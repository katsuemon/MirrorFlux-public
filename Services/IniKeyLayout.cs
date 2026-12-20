using System.Windows.Input;
using MirrorFlux.Input;
using MirrorFlux.Models;

namespace MirrorFlux.Services;

/// <summary>INIの機能別分類・並びと、命令の説明。実行時のキー解決には使わない。</summary>
internal static class IniKeyLayout
{
    private sealed record Group(string Title, string[] Commands);
    private static readonly Dictionary<string, Group[]> ViewerDefinitions = new()
    {
        ["text"] = [
            new("本文の移動・選択", ["moveup", "selectup", "movedown", "selectdown", "moveleft", "selectleft", "moveright", "selectright", "movepageup", "selectpageup", "movepagedown", "selectpagedown", "linestart", "selectlinestart", "lineend", "selectlineend", "filestart", "selectfilestart", "fileend", "selectfileend", "movewordleft", "selectwordleft", "movewordright", "selectwordright", "selectall", "jump"]),
            new("検索", ["search", "findnext", "findprevious", "regex", "matchcase"]),
            new("コピー", ["copy"]),
            new("表示・文字コード", ["encoding", "hex", "markdown", "wrap", "linenumbers", "minimap", "syntax"]),
            new("再読込・末尾追従", ["reload", "follow"]),
            new("前後のファイル", ["previousfile", "nextfile"]),
            new("外部アプリ", ["associated"]),
            new("ヘルプ・終了", ["help", "close"]),
        ],
        ["hex"] = [
            new("本文の移動・選択", ["moveup", "selectup", "movedown", "selectdown", "moveleft", "selectleft", "moveright", "selectright", "movepageup", "selectpageup", "movepagedown", "selectpagedown", "linestart", "selectlinestart", "lineend", "selectlineend", "filestart", "selectfilestart", "fileend", "selectfileend", "movewordleft", "selectwordleft", "movewordright", "selectwordright", "selectall", "jump"]),
            new("検索", ["search", "findnext", "findprevious", "bytesearch"]),
            new("コピー", ["copy", "copybytes", "copytext"]),
            new("表示・文字コード", ["encoding", "text", "minimap", "rowwidth", "endian"]),
            new("再読込・末尾追従", ["reload", "follow"]),
            new("外部アプリ", ["associated"]),
            new("ヘルプ・終了", ["help", "close"]),
        ],
        ["image"] = [
            new("画像・ページの移動", ["previous", "next", "first", "last"]),
            new("表示位置の移動", ["panup", "pandown", "panleft", "panright"]),
            new("拡大・縮小・フィット", ["fit", "fitwindow", "actualsize", "fitwidth", "zoomin", "zoomout"]),
            new("回転・反転・背景", ["rotate", "flip", "background"]),
            new("再読込・外部アプリ", ["reload", "associated", "editor"]),
            new("ヘルプ・終了", ["help", "close"]),
        ],
        ["music"] = [
            new("曲・フォルダーの選択", ["moveup", "movedown", "pageup", "pagedown", "parent", "drive"]),
            new("再生・シーク", ["playselected", "playpause", "stop", "previous", "next", "backward", "forward"]),
            new("曲番号", ["previoussubsong", "nextsubsong"]),
            new("再生方法", ["playall", "repeat", "shuffle", "loops"]),
            new("音量（PC出力）", ["volumeup", "volumedown"]),
            new("表示・鍵盤", ["titles", "registers", "keyboardup", "keyboarddown"]),
            new("チャンネル消音", ["mute01", "mute02", "mute03", "mute04", "mute05", "mute06", "mute07", "mute08", "mute09", "mute10", "mute11", "mute12", "mute13", "mute14", "mute15", "mute16"]),
            new("ヘルプ・終了", ["help", "close"]),
        ],
        ["video"] = [
            new("再生・停止", ["playpause", "stop"]),
            new("シーク", ["backward1", "forward1", "backward", "forward", "beginning"]),
            new("音量・消音", ["volumeup", "volumedown", "mute"]),
            new("ヘルプ・終了", ["help", "close"]),
        ],
    };
    private static readonly string[] FileTitles = ["英字キー", "特殊キー：移動・パネル切替", "特殊キー：マーク・ファイル操作", "特殊キー：実行・中止", "サウンドバー：再生・表示", "サウンドバー：曲番号・シーク", "サウンドバー：音量（PC出力）", "その他のキー"];
    private static readonly AppCommand[] FileOrder = [AppCommand.MoveUp, AppCommand.MoveDown, AppCommand.MovePageUp, AppCommand.MovePageDown, AppCommand.MoveHome, AppCommand.MoveEnd, AppCommand.ParentLeft, AppCommand.ParentRight, AppCommand.GoParent, AppCommand.SwitchPane, AppCommand.SyncPanePath, AppCommand.ChangeDirectory, AppCommand.ToggleMark, AppCommand.Delete, AppCommand.ExtExec, AppCommand.ExtExecWindows, AppCommand.OperationCancel, AppCommand.SoundPause, AppCommand.SoundStop, AppCommand.SoundExpand, AppCommand.SoundPrevious, AppCommand.SoundNext, AppCommand.SoundBackward, AppCommand.SoundForward, AppCommand.VolumeUp, AppCommand.VolumeDown];

