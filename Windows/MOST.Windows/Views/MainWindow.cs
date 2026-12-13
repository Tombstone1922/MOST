using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Most.Windows.Core;
using Forms = System.Windows.Forms;

namespace Most.Windows.Views;

public sealed class MainWindow : Window
{
    private readonly AppModel _model = new();
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _connect;
    private readonly StackPanel _content = new();
    private readonly TextBlock _notice = Theme.Label("", 13, Theme.Accent);
    private readonly TextBlock _sideStatus = Theme.Label("Не подключено", 12, Theme.Muted);
    private readonly List<Button> _nav = new();
    private readonly int[] _navPages = { 0, 1, 2, 8, 4 };
    private readonly TextBlock _pendingText = Theme.Label("", 13);
    private readonly TextBlock _pageLabel = Theme.Label("MOST", 25);
    private Border? _pendingBanner;
    private Button? _applyChanges;
    private readonly List<ListBox> _serverLists = new();
    private readonly DockPanel _main;
    private readonly Dictionary<string, ProfileDiagnostics.Result> _profileResults = new();
    private CancellationTokenSource? _profileCheck;
    private Task? _profileCheckTask;
    private Button? _checkProfiles;
    private TextBlock? _checkProgress;
    private string _checkSummary = "";
    private bool _wideServerLayout;
    private Button? _serverConnect, _serverFavorite;
    private string _serverViewKey = "";
    private readonly Forms.NotifyIcon _tray;
    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };
    private Task? _updateLoop;
    private int _page;
    private bool _busy, _rendering, _allowClose, _closing, _favoritesOnly;
    private bool? _siteRu, _siteRf, _siteSu;
    private string? _siteDirectDraft, _siteProxyDraft;
    private string _search = "", _appSearch = "";
    private IReadOnlyList<DesktopApp> _catalog = Array.Empty<DesktopApp>();
    private List<string>? _appDraft;
    private TextBlock? _powerCaption;
    private TextBlock? _statusTitle, _statusDetail, _exit, _country, _route, _duration, _latency, _updateDetail;
    private Button? _power, _connectButton, _stopButton, _checkUpdate, _downloadUpdate, _installUpdate;
    private ProgressBar? _progress;
    private Border? _updateBanner;
    private string? _shownUpdate;

    public MainWindow()
    {
        Title = "MOST"; Width = 1180; Height = 820; MinWidth = 840; MinHeight = 620;
        Background = Theme.Background; Foreground = Theme.Text; FontFamily = new FontFamily("Segoe UI"); FontSize = 14;
        UseLayoutRounding = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(194) });
        grid.ColumnDefinitions.Add(new ColumnDefinition()); Content = grid;
        var side = new DockPanel();
        grid.Children.Add(new Border {
            Child = side, Background = Theme.Sidebar, BorderBrush = Theme.BorderColor, BorderThickness = new Thickness(0, 0, 1, 0)
        });
        var brand = Theme.Label("MOST", 29);
        brand.FontWeight = FontWeights.Bold;
        brand.Margin = new Thickness(26, 24, 10, 25);
        DockPanel.SetDock(brand, Dock.Top); side.Children.Add(brand);
        var footer = new StackPanel { Margin = new Thickness(18, 10, 18, 20) };
        footer.Children.Add(_sideStatus); footer.Children.Add(Theme.Label($"Windows · {AppModel.Version}", 11, Theme.Muted));
        var trayButton = Theme.Button("Свернуть в трей"); trayButton.FontSize = 12; trayButton.Margin = new Thickness(0, 8, 0, 0);
        trayButton.Click += (_, _) => Hide(); footer.Children.Add(trayButton);
        DockPanel.SetDock(footer, Dock.Bottom); side.Children.Add(footer);
        var navigation = new StackPanel { Margin = new Thickness(12, 0, 12, 0) };
        var titles = new[] { "Главная", "Подключения", "Подписки", "Правила", "Настройки" };
        var icons = new[] { "\uE80F", "\uE774", "\uE8F1", "\uE71D", "\uE713" };
        for (var i = 0; i < titles.Length; i++) {
            var index = i; var button = Theme.Nav(titles[i], icons[i]);
            button.Click += (_, _) => Navigate(_navPages[index]); navigation.Children.Add(button); _nav.Add(button);
        }
        side.Children.Add(navigation);
        var main = _main = new DockPanel { Margin = new Thickness(24, 23, 24, 24), MaxWidth = 1160, HorizontalAlignment = HorizontalAlignment.Stretch };
        Grid.SetColumn(main, 1); grid.Children.Add(main);
        var top = new DockPanel { Margin = new Thickness(0, 0, 0, 20) };
        var add = Theme.Button("Добавить подписку");
        add.Margin = new Thickness(12, 0, 0, 0);
        add.Click += async (_, _) => await ShowImportAsync();
        DockPanel.SetDock(add, Dock.Right); top.Children.Add(add);
        _pageLabel.VerticalAlignment = VerticalAlignment.Center;
        _pageLabel.FontWeight = FontWeights.SemiBold;
        _pageLabel.Margin = new Thickness(0);
        AutomationProperties.SetHeadingLevel(_pageLabel, AutomationHeadingLevel.Level1);
        top.Children.Add(_pageLabel);
        DockPanel.SetDock(top, Dock.Top); main.Children.Add(top);
        _notice.Margin = new Thickness(0, 0, 0, 12); _notice.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_notice, Dock.Top); main.Children.Add(_notice);
        var pending = new DockPanel(); _applyChanges = Theme.Button("Применить и переподключить", true); _applyChanges.Margin = new Thickness(12, 0, 0, 0);
        _applyChanges.Click += async (_, _) => await ConnectAsync(); DockPanel.SetDock(_applyChanges, Dock.Right); pending.Children.Add(_applyChanges); pending.Children.Add(_pendingText);
        _pendingBanner = Theme.Card(pending); _pendingBanner.Background = Theme.AccentSoft; _pendingBanner.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(_pendingBanner, Dock.Top); main.Children.Add(_pendingBanner);
        main.Children.Add(new ScrollViewer { Content = _content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled });
        _tray = new Forms.NotifyIcon { Text = "MOST", Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application, Visible = true };
        _tray.DoubleClick += (_, _) => Dispatcher.Invoke(Restore);
        _tray.BalloonTipClicked += (_, _) => Dispatcher.Invoke(() => { Restore(); Navigate(6); });
        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add("Открыть MOST", null, (_, _) => Dispatcher.Invoke(Restore));
        trayMenu.Items.Add("Отключить VPN", null, (_, _) => Dispatcher.InvokeAsync(async () => await StopAsync()));
        trayMenu.Items.Add("Проверить обновления", null, (_, _) => Dispatcher.InvokeAsync(async () => { Restore(); Navigate(6); await _model.Updates.CheckAsync(_lifetime.Token); }));
        trayMenu.Items.Add("Выход", null, (_, _) => Dispatcher.Invoke(Close)); _tray.ContextMenuStrip = trayMenu;
        _model.Changed += () => Dispatcher.InvokeAsync(() => { if (!_closing) { if (_page == 1 && _serverLists.Count > 0 && _serverViewKey == ServerViewKey()) UpdateServerSelection(); else Render(); } });
        _model.Connection.Changed += _ => Dispatcher.InvokeAsync(() => { if (!_closing) UpdateStatus(); });
        _model.Updates.Changed += () => Dispatcher.InvokeAsync(() => {
            if (_closing) return;
            if (_shownUpdate != _model.Updates.Available?.Version && _page is 0 or 6) Render();
            else UpdateStatus();
        });
        SizeChanged += (_, _) => RefreshServerLayout();
        StateChanged += (_, _) => RefreshServerLayout();
        DpiChanged += (_, _) => RefreshServerLayout();
        _clock.Tick += (_, _) => UpdateStatus(); _clock.Start();
        Loaded += async (_, _) => {
            await RunAsync(async () => { await _model.InitializeAsync(_lifetime.Token); Render(); });
            if (_model.Initialized) _updateLoop = ObserveUpdatesAsync(_lifetime.Token);
        };
        Closing += async (_, e) => {
            if (_allowClose) return; e.Cancel = true;
            if (_closing) return;
            _closing = true; Notice("Завершаем соединение…"); _clock.Stop();
            _lifetime.Cancel(); _connect?.Cancel();
            try { if (_profileCheckTask != null) await _profileCheckTask; await _model.StopAsync(); if (_updateLoop != null) await _updateLoop; }
            catch (OperationCanceledException) { }
            catch (Exception) { }
            _allowClose = true; _tray.Dispose(); Close();
        };
        Render();
    }
    private void Navigate(int page) { _page = page; Render(); }
    private bool IsWideServerLayout() =>
        WindowState == WindowState.Maximized && ActualWidth * VisualTreeHelper.GetDpi(this).DpiScaleX >= 1600;
    private void RefreshServerLayout()
    {
        if (_page == 1 && _wideServerLayout != IsWideServerLayout()) Render();
    }
    private void Restore() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void Notice(string text) { _notice.Text = text; _notice.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible; }
    private async Task RunAsync(Func<Task> action)
    {
        if (_busy || _lifetime.IsCancellationRequested) return;
        SetBusy(true); Notice("");
        try { await action(); }
        catch (OperationCanceledException) { if (!_closing) Notice("Операция отменена"); }
        catch (Exception e) { if (!_closing) Notice(e is UserError ? e.Message : $"Не удалось выполнить действие ({e.GetType().Name}). Попробуйте ещё раз."); }
        finally { SetBusy(false); }
    }
    private void SetBusy(bool busy)
    {
        _busy = busy; foreach (var nav in _nav) nav.IsEnabled = !busy;
        if (!busy && !_closing && _page != 1) Render(); else UpdateStatus();
    }
    private void Render()
    {
        _rendering = true;
        try {
            _powerCaption = null;
            _content.Children.Clear(); _statusTitle = _statusDetail = _exit = _country = _route = _duration = _latency = _updateDetail = null;
            _power = _connectButton = _stopButton = _checkUpdate = _downloadUpdate = _installUpdate = null; _progress = null; _updateBanner = null;
            _shownUpdate = _model.Updates.Available?.Version;
            _serverLists.Clear();
            _serverConnect = _serverFavorite = _checkProfiles = null;
            _checkProgress = null;
            _wideServerLayout = _page == 1 && IsWideServerLayout();
            _main.MaxWidth = _wideServerLayout ? 1800 : 1160;
            var active = _page is 3 or 7 or 8 ? 8 : _page is 5 or 6 ? 4 : _page;
            for (var i = 0; i < _nav.Count; i++) { _nav[i].Background = _navPages[i] == active ? Theme.AccentSoft : Brushes.Transparent; _nav[i].Foreground = _navPages[i] == active ? Theme.Accent : Theme.Muted; }
            _pageLabel.Text = _page switch { 0 => "Главная", 1 => "Подключения", 2 => "Подписки", 3 or 7 or 8 => "Правила подключения", 5 or 6 or 4 => "Настройки MOST", _ => "MOST" };
            switch (_page) { case 0: Home(); break; case 1: Servers(); break; case 2: Subscriptions(); break; case 3: Apps(); break; case 4: Settings(); break; case 5: Logs(); break; case 6: Updates(); break; case 7: Sites(); break; case 8: Rules(); break; }
        } finally { _rendering = false; }
        UpdateStatus();
    }
    private void Heading(string title, string subtitle)
    {
        var heading = Theme.Label(title, 21); heading.FontWeight = FontWeights.SemiBold;
        _content.Children.Add(heading); var sub = Theme.Label(subtitle, 13, Theme.Muted); sub.Margin = new Thickness(0, 0, 0, 22); _content.Children.Add(sub);
    }
    private void Home()
    {
        var connection = new StackPanel();
        _statusTitle = Theme.Label("", 26);
        _statusTitle.FontWeight = FontWeights.SemiBold;
        _statusTitle.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetLiveSetting(_statusTitle, AutomationLiveSetting.Polite);
        connection.Children.Add(_statusTitle);

        _power = Theme.Button("Подключить VPN", radius: 52);
        _power.Width = _power.Height = 104;
        _power.HorizontalAlignment = HorizontalAlignment.Center;
        _power.Padding = new Thickness(0);
        _power.Margin = new Thickness(0, 12, 0, 12);
        // Keep the readable action outside the glyph button and expose the same name to UI Automation.
        _power.FontFamily = new FontFamily("Segoe MDL2 Assets");
        _power.FontSize = 39;
        _power.Content = "\uE7E8";
        _power.Click += async (_, _) => { if (_model.Connection.HasSession) await StopAsync(); else await ConnectAsync(); };
        connection.Children.Add(_power);

        _powerCaption = Theme.Label("", 16, Theme.Accent);
        _powerCaption.FontWeight = FontWeights.SemiBold;
        _powerCaption.TextAlignment = TextAlignment.Center;
        connection.Children.Add(_powerCaption);
        _statusDetail = Theme.Label("", 13, Theme.Muted);
        _statusDetail.TextAlignment = TextAlignment.Center;
        _statusDetail.Margin = new Thickness(0, 0, 0, 16);
        connection.Children.Add(_statusDetail);

        var route = new DockPanel { LastChildFill = true };
        var servers = Theme.Button("Все подключения");
        servers.Margin = new Thickness(12, 0, 0, 0);
        servers.VerticalAlignment = VerticalAlignment.Center;
        servers.Click += (_, _) => Navigate(1);
        DockPanel.SetDock(servers, Dock.Right);
        route.Children.Add(servers);

        var routeSummary = new StackPanel();
        routeSummary.Children.Add(Theme.Label("Текущий маршрут", 12, Theme.Muted));
        _route = Theme.Label("", 14);
        _route.Margin = new Thickness(0);
        routeSummary.Children.Add(_route);
        route.Children.Add(routeSummary);
        connection.Children.Add(new Border {
            Child = route, Background = Theme.Panel, CornerRadius = new CornerRadius(18),
            BorderBrush = Theme.BorderColor, BorderThickness = new Thickness(1), Padding = new Thickness(15)
        });

        var hero = Theme.Card(connection);
        hero.Background = Theme.ConnectionBackground;
        _content.Children.Add(Theme.AdaptiveColumns(hero, Theme.Card(QuickCountries())));

        var stats = new UniformGrid { Columns = 2 };
        stats.SizeChanged += (_, e) => {
            var columns = e.NewSize.Width >= 640 ? 4 : 2;
            if (stats.Columns != columns) stats.Columns = columns;
        };
        _country = Stat(stats, "Страна выхода");
        _exit = Stat(stats, "IP-адрес");
        _duration = Stat(stats, "Время сеанса");
        _latency = Stat(stats, "Отклик");
        _content.Children.Add(Theme.Card(stats));

        var update = new DockPanel(); var open = Theme.Button("Посмотреть", true); open.Margin = new Thickness(10, 0, 0, 0);
        open.Click += (_, _) => Navigate(6); DockPanel.SetDock(open, Dock.Right); update.Children.Add(open);
        update.Children.Add(Theme.Label("Доступно обновление MOST. Посмотрите, что нового.", 13));
        _updateBanner = Theme.Card(update); _updateBanner.Background = Theme.AccentSoft; _content.Children.Add(_updateBanner);
    }
    private static TextBlock Stat(Panel grid, string title)
    {
        var panel = new StackPanel { Margin = new Thickness(4) };
        panel.Children.Add(Theme.Label(title, 12, Theme.Muted));
        var value = Theme.Label("—", 16);
        value.FontWeight = FontWeights.SemiBold;
        value.Margin = new Thickness(0);
        panel.Children.Add(value);
        grid.Children.Add(new Border {
            Background = Theme.Sidebar, CornerRadius = new CornerRadius(14),
            Child = panel, Padding = new Thickness(10), Margin = new Thickness(4)
        });
        return value;
    }
    private sealed record Choice(string Id, string Title) { public override string ToString() => Title; }
    private ComboBox GroupPicker(string selected, bool all)
    {
        var groups = Theme.Combo(); groups.HorizontalAlignment = HorizontalAlignment.Stretch; groups.Margin = new Thickness(0, 0, 0, 12);
        if (all) groups.Items.Add(new Choice("", "Все подписки"));
        foreach (var sub in _model.State.Subscriptions) groups.Items.Add(new Choice(sub.Id, sub.Name));
        if (_model.State.Profiles.Any(p => p.GroupId == "local")) groups.Items.Add(new Choice("local", "Мои подключения"));
        groups.SelectedItem = groups.Items.Cast<Choice>().FirstOrDefault(x => x.Id == selected) ?? groups.Items.Cast<Choice>().FirstOrDefault();
        AutomationProperties.SetName(groups, "Подписка"); return groups;
    }
    private StackPanel QuickCountries()
    {
        var box = new StackPanel();
        var title = Theme.Label("Выбор страны", 21);
        title.FontWeight = FontWeights.SemiBold;
        box.Children.Add(title);
        if (_model.State.Profiles.Count == 0) {
            box.Children.Add(Theme.Label("Добавьте подписку или ссылку на сервер, чтобы выбрать маршрут.", 13, Theme.Muted));
            return box;
        }
        box.Children.Add(Theme.Label("Подписка", 13, Theme.Muted));
        var groupId = _model.State.AutoCountry ? _model.State.AutoGroupId : _model.State.GroupFilter;
        var picker = GroupPicker(groupId, false); box.Children.Add(picker);
        box.Children.Add(Theme.Label("Тип подключения", 13, Theme.Muted));
        var isDirect = _model.State.DirectRoutes;
        var countries = new UniformGrid { Columns = 2 };
        var hint = Theme.Label("", 13, Theme.Muted);
        hint.Margin = new Thickness(0, 6, 0, 0);
        void Populate() {
            countries.Children.Clear();
            var group = (picker.SelectedItem as Choice)?.Id ?? "";
            var direct = isDirect;
            var byCountry = _model.State.Profiles
                .Where(p => p.GroupId == group && p.IsBridge != direct)
                .GroupBy(p => p.Country)
                .Where(profiles => profiles.Key.Length > 0)
                .OrderBy(profiles => profiles.Key);
            foreach (var profiles in byCountry) {
                var code = profiles.Key;
                var total = profiles.Count();
                var active = _model.State.AutoCountry && _model.State.AutoCountryCode == code && _model.State.AutoGroupId == group && _model.State.AutoDirect == direct;
                var name = RoutePolicy.CountryName(code);
                var button = Theme.Button(name, radius: 17);
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.BorderBrush = active ? Theme.Accent : Theme.BorderColor;
                button.Background = active ? Theme.AccentSoft : Theme.Sidebar;
                var info = new StackPanel();
                var countryName = Theme.Label(name, 14, active ? Theme.Accent : Theme.Text);
                countryName.FontWeight = FontWeights.SemiBold;
                countryName.Margin = new Thickness(0, 0, 0, 2);
                info.Children.Add(CountryFlags.WithLabel(countryName, code, !direct));
                var count = Theme.Label($"Подключений: {total}", 12, Theme.Muted);
                count.Margin = new Thickness(0);
                info.Children.Add(count);
                button.Content = info;
                AutomationProperties.SetName(button, $"{name}, подключений: {total}");
                if (active) AutomationProperties.SetItemStatus(button, "Выбрано");
                button.IsEnabled = !_busy;
                button.Click += async (_, _) => await RunAsync(() => _model.ChooseCountryAsync(group, code, direct, _lifetime.Token));
                countries.Children.Add(button);
            }
            hint.Text = countries.Children.Count == 0 ? "Для этого типа подключения нет стран. Попробуйте другую подписку или тип подключения."
                : "При сбое MOST попробует другое соединение в выбранной стране.";
        }
        box.Children.Add(Theme.RouteType(isDirect, selected => { isDirect = selected; Populate(); }));
        picker.SelectionChanged += (_, _) => Populate();
        Populate();
        box.Children.Add(countries);
        box.Children.Add(hint);
        return box;
    }
    private async Task ConnectAsync()
    {
        if (_profileCheck != null) {
            Notice("Сначала завершите или отмените проверку подключений.");
            return;
        }
        await RunAsync(async () => {
            _connect?.Cancel(); _connect?.Dispose(); _connect = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            await _model.ConnectAsync(_connect.Token); _page = 0; Render();
        });
    }
    private async Task StopAsync()
    {
        _connect?.Cancel();
        try { await _model.StopAsync(); if (!_closing) Notice(""); }
        catch (Exception e) { Notice("Не удалось завершить соединение: " + e.GetType().Name); }
        UpdateStatus();
    }
    private void UpdateStatus()
    {
        var status = _model.Connection.Status; var connection = _model.Connection;
        if (_statusTitle != null) _statusTitle.Text = status.Title;
        if (_statusDetail != null) _statusDetail.Text = status.Detail;
        if (_exit != null) _exit.Text = status.Ip.Length > 0 ? status.Ip : "—";
        if (_country != null) {
            var code = status.Country.ToLowerInvariant();
            _country.Text = code switch {
                "" => "—",
                "ru" => RoutePolicy.CountryName("msk"),
                "al" or "de" or "ee" or "fi" or "nl" or "pl" => RoutePolicy.CountryName(code),
                _ => status.Country
            };
        }
        if (_latency != null) _latency.Text = connection.LatencyMs is int ms ? $"{ms} мс" : "—";
        if (_duration != null) _duration.Text = connection.ConnectedSince is DateTimeOffset since ? (DateTimeOffset.Now - since).ToString(@"hh\:mm\:ss") : "—";
        if (_route != null) {
            var selected = _model.State.Selected;
            var mode = _model.State.AutoCountry ? $"Автоподбор · {RoutePolicy.CountryName(_model.State.AutoCountryCode)} · {(_model.State.AutoDirect ? "Прямое" : "Мостовое")}" : selected == null ? "Добавьте подписку, чтобы начать" : $"{RoutePolicy.CountryName(selected.Country)} · {selected.RouteLabel} · вручную";
            _route.Text = mode + (status.Profile != null ? "\nСейчас: " + status.Profile.Name + " · " + status.Profile.Transport.ToUpperInvariant() : selected != null ? "\n" + selected.Name : "");
        }
        if (_connectButton != null) { _connectButton.IsEnabled = !_busy && _model.State.Selected != null; _connectButton.Content = connection.HasSession ? "Переподключить" : "Подключить"; }
        if (_stopButton != null) { _stopButton.IsEnabled = connection.HasSession; _stopButton.Visibility = connection.HasSession ? Visibility.Visible : Visibility.Collapsed; }
        if (_power != null) {
            var action = !connection.HasSession ? "Подключить VPN" : status.Busy ? "Отменить подключение" : "Отключить VPN";
            _power.IsEnabled = connection.HasSession || (!_busy && _model.State.Selected != null);
            _power.Background = status.Active ? Theme.Accent : Theme.Input;
            _power.Foreground = status.Active ? Theme.Background : status.Busy ? Theme.Warning : Theme.Accent;
            _power.BorderBrush = status.Busy ? Theme.Warning : Theme.Accent;
            AutomationProperties.SetName(_power, action);
            _power.ToolTip = action;
            if (_powerCaption != null) _powerCaption.Text = action;
        }
        _sideStatus.Text = status.Active ? "●  VPN подключён" : status.Busy ? "●  Подключение…" : "○  Не подключено";
        _sideStatus.Foreground = status.Active ? Theme.Accent : Theme.Muted;
        _tray.Text = status.Active ? "MOST — подключено" : "MOST — " + (status.Busy ? "подключение" : "нет соединения");
        var updates = _model.Updates;
        if (_updateBanner != null) _updateBanner.Visibility = updates.Available == null ? Visibility.Collapsed : Visibility.Visible;
        if (_updateDetail != null) _updateDetail.Text = updates.Message + (updates.Busy && updates.Progress > 0 ? $"  {updates.Progress}%" : "");
        if (_checkUpdate != null) _checkUpdate.IsEnabled = !updates.Busy && !_busy;
        if (_downloadUpdate != null) { _downloadUpdate.IsEnabled = updates.Available != null && !updates.Busy && !_busy; _downloadUpdate.Visibility = updates.Available != null && updates.DownloadedPath == null ? Visibility.Visible : Visibility.Collapsed; }
        if (_installUpdate != null) { _installUpdate.IsEnabled = !updates.Busy && !_busy; _installUpdate.Visibility = updates.DownloadedPath == null ? Visibility.Collapsed : Visibility.Visible; }
        if (_progress != null) { _progress.Value = updates.Progress; _progress.Visibility = updates.Busy ? Visibility.Visible : Visibility.Collapsed; _progress.IsIndeterminate = updates.Busy && updates.Progress == 0; }
        _nav[4].Foreground = updates.Available != null ? Theme.Accent : (_page is 4 or 5 or 6 ? Theme.Accent : Theme.Muted);
        if (_pendingBanner != null) _pendingBanner.Visibility = _model.RulesPending || _model.RoutePending ? Visibility.Visible : Visibility.Collapsed;
        _pendingText.Text = _model.RulesPending ? "Сохранены новые правила. Текущее соединение ещё использует прежние настройки." : "Выбрано другое подключение. Оно ещё не применено.";
        if (_applyChanges != null) _applyChanges.IsEnabled = !_busy && !status.Busy;
        if (_page == 1) UpdateServerSelection();
    }
    private void Servers()
    {
        Heading("Выбор сервера", "Выберите конкретный сервер или воспользуйтесь автоподбором на главной.");
        var controls = new StackPanel(); var row = new WrapPanel(); var groups = GroupPicker(_model.State.GroupFilter, true); row.Children.Add(groups);
        var countries = Theme.Combo(); countries.Margin = new Thickness(10, 0, 0, 12);
        foreach (var code in new[] { "", "al", "de", "nl", "pl", "msk", "fi", "ee" }) countries.Items.Add(new Choice(code, code.Length == 0 ? "Все страны" : RoutePolicy.CountryName(code)));
        countries.SelectedItem = countries.Items.Cast<Choice>().FirstOrDefault(c => c.Id == _model.State.CountryFilter) ?? countries.Items[0];
        AutomationProperties.SetName(countries, "Страна"); row.Children.Add(countries); controls.Children.Add(row);
        var options = new WrapPanel();
        var direct = Theme.Check("Прямые подключения", _model.State.DirectRoutes);
        direct.Margin = new Thickness(0, 6, 24, 13);
        if (!_wideServerLayout) options.Children.Add(direct);
        var favorites = Theme.Check("Только избранное", _favoritesOnly);
        options.Children.Add(favorites);
        controls.Children.Add(options);
        controls.Children.Add(Theme.Label("Найти подключение", 13, Theme.Muted));
        var search = Theme.TextInput(_search);
        AutomationProperties.SetName(search, "Поиск сервера");
        controls.Children.Add(search);

        var check = Theme.Button("Проверить все соединения");
        check.Click += async (_, _) => {
            if (_profileCheck != null) {
                _profileCheck.Cancel();
                return;
            }
            var operation = CheckProfilesAsync();
            _profileCheckTask = operation;
            await operation;
            if (ReferenceEquals(_profileCheckTask, operation)) _profileCheckTask = null;
        };
        _checkProfiles = check;
        _checkProgress = Theme.Label("", 13, Theme.Muted);
        var toolbar = new WrapPanel();
        toolbar.Children.Add(check);
        toolbar.Children.Add(_checkProgress);
        controls.Children.Add(toolbar);

        (StackPanel Panel, ListBox List, TextBlock Count) CreateColumn(string name)
        {
            var panel = new StackPanel();
            if (name.Length > 0) {
                var heading = Theme.Label(name, 19);
                heading.FontWeight = FontWeights.SemiBold;
                AutomationProperties.SetHeadingLevel(heading, AutomationHeadingLevel.Level2);
                panel.Children.Add(heading);
            }
            var count = Theme.Label("", 12, Theme.Muted);
            panel.Children.Add(count);
            var list = new ListBox {
                Background = Theme.Panel, Foreground = Theme.Text, BorderThickness = new Thickness(0),
                MinHeight = 200, MaxHeight = _wideServerLayout ? Math.Max(330, ActualHeight - 360) : 330,
                Margin = new Thickness(0, 0, 0, 14), FontSize = 14, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                ItemTemplate = ServerRowTemplate(),
            };
            AutomationProperties.SetName(list, name.Length == 0 ? "Подключения" : name);
            list.SelectionChanged += async (_, _) => {
                if (!_rendering && list.SelectedItem is ServerRow selected)
                    await RunAsync(() => _model.SelectAsync(selected.Profile.Id, _lifetime.Token));
            };
            _serverLists.Add(list);
            panel.Children.Add(list);
            return (panel, list, count);
        }

        var first = CreateColumn(_wideServerLayout ? "Прямые" : "");
        var second = _wideServerLayout ? CreateColumn("Мостовые") : first;
        controls.Children.Add(_wideServerLayout ? Theme.Columns(first.Panel, second.Panel) : first.Panel);

        void Populate()
        {
            var previous = _rendering;
            _rendering = true;
            try {
                var profiles = FilteredServers();
                if (_wideServerLayout) {
                    UpdateColumn(first, profiles.Where(p => !p.IsBridge));
                    UpdateColumn(second, profiles.Where(p => p.IsBridge));
                } else UpdateColumn(first, profiles);
                _serverViewKey = ServerViewKey();
                UpdateServerSelection();
            } finally { _rendering = previous; }
        }

        void UpdateColumn((StackPanel Panel, ListBox List, TextBlock Count) column, IEnumerable<Profile> profiles)
        {
            var rows = profiles.Select(profile => new ServerRow(profile, _profileResults.GetValueOrDefault(profile.Id))).ToArray();
            column.List.ItemsSource = rows;
            column.Count.Text = rows.Length == 0 ? "Нет подключений" : $"Подключений: {rows.Length}";
        }

        async Task Filter()
        {
            if (_rendering) return;
            await RunAsync(() => _model.FiltersAsync(
                (groups.SelectedItem as Choice)?.Id ?? "", ((Choice)countries.SelectedItem).Id,
                direct.IsChecked == true, _lifetime.Token));
        }
        groups.SelectionChanged += async (_, _) => await Filter();
        countries.SelectionChanged += async (_, _) => await Filter();
        direct.Checked += async (_, _) => await Filter();
        direct.Unchecked += async (_, _) => await Filter();
        favorites.Checked += (_, _) => { _favoritesOnly = true; Populate(); };
        favorites.Unchecked += (_, _) => { _favoritesOnly = false; Populate(); };
        search.TextChanged += (_, _) => { _search = search.Text; Populate(); };

        var actions = new WrapPanel();
        var connect = Theme.Button("Подключить", true);
        connect.Click += async (_, _) => await ConnectAsync();
        actions.Children.Add(connect);
        var star = Theme.Button("В избранное");
        star.Click += async (_, _) => {
            if (_serverLists.Select(list => list.SelectedItem).OfType<ServerRow>().FirstOrDefault() is { } selected)
                await RunAsync(() => _model.FavoriteAsync(selected.Profile.Id, _lifetime.Token));
        };
        actions.Children.Add(star);
        controls.Children.Add(actions);
        _content.Children.Add(Theme.Card(controls));
        _serverConnect = connect;
        _serverFavorite = star;
        Populate();
    }

    private static DataTemplate ServerRowTemplate()
    {
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(FrameworkElement.MarginProperty, new Thickness(12));
        var title = new FrameworkElementFactory(typeof(TextBlock));
        title.SetBinding(TextBlock.TextProperty, new Binding("Profile.FriendlyName"));
        title.SetValue(TextBlock.FontWeightProperty, FontWeights.SemiBold);
        var heading = new FrameworkElementFactory(typeof(DockPanel));
        var flagStyle = new Style(typeof(Image));
        var noFlag = new Trigger { Property = Image.SourceProperty, Value = null };
        noFlag.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Collapsed));
        flagStyle.Triggers.Add(noFlag);
        foreach (var part in new[] { "origin", "destination" }) {
            var flag = new FrameworkElementFactory(typeof(Image));
            flag.SetBinding(Image.SourceProperty, new Binding("Profile") { Converter = CountryFlags.Source, ConverterParameter = part });
            flag.SetValue(FrameworkElement.StyleProperty, flagStyle);
            flag.SetValue(FrameworkElement.WidthProperty, 19.0);
            flag.SetValue(FrameworkElement.HeightProperty, 14.0);
            flag.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 5, 0));
            heading.AppendChild(flag);
        }
        heading.AppendChild(title);
        row.AppendChild(heading);
        var detail = new FrameworkElementFactory(typeof(TextBlock));
        detail.SetBinding(TextBlock.TextProperty, new Binding("Profile.Name"));
        detail.SetValue(TextBlock.ForegroundProperty, Theme.Muted);
        detail.SetValue(TextBlock.FontSizeProperty, 12.0);
        detail.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        row.AppendChild(detail);
        var diagnostic = new FrameworkElementFactory(typeof(TextBlock));
        diagnostic.SetBinding(TextBlock.TextProperty, new Binding(nameof(ServerRow.CheckText)));
        diagnostic.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(ServerRow.CheckColor)));
        diagnostic.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(ServerRow.CheckVisibility)));
        diagnostic.SetValue(TextBlock.FontSizeProperty, 12.0);
        row.AppendChild(diagnostic);
        return new DataTemplate { VisualTree = row };
    }

    private sealed class ServerRow(Profile profile, ProfileDiagnostics.Result? result) : INotifyPropertyChanged
    {
        private ProfileDiagnostics.Result? _result = result;
        public Profile Profile { get; } = profile;
        public string CheckText => _result?.Summary ?? "";
        public Brush CheckColor => _result?.Available == true ? Theme.Accent : Theme.Warning;
        public Visibility CheckVisibility => _result == null ? Visibility.Collapsed : Visibility.Visible;
        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetResult(ProfileDiagnostics.Result? value)
        {
            _result = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    private async Task CheckProfilesAsync()
    {
        if (_busy || _closing || _model.Connection.HasSession) return;
        var profiles = ProfilesForCheck().ToArray();
        if (profiles.Length == 0) return;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _profileCheck = request;
        var completed = 0;
        var available = 0;
        foreach (var profile in profiles) _profileResults.Remove(profile.Id);
        foreach (var row in VisibleServerRows()) row.SetResult(_profileResults.GetValueOrDefault(row.Profile.Id));
        _checkSummary = $"Проверено: 0 из {profiles.Length}";
        UpdateServerSelection();
        try {
            await ProfileDiagnostics.CheckAsync(profiles, result => Dispatcher.InvokeAsync(() => {
                if (request.IsCancellationRequested || _closing) return;
                _profileResults[result.ProfileId] = result;
                foreach (var row in VisibleServerRows().Where(row => row.Profile.Id == result.ProfileId)) row.SetResult(result);
                completed++;
                if (result.Available) available++;
                _checkSummary = $"Проверено: {completed} из {profiles.Length} · доступно: {available}";
                if (_checkProgress != null) _checkProgress.Text = _checkSummary;
            }).Task, request.Token);
        } catch (OperationCanceledException) when (request.IsCancellationRequested) {
            _checkSummary = $"Проверка отменена · проверено: {completed} из {profiles.Length}";
        } catch (Exception error) {
            _checkSummary = error is UserError ? error.Message : "Не удалось запустить проверку соединений.";
        } finally {
            _profileCheck = null;
            if (!_closing) UpdateServerSelection();
        }
    }

    private void Subscriptions()
    {
        Heading("Ваши подписки", "Все направления в одном месте. Назовите подписки так, как удобно вам.");
        if (_model.State.Subscriptions.Count > 0) _content.Children.Add(RefreshSubscriptionsButton());
        foreach (var sub in _model.State.Subscriptions) {
            var card = new StackPanel(); card.Children.Add(Theme.Label(sub.Name, 21));
            card.Children.Add(Theme.Label(new Uri(sub.Url).Host, 12, Theme.Muted));
            var profiles = _model.State.Profiles.Where(p => p.GroupId == sub.Id).ToArray();
            var badges = new WrapPanel(); badges.Children.Add(Theme.Pill($"{profiles.Length} подключений", true));
            badges.Children.Add(Theme.Pill($"{profiles.Count(p => p.IsBridge)} мостов")); badges.Children.Add(Theme.Pill($"{profiles.Count(p => !p.IsBridge)} прямых")); card.Children.Add(badges);
            card.Children.Add(Theme.Label(AppModel.UsageText(sub.Usage), 13, Theme.Muted));
            card.Children.Add(Theme.Label(sub.Updated is DateTimeOffset updated ? "Обновлено " + updated.ToString("dd.MM · HH:mm") : "Ещё не обновлялась", 11, Theme.Muted));
            var actions = new WrapPanel();
            var refresh = Theme.Button("Обновить"); refresh.IsEnabled = !_busy; refresh.Click += async (_, _) => await RunAsync(() => _model.RefreshAsync(sub.Id, _lifetime.Token)); actions.Children.Add(refresh);
            var rename = Theme.Button("Переименовать"); rename.Click += async (_, _) => { var value = AskText("Название подписки", sub.Name); if (value != null) await RunAsync(() => _model.RenameAsync(sub.Id, value, _lifetime.Token)); }; actions.Children.Add(rename);
            var remove = Theme.Button("Удалить"); remove.Click += async (_, _) => {
                if (MessageBox.Show(this, "Удалить подписку и её подключения с этого компьютера?", "MOST", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    await RunAsync(() => _model.RemoveAsync(sub.Id, _lifetime.Token));
            }; actions.Children.Add(remove); card.Children.Add(actions); _content.Children.Add(Theme.Card(card));
        }
        if (_model.State.Subscriptions.Count == 0) {
            var empty = new StackPanel(); empty.Children.Add(Theme.Label("Начнём с подписки", 22)); empty.Children.Add(Theme.Label("Вставьте ссылку от вашего VPN-провайдера. MOST добавит доступные страны и подключения.", 14, Theme.Muted));
            var add = Theme.Button("Добавить подписку", true); add.Click += async (_, _) => await ShowImportAsync(); empty.Children.Add(add); _content.Children.Add(Theme.Card(empty));
        }
        _content.Children.Add(Theme.Label($"Мои подключения без подписки: {_model.State.Profiles.Count(p => p.GroupId == "local")}", 12, Theme.Muted));
    }
    private Button RefreshSubscriptionsButton()
    {
        var refresh = Theme.Button("Обновить подписки", true);
        refresh.HorizontalAlignment = HorizontalAlignment.Left;
        refresh.IsEnabled = !_busy && _model.State.Subscriptions.Count > 0;
        refresh.Click += async (_, _) => await RunAsync(async () => {
            var (updated, failed) = await _model.RefreshAllAsync(_lifetime.Token);
            Notice(failed == 0 ? $"Подписки обновлены: {updated}." : $"Обновлено: {updated} · с ошибкой: {failed}.");
        });
        return refresh;
    }

    private void Apps()
    {
        BackToRules();
        Heading("Какие приложения работают без VPN?", "Отметьте программы, которым нужно прямое подключение к интернету.");
        _appDraft ??= _model.State.ExcludedApps.ToList();
        var card = new StackPanel(); var actions = new WrapPanel();
        var running = Theme.Button("Показать запущенные приложения"); running.IsEnabled = !_busy;
        running.Click += async (_, _) => await RunAsync(async () => { _catalog = await Task.Run(AppCatalog.Running, _lifetime.Token); }); actions.Children.Add(running);
        var add = Theme.Button("Выбрать .exe"); add.Click += (_, _) => {
            var file = new Microsoft.Win32.OpenFileDialog { Filter = "Программы Windows (*.exe)|*.exe", CheckFileExists = true, Multiselect = true };
            if (file.ShowDialog(this) == true) { _appDraft.AddRange(file.FileNames.Where(p => !_appDraft.Contains(p, StringComparer.OrdinalIgnoreCase))); Render(); }
        }; actions.Children.Add(add); card.Children.Add(actions);
        card.Children.Add(Theme.Label("Найти приложение", 13, Theme.Muted));
        var search = Theme.TextInput(_appSearch); AutomationProperties.SetName(search, "Поиск приложения"); card.Children.Add(search);
        var appList = new StackPanel();
        var all = _catalog.Concat(_appDraft.Select(p => new DesktopApp(Path.GetFileNameWithoutExtension(p), p)))
            .DistinctBy(p => p.Path, StringComparer.OrdinalIgnoreCase).OrderByDescending(p => _appDraft.Contains(p.Path, StringComparer.OrdinalIgnoreCase)).ThenBy(p => p.Name).ToArray();
        void Populate() {
            appList.Children.Clear();
            foreach (var app in all.Where(a => a.Name.Contains(_appSearch, StringComparison.OrdinalIgnoreCase) || Path.GetFileName(a.Path).Contains(_appSearch, StringComparison.OrdinalIgnoreCase))) {
                var check = Theme.Check(app.Name + "   ·   " + Path.GetFileName(app.Path), _appDraft.Contains(app.Path, StringComparer.OrdinalIgnoreCase)); check.ToolTip = app.Path;
                check.Checked += (_, _) => { if (!_appDraft.Contains(app.Path, StringComparer.OrdinalIgnoreCase)) _appDraft.Add(app.Path); };
                check.Unchecked += (_, _) => _appDraft.RemoveAll(p => p.Equals(app.Path, StringComparison.OrdinalIgnoreCase)); appList.Children.Add(check);
            }
        }
        Populate(); search.TextChanged += (_, _) => { _appSearch = search.Text; Populate(); };
        card.Children.Add(new ScrollViewer { Content = appList, MaxHeight = 310, MinHeight = 100, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var save = Theme.Button("Сохранить исключения", true); save.Margin = new Thickness(0, 18, 0, 8); save.IsEnabled = !_busy;
        save.Click += async (_, _) => await RunAsync(async () => { await _model.SaveSettingsAsync(_model.State.TunMode, _appDraft, _lifetime.Token); Notice(_model.Connection.HasSession ? "Исключения сохранены. Примените изменения кнопкой сверху." : "Исключения сохранятся и применятся при подключении."); }); card.Children.Add(save);
        _content.Children.Add(Theme.Card(card));
        _content.Children.Add(Theme.Label("Галочка означает «без VPN». Исключения применяются после переподключения в полном режиме VPN. Для игры и лаунчера иногда нужно отметить оба .exe.", 12, Theme.Muted));
    }
    private void Settings()
    {
        Heading("Настройки", "Сделайте MOST удобным для себя.");
        var card = new StackPanel(); card.Children.Add(Theme.Label("Режим подключения", 20));
        var tun = Theme.Check("VPN для всего компьютера", _model.State.TunMode); card.Children.Add(tun);
        card.Children.Add(Theme.Label("Приложения используют VPN, кроме ваших исключений. Если выключить, останется локальный прокси для ручной настройки программ.", 13, Theme.Muted));
        var save = Theme.Button("Сохранить режим", true); save.Click += async (_, _) => await RunAsync(() => _model.SaveSettingsAsync(tun.IsChecked == true, _model.State.ExcludedApps, _lifetime.Token)); card.Children.Add(save);
        card.Children.Add(Theme.Label("Изменение режима применяется после переподключения.", 12, Theme.Muted));
        if (_model.Connection.ProxyAddress.Length > 0) card.Children.Add(Theme.Label(_model.Connection.ProxyAddress, 12, Theme.Muted)); _content.Children.Add(Theme.Card(card));
        var links = new WrapPanel();
        var logs = Theme.Button("Журнал подключения"); logs.Click += (_, _) => Navigate(5); links.Children.Add(logs);
        var rules = Theme.Button("Правила подключения"); rules.Click += (_, _) => Navigate(8); links.Children.Add(rules); _content.Children.Add(links);
        var info = new StackPanel(); info.Children.Add(Theme.Label("MOST · " + AppModel.Version, 20)); info.Children.Add(Theme.Label("Связь без границ", 14, Theme.Accent));
        info.Children.Add(Theme.Label("Ваши подписки и настройки сохраняются на компьютере и защищаются вашей учётной записью Windows.", 13, Theme.Muted));
        var update = Theme.Button("Обновления MOST →"); update.Click += (_, _) => Navigate(6); info.Children.Add(update); _content.Children.Add(Theme.Card(info));
    }
    private void Sites()
    {
        BackToRules();
        Heading("Сайты без VPN", "Выберите домены для прямого подключения. Остальные сайты сохраняют обычный маршрут VPN.");
        var policy = _model.State.SiteRouting;
        var panel = new StackPanel();
        var ru = Theme.Check("Все сайты .ru без VPN", _siteRu ?? policy.RuDirect);
        var rf = Theme.Check("Все сайты .рф без VPN", _siteRf ?? policy.RfDirect);
        var su = Theme.Check("Все сайты .su без VPN", _siteSu ?? policy.SuDirect);
        ru.Checked += (_, _) => _siteRu = true; ru.Unchecked += (_, _) => _siteRu = false;
        rf.Checked += (_, _) => _siteRf = true; rf.Unchecked += (_, _) => _siteRf = false;
        su.Checked += (_, _) => _siteSu = true; su.Unchecked += (_, _) => _siteSu = false;
        panel.Children.Add(ru); panel.Children.Add(rf); panel.Children.Add(su);
        panel.Children.Add(Theme.Label("Дополнительные сайты без VPN", 17));
        var direct = Theme.TextInput(_siteDirectDraft ?? string.Join(Environment.NewLine, policy.DirectDomains), true); direct.MinHeight = 95;
        direct.TextChanged += (_, _) => _siteDirectDraft = direct.Text;
        AutomationProperties.SetName(direct, "Дополнительные сайты без VPN"); panel.Children.Add(direct);
        panel.Children.Add(Theme.Label("Всегда через VPN", 17));
        var proxy = Theme.TextInput(_siteProxyDraft ?? string.Join(Environment.NewLine, policy.ProxyDomains), true); proxy.MinHeight = 95;
        proxy.TextChanged += (_, _) => _siteProxyDraft = proxy.Text;
        AutomationProperties.SetName(proxy, "Всегда через VPN"); panel.Children.Add(proxy);
        panel.Children.Add(Theme.Label("По одному домену или адресу на строку. Поддомены включены. «Всегда через VPN» перекрывает .ru и список сайтов без VPN. Исключение всего приложения действует раньше правил сайтов.", 12, Theme.Muted));
        var save = Theme.Button("Сохранить правила", true); save.IsEnabled = !_busy;
        save.Click += async (_, _) => await RunAsync(async () => {
            await _model.SaveSitesAsync(ru.IsChecked == true, rf.IsChecked == true, su.IsChecked == true, direct.Text, proxy.Text, _lifetime.Token);
            _siteRu = _siteRf = _siteSu = null; _siteDirectDraft = _siteProxyDraft = null;
            Notice(_model.Connection.HasSession ? "Правила сохранены. Примените изменения кнопкой сверху." : "Правила применятся при следующем подключении.");
        }); panel.Children.Add(save); _content.Children.Add(Theme.Card(panel));
        _content.Children.Add(Theme.Label("Для предсказуемой работы правил используйте системный DNS в браузере. Собственный защищённый DNS и ECH могут скрывать домен: если MOST не распознаёт сайт, он остаётся на обычном маршруте. Изменения применяются после переподключения.", 12, Theme.Muted));
    }
    private void Logs()
    {
        Heading("Журнал подключения", "Здесь можно посмотреть сообщения о соединении и скопировать их для поддержки.");
        var box = Theme.TextInput(_model.Connection.Logs, true); box.IsReadOnly = true; box.Height = 360; box.FontFamily = new FontFamily("Consolas"); box.FontSize = 12;
        _content.Children.Add(box); var actions = new WrapPanel();
        var refresh = Theme.Button("Обновить"); refresh.Click += (_, _) => box.Text = _model.Connection.Logs; actions.Children.Add(refresh);
        var copy = Theme.Button("Скопировать"); copy.Click += (_, _) => { Clipboard.SetText(_model.Connection.Logs.Length == 0 ? "Журнал пуст" : _model.Connection.Logs); Notice("Журнал скопирован"); }; actions.Children.Add(copy); _content.Children.Add(actions);
    }
    private void Updates()
    {
        Heading("Всегда свежий MOST", "Новые возможности и улучшения — прямо в приложении.");
        var box = new StackPanel(); box.Children.Add(Theme.Pill("УСТАНОВЛЕНО · " + AppModel.Version, true));
        var available = _model.Updates.Available;
        box.Children.Add(Theme.Label(available == null ? "Обновления MOST" : "MOST " + available.Version, 24));
        _updateDetail = Theme.Label("", 14, Theme.Muted); box.Children.Add(_updateDetail);
        _progress = new ProgressBar { Minimum = 0, Maximum = 100, Height = 5, Foreground = Theme.Accent, Background = Theme.Input, Margin = new Thickness(0, 12, 0, 18) }; box.Children.Add(_progress);
        var actions = new WrapPanel(); _checkUpdate = Theme.Button("Проверить обновления");
        _checkUpdate.Click += async (_, _) => await _model.Updates.CheckAsync(_lifetime.Token); actions.Children.Add(_checkUpdate);
        _downloadUpdate = Theme.Button("Скачать обновление", true); _downloadUpdate.Click += async (_, _) => await _model.Updates.DownloadAsync(_lifetime.Token); actions.Children.Add(_downloadUpdate);
        _installUpdate = Theme.Button("Установить и закрыть MOST", true);
        _installUpdate.Click += async (_, _) => await RunAsync(async () => { await _model.StopAsync(); await _model.Updates.StartInstallerAsync(_lifetime.Token); Close(); }); actions.Children.Add(_installUpdate);
        box.Children.Add(actions);
        if (_model.State.Subscriptions.Count > 0) box.Children.Add(RefreshSubscriptionsButton());
        box.Children.Add(Theme.Label("Перед установкой VPN отключится, а MOST закроется. Подписки и настройки сохранятся. Windows откроет обычный установщик.", 12, Theme.Muted));
        _content.Children.Add(Theme.Card(box));
        if (available != null) { var notes = new StackPanel(); notes.Children.Add(Theme.Label("Что нового", 20)); notes.Children.Add(Theme.Label(available.Notes, 14, Theme.Muted)); _content.Children.Add(Theme.Card(notes)); }
        var preference = new StackPanel(); var auto = Theme.Check("Сообщать о новых версиях", _model.State.CheckUpdates);
        auto.Checked += async (_, _) => { if (!_rendering) await RunAsync(() => _model.UpdatePreferencesAsync(true, _lifetime.Token)); };
        auto.Unchecked += async (_, _) => { if (!_rendering) await RunAsync(() => _model.UpdatePreferencesAsync(false, _lifetime.Token)); }; preference.Children.Add(auto);
        preference.Children.Add(Theme.Label("Проверяем при запуске и примерно раз в 6 часов, пока MOST открыт или свёрнут в трей. Загрузка и установка начинаются по вашему нажатию.", 12, Theme.Muted));
        _content.Children.Add(Theme.Card(preference));
    }
    private async Task ObserveUpdatesAsync(CancellationToken ct)
    {
        try {
            while (true) {
                if (_model.State.CheckUpdates) {
                    await _model.Updates.CheckAsync(ct);
                    if (_model.Updates.Available is DesktopUpdate update && _model.State.NotifiedUpdate != update.Version && !ct.IsCancellationRequested) {
                        await _model.MarkUpdateNotifiedAsync(update.Version, ct);
                        _tray.ShowBalloonTip(6000, "Доступна MOST " + update.Version, "Откройте обновления MOST. Если изменились маршруты, нажмите «Обновить подписки».", Forms.ToolTipIcon.Info);
                    }
                }
                await Task.Delay(TimeSpan.FromHours(6), ct);
            }
        } catch (OperationCanceledException) { }
        catch (Exception) { /* Automatic checks must never interrupt the VPN or block the window. */ }
    }
    private async Task ShowImportAsync()
    {
        if (_busy) return;
        var dialog = new ImportWindow(_model.ImportAsync, _lifetime.Token) { Owner = this };
        if (dialog.ShowDialog() == true) { Navigate(0); Notice("Подписка или подключения добавлены."); }
        await Task.CompletedTask;
    }
    private IEnumerable<Profile> FilteredServers() =>
        RoutePolicy.Filter(_model.State, _search, bothRouteTypes: _wideServerLayout)
            .Where(profile => !_favoritesOnly || _model.State.Favorites.Contains(profile.Id));

    private IEnumerable<Profile> ProfilesForCheck() =>
        _model.State.Profiles.Where(profile => _model.State.GroupFilter.Length == 0 || profile.GroupId == _model.State.GroupFilter);

    private IEnumerable<ServerRow> VisibleServerRows() => _serverLists.SelectMany(list => list.Items.OfType<ServerRow>());

    private string ServerViewKey() => string.Join("|", _model.State.GroupFilter, _model.State.CountryFilter, _model.State.DirectRoutes, _search, _favoritesOnly,
        string.Join(";", FilteredServers().Select(p => p.Id + p.Name)));

    private void UpdateServerSelection()
    {
        if (_serverLists.Count == 0) return;
        var previous = _rendering;
        _rendering = true;
        try {
            foreach (var list in _serverLists)
                list.SelectedItem = list.Items.OfType<ServerRow>().FirstOrDefault(row => row.Profile.Id == _model.State.SelectedId);
        } finally { _rendering = previous; }
        var selected = _serverLists.Any(list => list.SelectedItem != null);
        if (_serverConnect != null) _serverConnect.IsEnabled = !_busy && selected && _profileCheck == null;
        if (_serverFavorite != null) {
            _serverFavorite.IsEnabled = !_busy && selected;
            _serverFavorite.Content = _model.State.Favorites.Contains(_model.State.SelectedId) ? "Убрать из избранного" : "В избранное";
        }
        if (_checkProfiles != null) {
            var action = _profileCheck == null ? "Проверить все соединения" : "Отменить проверку";
            _checkProfiles.Content = action;
            AutomationProperties.SetName(_checkProfiles, action);
            _checkProfiles.IsEnabled = _profileCheck != null || (!_busy && !_model.Connection.HasSession && ProfilesForCheck().Any());
            ToolTipService.SetShowOnDisabled(_checkProfiles, true);
            _checkProfiles.ToolTip = _model.Connection.HasSession
                ? "Отключите VPN, чтобы проверить профили по отдельности."
                : "Проверяются прямые и мостовые профили выбранной подписки.";
        }
        if (_checkProgress != null) _checkProgress.Text = _checkSummary;
    }
    private void BackToRules()
    {
        var back = Theme.Button("← Правила подключения"); back.HorizontalAlignment = HorizontalAlignment.Left;
        back.Click += (_, _) => Navigate(8); _content.Children.Add(back);
    }
    private void Rules()
    {
        Heading("Правила подключения", "Настройте, что работает без VPN. Сохранённые изменения применяются к новому соединению.");
        var apps = new StackPanel(); apps.Children.Add(Theme.Label("Приложения без VPN", 20));
        apps.Children.Add(Theme.Label($"Выбрано приложений: {_model.State.ExcludedApps.Count}", 13, Theme.Muted));
        var openApps = Theme.Button("Выбрать приложения →"); openApps.Click += (_, _) => Navigate(3); apps.Children.Add(openApps);
        var sites = new StackPanel(); sites.Children.Add(Theme.Label("Сайты без VPN", 20));
        sites.Children.Add(Theme.Label(_model.State.SiteRouting.Active ? "Есть настроенные правила сайтов" : "Все сайты используют обычный маршрут VPN", 13, Theme.Muted));
        var openSites = Theme.Button("Настроить сайты →"); openSites.Click += (_, _) => Navigate(7); sites.Children.Add(openSites);
        _content.Children.Add(Theme.Card(apps)); _content.Children.Add(Theme.Card(sites));
    }
    private string? AskText(string title, string value)
    {
        var dialog = new Window { Owner = this, Title = title, Width = 440, Height = 250, Background = Theme.Background, Foreground = Theme.Text, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize };
        var panel = new StackPanel { Margin = new Thickness(22) }; panel.Children.Add(Theme.Label(title, 20));
        var text = Theme.TextInput(value); panel.Children.Add(text); var save = Theme.Button("Сохранить", true); save.Click += (_, _) => dialog.DialogResult = true; panel.Children.Add(save);
        dialog.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }; return dialog.ShowDialog() == true ? text.Text : null;
    }
}
