using System.Globalization;
using MirrorFlux.Models;
using MirrorFlux.Input;

namespace MirrorFlux.Services;

/// <summary>
/// INIの文字列を設定に変換する。キーと拡張子は明記された行だけを使い、補完・置換しない。
/// </summary>
internal static class SettingsIniReader
{
    /// <summary>
    /// INI を1行ずつ読み、変数・キー割り当て・拡張子の割り当てを設定に取り込む。
    /// </summary>
    public static AppSettings Parse(string text)
    {
        var settings = AppSettings.CreateForIni();
        var lines = text.Split('\n');
        var loadedKeyBindings = new List<KeyBindingItem>();
        var loadedExtBindings = new List<ExtBindingItem>();
        string section = "";
        string? keyContext = "file";
        CommandMenu? menu = null;
        foreach (var rawLine in lines)
        {
            // 空行とコメント行を飛ばす。
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';'))
            {
                continue;
            }

            // セクション見出し。「keys.」のセクションならキー割り当ての対象を切り替える。「menu.」なら外部実行メニューを読む。
            if (IniDocument.TrySection(line, out var header))
            {
                section = header;
                keyContext = section.StartsWith("keys.") ? section[5..] : null;
                menu = null;
                if (section.StartsWith("menu."))
                {
                    string name = line.Trim()[1..^1].Trim()[5..].Trim();
                    if (CommandMenu.IsValidName(name))
                    {
                        menu = new CommandMenu { Name = name };
                        settings.CommandMenus[name] = menu;
                    }
                    else settings.MenuWarnings.Add($"メニュー名を確認してください: {line}");
                }
                continue;
            }
            // メニューの行。読めない行は起動時のログで知らせる。
            if (section.StartsWith("menu."))
            {
                if (menu != null && !menu.TryAddLine(line)) settings.MenuWarnings.Add($"[menu.{menu.Name}] の行を確認してください: {line}");
                continue;
            }
            // 「>」はキー割り当て。ファイル一覧用とビューアー用で読み方を分ける。
            if (line.StartsWith('>'))
            {
                if (keyContext == null) continue;
                if (keyContext != "file")
                {
                    if (ViewerFunctionBindings.TryParse(keyContext, line, out var viewerBinding) && viewerBinding != null)
                        settings.ViewerKeyBindings.Add(viewerBinding);
                    continue;
                }
                if (IniKeyParser.TryParseLine(line, out var keyItem) && keyItem is not null)
                {
                    loadedKeyBindings.Add(keyItem);
                }
                continue;
            }

            // 「.」は拡張子の割り当て。全体設定のセクションでだけ受け付ける。
            if (line.StartsWith('.'))
            {
                if (section is not ("" or "extensions" or "settings" or "general")) continue;
                if (IniKeyParser.TryParseExtBinding(line, out var extItem) && extItem is not null)
                {
                    loadedExtBindings.Add(extItem);
                }
                continue;
            }