    private static int ModifierOrder(ModifierKeys modifiers) => modifiers switch
    { ModifierKeys.None => 0, ModifierKeys.Shift => 1, ModifierKeys.Alt => 2, ModifierKeys.Control => 3, _ => 4 + (int)modifiers };

    public static IEnumerable<(string Title, IEnumerable<ViewerFunctionBinding> Bindings)> ViewerGroups(string viewer, IEnumerable<ViewerFunctionBinding> bindings)
    {
        var definitions = ViewerDefinitions[viewer];
        int GroupIndex(string command) => Array.FindIndex(definitions, g => g.Commands.Contains(command)) is int index && index >= 0 ? index : definitions.Length;
        foreach (var group in bindings.GroupBy(b => GroupIndex(b.Command)).OrderBy(g => g.Key))
            yield return (group.Key < definitions.Length ? definitions[group.Key].Title : "その他・未割り当て",
                group.OrderBy(b => group.Key < definitions.Length ? Array.IndexOf(definitions[group.Key].Commands, b.Command) : 0)
                    .ThenBy(b => b.InputKey).ThenBy(b => ModifierOrder(b.Modifiers)));
    }

    private static int FileGroup(KeyBindingItem binding)
    {
        if (SoundBarCommands.IsCommand(binding.Command)) return binding.Command switch
        {
            AppCommand.SoundPause or AppCommand.SoundStop or AppCommand.SoundExpand => 4,
            AppCommand.VolumeUp or AppCommand.VolumeDown => 6, _ => 5
        };
        if (binding.Key is >= Key.A and <= Key.Z) return 0;
        return binding.Command switch
        {
            AppCommand.MoveUp or AppCommand.MoveDown or AppCommand.MovePageUp or AppCommand.MovePageDown or
            AppCommand.MoveHome or AppCommand.MoveEnd or AppCommand.GoParent or AppCommand.ParentLeft or AppCommand.ParentRight or
            AppCommand.SwitchPane or AppCommand.ActivateLeftPane or AppCommand.ActivateRightPane or AppCommand.SyncPanePath or AppCommand.ChangeDirectory => 1,
            AppCommand.ToggleMark or AppCommand.MarkAll or AppCommand.MarkClear or AppCommand.Delete or AppCommand.FileCopy or
            AppCommand.FileCopyCheck or AppCommand.FileMove or AppCommand.FileMoveCheck or AppCommand.MakeDir or AppCommand.Archive => 2,
            AppCommand.ExtExec or AppCommand.ExtExecWindows or AppCommand.OperationCancel or AppCommand.Exit => 3, _ => 7
        };
    }

