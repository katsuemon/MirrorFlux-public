using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using MirrorFlux;
using MirrorFlux.Controls;
using MirrorFlux.Models;
using MirrorFlux.ViewModels;

internal static class DialogFooterRendering
{
    public static void Run()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            string root = Path.Combine(Path.GetTempPath(), "MF-footer-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
            try
            {
                var app = new App(); app.InitializeComponent();
                string file = Path.Combine(root, "sample.txt"), other = Path.Combine(root, "other.txt"); File.WriteAllText(file, "sample"); File.WriteAllText(other, "sample");
                var entry = new FileEntry(file, "sample.txt", false, false, 6, DateTime.Now);
                var archive = new ArchiveCreateDialog("sample.zip", 1);
                if (archive.FindName("LhaButton") != null) throw new Exception("LHA option is still visible");
                foreach (var (name, label, level) in new[] {
                    ("LevelNone", "無圧縮", 0), ("LevelFast", "高速", 1),
                    ("LevelStandard", "標準", 6), ("LevelHigh", "高圧縮", 9)
                })
                {
                    var button = (Button)archive.FindName(name);
                    if ((string)button.Content != label) throw new Exception("ZIP level label mismatch: " + name);
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                    if (archive.ZipLevel != level) throw new Exception("ZIP level choice mismatch: " + name);
                }
                ((Button)archive.FindName("LzhButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var notice = (TextBlock)archive.FindName("FormatNoticeText");
                if ((string)((Button)archive.FindName("FixedLevelButton")).Content != "固定" ||
                    notice.Text != "LZHの名前はCP932対応文字のみです。" ||
                    notice.Visibility != Visibility.Visible ||
                    !((TextBox)archive.FindName("NameBox")).Text.EndsWith(".lzh", StringComparison.OrdinalIgnoreCase))
                    throw new Exception("LZH warning or extension mismatch");
                var lzhArchive = new ArchiveCreateDialog("sample.zip", 1);
                ((Button)lzhArchive.FindName("LzhButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                ((Button)archive.FindName("ZipButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                if (notice.Visibility != Visibility.Collapsed)
                    throw new Exception("LZH warning remains visible for ZIP");
                var windows = new Window[] {
                    new MakeDirDialog(), new PathInputDialog(root), ConfirmDialog.ForTransfer([entry], root, false), ConfirmDialog.ForTransfer([entry], root, true),
                    ConfirmDialog.ForDelete([entry]), new CopyConflictDialog(new(new FileInfo(file), new FileInfo(other), "同一内容", "同一サイズ", "同一日時", true)),
                    ConfirmDialog.ForExit(), new ErrorDialog("エラー", "確認用メッセージ"), new SortDialog(PaneSortMode.Name, true, true),
                    new FileRenameDialog(file), new DriveSelectDialog([new DriveItem('C', "FIXED", "TEST", "C:\\", true, true)], 'C'),
                    archive, lzhArchive, CommandMenuSample()
                };
                int rendered = 0;
                foreach (var dialog in windows)
                {
                    foreach (double scale in new[] { 1.0, 1.25 })
                    {
                        var content = (FrameworkElement)dialog.Content; VisualTreeHelper.SetRootDpi(content, new DpiScale(scale, scale));
                        content.Measure(new Size(dialog.Width, double.PositiveInfinity)); content.Arrange(new Rect(0, 0, dialog.Width, content.DesiredSize.Height)); content.UpdateLayout();
                        var footer = Find<RetroDialogKeyHelp>(content) ?? throw new Exception("Missing common footer: " + dialog.GetType().Name);
                        var label = footer.Children.OfType<TextBlock>().Single();
                        if (footer.ActualHeight <= 0 || label.ActualWidth <= 0 || label.ActualWidth > footer.ActualWidth + 1) throw new Exception("Footer text clips: " + dialog.GetType().Name);
                        string directory = Path.Combine(Environment.CurrentDirectory, ".dotnet", "dialog-footers"); Directory.CreateDirectory(directory);
                        string suffix = dialog == lzhArchive ? "-lzh" : dialog is ConfirmDialog ? "-" + dialog.Title : "";
                        using var stream = File.Create(Path.Combine(directory, dialog.GetType().Name + suffix + "-" + (int)(96 * scale) + ".png"));
                        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(dialog.Width * scale), (int)Math.Ceiling(content.ActualHeight * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
                        bitmap.Render(content); var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); encoder.Save(stream); rendered++;
                    }
                }
                Console.WriteLine($"PASS dialog footers: {windows.Length} dialogs; {rendered} renderings at 100/125 percent");
                VerifySelectionTheme(app, entry, file, other);
                VerifyLabelTheme(app, entry, file, other);
                VerifyTextInput(root);
            }
            catch (Exception ex) { failure = ex; }
            finally { Directory.Delete(root, true); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (failure != null) throw failure;
    }
    // 基底クラスの private メソッドも探して呼ぶ。
    private static object? Call(object target, string method, params object?[] args)
    {
        for (var type = target.GetType(); type != null; type = type.BaseType)
            if (type.GetMethod(method, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.DeclaredOnly) is { } found)
                return found.Invoke(target, args);
        throw new MissingMethodException(target.GetType().Name, method);
    }

    /// <summary>
    /// 確認・競合・並び順のダイアログの選択行の背景が、テーマの InteractionSelectionBackground に従うこと（色を決め打ちしない）。
    /// </summary>
    private static void VerifySelectionTheme(App app, FileEntry entry, string file, string other)
    {
        var themed = Color.FromRgb(0x12, 0x34, 0x56);
        object? saved = app.Resources["InteractionSelectionBackground"];
        app.Resources["InteractionSelectionBackground"] = new SolidColorBrush(themed);
        try
        {
            static Color Back(Border border) => ((SolidColorBrush)border.Background).Color;
            var confirm = ConfirmDialog.ForTransfer([entry], Path.GetDirectoryName(file)!, false);
            Call(confirm, "UpdateSelection");
            var yes = (Border)confirm.FindName("OptionYes"); var no = (Border)confirm.FindName("OptionNo");
            var conflict = new CopyConflictDialog(new(new FileInfo(file), new FileInfo(other), "同一内容", "同一サイズ", "同一日時", true));
            Call(conflict, "Window_Loaded", conflict, new RoutedEventArgs());
            // コピー先がアーカイブ内の項目（ディスク上にないファイル）でも確認ダイアログを作れ、項目のサイズを出す。
            var archiveInfo = MirrorFlux.Services.FileConflicts.Uncompared(file, 6, DateTime.Now,
                new FileInfo(Path.Combine(Path.GetDirectoryName(file)!, "アーカイブ内にだけある.txt")), 1234, DateTime.Now.AddDays(-1));
            var archiveConflict = new CopyConflictDialog(archiveInfo);
            var archiveDest = (System.Windows.Documents.Run)archiveConflict.FindName("TxtDest");
            if (archiveDest.Text != $"アーカイブ内にだけある.txt ({FileEntry.FormatFileSize(1234)})")
                throw new Exception("Archive conflict dialog destination mismatch: " + archiveDest.Text);
            archiveConflict.Close();
            var sort = new SortDialog(PaneSortMode.Size, false, true);
            Call(sort, "UpdateSelectionHighlight");
            // 上書き確認は先頭の「更新（コピー元が新しい場合のみ）」が初期選択。
            if (Back(yes) != themed || Back(no) != Colors.Transparent || Back((Border)conflict.FindName("OptionU")) != themed ||
                Back((Border)conflict.FindName("OptionO")) != Colors.Transparent || Back((Border)sort.FindName("OptionSizeDesc")) != themed)
                throw new Exception("Dialog selection background must follow %theme_InteractionSelectionBackground");
            var conflictPanel = (StackPanel)conflict.FindName("OptionsPanel");
            if (!ReferenceEquals(conflictPanel.Children[0], conflict.FindName("OptionU")) || !ReferenceEquals(conflictPanel.Children[1], conflict.FindName("OptionO")))
                throw new Exception("Conflict dialog must list Update first, then Overwrite");
            // 開いた直後に Enter で決める項目（選択中の Tag）が「更新」。
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var conflictOptions = (List<Border>)typeof(CopyConflictDialog).GetField("_options", flags)!.GetValue(conflict)!;
            int conflictSelected = (int)typeof(CopyConflictDialog).GetField("_selectedIndex", flags)!.GetValue(conflict)!;
            if ((string?)conflictOptions[conflictSelected].Tag != "Update")
                throw new Exception("Enter right after opening the conflict dialog must choose Update");
        }
        finally { app.Resources["InteractionSelectionBackground"] = saved; }
        Console.WriteLine("PASS confirm, conflict and sort dialogs use the themed selection background");
    }

    /// <summary>
    /// 詳細の見出し・説明文は DialogLabelText、下部キーヘルプは MutedText のまま。
    /// </summary>
    private static void VerifyLabelTheme(App app, FileEntry entry, string file, string other)
    {
        var label = Color.FromRgb(0xAB, 0xCD, 0xEF);
        object? saved = app.Resources["DialogLabelText"];
        app.Resources["DialogLabelText"] = new SolidColorBrush(label);
        try
        {
            var muted = ((SolidColorBrush)app.Resources["MutedText"]).Color;
            Color Fore(Window dialog, string text)
            {
                var content = (FrameworkElement)dialog.Content;
                content.Measure(new Size(dialog.Width, double.PositiveInfinity)); content.Arrange(new Rect(content.DesiredSize)); content.UpdateLayout();
                var block = FindAll<TextBlock>(content).FirstOrDefault(t => t.Text == text) ?? throw new Exception($"{dialog.GetType().Name}: missing \"{text}\"");
                return ((SolidColorBrush)block.Foreground).Color;
            }
            Color Footer(Window dialog) => ((SolidColorBrush)Find<RetroDialogKeyHelp>((DependencyObject)dialog.Content)!.Children.OfType<TextBlock>().Single().Foreground).Color;
            var confirm = ConfirmDialog.ForDelete([entry]);
            var conflict = new CopyConflictDialog(new(new FileInfo(file), new FileInfo(other), "同一内容", "同一サイズ", "同一日時", true));
            var menu = CommandMenuSample();
            var error = new ErrorDialog("エラー", "確認用メッセージ", [new DialogDetailRow("対象", "sample.txt")]);
            if (Fore(confirm, "対象ファイル") != label || Fore(confirm, ":") != label || Fore(conflict, "コピー元") != label ||
                Fore(conflict, "判定情報") != label || Fore(menu, "対象: マークした 3件") != label || Fore(error, "対象") != label ||
                Fore(new FileRenameDialog(file), "属性・更新日時") != label)
                throw new Exception("Dialog labels must follow %theme_DialogLabelText");
            if (Footer(confirm) != muted || Footer(conflict) != muted || Footer(menu) != muted)
                throw new Exception("Dialog key help must stay MutedText");
        }
        finally { app.Resources["DialogLabelText"] = saved; }
        Console.WriteLine("PASS dialog labels use DialogLabelText and key help stays MutedText");
    }

    /// <summary>
    /// 入力欄1つのダイアログ: 不正な入力はエラーを出して閉じず、入力を直すとエラーが消える。IME の変換を確定する Enter では決定しない。
    /// </summary>
    /// <summary>外部実行メニューの見本（3項目、長い表示名を含む）。</summary>
    private static CommandMenuDialog CommandMenuSample()
    {
        var menu = new MirrorFlux.Models.CommandMenu { Name = "video", Title = "動画変換" };
        foreach (string line in new[] { ">1 \"mp4変換\" ffmpeg -i %path %base.mp4;", ">2 \"mov変換\" ffmpeg -i %path %base.mov;",
                     ">A \"音声だけを取り出す (m4a、再エンコードなし、とても長い表示名)\" ffmpeg -i %path -vn -c:a copy %base.m4a;" })
            if (!menu.TryAddLine(line)) throw new Exception("Menu sample line rejected: " + line);
        return new CommandMenuDialog(menu, "対象: マークした 3件");
    }

    private static void VerifyTextInput(string root)
    {
        var dialog = new MakeDirDialog();
        Call(dialog, "OnInputDialogLoaded", dialog, new RoutedEventArgs());
        var box = (TextBox)dialog.FindName("DirNameTextBox"); var error = (TextBlock)dialog.FindName("ErrorText");
        box.Text = "bad|name";
        Call(dialog, "Confirm");
        if (error.Visibility != Visibility.Visible || dialog.DirectoryName != "") throw new Exception("Invalid folder name must show an error and stay open");
        box.Text = "good";
        if (error.Visibility != Visibility.Collapsed) throw new Exception("Editing the name must hide the error");
        var source = new System.Windows.Interop.HwndSource(new System.Windows.Interop.HwndSourceParameters("mf-test") { Width = 1, Height = 1, WindowStyle = 0 });
        try
        {
            var ime = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.ImeProcessed)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            var path = new PathInputDialog(root);
            Call(path, "OnInputDialogLoaded", path, new RoutedEventArgs());
            ((TextBox)path.FindName("PathTextBox")).Text = Path.Combine(root, "missing");
            Call(path, "OnPreviewKeyDown", ime);
            if (ime.Handled || ((TextBlock)path.FindName("ErrorText")).Visibility == Visibility.Visible)
                throw new Exception("Enter that confirms IME conversion must not confirm the path dialog");
            var enter = new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice, source, 0, System.Windows.Input.Key.Enter)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent };
            Call(path, "OnPreviewKeyDown", enter);
            if (!enter.Handled || ((TextBlock)path.FindName("ErrorText")).Visibility != Visibility.Visible)
                throw new Exception("Enter must check the path and report a missing folder");
        }
        finally { source.Dispose(); }
        Console.WriteLine("PASS text input dialogs: errors, editing clears them, IME Enter is not a confirm");
    }

    private static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T result) yield return result;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            foreach (var child in FindAll<T>(VisualTreeHelper.GetChild(root, i))) yield return child;
    }
    private static T? Find<T>(DependencyObject root) where T : DependencyObject
    {
        if (root is T result) return result;
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) if (Find<T>(VisualTreeHelper.GetChild(root, i)) is T child) return child;
        return null;
    }
}
