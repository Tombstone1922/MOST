using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Most.Windows.Core;

internal static class ProfileDiagnostics
{
    internal sealed record Result(string ProfileId, string Summary, bool Available);

    public static async Task CheckAsync(IReadOnlyList<Profile> profiles, Func<Result, Task> report, CancellationToken ct)
    {
        await NativeCore.VerifyAsync(ct);
        var usedPorts = new ConcurrentDictionary<int, byte>();
        await Parallel.ForEachAsync(profiles, new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = ct },
            async (profile, token) => {
                var result = await CheckProfileAsync(profile, usedPorts, token);
                token.ThrowIfCancellationRequested();
                await report(result);
            });
    }

    private static async Task<Result> CheckProfileAsync(Profile profile, ConcurrentDictionary<int, byte> usedPorts, CancellationToken ct)
    {
        var folder = Path.Combine(Storage.Root, "runtime", Guid.NewGuid().ToString("N"));
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(24));
        var token = limit.Token;
        try {
            int port;
            do {
                token.ThrowIfCancellationRequested();
                port = ConnectionController.FreePort();
            } while (!usedPorts.TryAdd(port, 0));
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "probe.json");
            var config = ConfigBuilder.BuildDiagnostic(profile, port);
            await File.WriteAllTextAsync(path, config.ToJsonString(), token);
            using var job = new CoreJob();
            using var process = NativeCore.Start(path, test: false, isolated: true);
            job.Add(process);
            var stdout = process.StandardOutput.BaseStream.CopyToAsync(Stream.Null, token);
            var stderr = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            try {
                while (!await ConnectionController.PortOpenAsync(port, token)) {
                    if (process.HasExited) return new(profile.Id, "Не удалось запустить профиль", false);
                    await Task.Delay(150, token);
                }
                if (process.HasExited) return new(profile.Id, "Не удалось запустить профиль", false);
                var (health, latency) = await ConnectionController.ProbeProfileAsync(profile, port, token);
                if (!health.Active) return new(profile.Id, "Интернет через профиль недоступен", false);
                var exit = health.Country.Length == 0 ? "страна не определена" : health.Country;
                var match = RoutePolicy.ExitMatches(profile, health.Country);
                var description = match ? $"Доступно · {exit}" : $"Доступно · другой выход: {exit}";
                return new(profile.Id, latency is int ms ? $"{description} · {ms} мс" : description, true);
            } finally {
                job.Dispose();
                await process.WaitForExitAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3));
                try { await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (Exception e) when (e is IOException or OperationCanceledException) { }
            }
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
            return new(profile.Id, "Время проверки истекло", false);
        } catch (Exception e) when (e is not OperationCanceledException) {
            return new(profile.Id, "Не удалось проверить профиль", false);
        } finally {
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }
}
