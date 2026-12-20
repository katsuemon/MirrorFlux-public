using System.Windows.Input;
using MirrorFlux.Models;

namespace MirrorFlux.Input;

/// <summary>サウンドバーもファイル一覧の明示キーと通常のコマンド経路で操作する。</summary>
public static class SoundBarCommands
{
    public static bool IsCommand(AppCommand command) => command is
        AppCommand.VolumeUp or AppCommand.VolumeDown or
        AppCommand.SoundPause or AppCommand.SoundStop or AppCommand.SoundExpand or
        AppCommand.SoundPrevious or AppCommand.SoundNext or AppCommand.SoundBackward or AppCommand.SoundForward;

    public static string Label(AppCommand command) => command switch
    {
        AppCommand.VolumeUp => "音量＋", AppCommand.VolumeDown => "音量－",
        AppCommand.SoundPause => "再生/休止", AppCommand.SoundStop => "演奏停止",
        AppCommand.SoundExpand => "サウンドビューア", AppCommand.SoundPrevious => "前の曲番号",
        AppCommand.SoundNext => "次の曲番号", AppCommand.SoundBackward => "5秒戻る",
        AppCommand.SoundForward => "5秒進む", _ => ""
    };

    public static IEnumerable<KeyBindingItem> CreateDefaults()
    {
        foreach (var (key, modifiers, command) in new (Key, ModifierKeys, AppCommand)[] {
            (Key.P, ModifierKeys.Control, AppCommand.SoundPause), (Key.S, ModifierKeys.Control, AppCommand.SoundStop),
            (Key.M, ModifierKeys.Control, AppCommand.SoundExpand),
            (Key.Left, ModifierKeys.Control, AppCommand.SoundPrevious), (Key.Right, ModifierKeys.Control, AppCommand.SoundNext),
            (Key.Left, ModifierKeys.Control | ModifierKeys.Shift, AppCommand.SoundBackward),
            (Key.Right, ModifierKeys.Control | ModifierKeys.Shift, AppCommand.SoundForward),
            (Key.Up, ModifierKeys.Control, AppCommand.VolumeUp), (Key.Down, ModifierKeys.Control, AppCommand.VolumeDown) })
            yield return new(key, modifiers, command, command.ToString().ToLowerInvariant());
    }

}
