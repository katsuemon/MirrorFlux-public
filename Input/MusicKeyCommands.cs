using System.Windows.Input;

namespace MirrorFlux.Input;

/// <summary>音楽ビューアの一般操作。キーとFキーボタンは同じ命令を実行する。</summary>
public static class MusicKeyCommands
{
    public static IReadOnlyList<ViewerFunctionAction> Actions { get; } =
    [
        new("volumeup", 42, false, "音量＋"), new("volumedown", 43, false, "音量－"),
        new("backward", 14, false, "5秒戻る"),
        new("playselected", 15, false, "選択曲を再生"),
        new("parent", 16, false, "親フォルダー"),
        new("drive", 17, false, "ドライブ"),
        new("moveup", 18, false, "上へ"), new("movedown", 19, false, "下へ"),
        new("pageup", 20, false, "前ページ"), new("pagedown", 21, false, "次ページ"),
        new("previoussubsong", 22, false, "前の曲番号"), new("nextsubsong", 23, false, "次の曲番号"),
        new("keyboardup", 24, false, "鍵盤を上へ"), new("keyboarddown", 25, false, "鍵盤を下へ"),
        .. Enumerable.Range(1, 16).Select(n => new ViewerFunctionAction($"mute{n:00}", 25 + n, false, $"CH{n:00}消音切替")),
    ];

    public static bool IgnoreRepeat(string command) => command.StartsWith("mute", StringComparison.Ordinal);

    // 初期INIの作成・照合用。読込時に不足キーを補うためには使用しない。
    public static IEnumerable<ViewerFunctionBinding> CreateDefaults()
    {
        foreach (var (key, command) in new (Key, string)[] {
            (Key.T, "titles"), (Key.Space, "playpause"), (Key.Return, "playselected"),
            (Key.Escape, "close"), (Key.Back, "parent"),
            (Key.L, "drive"), (Key.Up, "moveup"), (Key.Down, "movedown"),
            (Key.PageUp, "pageup"), (Key.PageDown, "pagedown"),
            (Key.Left, "previoussubsong"), (Key.Right, "nextsubsong") })
            yield return new("music", 0, ModifierKeys.None, command, key);
        yield return new("music", 0, ModifierKeys.Control, "volumeup", Key.Up);
        yield return new("music", 0, ModifierKeys.Control, "volumedown", Key.Down);
        yield return new("music", 0, ModifierKeys.Shift, "keyboardup", Key.PageUp);
        yield return new("music", 0, ModifierKeys.Shift, "keyboarddown", Key.PageDown);
        foreach (var shift in new[] { false, true })
        for (int i = 0; i < 8; i++)
            yield return new("music", 0, shift ? ModifierKeys.Shift : ModifierKeys.None,
                $"mute{i + (shift ? 9 : 1):00}", Key.D1 + i);
    }
}