            // 値なしの「%名前」も空値として読み、設定ごとに解除または無効値として扱う。
            if (line.StartsWith('%'))
            {
                var sepIndex = line.IndexOfAny(['\t', ' ', '=']);
                var key = (sepIndex < 0 ? line[1..] : line[1..sepIndex]).Trim();
                var value = sepIndex < 0 ? "" : line[(sepIndex + 1)..].Trim();
                if (key.Length > 0 && IniDocument.AllowsVariable(section, key)) ApplyKey(settings, key, value);
            }
            else
            {
                var eqIndex = line.IndexOf('=');
                if (eqIndex > 0)
                {
                    var key = line[..eqIndex].Trim();
                    var value = line[(eqIndex + 1)..].Trim();
                    if (IniDocument.AllowsVariable(section, key)) ApplyKey(settings, key, value);
                }
            }
        }

        // 未定義キーは補完しない。空のキー設定もそのまま保持する。
        settings.KeyBindings = loadedKeyBindings;

        settings.ExtBindings = loadedExtBindings;
        return settings;
    }

    /// <summary>
    /// 変数1つを設定に反映する。古い別名も受け付け、範囲外の数値は無視する。
    /// </summary>
    private static void ApplyKey(AppSettings s, string key, string value)
    {
        if (value == "\"\"") value = "";
        // テーマ色。値の最初の語だけを使い、古い名前は今の名前に直す。
        if (key.StartsWith("theme_", StringComparison.OrdinalIgnoreCase) && key.Length > 6)
        {
            string themeKey = ThemeKeyCatalog.CurrentName(key[6..].Trim());
            string themeValue = value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (themeValue.Length > 0 && !ThemeKeyCatalog.TrySetCore(s, themeKey, themeValue))
                s.ThemeColors[themeKey] = themeValue;
            return;
        }
        // ジャンプ先。空の値は登録の削除とする。
        if (key.StartsWith("jumppath", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(key[8..], out int jumpSlot) && jumpSlot is >= 1 and <= 10)
        {
            if (string.IsNullOrWhiteSpace(value)) s.JumpPaths.Remove(jumpSlot);
            else s.JumpPaths[jumpSlot] = JumpListService.NormalizeIniValue(value);
            return;
        }
        // 拡張子ごとの構文の割り当てと、ファンクションキーの表示名。
        if (key.StartsWith("tvsyntax_", StringComparison.OrdinalIgnoreCase))
        {
            string extension = key[9..].TrimStart('.');
            s.TVSyntaxMappings[extension] = value.Length == 0 ? "none" : value;
            return;
        }
        if (AppSettings.TryGetFunctionLabelSlot(s, key.ToLowerInvariant(), out string[] labels, out int labelIndex))
        {
            labels[labelIndex] = value;
            return;
        }
        // 任意指定のパス・個別ソートは空欄で解除できる。数値・色などは空欄を採用しない。
        switch (key.ToLowerInvariant())
        {
            case "imageeditorpath": s.ImageEditorPath = value.Trim().Trim('"'); return;
            case "pdxsearchpaths": s.PdxSearchPaths = value; return;
            case "tvsyntaxpath": s.TVSyntaxPath = value; return;
            case "leftsort" or "leftsortmode" or "sortl" or "left_sort": s.LeftSortMode = value.ToLowerInvariant(); return;
            case "rightsort" or "rightsortmode" or "sortr" or "right_sort": s.RightSortMode = value.ToLowerInvariant(); return;
        }
        if (value.Length == 0) return;
        switch (key.ToLowerInvariant())
        {
            // テキストビューアーの構文ハイライトと音楽再生の設定。
            case "tvhighlight": s.TVHighlight = value is "1" or "true" or "on"; break;
            case "tvcolorcomment": s.TVColorComment = value; break;
            case "tvcolorkeyword": s.TVColorKeyword = value; break;
            case "tvcolorstring": s.TVColorString = value; break;
            case "tvcolornumber": s.TVColorNumber = value; break;
            case "tvcolorkey": s.TVColorKey = value; break;
            case "tvsyntaxprefix":
                if (TextSyntaxRule.TryParse(value, out var prefixRule) && prefixRule != null) s.TVSyntaxPrefixes[prefixRule.Pattern] = prefixRule.Syntax;
                break;
            case "tvsyntaxrule":
                if (TextSyntaxRule.TryParse(value, out var syntaxRule) && syntaxRule != null) s.TVSyntaxRules.Add(syntaxRule);
                break;
            case "tvcolorscenariovoice": s.TVColorScenarioVoice = value; break;
            case "tvcolorurl": s.TVColorUrl = value; break;
            case "tvcolorsection": s.TVColorSection = value; break;
            case "nd6-ndsif" or "nd6_ndsif" or "nd6ndsif":
                s.Nd6Ndsif = ParseBool(value, false); break;
            case "nd7-ndsif" or "nd7_ndsif" or "nd7ndsif":
                s.Nd7Ndsif = ParseBool(value, false); break;
            case "nd8-ndsif" or "nd8_ndsif" or "nd8ndsif":
                s.Nd8Ndsif = ParseBool(value, false); break;
            // パネルのパスと保存設定。
            case "leftpath" or "pathl":
                s.LeftPath = value;
                break;
            case "rightpath" or "pathr":
                s.RightPath = value;
                break;
            case "savestate" or "save_state":
                s.SaveState = ParseBool(value, true);
                break;
            case "filerows" or "file_rows":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fileRows))
                    s.FileRows = fileRows;
                break;

            // ウィンドウ・表示の設定。
            case "fontfamily" or "font":
                s.FontFamily = value;
                break;
            case "fontsize" or "font_size":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var fs) && fs >= 8 && fs <= 32)
                    s.FontSize = fs;
                break;
            case "logheight" or "log_h":
                if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var lh) && lh >= 40 && lh <= 400)
                    s.LogHeight = lh;
                break;
            case "logrows" or "log_rows":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rows) && rows is >= 1 and <= 20)
                    s.LogRows = rows;
                break;
            case "loglevel" or "log_level":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lvl))
                    s.LogLevel = Math.Clamp(lvl, 0, 3);
                break;
            case "mastervolume":
                if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var masterVolume))
                    s.MasterVolumePercent = masterVolume;
                break;

            // 動作・ファイル一覧の設定。
            case "showicons" or "icons" or "show_icons":
                s.ShowIcons = ParseBool(value, true);
                break;
            case "showhidden" or "hidden" or "show_hidden":
                s.ShowHidden = ParseBool(value, false);
                break;
            case "sortmode" or "sort" or "sort_mode":
                s.SortMode = value.Trim().ToLowerInvariant();
                break;

            // 古い形式のテーマ色の名前。
            case "col_screen" or "col0" or "screenbackground":
                s.ColScreen = value;
                break;
            case "col_panel" or "panelbackground":
                s.ColPanel = value;
                break;
            case "col_text" or "primarytext":
                s.ColText = value;
                break;
            case "col_panetext" or "col_pane_text" or "panetext":
                s.ColPaneText = value;
                break;
            case "col_muted" or "mutedtext":
                s.ColMuted = value;
                break;
            case "col_accent" or "accenttext":
                s.ColAccent = value;
                break;
            case "col_highlight" or "col_emerald" or "highlighttext" or "emeraldtext":
                s.ColHighlight = value;
                break;
            case "col_darkpurple" or "col_dark_purple" or "darkpurple":
                s.ColDarkPurple = value;
                break;
            case "col_darkpurplehighlight" or "col_dark_purple_highlight" or "darkpurplehighlight":
                s.ColDarkPurpleHighlight = value;
                break;
            case "col_darkpurpleshadow" or "col_dark_purple_shadow" or "darkpurpleshadow":
                s.ColDarkPurpleShadow = value;
                break;
            case "col_bordi" or "col_border_inact" or "inactiveborder":
                s.ColInactiveBorder = value;
                break;
            case "col_search_bg": s.ColSearchBg = value; break;
            case "col_search_fg": s.ColSearchFg = value; break;
            case "col_search_current_bg": s.ColSearchCurrentBg = value; break;
            case "col_search_current_fg": s.ColSearchCurrentFg = value; break;
            case "col_mark" or "markcolor":
                s.ColMark = value;
                break;
            case "col_mark_fg" or "col_markfg" or "markforeground":
                s.ColMarkFg = value;
                break;
            case "col_log_bg" or "logbackground":
                s.ColLogBg = value;
                break;
            case "col_fn_bg" or "functionbarbackground":
                s.ColFunctionBg = value;
                break;
            case "col_fn_btn_bg" or "fnbtnbackground":
                s.ColFnBtnBg = value;
                break;
            case "col_fn_btn_fg" or "fnbtnforeground":
                s.ColFnBtnFg = value;
                break;

            // ファンクションキーの表示名は、この switch の前で AppSettings.TryGetFunctionLabelSlot が扱う。
        }
    }

    /// <summary>
    /// 1/true/yes/on と 0/false/no/off を真偽値にする。どれでもなければ既定値を返す。
    /// </summary>
    private static bool ParseBool(string value, bool defaultValue)
    {
        var v = value.Trim().ToLowerInvariant();
        return v switch
        {
            "1" or "true" or "yes" or "on" => true,
            "0" or "false" or "no" or "off" => false,
            _ => defaultValue
        };
    }

}
