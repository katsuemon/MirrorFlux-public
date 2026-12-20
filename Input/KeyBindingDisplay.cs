using System.Windows.Input;
using MirrorFlux.Models;

namespace MirrorFlux.Input;

/// <summary>有効な最終定義からキー案内を作る。未設定・無効化したキーを案内しない。</summary>
public static class KeyBindingDisplay
{
    public static IEnumerable<KeyBindingItem> Effective(IEnumerable<KeyBindingItem> bindings) =>
        bindings.GroupBy(b => (b.Key, b.Modifiers)).Select(g => g.Last());

    public static string Gesture(Key key, ModifierKeys modifiers)
    {
        string name = key switch
        {
            Key.Return => "Enter", Key.Escape => "Esc", Key.Back => "BS",
            Key.OemMinus => "-", Key.Subtract => "Num -", Key.Add => "Num +",
            >= Key.D0 and <= Key.D9 => ((int)key - (int)Key.D0).ToString(),
            _ => IniKeyParser.FriendlyKeyName(key) ?? key.ToString()
        };
        return (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + name;
    }

    public static string KeysFor(IEnumerable<KeyBindingItem> bindings, AppCommand command) =>
        string.Join(" / ", Effective(bindings).Where(b => b.Command == command ||
            b.FollowingCommands?.Any(c => c.Command == command) == true).Select(b => Gesture(b.Key, b.Modifiers)));

    public static IEnumerable<string> FileHelp(IEnumerable<KeyBindingItem> bindings) => Effective(bindings)
        .Select(b => (Binding: b, Commands: new[] { b }.Concat(b.FollowingCommands ?? [])
            .Where(c => c.Command is not (AppCommand.None or AppCommand.FunctionKey)).ToArray()))
        .Where(x => x.Commands.Length > 0)
        .Select(x => Gesture(x.Binding.Key, x.Binding.Modifiers) + ": " + string.Join(" → ",
            x.Commands.Select(c => FunctionKeyBindings.Label(c.Command) is "実行" ? c.RawCommandName : FunctionKeyBindings.Label(c.Command))));

    public static string ViewerHelp(IEnumerable<ViewerFunctionBinding> bindings, string viewer) =>
        string.Join("\n", bindings.Where(b => b.Viewer == viewer)
            .GroupBy(b => (b.Number, b.InputKey, b.Modifiers)).Select(g => g.Last())
            .Where(b => b.Command != "none").GroupBy(b => b.Command)
            .Select(g => string.Join(" / ", g.Select(b => Gesture(b.InputKey ?? Key.F1 + b.Number - 1, b.Modifiers))) +
                ": " + ViewerFunctionBindings.FindAction(viewer, g.Key)?.Label));
}