    public static IEnumerable<(string Title, IEnumerable<KeyBindingItem> Bindings)> FileGroups(IEnumerable<KeyBindingItem> bindings)
    {
        foreach (var group in bindings.GroupBy(FileGroup).OrderBy(g => g.Key))
            yield return (FileTitles[group.Key], group.OrderBy(b => group.Key == 0 ? 0 : Array.IndexOf(FileOrder, b.Command))
                .ThenBy(b => b.Key).ThenBy(b => ModifierOrder(b.Modifiers)));
    }

    public static string DescribeFile(KeyBindingItem binding) => string.Join(" → ", new[] { binding }.Concat(binding.FollowingCommands ?? [])
        .Select(b => DescribeCommand(b.Command)));

    public static string DescribeCommand(AppCommand command) => command switch
    {
        AppCommand.MoveUp => "カーソルを上へ",
        AppCommand.MoveDown => "カーソルを下へ",
        AppCommand.MovePageUp => "前ページへ",
        AppCommand.MovePageDown => "次ページへ",
        AppCommand.MoveHome => "一覧の先頭へ",
        AppCommand.MoveEnd => "一覧の末尾へ",
        AppCommand.ParentLeft => "左ペイン操作中だけ親フォルダーへ",
        AppCommand.ParentRight => "右ペイン操作中だけ親フォルダーへ",
        AppCommand.ActivateLeftPane => "左ペインに切り替え",
        AppCommand.ActivateRightPane => "右ペインに切り替え",
        AppCommand.GoParent => "親フォルダーへ",
        AppCommand.SwitchPane => "左右ペインを切り替え",
        AppCommand.SyncPanePath => "反対側ペインを同じフォルダーにする",
        AppCommand.ChangeDirectory => "パスを指定して移動",
        AppCommand.ToggleMark => "選択項目のマーク切替",
        AppCommand.MarkAll => "表示中の全項目をマーク",
        AppCommand.MarkClear => "マークをすべて解除",
        AppCommand.Archive => "マーク項目からアーカイブ作成",
        AppCommand.FileCopyCheck => "確認してコピー",
        AppCommand.FileCopy => "対向ペインへコピー",
        AppCommand.FileMoveCheck => "確認して移動",
        AppCommand.FileMove => "対向ペインへ移動",
        AppCommand.Delete => "ファイル・フォルダーを削除",
        AppCommand.FileRename => "名前・属性・更新日時を変更",
        AppCommand.MakeDir => "フォルダーを作成",
        AppCommand.IncrementalSearch => "一覧を絞り込み",
        AppCommand.JumpList => "ジャンプリストを開く",
        AppCommand.DriveMenu => "ドライブを選択",
        AppCommand.Refresh => "一覧を再読み込み",
        AppCommand.Sort => "並び順を変更",
        AppCommand.Exit => "アプリを終了",
        AppCommand.OperationCancel => "実行中のファイル操作を中止",
        AppCommand.LogLevel => "ログレベルを切り替え（Shift付きは逆順）",
        AppCommand.View => "種類に応じたビューアで表示",
        AppCommand.TextViewer => "テキストビューアで開く",
        AppCommand.HexViewer => "HEXビューアで開く",
        AppCommand.GraphicViewer => "画像ビューアで開く",
        AppCommand.PdfViewer => "PDFビューアで開く",
        AppCommand.VideoViewer => "動画ビューアで開く",
        AppCommand.VgmPlayer => "サウンドビューアで開く（再生中の対応曲を優先）",
        AppCommand.MiniPlayer => "サウンドバーで再生",
        AppCommand.OpenSelected => "フォルダー・アーカイブ内を表示",
        AppCommand.ExtExec => "フォルダーへ移動／拡張子と修飾に合う設定で開く",
        AppCommand.ExtExecWindows => "Windowsの関連付けで開く(拡張子設定があればそれを優先)",
        AppCommand.Help => "操作ヘルプを表示",
        AppCommand.None => "未割り当て",
        AppCommand.SoundPause => "再生中の曲を一時停止／再開",
        AppCommand.SoundStop => "再生を停止",
        AppCommand.SoundExpand => "サウンドビューアを開く",
        AppCommand.SoundPrevious => "前の曲番号",
        AppCommand.SoundNext => "次の曲番号",
        AppCommand.SoundBackward => "5秒戻る（長さが分かるシーク対応曲のみ）",
        AppCommand.SoundForward => "5秒進む（長さが分かるシーク対応曲のみ）",
        AppCommand.VolumeUp => "PC出力の再生音量を5ポイント上げる（0～100）",
        AppCommand.VolumeDown => "PC出力の再生音量を5ポイント下げる（0～100）",
        AppCommand.ExternalProgram => "外部アプリを起動",
        AppCommand.CommandMenu => "外部実行メニューを開く（[menu.名前]）",
        _ => FunctionKeyBindings.Label(command)
    };

