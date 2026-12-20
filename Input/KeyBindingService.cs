using System.Windows.Input;

namespace MirrorFlux.Input;

/// <summary>
/// ファイル一覧画面のキーとコマンドの対応表。INIに明記された割り当てだけを登録する。
/// </summary>
public sealed class KeyBindingService
{
    private readonly Dictionary<(Key Key, ModifierKeys Modifiers), ResolvedCommand> _bindings = new();

    /// <summary>
    /// キーと修飾キーから実行するコマンドを探す。見つかったら押されていた修飾キーを添えて返す。
    /// </summary>
    public bool TryResolve(Key key, ModifierKeys modifiers, out ResolvedCommand command)
    {
        if (_bindings.TryGetValue((key, modifiers), out command))
        {
            command = command with { Modifiers = modifiers };
            return true;
        }
        return false;
    }

    /// <summary>対応表を置換する。異なる物理キーへ割り当てを広げない。</summary>
    public void ApplyBindings(IEnumerable<MirrorFlux.Models.KeyBindingItem> customBindings)
    {
        var items = customBindings.ToArray();
        _bindings.Clear();
        foreach (var item in items)
        {
            var following = item.FollowingCommands?.Select(c => new ResolvedCommand(c.Command)).ToArray();
            _bindings[(item.Key, item.Modifiers)] = new ResolvedCommand(item.Command, 0,
                ExternalCommand: item.ExternalCommand, FollowingCommands: following);
        }
    }
}
