using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

internal static class ScrollThemeTest
{
    public static void Verify(Action<bool, string> check)
    {
        ExceptionDispatchInfo? error = null;
        var thread = new Thread(() => {
            var app = new Application();
            try {
                app.Resources.MergedDictionaries.Add(
                    new ResourceDictionary { Source = new Uri("/MOST;component/Views/Controls.xaml", UriKind.Relative) });
                VerifyLayout(check);
            } catch (Exception exception) {
                error = ExceptionDispatchInfo.Capture(exception);
            } finally {
                app.Shutdown();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        error?.Throw();
    }

    private static void VerifyLayout(Action<bool, string> check)
    {
        var list = new ListBox {
            Height = 115, ItemsSource = Enumerable.Range(0, 40).ToArray()
        };
        ScrollViewer.SetVerticalScrollBarVisibility(list, ScrollBarVisibility.Auto);
        var content = new StackPanel();
        content.Children.Add(list);
        content.Children.Add(new Border { Width = 700, Height = 600 });
        var scroll = new ScrollViewer {
            Content = content,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        var viewport = new Size(360, 240);
        scroll.Measure(viewport);
        scroll.Arrange(new Rect(viewport));
        scroll.UpdateLayout();

        var outer = (ScrollBar)scroll.Template.FindName("PART_VerticalScrollBar", scroll);
        var horizontal = (ScrollBar)scroll.Template.FindName("PART_HorizontalScrollBar", scroll);
        var inner = FindListScrollerOrNull(list) ?? throw new InvalidOperationException("The WPF list has no scroll viewer.");
        var nested = (ScrollBar)inner.Template.FindName("PART_VerticalScrollBar", inner);
        CheckTrack(outer, Orientation.Vertical, check);
        CheckTrack(nested, Orientation.Vertical, check);
        CheckTrack(horizontal, Orientation.Horizontal, check);
        check(scroll.ScrollableHeight > 0 && inner.ScrollableHeight > 0, "outer and nested lists retain scrollable content");
    }

    // The WPF ListBox provides its own ScrollViewer in its default template.
    private static ScrollViewer? FindListScrollerOrNull(DependencyObject node)
    {
        if (node is ScrollViewer scroll) return scroll;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++) {
            var child = FindListScrollerOrNull(VisualTreeHelper.GetChild(node, index));
            if (child != null) return child;
        }
        return null;
    }

    private static void CheckTrack(ScrollBar bar, Orientation orientation, Action<bool, string> check)
    {
        bar.ApplyTemplate();
        var track = (Track)bar.Template.FindName("PART_Track", bar);
        track.Thumb.ApplyTemplate();
        check(track.Thumb.Template.FindName("ThumbSurface", track.Thumb) is Border { Background: SolidColorBrush brush } &&
              brush.Color == Color.FromRgb(104, 100, 104), $"custom dark thumb is applied to the {orientation} scroll bar");
        var thickness = orientation == Orientation.Vertical ? bar.ActualWidth : bar.ActualHeight;
        check(thickness == 14 && bar.Visibility == Visibility.Visible, $"visible {orientation} scrollbar is 14 DIPs wide");
        check(track.Orientation == orientation && track.IsDirectionReversed == (orientation == Orientation.Vertical),
              $"thumb drag direction matches {orientation} orientation");
    }
}
