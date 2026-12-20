using System.Windows;
using System.Windows.Documents;
using System.Windows.Input;

namespace MirrorFlux.Input;

/// <summary>TEXT/HEX共通の本文移動命令と初期キー定義。</summary>
internal static class TextViewerKeyCommands
{
    private static readonly (string Name, Key Key, bool Control)[] Navigation =
    [
        ("up", Key.Up, false), ("down", Key.Down, false),
        ("left", Key.Left, false), ("right", Key.Right, false),
        ("pageup", Key.PageUp, false), ("pagedown", Key.PageDown, false),
        ("linestart", Key.Home, false), ("lineend", Key.End, false),
        ("filestart", Key.Home, true), ("fileend", Key.End, true),
        ("wordleft", Key.Left, true), ("wordright", Key.Right, true)
    ];
    private static string Name(string name, bool select) => select ? "select" + name :
        name is "up" or "down" or "left" or "right" or "pageup" or "pagedown" or "wordleft" or "wordright" ? "move" + name : name;
    public static readonly ViewerFunctionAction[] Actions = Navigation.SelectMany(n => new[] { Name(n.Name, false), Name(n.Name, true) })
        .Concat(["selectall", "associated", "markdown", "copy"])
        .Select((name, index) => new ViewerFunctionAction(name, 100 + index, false, name switch {
            "selectall" => "全選択", "associated" => "関連", "markdown" => "Markdown", "copy" => "コピー",
            _ when name.StartsWith("select") => "範囲選択", _ => "カーソル移動" })).ToArray();

    public static bool TryNavigation(string command, out Key key, out ModifierKeys modifiers)
    {
        foreach (var n in Navigation)
        foreach (bool select in new[] { false, true })
            if (command == Name(n.Name, select))
            { key = n.Key; modifiers = (n.Control ? ModifierKeys.Control : ModifierKeys.None) | (select ? ModifierKeys.Shift : ModifierKeys.None); return true; }
        key = Key.None; modifiers = ModifierKeys.None; return false;
    }

    public static IEnumerable<ViewerFunctionBinding> CreateDefaults()
    {
        foreach (string viewer in new[] { "text", "hex" })
        {
            foreach (var n in Navigation.Where(n => viewer == "text" || !n.Name.StartsWith("word")))
            foreach (bool select in new[] { false, true })
                yield return new(viewer, 0, (n.Control ? ModifierKeys.Control : ModifierKeys.None) | (select ? ModifierKeys.Shift : ModifierKeys.None), Name(n.Name, select), n.Key);
            foreach (var (key, modifiers, command) in new (Key, ModifierKeys, string)[] {
                (Key.A, ModifierKeys.Control, "selectall"), (Key.C, ModifierKeys.Control, "copy"),
                (Key.F, ModifierKeys.Control, "search"),
                (Key.Escape, ModifierKeys.None, "close"), (Key.Return, ModifierKeys.None, "close"),
                (Key.J, ModifierKeys.None, "jump"),
                (Key.OemQuestion, ModifierKeys.None, "search"), (Key.E, ModifierKeys.None, "associated"),
                (Key.C, ModifierKeys.None, "encoding"), (Key.T, ModifierKeys.None, "follow") })
                yield return new(viewer, 0, modifiers, command, key);
            yield return new(viewer, 0, ModifierKeys.None, viewer == "text" ? "hex" : "text", Key.H);
            if (viewer == "text")
            {
                yield return new(viewer, 0, ModifierKeys.None, "wrap", Key.W);
                yield return new(viewer, 0, ModifierKeys.None, "linenumbers", Key.N);
                yield return new(viewer, 0, ModifierKeys.None, "markdown", Key.M);
            }
            else yield return new(viewer, 0, ModifierKeys.Control | ModifierKeys.Shift, "copybytes", Key.C);
        }
    }

    public static void ExecuteTextNavigation(IInputElement target, Key key, ModifierKeys modifiers)
    {
        bool select = modifiers.HasFlag(ModifierKeys.Shift), word = modifiers.HasFlag(ModifierKeys.Control);
        RoutedCommand? command = key switch {
            Key.Up => select ? EditingCommands.SelectUpByLine : EditingCommands.MoveUpByLine,
            Key.Down => select ? EditingCommands.SelectDownByLine : EditingCommands.MoveDownByLine,
            Key.Left when word => select ? EditingCommands.SelectLeftByWord : EditingCommands.MoveLeftByWord,
            Key.Right when word => select ? EditingCommands.SelectRightByWord : EditingCommands.MoveRightByWord,
            Key.Left => select ? EditingCommands.SelectLeftByCharacter : EditingCommands.MoveLeftByCharacter,
            Key.Right => select ? EditingCommands.SelectRightByCharacter : EditingCommands.MoveRightByCharacter,
            Key.PageUp => select ? EditingCommands.SelectUpByPage : EditingCommands.MoveUpByPage,
            Key.PageDown => select ? EditingCommands.SelectDownByPage : EditingCommands.MoveDownByPage,
            _ => null
        };
        if (command?.CanExecute(null, target) == true) command.Execute(null, target);
    }
}
