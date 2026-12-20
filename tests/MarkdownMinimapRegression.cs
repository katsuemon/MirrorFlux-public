using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using MirrorFlux.Controls;

/// <summary>Markdown 表示のミニマップが、裏のテキスト表示ではなく、見えている文書の縮図・表示範囲・移動先になることを確かめる。</summary>
internal static class MarkdownMinimapRegression
{
    public static void Run(Action<bool, string> check)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var task = Exercise(check);
            task.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background), TaskScheduler.Default);
            Dispatcher.Run();
            try { task.GetAwaiter().GetResult(); } catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) throw failure;
    }

    private static async Task Exercise(Action<bool, string> check)
    {
        string path = Path.Combine(Path.GetTempPath(), "MF-markdown-map-" + Guid.NewGuid().ToString("N") + ".md");
        var viewer = new TextViewerControl { FontSize = 14, FontFamily = new FontFamily("Consolas") };
        viewer.Resources["PaneText"] = Brushes.Silver; viewer.Resources["MutedText"] = Brushes.Gray;
        viewer.Resources["TextMinimapBackground"] = Brushes.Black; viewer.Resources["HighlightText"] = Brushes.Violet;
        var window = new Window { Content = viewer, Width = 900, Height = 600, Left = -20000, Top = 0, ShowInTaskbar = false, ShowActivated = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            var text = new StringBuilder("# HEADING\n\n| CELL_A | CELL_B |\n|---|---|\n| a | b |\n\n");
            text.Append("WRAP " + string.Concat(Enumerable.Repeat("wrapped words ", 60)) + "\n\n");
            for (int i = 1; i <= 40; i++) text.Append($"## SECTION {i}\n\n- item {i}\n\n```\ncode {i}\n```\n\n");
            File.WriteAllText(path, text + "LASTLINE\n");
            window.Show(); viewer.Load(path, false);
            var document = (FlowDocumentScrollViewer)viewer.FindName("MarkdownViewer");
            var map = (TextMinimap)viewer.FindName("Minimap");
            async Task Until(Func<bool> ready) { for (int i = 0; i < 200 && !ready(); i++) await Task.Delay(20); }
            await Until(() => map.Page?.Lines.Any(line => line.Text.Contains("LASTLINE")) == true);
            var scroll = Find(document)!; var lines = map.Page!.Lines;
            check(Math.Abs(map.Viewport!().Top) < 1e-6 && Math.Abs(map.Viewport!().Span - scroll.ViewportHeight / scroll.ExtentHeight) < 1e-6,
                "Markdown minimap frame covers only the visible part of the document");
            check(lines.Any(line => line.Text == "HEADING" && line.Scale > 1) && !lines.Any(line => line.Text.Contains('#') || line.Text.Contains("```")),
                "Markdown minimap draws the formatted text instead of the Markdown source");
            var left = lines.First(line => line.Text.Contains("CELL_A")); var right = lines.First(line => line.Text.Contains("CELL_B"));
            check(Math.Abs(left.Position - right.Position) < 1e-6 && right.Left > left.Left, "Markdown minimap keeps table cells side by side");
            check(lines.Count(line => line.Text.Contains("wrapped")) > 3, "Markdown minimap follows wrapped lines");
            var target = document.Document.Blocks.OfType<Paragraph>().First(p => new TextRange(p.ContentStart, p.ContentEnd).Text == "SECTION 20");
            double before = lines.First(line => line.Text == "SECTION 20").Position;
            map.Navigate!(before); await Task.Delay(50); window.UpdateLayout();
            double y = target.ContentStart.GetCharacterRect(LogicalDirection.Forward).Y;
            check(Math.Abs(y - scroll.ViewportHeight / 2) < 30, $"Clicking the Markdown minimap centers the pointed section: {y:F0}/{scroll.ViewportHeight:F0}");
            check(Math.Abs(map.Viewport!().Top - scroll.VerticalOffset / scroll.ExtentHeight) < 1e-6 && map.Viewport!().Top > 0.2, "Markdown minimap frame follows scrolling");
            var rebuilt = MinimapPage.FromDocument(document.Document, scroll.VerticalOffset, scroll.ExtentHeight, 1000);
            check(Math.Abs(rebuilt.Lines.First(line => line.Text == "SECTION 20").Position - before) < 1e-6, "Markdown minimap positions do not depend on the scroll position");
            check(MinimapPage.FromDocument(document.Document, scroll.VerticalOffset, scroll.ExtentHeight, 20).Lines.Count < lines.Count / 2, "Markdown minimap thins out long documents");
            window.Width = 600; double extent = scroll.ExtentHeight; var old = map.Page;
            await Until(() => scroll.ExtentHeight != extent && map.Page!.Lines != old!.Lines);
            check(map.Page!.Lines != old!.Lines && Math.Abs(map.Page.Rows - scroll.ExtentHeight / 21) < 1e-6, "Markdown minimap is rebuilt after resizing");
            viewer.ToggleMarkdownMode();
            check(map.Page == null && map.ReadLine!(0) == "# HEADING", "Switching to text restores the source minimap");
            viewer.ToggleMarkdownMode(); await Until(() => map.Page?.Lines.Count > 0);
            check(map.Page?.Lines.Count > 0, "Switching back to Markdown restores the formatted minimap");
        }
        finally { viewer.Close(); window.Close(); File.Delete(path); }
    }

    private static ScrollViewer? Find(DependencyObject parent)
    {
        if (parent is ScrollViewer scroll) return scroll;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            if (Find(VisualTreeHelper.GetChild(parent, i)) is { } found) return found;
        return null;
    }
}
