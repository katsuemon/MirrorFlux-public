using System.Text;
using MirrorFlux.Models;
using MirrorFlux.Input;

namespace MirrorFlux.Services;

/// <summary>
/// 設定を新しい INI（mf.ini）の文字列に書き出す。
/// </summary>
internal static class SettingsIniWriter
{
    /// <summary>
    /// すべての設定を、見出しコメント付きの INI の文字列にする。
    /// </summary>
    public static string Serialize(AppSettings settings)
    {
        // 冒頭の説明とパス設定。
        var sb = new StringBuilder();
        sb.AppendLine("# mf.ini - 設定ファイル");
        sb.AppendLine("# 定義ファイル形式 (%変数名 値)");
        sb.AppendLine("# 命令は正規名のみ。旧命令名・別名は無効。キー名の別名は使用できます。");
        sb.AppendLine("# キー・拡張子は同じ修飾の最後の定義を優先。#以降はコメント（外部コマンドの引用符内は保持）。");
        sb.AppendLine("# 修飾はs/a/cと-/ _のみ。旧tや不明な修飾を含む行は無効。");
        sb.AppendLine("# 任意パス・個別ソート・ジャンプ先は空欄で解除。F表示名の空欄は非表示。");
        sb.AppendLine();
        sb.AppendLine("[settings]");
        sb.AppendLine("# [ パス設定 ]");
        sb.AppendLine($"%leftPath\t{settings.LeftPath}");
        sb.AppendLine($"%rightPath\t{settings.RightPath}");
        sb.AppendLine($"%saveState\t{(settings.SaveState ? "1" : "0")}");
        sb.AppendLine();
        sb.AppendLine("# ウィンドウの高さ");
        sb.AppendLine($"%fileRows\t{settings.FileRows}");
        sb.AppendLine();
        sb.AppendLine("# ファイル一覧・並び順");
        sb.AppendLine($"%showIcons\t{(settings.ShowIcons ? "1" : "0")}");
        sb.AppendLine($"%showHidden\t{(settings.ShowHidden ? "1" : "0")}");
        sb.AppendLine($"%sortMode\t{settings.SortMode}");
        if (!string.IsNullOrWhiteSpace(settings.LeftSortMode)) sb.AppendLine($"%leftSort\t{settings.LeftSortMode}");
        if (!string.IsNullOrWhiteSpace(settings.RightSortMode)) sb.AppendLine($"%rightSort\t{settings.RightSortMode}");
        sb.AppendLine();
        sb.AppendLine("# 文字表示");
        sb.AppendLine($"%fontFamily\t{settings.FontFamily}");
        sb.AppendLine($"%fontSize\t{settings.FontSize:F0}");
        sb.AppendLine();
        sb.AppendLine("# 操作ログ");
        sb.AppendLine($"%logRows\t{settings.LogRows}");
        sb.AppendLine($"%logLevel\t{settings.LogLevel}");
        sb.AppendLine();
        // ジャンプリストの10か所。
        sb.AppendLine("# [ ジャンプリスト (Shift+J / &jumplist;、01〜10、環境変数・EXE基準の相対パス可) ]");
        for (int slot = 1; slot <= 10; slot++)
            sb.AppendLine($"%jumpPath{slot:00}\t{settings.JumpPaths.GetValueOrDefault(slot, "")}");
        sb.AppendLine();
        // 音楽再生の設定（PDX の検索先と NanoDrive の実機出力）。
        sb.AppendLine("[GME]");
        sb.AppendLine("# 音楽の初期音量・動画を開くときの音量（PC出力、0～100、操作による変更は保存しない）");
        sb.AppendLine($"%masterVolume\t{settings.MasterVolumePercent}");
        sb.AppendLine();
        sb.AppendLine("# MDXのPDX検索先 (同じフォルダー優先、複数は ; 区切り、相対パスはEXE基準)");
        sb.AppendLine($"%pdxSearchPaths\t{settings.PdxSearchPaths}");
        sb.AppendLine();
        sb.AppendLine("# NanoDrive 6/7/8 実機出力: true=有効 / false=無効");
        sb.AppendLine($"%ND6-NDSIF\t{(settings.Nd6Ndsif ? "true" : "false")}");
        sb.AppendLine($"%ND7-NDSIF\t{(settings.Nd7Ndsif ? "true" : "false")}");
        sb.AppendLine($"%ND8-NDSIF\t{(settings.Nd8Ndsif ? "true" : "false")}");
        sb.AppendLine();

        // 拡張子ごとの実行設定。
        sb.AppendLine("[extensions]");
        sb.AppendLine("# [ 拡張子実行設定 (.拡張子 ---- &コマンド;) ]");
        foreach (var group in IniKeyLayout.ExtensionGroups(settings.ExtBindings))
        {
            sb.AppendLine("# " + group.Title);
            foreach (var binding in group.Bindings)
                sb.AppendLine(IniKeyLayout.WithDescription(IniKeyParser.FormatExtBinding(binding), IniKeyLayout.DescribeCommand(binding.Command)));
            sb.AppendLine();
        }
        sb.AppendLine();
        // 操作キー、通常/Shift表示名、通常/Shiftキー割り当ての順。表示名をひとまとまりにする。
        AppendFileKeys(sb, settings);
        // 外部実行メニュー（&menu 名前; で開く）。
        foreach (var menu in settings.CommandMenus.Values)
        {
            foreach (string line in menu.ToIniLines()) sb.AppendLine(line);
            sb.AppendLine();
        }
        foreach (var viewer in ViewerFunctionBindings.Viewers)
        {
            sb.AppendLine($"[keys.{viewer}]");
            if (viewer == "image")
            {
                sb.AppendLine("# 画像エディタのEXE。空欄は未設定、相対パスはmf.exeのフォルダー基準。");
                sb.AppendLine($"%imageEditorPath\t\"{settings.ImageEditorPath}\"");
            }
            sb.AppendLine("# 明示したキーのみ有効。省略時の補完なし。&none; で無効化。");
            var bindings = settings.ViewerKeyBindings.Where(b => b.Viewer == viewer)
                .GroupBy(b => (b.Number, b.InputKey, b.Modifiers)).Select(g => g.Last()).ToArray();
            foreach (var group in IniKeyLayout.ViewerGroups(viewer, bindings.Where(b => b.InputKey != null)))
            {
                sb.AppendLine();
                sb.AppendLine("# " + group.Title);
                foreach (var binding in group.Bindings)
                    AppendViewerBinding(sb, binding);
            }
            AppendFunctionLabels(sb, settings, viewer, false);
            AppendFunctionLabels(sb, settings, viewer, true);
            foreach (bool shift in new[] { false, true })
            {
                sb.AppendLine();
                sb.AppendLine(shift ? "# Shift+F1～F12" : "# 通常 F1～F12");
                foreach (var binding in bindings.Where(b => b.InputKey == null && b.Modifiers == (shift ? System.Windows.Input.ModifierKeys.Shift : System.Windows.Input.ModifierKeys.None)).OrderBy(b => b.Number))
                    AppendViewerBinding(sb, binding);
            }
            var others = bindings.Where(b => b.InputKey == null && b.Modifiers is not (System.Windows.Input.ModifierKeys.None or System.Windows.Input.ModifierKeys.Shift));
            if (others.Any()) sb.AppendLine("# その他の修飾キー付きFキー");
            foreach (var binding in others) AppendViewerBinding(sb, binding);
            sb.AppendLine();
            if (viewer == "text") AppendTextSyntax(sb, settings);
        }
        sb.AppendLine("[theme]");
        var themeValues = ThemeKeyCatalog.Core.Select(item => (item.Key, Value: item.Get(settings)))
            .Concat(settings.ThemeColors.Where(pair => !ThemeKeyCatalog.IsCoreKey(pair.Key) && !string.IsNullOrEmpty(pair.Value))
                .Select(pair => (pair.Key, Value: pair.Value)));
        foreach (var group in themeValues.GroupBy(pair => ThemeGroup(pair.Key)).OrderBy(g => g.Key.Order))
        {
            sb.AppendLine("# " + group.Key.Title);
            foreach (var pair in group) AppendThemeLine(sb, pair.Key, pair.Value);
            sb.AppendLine();
        }
        return sb.ToString();
    }

