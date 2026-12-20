using System.Text.RegularExpressions;
using System.Windows.Input;
using MirrorFlux.Input;

namespace MirrorFlux.Models;

/// <summary>コマンドメニューの1項目。選択キー、表示名、外部実行のコマンド行（行末の「;」なし）。</summary>
public sealed record CommandMenuItem(Key Key, string Label, string Command);

/// <summary>
/// INIの [menu.名前] に書く、外部実行の選択メニュー。&amp;menu 名前; で開き、選んだ項目のコマンドを実行する。
/// </summary>
public sealed class CommandMenu
{
    public string Name { get; init; } = "";
    /// <summary>見出しに出す名前。未指定ならメニュー名。</summary>
    public string Title { get; set; } = "";
    /// <summary>console=hide のとき、コンソールのウィンドウを出さずに起動する。</summary>
    public bool HideConsole { get; set; }
    public List<CommandMenuItem> Items { get; } = [];

    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? Name : Title;

    // 「>選択キー "表示名" コマンド;」の行。選択キーは KEY_ を付けても付けなくてもよい。
    private static readonly Regex ItemRegex = new(@"^>(\S+)\s+""([^""]*)""\s+(.+)$", RegexOptions.Compiled);

    /// <summary>メニュー名に使える文字（英数字・「_」「-」）だけか。</summary>
    public static bool IsValidName(string name) => Regex.IsMatch(name, @"^[A-Za-z0-9_\-]+$");

    /// <summary>
    /// メニューの1行を読む。「title=」「console=」の指定か項目の行なら true。読めない行は false にして呼び出し側がログに残す。
    /// 同じ選択キーの項目は後の行で置き換える。
    /// </summary>
    public bool TryAddLine(string line)
    {
        line = line.Trim();
        if (line.StartsWith('>'))
        {
            var match = ItemRegex.Match(line);
            if (!match.Success || !IniKeyParser.TryParseKey(match.Groups[1].Value, out Key key) || key == Key.None ||
                key is Key.Escape or Key.Return or Key.Up or Key.Down or Key.Tab ||
                !ExternalCommandTemplate.TryParse(match.Groups[3].Value, out var template)) return false;
            Items.RemoveAll(item => item.Key == key);
            Items.Add(new CommandMenuItem(key, match.Groups[2].Value, template!.Text));
            return true;
        }
        int equals = line.IndexOf('=');
        if (equals <= 0) return false;
        string name = line[..equals].Trim().TrimStart('%').ToLowerInvariant();
        string value = line[(equals + 1)..].Trim();
        switch (name)
        {
            case "title": Title = value; return true;
            case "console":
                if (!value.Equals("hide", StringComparison.OrdinalIgnoreCase) && !value.Equals("show", StringComparison.OrdinalIgnoreCase)) return false;
                HideConsole = value.Equals("hide", StringComparison.OrdinalIgnoreCase);
                return true;
            default: return false;
        }
    }

    /// <summary>選択キーを画面とINIで使う名前にする（例 1、A、F5）。</summary>
    public static string KeyName(Key key) => IniKeyParser.FormatBinding(key, ModifierKeys.None, "").Split('\t')[0].Trim()[">KEY_".Length..];

    /// <summary>INIの [menu.名前] セクションとして書き出す。</summary>
    public IEnumerable<string> ToIniLines()
    {
        yield return $"[menu.{Name}]";
        if (!string.IsNullOrWhiteSpace(Title)) yield return $"title={Title}";
        if (HideConsole) yield return "console=hide";
        foreach (var item in Items) yield return $">{KeyName(item.Key),-4} \"{item.Label}\" {item.Command};";
    }
}
