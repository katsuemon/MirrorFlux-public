using System.Text.RegularExpressions;
using System.Windows.Input;
using MirrorFlux.Models;

namespace MirrorFlux.Input;

/// <summary>
/// INIのキー割り当て行と拡張子関連付け行を読み書きする。
/// 書式例：
///   >KEY_C     ----    &filecopy;
///   >KEY_F5    ----    &filecopy;
///   >KEY_C     -s--    &filecopy;
///   >KEY_A     -s-c    &exit;
///   >KEY_F     -ac-    &exit;
/// </summary>
public static class IniKeyParser
{
    /// <summary>
    /// 「>キー名 修飾キー &amp;コマンド;」の行。
    /// </summary>
    private static readonly Regex LineRegex = new(
        @"^>(KEY_[A-Za-z0-9_\-\\]+)\s+(\S{1,8})\s+(.+)$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>「&amp;menu 名前;」の命令（行末のコメント可）。</summary>
    private static readonly Regex MenuRegex = new(
        @"^&menu\s+([A-Za-z0-9_\-]+)\s*;?\s*(#.*)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// キー割り当ての1行を読む。「&amp;」で始まらない3列目は外部プログラムのコマンド行として扱う。
    /// </summary>
    public static bool TryParseLine(string line, out KeyBindingItem? item)
    {
        // 「>」で始まる行だけを対象にする。
        item = null;
        if (string.IsNullOrWhiteSpace(line)) return false;

        string trimmed = line.Trim();
        if (!trimmed.StartsWith('>')) return false;

        var match = LineRegex.Match(trimmed);
        if (!match.Success || !TryParseKey(match.Groups[1].Value, out Key key) || key == Key.None ||
            !TryParseModifiers(match.Groups[2].Value, out ModifierKeys modifiers)) return false;
        string rawCommand = match.Groups[3].Value;
        // 「&menu 名前;」は [menu.名前] の外部実行メニューを開く。名前を ExternalCommand に持たせる。
        var menuMatch = MenuRegex.Match(rawCommand);
        if (menuMatch.Success)
        {
            item = new KeyBindingItem(key, modifiers, AppCommand.CommandMenu, "menu", menuMatch.Groups[1].Value);
            return true;
        }
        // 外部コマンドの引用符内の#はパスの一部。専用の解析器で扱う。
        if (!rawCommand.StartsWith('&'))
        {
            if (!ExternalCommandTemplate.TryParse(rawCommand, out var template)) return false;
            item = new KeyBindingItem(key, modifiers, AppCommand.ExternalProgram, "", template!.Text);
            return true;
        }
        string rawCmd = rawCommand.Split('#', 2)[0].Trim();

        // Validate the whole sequence before accepting any command.
        string sequence = rawCmd.TrimEnd();
        if (sequence.EndsWith(';')) sequence = sequence[..^1];
        var parts = sequence.Split(';');
        var commands = new List<KeyBindingItem>();
        foreach (var part in parts)
        {
            string token = part.Trim();
            if (!Regex.IsMatch(token, @"^&[A-Za-z0-9_\-]+$") ||
                !TryParseCommand(token, out var command)) return false;
            commands.Add(new KeyBindingItem(key, modifiers, command, token[1..].ToLowerInvariant()));
        }
        item = commands[0] with { FollowingCommands = commands.Count > 1 ? commands.Skip(1).ToArray() : null };
        return true;
    }

    // 配列依存の記号キーと特殊キーは、INI・ヘルプ共通の読みやすい名前にする。
    private static readonly Dictionary<Key, string> FriendlyKeyNames = new()
    {
        [Key.OemPlus] = "PLUS",
        [Key.OemMinus] = "MINUS",
        [Key.OemComma] = "COMMA",
        [Key.OemPeriod] = "PERIOD",
        [Key.OemSemicolon] = "SEMICOLON",
        [Key.OemQuestion] = "SLASH",
        [Key.OemTilde] = "TILDE",
        [Key.OemOpenBrackets] = "OPENBRACKET",
        [Key.OemPipe] = "PIPE",
        [Key.OemCloseBrackets] = "CLOSEBRACKET",
        [Key.OemQuotes] = "QUOTE",
        [Key.Oem8] = "LAYOUT8",
        [Key.OemBackslash] = "BACKSLASH",
        [Key.OemAttn] = "LAYOUTATTN",
        [Key.OemFinish] = "LAYOUTFINISH",
        [Key.OemCopy] = "LAYOUTCOPY",
        [Key.OemAuto] = "LAYOUTAUTO",
        [Key.OemEnlw] = "LAYOUTENLW",
        [Key.OemBackTab] = "BACKTAB",
        [Key.OemClear] = "LAYOUTCLEAR",
    };
    private static readonly Dictionary<string, Key> FriendlyKeysByName =
        FriendlyKeyNames.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    internal static string? FriendlyKeyName(Key key) => FriendlyKeyNames.GetValueOrDefault(key);

    /// <summary>
    /// キー名（例：KEY_C、KEY_F5、KEY_ENTER）をWPFのKeyに変える。
    /// </summary>
    public static bool TryParseKey(string rawKeyName, out Key key)
    {
        // 先頭の「KEY_」を外して大文字にそろえる。
        key = Key.None;
        if (string.IsNullOrWhiteSpace(rawKeyName)) return false;

        string name = rawKeyName;
        if (name.StartsWith("KEY_", StringComparison.OrdinalIgnoreCase))
        {
            name = name.Substring(4);
        }

        name = name.ToUpperInvariant();
        if (FriendlyKeysByName.TryGetValue(name, out key)) return true;

        // 記号や別名で書けるキー。HELPはEnd、CLRはHome、ROLLUPはPageUpとして扱う。
        switch (name)
        {
            case "-":
            case "MINUS":
            case "OEMMINUS":
                key = Key.OemMinus;
                return true;
            case "\\":
            case "YEN":
            case "BACKSLASH":
            case "OEMBACKSLASH":
                key = Key.OemBackslash;
                return true;
            case "ESC":
            case "ESCAPE":
                key = Key.Escape;
                return true;
            case "TAB":
                key = Key.Tab;
                return true;
            case "ENTER":
            case "RETURN":
            case "CR":
                key = Key.Return;
                return true;
            case "BS":
            case "BACKSPACE":
                key = Key.Back;
                return true;
            case "SPACE":
            case "SPC":
                key = Key.Space;
                return true;
            case "UP":
                key = Key.Up;
                return true;
            case "DOWN":
                key = Key.Down;
                return true;
            case "LEFT":
                key = Key.Left;
                return true;
            case "RIGHT":
                key = Key.Right;
                return true;
            case "INS":
            case "INSERT":
                key = Key.Insert;
                return true;
            case "DEL":
            case "DELETE":
                key = Key.Delete;
                return true;
            case "HOME":
            case "CLR":
                key = Key.Home;
                return true;
            case "END":
            case "HELP":
                key = Key.End;
                return true;
            case "PAGEUP":
            case "PGUP":
            case "ROLLUP":
                key = Key.PageUp;
                return true;
            case "PAGEDOWN":
            case "PGDN":
            case "ROLLDOWN":
                key = Key.PageDown;
                return true;
        }

        // 1文字の数字は数字キーとして扱う。
        if (name.Length == 1 && name[0] >= '0' && name[0] <= '9')
        {
            key = Key.D0 + (name[0] - '0');
            return true;
        }

        // A～Z、F1～F24などはKeyの名前として読む。
        if (Enum.TryParse<Key>(name, true, out var parsedKey))
        {
            key = parsedKey;
            return true;
        }

        return false;
    }

    /// <summary>修飾キーはs/a/cと区切りだけを許可する。無効な指定を無修飾キーに読み替えない。</summary>
    public static bool TryParseModifiers(string rawFlags, out ModifierKeys modifiers)
    {
        modifiers = ModifierKeys.None;
        if (rawFlags.Length is < 1 or > 8) return false;
        foreach (char flag in rawFlags)
        {
            switch (char.ToLowerInvariant(flag))
            {
                case 's': modifiers |= ModifierKeys.Shift; break;
                case 'a': modifiers |= ModifierKeys.Alt; break;
                case 'c': modifiers |= ModifierKeys.Control; break;
                case '-': case '_': break;
                default: modifiers = ModifierKeys.None; return false;
            }
        }
        return true;
    }

    // ファイル一覧・拡張子で使う正規名。別名の読込や保存時の補正は行わない。
    private static readonly Dictionary<AppCommand, string> CommandNames = new()
    {
        [AppCommand.MoveUp] = "moveup",
        [AppCommand.MoveDown] = "movedown",
        [AppCommand.MovePageUp] = "movepageup",
        [AppCommand.MovePageDown] = "movepagedown",
        [AppCommand.MoveHome] = "movehome",
        [AppCommand.MoveEnd] = "moveend",
        [AppCommand.SwitchPane] = "switchpane",
        [AppCommand.ActivateLeftPane] = "paneleft",
        [AppCommand.ActivateRightPane] = "paneright",
        [AppCommand.GoParent] = "parent",
        [AppCommand.OpenSelected] = "archiveopen",
        [AppCommand.ParentLeft] = "parentleft",
        [AppCommand.ParentRight] = "parentright",
        [AppCommand.None] = "none",
        [AppCommand.Help] = "help",
        [AppCommand.ToggleMark] = "mark",
        [AppCommand.MarkAll] = "markall",
        [AppCommand.MarkClear] = "markclear",
        [AppCommand.IncrementalSearch] = "incrimentalsearch",
        [AppCommand.Archive] = "archive",
        [AppCommand.View] = "view",
        [AppCommand.Refresh] = "refresh",
        [AppCommand.FileRename] = "filerename",
        [AppCommand.TextViewer] = "textviewer",
        [AppCommand.HexViewer] = "hexviewer",
        [AppCommand.VideoViewer] = "videoviewer",
        [AppCommand.GraphicViewer] = "graphicviewer",
        [AppCommand.VgmPlayer] = "vgmplayer",
        [AppCommand.VolumeUp] = "volumeup",
        [AppCommand.VolumeDown] = "volumedown",
        [AppCommand.SoundPause] = "soundpause",
        [AppCommand.SoundStop] = "soundstop",
        [AppCommand.SoundExpand] = "soundexpand",
        [AppCommand.SoundPrevious] = "soundprevious",
        [AppCommand.SoundNext] = "soundnext",
        [AppCommand.SoundBackward] = "soundbackward",
        [AppCommand.SoundForward] = "soundforward",
        [AppCommand.MiniPlayer] = "miniplayer",
        [AppCommand.ExtExec] = "extexec",
        [AppCommand.ExtExecWindows] = "extexecwin",
        [AppCommand.FileCopy] = "filecopy",
        [AppCommand.FileCopyCheck] = "filecopycheck",
        [AppCommand.FileMove] = "filemove",
        [AppCommand.FileMoveCheck] = "filemovecheck",
        [AppCommand.Exit] = "exit",
        [AppCommand.DriveMenu] = "drive",
        [AppCommand.MakeDir] = "mkdir",
        [AppCommand.Delete] = "filedelete",
        [AppCommand.Sort] = "sort",
        [AppCommand.PdfViewer] = "pdfviewer",
        [AppCommand.SyncPanePath] = "samepath",
        [AppCommand.JumpList] = "jumplist",
        [AppCommand.ChangeDirectory] = "chdir",
        [AppCommand.OperationCancel] = "opcancel",
        [AppCommand.LogLevel] = "loglevel",
    };
    private static readonly Dictionary<string, AppCommand> CommandsByName =
        CommandNames.ToDictionary(pair => pair.Value, pair => pair.Key, StringComparer.OrdinalIgnoreCase);

    /// <summary>正規の命令名だけを受け付ける。大文字・小文字は区別しない。</summary>
    public static bool TryParseCommand(string rawCmd, out AppCommand command)
    {
        command = AppCommand.None;
        return !string.IsNullOrWhiteSpace(rawCmd) &&
            CommandsByName.TryGetValue(rawCmd.Trim().Trim('&', ';'), out command);
    }

    /// <summary>
    /// キー割り当てをINIの1行に書き出す。
    /// </summary>
    public static string FormatLine(KeyBindingItem item)
    {
        if (item.Command == AppCommand.ExternalProgram)
            return FormatBinding(item.Key, item.Modifiers, item.ExternalCommand + ";");
        if (item.Command == AppCommand.CommandMenu)
            return FormatBinding(item.Key, item.Modifiers, $"&menu {item.ExternalCommand};");
        string commandText = "&" + CommandNames[item.Command] + ";";
        if (item.FollowingCommands is { } following)
            foreach (var command in following) commandText += "&" + CommandNames[command.Command] + ";";
        return FormatBinding(item.Key, item.Modifiers, commandText);
    }

    /// <summary>キー名と修飾欄を共通書式にする。ビューアの命令名は呼出側で検証する。</summary>
    internal static string FormatBinding(Key key, ModifierKeys modifiers, string commandText)
    {
        // 記号キーは共通名、数字・Enter・Esc・BSは読み込みと対になる名前にする。
        string keyName = "KEY_" + (FriendlyKeyName(key) ?? key.ToString().ToUpperInvariant());
        if (key >= Key.D0 && key <= Key.D9)
        {
            keyName = "KEY_" + (key - Key.D0);
        }
        else if (key == Key.Return)
        {
            keyName = "KEY_ENTER";
        }
        else if (key == Key.Escape)
        {
            keyName = "KEY_ESC";
        }
        else if (key == Key.Back)
        {
            keyName = "KEY_BS";
        }
        // 修飾キーの欄を「-sac」の順で作る。
        char s = modifiers.HasFlag(ModifierKeys.Shift) ? 's' : '-';
        char a = modifiers.HasFlag(ModifierKeys.Alt) ? 'a' : '-';
        char c = modifiers.HasFlag(ModifierKeys.Control) ? 'c' : '-';
        string flags = $"-{s}{a}{c}";

        return $">{keyName,-10}\t{flags}\t{commandText}";
    }

    /// <summary>
    /// 拡張子関連付けの行（.txt ---- &amp;textviewer;）を読む。修飾キーの欄は省略できる。
    /// </summary>
    public static bool TryParseExtBinding(string line, out ExtBindingItem? item)
    {
        item = null;
        if (string.IsNullOrWhiteSpace(line)) return false;
        string trimmed = line.Split('#', 2)[0].Trim();
        if (!trimmed.StartsWith('.')) return false;
        var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length is not (2 or 3)) return false;
        ModifierKeys modifiers = ModifierKeys.None;
        if (tokens.Length == 3 && !TryParseModifiers(tokens[1], out modifiers)) return false;
        string rawCommand = tokens[^1];
        if (!Regex.IsMatch(rawCommand, @"^&?[A-Za-z0-9_\-]+;?$") ||
            !TryParseCommand(rawCommand, out var command)) return false;
        string extension = tokens[0].ToLowerInvariant();
        if (extension.Length == 1) return false;
        item = new ExtBindingItem(extension, command, rawCommand.Trim('&', ';').ToLowerInvariant(), modifiers);
        return true;
    }

    /// <summary>
    /// 拡張子関連付けをINIの1行に書き出す。
    /// </summary>
    public static string FormatExtBinding(ExtBindingItem item)
    {
        char s = item.Modifiers.HasFlag(ModifierKeys.Shift) ? 's' : '-';
        char a = item.Modifiers.HasFlag(ModifierKeys.Alt) ? 'a' : '-';
        char c = item.Modifiers.HasFlag(ModifierKeys.Control) ? 'c' : '-';
        string name = CommandNames[item.Command];
        return $"{item.Extension,-10}\t-{s}{a}{c}\t&{name};";
    }
}