    /// <summary>
    /// テーマ色の1行を書く。用途の説明があれば行末にコメントで添える。
    /// </summary>
    private static (int Order, string Title) ThemeGroup(string key)
    {
        if (key.StartsWith("Search", StringComparison.OrdinalIgnoreCase)) return (1, "検索");
        if (key.StartsWith("Log", StringComparison.OrdinalIgnoreCase) || key.StartsWith("Function", StringComparison.OrdinalIgnoreCase)) return (2, "ログ・ファンクションバー");
        if (key.StartsWith("Dialog", StringComparison.OrdinalIgnoreCase) || key.Equals("ErrorText", StringComparison.OrdinalIgnoreCase)) return (3, "ダイアログ");
        if (key.StartsWith("Viewer", StringComparison.OrdinalIgnoreCase) || key.StartsWith("TextViewer", StringComparison.OrdinalIgnoreCase) || key.StartsWith("TextMinimap", StringComparison.OrdinalIgnoreCase)) return (4, "ビューアー");
        if (key.StartsWith("Icon", StringComparison.OrdinalIgnoreCase)) return (5, "種類別アイコン");
        if (key.StartsWith("MiniPlayer", StringComparison.OrdinalIgnoreCase) || key.Equals("MusicSevenSegment", StringComparison.OrdinalIgnoreCase)) return (7, "サウンドバー");
        if (key.StartsWith("Music", StringComparison.OrdinalIgnoreCase)) return (6, "音楽プレイヤー");
        return (0, "画面・ファイル一覧");
    }