    private static readonly Dictionary<string, string> Descriptions = new(StringComparer.Ordinal)
    {
        ["none"] = "未割り当て",
        ["help"] = "操作ヘルプを表示",
        ["close"] = "ビューアを閉じる",
        ["encoding"] = "文字コードを切り替え",
        ["copy"] = "選択範囲をコピー",
        ["copybytes"] = "選択範囲を16進バイト列でコピー",
        ["copytext"] = "選択範囲をLatin1の文字列でコピー",
        ["search"] = "検索欄を開く",
        ["findnext"] = "次の検索一致へ",
        ["findprevious"] = "前の検索一致へ",
        ["regex"] = "正規表現検索を切り替え",
        ["matchcase"] = "大文字・小文字の区別を切り替え",
        ["bytesearch"] = "文字列検索／16進バイト列検索を切り替え",
        ["hex"] = "HEX表示へ切り替え",
        ["text"] = "テキスト表示へ切り替え",
        ["markdown"] = ".mdファイルのMarkdown表示を切り替え",
        ["wrap"] = "折り返しを切り替え",
        ["linenumbers"] = "行番号の表示を切り替え",
        ["minimap"] = "ミニマップを切り替え",
        ["syntax"] = "構文ハイライトを切り替え",
        ["reload"] = "再読み込み",
        ["follow"] = "ファイル末尾への追従を切り替え",
        ["rowwidth"] = "1行のバイト数を8→16→32で切り替え",
        ["endian"] = "下部の数値解釈をLE／BEで切り替え（データは不変）",
        ["associated"] = "Windowsの関連付けで開く",
        ["editor"] = "指定エディタへ画像を渡す（PDFでは無効）",
        ["previousfile"] = "前のファイルを開く",
        ["nextfile"] = "次のファイルを開く",
        ["selectall"] = "全範囲を選択",
        ["fit"] = "全体フィット／等倍を切り替え",
        ["fitwindow"] = "ウィンドウ全体に合わせる",
        ["actualsize"] = "等倍で表示",
        ["fitwidth"] = "横幅に合わせる",
        ["zoomin"] = "拡大",
        ["zoomout"] = "縮小",
        ["rotate"] = "90度右に回転",
        ["flip"] = "左右反転",
        ["background"] = "背景を切り替え",
        ["panup"] = "表示範囲を上へ（画像は下へ移動）",
        ["pandown"] = "表示範囲を下へ（画像は上へ移動）",
        ["panleft"] = "表示範囲を左へ（画像は右へ移動）",
        ["panright"] = "表示範囲を右へ（画像は左へ移動）",
        ["playselected"] = "選択曲を再生／選択フォルダーへ移動",
        ["playpause"] = "再生／一時停止",
        ["stop"] = "再生を停止",
        ["volumeup"] = "音量を5ポイント上げる（0～100）",
        ["volumedown"] = "音量を5ポイント下げる（0～100）",
        ["mute"] = "消音を切り替え",
        ["parent"] = "親フォルダーへ",
        ["drive"] = "ドライブを選択",
        ["previoussubsong"] = "前の曲番号",
        ["nextsubsong"] = "次の曲番号",
        ["playall"] = "連続再生を切り替え",
        ["repeat"] = "リピートを切り替え",
        ["shuffle"] = "シャッフルを切り替え",
        ["loops"] = "ループ設定を無制限→1回→2回で切り替え",
        ["titles"] = "曲名／ファイル名表示を切り替え",
        ["registers"] = "表示するレジスタバンクを次へ切り替え",
        ["keyboardup"] = "表示チャンネルを12個分上へ",
        ["keyboarddown"] = "表示チャンネルを12個分下へ",
        ["backward1"] = "1秒戻る",
        ["forward1"] = "1秒進む",
        ["beginning"] = "再生位置を先頭へ",
        ["pageup"] = "一覧の前ページへ",
        ["pagedown"] = "一覧の次ページへ",
        ["moveup"] = "上へ移動",
        ["selectup"] = "上へ範囲選択",
        ["movedown"] = "下へ移動",
        ["selectdown"] = "下へ範囲選択",
        ["moveleft"] = "左へ移動",
        ["selectleft"] = "左へ範囲選択",
        ["moveright"] = "右へ移動",
        ["selectright"] = "右へ範囲選択",
        ["movepageup"] = "前ページへ移動",
        ["selectpageup"] = "前ページへ範囲選択",
        ["movepagedown"] = "次ページへ移動",
        ["selectpagedown"] = "次ページへ範囲選択",
        ["linestart"] = "行頭へ移動",
        ["selectlinestart"] = "行頭へ範囲選択",
        ["lineend"] = "行末へ移動",
        ["selectlineend"] = "行末へ範囲選択",
        ["filestart"] = "ファイルの先頭へ移動",
        ["selectfilestart"] = "ファイルの先頭へ範囲選択",
        ["fileend"] = "ファイルの末尾へ移動",
        ["selectfileend"] = "ファイルの末尾へ範囲選択",
        ["movewordleft"] = "前の単語へ移動",
        ["selectwordleft"] = "前の単語へ範囲選択",
        ["movewordright"] = "次の単語へ移動",
        ["selectwordright"] = "次の単語へ範囲選択",
        ["mute01"] = "表示CH01消音切替",
        ["mute02"] = "表示CH02消音切替",
        ["mute03"] = "表示CH03消音切替",
        ["mute04"] = "表示CH04消音切替",
        ["mute05"] = "表示CH05消音切替",
        ["mute06"] = "表示CH06消音切替",
        ["mute07"] = "表示CH07消音切替",
        ["mute08"] = "表示CH08消音切替",
        ["mute09"] = "表示CH09消音切替",
        ["mute10"] = "表示CH10消音切替",
        ["mute11"] = "表示CH11消音切替",
        ["mute12"] = "表示CH12消音切替",
        ["mute13"] = "表示CH13消音切替",
        ["mute14"] = "表示CH14消音切替",
        ["mute15"] = "表示CH15消音切替",
        ["mute16"] = "表示CH16消音切替",
    };
    private static readonly Dictionary<string, string> ContextDescriptions = new(StringComparer.Ordinal)
    {
        ["video:stop"] = "停止して先頭へ戻す",
        ["image:reload"] = "再読み込み（PDFは先頭ページへ）",
        ["music:playpause"] = "再生／一時停止／再開（停止中は選択項目を開く）",
        ["music:close"] = "ビューアを閉じる（再生はサウンドバーで継続）",
        ["hex:copy"] = "最後にクリックした列の形式でコピー（16進／Latin1）",
        ["text:copy"] = "選択範囲をコピー（未選択なら現在行）",
        ["text:jump"] = "行番号を指定して移動",
        ["hex:jump"] = "アドレスを指定して移動",
        ["image:previous"] = "前の画像・ページへ",
        ["image:next"] = "次の画像・ページへ",
        ["image:first"] = "最初の画像・ページへ",
        ["image:last"] = "最後の画像・ページへ",
        ["music:previous"] = "前の曲へ",
        ["music:next"] = "次の曲へ（シャッフル有効時はランダム）",
        ["music:backward"] = "5秒戻る（シーク対応曲のみ）",
        ["music:forward"] = "5秒進む（シーク対応曲のみ）",
        ["video:backward"] = "10秒戻る",
        ["video:forward"] = "10秒進む",
    };
    public static string DescribeViewer(string viewer, string command) =>
        ContextDescriptions.GetValueOrDefault(viewer + ":" + command) ?? Descriptions.GetValueOrDefault(command) ??
        ViewerFunctionBindings.FindAction(viewer, command)?.Label ?? command;

