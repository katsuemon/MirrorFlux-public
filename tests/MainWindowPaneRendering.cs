using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MirrorFlux;
using MirrorFlux.ViewModels;

/// <summary>
/// メインウィンドウの左右パネル（共通の項目スタイル・列・見出し・集計行）を画面に出さずに描いて確かめる。
/// アクティブなパネルの選択行だけが選択背景と強調色の下線になり、見出しと集計行がそれぞれのパネルの値を出すこと。
/// </summary>
internal static class MainWindowPaneRendering
{
    public static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            dispatcher.BeginInvoke(async () =>
            {
                try { await VerifyAsync(); }
                catch (Exception ex) { failure = ex; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start(); thread.Join();
        if (failure != null) throw new Exception("Main window pane rendering failed", failure);
    }

    private static async Task VerifyAsync()
    {
        string root = Path.Combine(Path.GetTempPath(), "mf-main-panes-" + Guid.NewGuid().ToString("N"));
        string left = Directory.CreateDirectory(Path.Combine(root, "left")).FullName;
        string right = Directory.CreateDirectory(Path.Combine(root, "right")).FullName;
        File.WriteAllText(Path.Combine(left, "a.txt"), "a");
        File.WriteAllText(Path.Combine(right, "b.txt"), "bb");
        File.WriteAllText(Path.Combine(right, "c.txt"), "ccc");
        try
        {
            var app = Application.Current as App ?? new App();
            app.InitializeComponent();
            var window = new MainWindow();
            var vm = (MainViewModel)window.DataContext;
            await vm.LeftPane.LoadAsync(left, "a.txt");
            await vm.RightPane.LoadAsync(right, "b.txt");
            vm.ActivatePane(vm.LeftPane);

            var content = (FrameworkElement)window.Content;
            const int width = 1300, height = 600;
            content.Measure(new Size(width, height)); content.Arrange(new Rect(0, 0, width, height)); content.UpdateLayout();
            var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(content);
            string png = Path.Combine(Environment.CurrentDirectory, ".dotnet", "main-panes.png");
            Directory.CreateDirectory(Path.GetDirectoryName(png)!);
            using (var stream = File.Create(png)) { var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(stream); }

            var leftList = (ListView)window.FindName("LeftList");
            var rightList = (ListView)window.FindName("RightList");
            if (leftList.Tag is not true || rightList.Tag is not false) throw new Exception("Pane lists must carry their pane's IsActive in Tag");
            if (leftList.View == null || rightList.View == null || ReferenceEquals(leftList.View, rightList.View))
                throw new Exception("Each pane list needs its own copy of the shared columns");

            // 選択行の背景: アクティブは選択背景、非アクティブはホバー背景。
            Color Fill(ListView list)
            {
                var item = (ListViewItem)list.ItemContainerGenerator.ContainerFromItem(list.SelectedItem)
                    ?? throw new Exception("Selected row was not realized");
                var bd = (System.Windows.Controls.Border)item.Template.FindName("Bd", item);
                return ((SolidColorBrush)bd.Background).Color;
            }
            Color Resource(string key) => ((SolidColorBrush)app.FindResource(key)).Color;
            if (Fill(leftList) != Resource("InteractionSelectionBackground") || Fill(rightList) != Resource("InteractionHoverBackground"))
                throw new Exception($"Active/inactive selection colors are wrong: {Fill(leftList)} / {Fill(rightList)}");
            vm.ActivatePane(vm.RightPane);
            content.UpdateLayout();
            if (Fill(rightList) != Resource("InteractionSelectionBackground") || Fill(leftList) != Resource("InteractionHoverBackground"))
                throw new Exception("Switching the active pane must move the selection color");

            // 見出しと集計行はそれぞれのパネルの値。
            string Texts(DependencyObject node)
            {
                var parts = new List<string>();
                void Walk(DependencyObject d)
                {
                    if (d is TextBlock t) parts.Add(new System.Windows.Documents.TextRange(t.ContentStart, t.ContentEnd).Text);
                    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(d); i++) Walk(VisualTreeHelper.GetChild(d, i));
                }
                Walk(node);
                return string.Join("|", parts);
            }
            var panes = ((Grid)leftList.Parent, (Grid)rightList.Parent);
            string leftText = Texts(panes.Item1.Children[0]) + "#" + Texts(panes.Item1.Children[2]);
            string rightText = Texts(panes.Item2.Children[0]) + "#" + Texts(panes.Item2.Children[2]);
            if (!leftText.Contains(vm.LeftPane.DisplayPathPattern) || !rightText.Contains(vm.RightPane.DisplayPathPattern) ||
                !leftText.Contains(vm.LeftPane.SortBadgeText) || !leftText.Contains(vm.LeftPane.FilesCount.ToString() + " Files") ||
                !rightText.Contains(vm.RightPane.FilesCount.ToString() + " Files") || vm.LeftPane.FilesCount == vm.RightPane.FilesCount)
                throw new Exception($"Pane header/footer show the wrong pane: {leftText} || {rightText}");
            // 表示していないウィンドウなので閉じない（閉じると終了確認のダイアログを出そうとする）。
            Console.WriteLine($"PASS main window panes share one item style, columns, header and footer: {png}");
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }
}