    private static void AppendThemeLine(StringBuilder builder, string key, string value)
    {
        string comment = ThemeKeyCatalog.Purposes.TryGetValue(key, out string? purpose) ? $"\t# {purpose}" : "";
        builder.AppendLine($"%theme_{key}\t{value}{comment}");
    }

    private static void AppendFunctionLabels(StringBuilder sb, AppSettings settings, string viewer, bool shift)
    {
        string prefix = (viewer, shift) switch
        {
            ("file", false) => "fn", ("file", true) => "sfn",
            ("text", false) => "vfn", ("text", true) => "vsfn",
            ("hex", false) => "hfn", ("hex", true) => "hsfn",
            ("image", false) => "ifn", ("image", true) => "isfn",
            ("music", false) => "mfn", ("music", true) => "msfn",
            ("video", false) => "vvfn", ("video", true) => "vvsfn",
            _ => throw new ArgumentOutOfRangeException(nameof(viewer))
        };
        sb.AppendLine();
        sb.AppendLine((shift ? "# Shift+F1～F12" : "# 通常 F1～F12") + " の表示名（未指定は機能名、\"\" は空欄）");
        var labels = settings.FunctionLabels(viewer, shift);
        for (int i = 0; i < labels.Length; i++)
        {
            string key = $"%{prefix}{i + 1:00}";
            if (labels[i] != null) sb.AppendLine($"{key,-22} {(labels[i].Length == 0 ? "\"\"" : labels[i])}");
        }
    }

    private static void AppendFileKeys(StringBuilder sb, AppSettings settings)
    {
        sb.AppendLine("[keys.file]");
        sb.AppendLine("# 明示したキーのみ有効。省略時の補完なし。&none; で無効化。");
        sb.AppendLine("# &extexecwin; は同じ修飾の拡張子設定を優先。フォルダーはエクスプローラーで開きます。");
        var bindings = KeyBindingDisplay.Effective(settings.KeyBindings).ToArray();
        foreach (var group in IniKeyLayout.FileGroups(bindings.Where(b => b.Key is < System.Windows.Input.Key.F1 or > System.Windows.Input.Key.F12)))
        {
            sb.AppendLine();
            sb.AppendLine("# " + group.Title);
            foreach (var binding in group.Bindings) AppendFileBinding(sb, binding);
        }
        AppendFunctionLabels(sb, settings, "file", false);
        AppendFunctionLabels(sb, settings, "file", true);
        foreach (bool shift in new[] { false, true })
        {
            sb.AppendLine();
            sb.AppendLine(shift ? "# Shift+F1～F12" : "# 通常 F1～F12");
            foreach (var binding in bindings.Where(b => b.Key is >= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F12 && b.Modifiers == (shift ? System.Windows.Input.ModifierKeys.Shift : System.Windows.Input.ModifierKeys.None)).OrderBy(b => b.Key))
                AppendFileBinding(sb, binding);
        }
        var others = bindings.Where(b => b.Key is >= System.Windows.Input.Key.F1 and <= System.Windows.Input.Key.F12 && b.Modifiers is not (System.Windows.Input.ModifierKeys.None or System.Windows.Input.ModifierKeys.Shift));
        if (others.Any()) sb.AppendLine("# その他の修飾キー付きFキー");
        foreach (var binding in others) AppendFileBinding(sb, binding);
        sb.AppendLine();
    }

    private static void AppendFileBinding(StringBuilder sb, KeyBindingItem binding) =>
        sb.AppendLine(IniKeyLayout.WithDescription(IniKeyParser.FormatLine(binding), IniKeyLayout.DescribeFile(binding)));

    private static void AppendViewerBinding(StringBuilder sb, ViewerFunctionBinding binding) =>
        sb.AppendLine(IniKeyLayout.WithDescription(ViewerFunctionBindings.Format(binding), IniKeyLayout.DescribeViewer(binding.Viewer, binding.Command)));

    private static void AppendTextSyntax(StringBuilder sb, AppSettings settings)
    {
        // テキストビューアーの構文ハイライト。
        sb.AppendLine("# [ テキストビューア 構文ハイライト ]");
        sb.AppendLine($"%tvHighlight\t{(settings.TVHighlight ? 1 : 0)}");
        sb.AppendLine($"%tvSyntaxPath\t{settings.TVSyntaxPath}");
        sb.AppendLine();
        sb.AppendLine("# 拡張子と構文定義の対応");
        foreach (var syntax in settings.TVSyntaxMappings.OrderBy(pair => pair.Key))
            sb.AppendLine($"%tvSyntax_{syntax.Key}\t{syntax.Value}");
        sb.AppendLine();
        sb.AppendLine("# 特定のファイルに構文定義を適用");
        foreach (var rule in settings.TVSyntaxRules) sb.AppendLine($"%tvSyntaxRule\t{rule.ToIniValue()}");
        foreach (var prefix in settings.TVSyntaxPrefixes) sb.AppendLine($"%tvSyntaxPrefix\t{new TextSyntaxRule(prefix.Key, prefix.Value).ToIniValue()}");
        sb.AppendLine();
        sb.AppendLine("# 構文ハイライトの色");
        sb.AppendLine($"%tvColorComment\t{settings.TVColorComment}");
        sb.AppendLine($"%tvColorKeyword\t{settings.TVColorKeyword}");
        sb.AppendLine($"%tvColorString\t{settings.TVColorString}");
        sb.AppendLine($"%tvColorNumber\t{settings.TVColorNumber}");
        sb.AppendLine($"%tvColorKey\t{settings.TVColorKey}");
        sb.AppendLine($"%tvColorScenarioVoice\t{settings.TVColorScenarioVoice}");
        sb.AppendLine($"%tvColorUrl\t{settings.TVColorUrl}");
        sb.AppendLine($"%tvColorSection\t{settings.TVColorSection}");
        sb.AppendLine();
    }

}