    private static readonly Group[] ExtensionDefinitions =
    [
        new("テキスト・ソースコード", [".bat", ".c", ".cc", ".cfg", ".cpp", ".cs", ".cxx", ".doc", ".h", ".hh", ".hpp", ".hxx", ".ini", ".json", ".log", ".man", ".md", ".ps1", ".text", ".txt", ".xaml", ".xml"]),
        new("PDF", [".pdf"]),
        new("画像", [".ai", ".avif", ".bmp", ".cb7", ".cbr", ".cbz", ".clip", ".dds", ".epub", ".exr", ".gif", ".heic", ".heif", ".ico", ".jng", ".jpeg", ".jpg", ".jxr", ".mag", ".mki", ".p2", ".pi", ".pic", ".png", ".psb", ".psd", ".q4", ".sai", ".sai2", ".tif", ".tiff", ".tim", ".tim2", ".tm2", ".wdp", ".webp"]),
        new("動画", [".avi", ".m4v", ".mkv", ".mov", ".mp4", ".mpeg", ".mpg", ".webm", ".wmv"]),
        new("音源ファイル", [".ay", ".gbs", ".gym", ".hes", ".kss", ".mdx", ".nsf", ".nsfe", ".s98", ".sap", ".spc", ".vgm", ".vgz"]),
        new("一般の音声ファイル", [".aac", ".flac", ".m4a", ".mp3", ".wav", ".wma"]),
        new("アーカイブ", [".7z", ".arj", ".bz2", ".gz", ".lha", ".lzh", ".rar", ".tar", ".tgz", ".xz", ".zip"]),
        new("ディスクイメージ", [".d88", ".dim", ".hdf", ".hdm", ".hds", ".xdf"]),
    ];
    public static IEnumerable<(string Title, IEnumerable<ExtBindingItem> Bindings)> ExtensionGroups(IEnumerable<ExtBindingItem> bindings)
    {
        int GroupIndex(string extension) => Array.FindIndex(ExtensionDefinitions, g => g.Commands.Contains(extension, StringComparer.OrdinalIgnoreCase)) is int index && index >= 0 ? index : ExtensionDefinitions.Length;
        foreach (var group in bindings.GroupBy(b => GroupIndex(b.Extension)).OrderBy(g => g.Key))
            yield return (group.Key < ExtensionDefinitions.Length ? ExtensionDefinitions[group.Key].Title : "その他の拡張子",
                group.OrderBy(b => b.Extension, StringComparer.OrdinalIgnoreCase).ThenBy(b => ModifierOrder(b.Modifiers)));
    }

    public static string WithDescription(string line, string description)
    {
        var columns = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
        int keyWidth = line.StartsWith('.') ? 5 : 16;
        return $"{columns[0].PadRight(keyWidth)}  {columns[1]}  {columns[2],-27} # {description}";
    }
}
