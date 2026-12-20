using System.IO;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using ICSharpCode.AvalonEdit;
using MirrorFlux.Controls;
using MirrorFlux.Input;
using MirrorFlux.Services;
using MirrorFlux.ViewModels;

internal static class TextKeyBindingRegression
{
    public static void Run(Action<bool,string> check)
    {
        Exception? failure = null;
        var thread = new Thread(() => {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var task = Exercise(check);
            task.ContinueWith(_ => dispatcher.BeginInvokeShutdown(DispatcherPriority.Background), TaskScheduler.Default);
            Dispatcher.Run();
            try { task.GetAwaiter().GetResult(); } catch(Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if(failure != null) throw failure;
    }
    private static async Task Exercise(Action<bool,string> check)
    {
        string root = Path.Combine(Path.GetTempPath(), "mf-textkeys-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try {
            string ini = Path.Combine(root,"mf.ini");
            File.WriteAllText(ini, "[keys.file]\n%sfn02 選択切替\n>KEY_F2 -s-- &mark;\n[keys.text]\n%vsfn02 検索開始\n>KEY_F2 -s-- &search;\n>KEY_J ---- &lineend;\n[keys.hex]\n%hfn06 独自HEX表示\n%hsfn02 末尾監視\n>KEY_F2 -s-- &follow;\n");
            var store = new SettingsStore(ini);var settings = store.Load().Settings;
            check(settings.ViewerKeyBindings.Count(b=>b.Viewer=="text")==2 && settings.ViewerKeyBindings.Count(b=>b.Viewer=="hex")==1,"Text/HEX have only explicit INI mappings");
            check(store.TrySave(settings,out _),"Shift labels save");settings=store.Load().Settings;
            check(settings.FileShiftFunctionLabels[1]=="選択切替" && settings.TextShiftFunctionLabels[1]=="検索開始" && settings.HexShiftFunctionLabels[1]=="末尾監視","All three shift label sets roundtrip independently");
            check(settings.HexFunctionLabels[5]=="独自HEX表示", "HEX normal label survives INI roundtrip");
            var vm = new MainViewModel(store);vm.FunctionShiftPressed=true;
            check(vm.Fn02Label=="選択切替","Filer displays configured Shift label");
            vm.IsViewerActive=true; check(vm.Fn02Label=="検索開始","Text displays configured Shift label");
            vm.IsHexViewer=true;check(vm.Fn02Label=="末尾監視","HEX displays its own Shift label");
            vm.FunctionShiftPressed=false;check(vm.Fn02Label=="","Release Shift restores unassigned normal label");
            check(vm.Fn06Label=="独自HEX表示", "HEX normal label is independent of Text and key action");
            vm.FunctionShiftPressed=true;check(vm.Fn06Label=="", "HEX Shift does not inherit normal label");
            string file=Path.Combine(root,"sample.txt");File.WriteAllText(file,"first line\nsecond line\nlast line");
            using var source = new HwndSource(new HwndSourceParameters("text-keys-test") {Width=1,Height=1});
            KeyEventArgs Event(Key key)=>new(Keyboard.PrimaryDevice,source,0,key);
            var viewer=new TextViewerControl(settings.ViewerKeyBindings);viewer.Load(file,false);await viewer.PendingLoad;
            var editor=(TextEditor)viewer.FindName("Editor");editor.CaretOffset=13;
            var home=Event(Key.Home);bool consumed=viewer.HandleKeyDown(home,ModifierKeys.None);
            check(consumed && editor.CaretOffset==13,"Unassigned Home consumed without native navigation");
            viewer.HandleKeyDown(Event(Key.J),ModifierKeys.None);
            check(editor.CaretOffset==editor.Document.GetLineByNumber(2).EndOffset,"Arbitrary key executes line-end command");
            viewer.Close();
            viewer=new TextViewerControl(ViewerFunctionBindings.CreateDefaults());viewer.Load(file,true);await viewer.PendingLoad;
            var hex=(HexViewerControl)viewer.FindName("HexView");hex.Jump(20);
            viewer.HandleKeyDown(Event(Key.Home),ModifierKeys.None);check(hex.SelectionStart==16,"HEX Home goes to row start");
            viewer.HandleKeyDown(Event(Key.End),ModifierKeys.None);check(hex.SelectionStart==File.ReadAllBytes(file).Length-1,"HEX End clamps final row to last byte");
            viewer.HandleKeyDown(Event(Key.Home),ModifierKeys.Control);check(hex.SelectionStart==0,"HEX Ctrl Home goes to file start");
            viewer.HandleKeyDown(Event(Key.End),ModifierKeys.Control|ModifierKeys.Shift);check(hex.SelectionLength==File.ReadAllBytes(file).Length,"HEX Ctrl Shift End selects to file end");
            viewer.Close();
            var sharedIni = Path.Combine(root, "image.ini");
            File.WriteAllText(sharedIni, "[keys.image]\n%ifn06 Mirror\n%isfn06 Smaller\n>KEY_F6 ---- &flip;\n>KEY_F6 -s-- &zoomout;\n>KEY_Z ---- &zoomin;\n");
            var imageStore = new SettingsStore(sharedIni); var imageSettings = imageStore.Load().Settings;
            check(imageSettings.ViewerKeyBindings.Count(b => b.Viewer == "image") == 3, "Image keys have no implicit defaults");
            check(imageStore.TrySave(imageSettings, out _), "Shared image INI saves");
            var imageVm = new MainViewModel(imageStore) { IsViewerActive = true, IsGraphicViewer = true };
            int imageAction = 0; imageVm.ViewerFunctionKeyRequested += n => imageAction = n;
            imageVm.ExecuteViewerFunctionKey(6, ModifierKeys.None);
            check(imageAction == 6 && imageVm.Fn06Label == "Mirror", "Image button dispatches common flip and label");
            imageVm.IsGraphicViewer = false; imageVm.IsPdfViewer = true;
            imageVm.ExecuteViewerFunctionKey(6, ModifierKeys.None);
            check(imageAction == 6 && imageVm.Fn06Label == "Mirror", "PDF uses identical common button and label");
            imageVm.FunctionShiftPressed = true; imageVm.ExecuteFunctionKeyAsync(6).GetAwaiter().GetResult();
            check(imageAction == 13 && imageVm.Fn06Label == "Smaller", "PDF Shift dispatches common zoomout");
            var commands = new ImageViewerCommands(imageSettings.ViewerKeyBindings, c => imageAction = c == "zoomin" ? 99 : -1);
            imageAction = 0; check(commands.HandleKey(Key.Escape, ModifierKeys.None) && imageAction == 0, "Unassigned image Escape is consumed without closing");
            commands.HandleKey(Key.Z, ModifierKeys.None); check(imageAction == 99, "Image general key shares named action dispatch");
            var videoIni = Path.Combine(root, "video.ini");
            File.WriteAllText(videoIni, "[keys.video]\n%vvfn02 Play\n%vvsfn02 Pause\n>KEY_F2 ---- &playpause;\n>KEY_F2 -s-- &stop;\n");
            var videoStore = new SettingsStore(videoIni); var videoSettings = videoStore.Load().Settings;
            check(videoSettings.ViewerKeyBindings.Count(b => b.Viewer == "video") == 2, "Video INI has only explicit bindings");
            check(videoStore.TrySave(videoSettings, out _), "Video labels save");
            var videoVm = new MainViewModel(videoStore) { IsViewerActive = true, IsVideoViewer = true };
            int videoAction = 0; videoVm.ViewerFunctionKeyRequested += n => videoAction = n;
            videoVm.ExecuteViewerFunctionKey(2, ModifierKeys.None);
            check(videoAction == 2 && videoVm.Fn02Label == "Play", "Video normal action and custom label roundtrip");
            videoVm.FunctionShiftPressed = true; videoVm.ExecuteFunctionKeyAsync(2).GetAwaiter().GetResult();
            check(videoAction == 8 && videoVm.Fn02Label == "Pause", "Video Shift button dispatch and custom label roundtrip");
            var videoControl = new VideoViewerControl([], 50); int closes = 0;
            videoControl.CloseRequested += (_, _) => closes++;
            check(videoControl.HandleKeyDown(Event(Key.Escape)) && closes == 0, "Unassigned video Escape is consumed without closing");
            videoControl.Close();
            var bitmap = System.Windows.Media.Imaging.BitmapSource.Create(2, 1, 96, 96, System.Windows.Media.PixelFormats.Bgr32, null,
                new byte[] { 0, 0, 255, 0, 255, 0, 0, 0 }, 8);
            foreach (bool pdfMode in new[] { false, true })
            {
                System.Windows.Controls.UserControl control = pdfMode ? new PdfViewerControl([]) : new GraphicViewerControl([]);
                var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                control.GetType().GetField(pdfMode ? "_currentBitmap" : "_originalBitmap", flags)!.SetValue(control, bitmap);
                var viewport = (ViewerViewport)control.GetType().GetField("_viewport", flags)!.GetValue(control)!;
                viewport.SetSourceSize(2, 1);
                control.Measure(new System.Windows.Size(400, 300)); control.Arrange(new System.Windows.Rect(0, 0, 400, 300));
                void Execute(string command) { if (control is PdfViewerControl p) p.ExecuteImageCommand(command); else ((GraphicViewerControl)control).ExecuteImageCommand(command); }
                Execute("actualsize"); Execute("zoomout"); check(Math.Abs(viewport.Zoom - .8) < .001, "Shared zoomout works: PDF=" + pdfMode);
                Execute("zoomin"); check(Math.Abs(viewport.Zoom - 1) < .001, "Shared zoomin works: PDF=" + pdfMode);
                Execute("flip");
                var visual = (System.Windows.Controls.Image)control.FindName(pdfMode ? "PageImage" : "MainImage");
                var pixels = new byte[8]; ((System.Windows.Media.Imaging.BitmapSource)visual.Source).CopyPixels(pixels, 8, 0);
                check(pixels[0] == 255 && pixels[2] == 0 && pixels[6] == 255, "Flip mirrors actual displayed pixels: PDF=" + pdfMode);
                Execute("flip"); ((System.Windows.Media.Imaging.BitmapSource)visual.Source).CopyPixels(pixels, 8, 0);
                check(pixels[2] == 255 && pixels[4] == 255, "Second flip restores pixels: PDF=" + pdfMode);
                Execute("fitwidth"); check(viewport.FitMode == ViewerFitMode.Width, "Width fit works: PDF=" + pdfMode);
                Execute("fit"); check(viewport.FitMode == ViewerFitMode.Window, "Fit toggles to window fit: PDF=" + pdfMode);
                Execute("fit"); check(Math.Abs(viewport.Zoom - 1) < .001, "Fit toggles back to actual size: PDF=" + pdfMode);
                int imageCloses = 0; ((IViewerControl)control).CloseRequested += (_, _) => imageCloses++;
                Execute("close"); check(imageCloses == 1, "Shared close command asks to close: PDF=" + pdfMode);
                // 背景の市松模様は App.xaml の共通リソース。
                var app = System.Windows.Application.Current ?? new MirrorFlux.App();
                if (app.TryFindResource("CheckerboardBrush") == null) ((MirrorFlux.App)app).InitializeComponent();
                Execute("background");
                check(((System.Windows.Controls.Grid)control.FindName("RootGrid")).Background is System.Windows.Media.DrawingBrush,
                    "Background switch uses the shared checkerboard brush: PDF=" + pdfMode);
                ((IViewerControl)control).Close();
            }
        } finally {Directory.Delete(root,true);}
    }
}
