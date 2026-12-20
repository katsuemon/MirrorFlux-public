using System.Windows;
using System.Windows.Input;
using MirrorFlux.Input;

namespace MirrorFlux.Controls;

/// <summary>画像ビューアと PDF ビューアに共通の表示操作。共通の命令はこれを通して実行する。</summary>
internal interface IImageViewerActions
{
    double ActualWidth { get; }
    double ActualHeight { get; }
    string FilePath { get; }
    bool IsFitToWindow { get; }
    void FitToWindow();
    void FitToWidth();
    void SetZoom100();
    void ZoomAt(double factor, Point center);
    void FlipHorizontal();
    void RotateRight();
    void CycleBackground();
    void PanImage(double x, double y);
    void RequestClose();
}

/// <summary>画像・PDF ビューアのキー割り当て（[keys.image]）と、両方に共通の命令の実行。</summary>
internal sealed class ImageViewerCommands(IEnumerable<ViewerFunctionBinding>? bindings, Action<string> execute)
{
    /// <summary>
    /// 画像と PDF に共通の命令（ヘルプ・フィット・拡大縮小・反転・回転・背景・関連付け・閉じる・スクロール）を実行する。
    /// 前後・最初・最後・再読込など、ビューアごとに違う命令なら false を返す。
    /// </summary>
    internal bool ExecuteCommon(IImageViewerActions viewer, string command)
    {
        var center = new Point(viewer.ActualWidth / 2, viewer.ActualHeight / 2);
        switch (command)
        {
            case "help": MessageBox.Show(HelpText, "画像・PDFビューア"); break;
            case "fit": if (viewer.IsFitToWindow) viewer.SetZoom100(); else viewer.FitToWindow(); break;
            case "fitwindow": viewer.FitToWindow(); break;
            case "fitwidth": viewer.FitToWidth(); break;
            case "actualsize": viewer.SetZoom100(); break;
            case "zoomin": viewer.ZoomAt(1.25, center); break;
            case "zoomout": viewer.ZoomAt(0.8, center); break;
            case "flip": viewer.FlipHorizontal(); break;
            case "rotate": viewer.RotateRight(); break;
            case "background": viewer.CycleBackground(); break;
            case "associated": ViewerVisuals.OpenWithDefaultApp(viewer.FilePath); break;
            case "close": viewer.RequestClose(); break;
            case "panleft": viewer.PanImage(64, 0); break;
            case "panright": viewer.PanImage(-64, 0); break;
            case "panup": viewer.PanImage(0, 64); break;
            case "pandown": viewer.PanImage(0, -64); break;
            default: return false;
        }
        return true;
    }

    private readonly ViewerFunctionBinding[] _bindings = (bindings ?? []).Where(b => b.Viewer == "image").ToArray();
    internal string HelpText => KeyBindingDisplay.ViewerHelp(_bindings, "image");
    internal bool HandleKey(Key key, ModifierKeys modifiers)
    {
        var binding = _bindings.LastOrDefault(b => b.Modifiers == modifiers &&
            (key is >= Key.F1 and <= Key.F12 ? b.InputKey == null && b.Number == key - Key.F1 + 1 : b.InputKey == key));
        if (binding != null) Execute(binding.Command);
        return true;
    }
    internal void Execute(string command)
    {
        if (command != "none" && ViewerFunctionBindings.FindAction("image", command) != null) execute(command);
    }
    internal void Execute(int actionNumber)
    {
        var action = ViewerFunctionBindings.FindActionByNumber("image", actionNumber);
        if (action != null) Execute(action.Command);
    }
}
