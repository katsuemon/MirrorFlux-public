using System.IO;
using System.Windows.Input;
using MirrorFlux.Input;
using MirrorFlux.Models;
using MirrorFlux.Services;

internal static class IniExplicitSettingsRegression
{
    public static void Run(string root, Action<bool, string> check)
    {
        check(IniKeyParser.TryParseExtBinding(".zip ---- &none; # 以前は &archiveopen;", out var disabled) &&
            disabled!.Command == AppCommand.None, "Extension comment cannot override explicit none");
        check(IniKeyParser.TryParseExtBinding(".txt &textviewer; # &unknown;", out var text) &&
            text!.Command == AppCommand.TextViewer && text.Modifiers == ModifierKeys.None,
            "Two-column extension definition ignores trailing commands in comments");
        check(!IniKeyParser.TryParseExtBinding(".zip ---- &none; &archiveopen;", out _) &&
            !IniKeyParser.TryParseExtBinding(".zip ---- extra &archiveopen;", out _),
            "Malformed extension rows do not silently choose a trailing command");
        foreach (string flags in new[] { "-t--", "-s-t", "--x-" })
        {
            check(!IniKeyParser.TryParseLine($">KEY_E {flags} &view;", out _) &&
                !IniKeyParser.TryParseLine($">KEY_E {flags} editor.exe;", out _) &&
                !ViewerFunctionBindings.TryParse("image", $">KEY_E {flags} &editor;", out _) &&
                !IniKeyParser.TryParseExtBinding($".png {flags} &graphicviewer;", out _),
                $"Invalid modifier {flags} never becomes an unmodified binding");
        }
        var definitions = new[] {
            new ExtBindingItem(".mp4", AppCommand.VideoViewer, "videoviewer"),
            new ExtBindingItem(".MP4", AppCommand.None, "none"),
            new ExtBindingItem(".mp4", AppCommand.TextViewer, "textviewer", ModifierKeys.Shift) };
        check(ExtensionBindings.Resolve(definitions, ".mp4", ModifierKeys.None)?.Command == AppCommand.None &&
            ExtensionBindings.Resolve(definitions, ".MP4", ModifierKeys.Shift)?.Command == AppCommand.TextViewer &&
            ExtensionBindings.Resolve(definitions, ".mp4", ModifierKeys.Control) == null,
            "Common extension lookup honors last definition, case and exact modifiers");

        string path = Path.Combine(root, "empty-explicit-settings.ini");
        File.WriteAllText(path, """
            [settings]
            %leftSort date
            %leftSort
            %rightSort size
            %rightSort ""
            %logRows 4
            %logRows
            %jumpPath01 C:\Old
            %jumpPath01 ""
            [GME]
            %pdxSearchPaths C:\Old
            %pdxSearchPaths
            %masterVolume 65
            %masterVolume
            [keys.image]
            %imageEditorPath C:\Old\editor.exe
            %imageEditorPath
            %ifn05 Old
            %ifn05
            [keys.text]
            %tvSyntaxPath C:\Old
            %tvSyntaxPath
            %tvSyntax_ini json
            %tvSyntax_ini
            """);
        var store = new SettingsStore(path);
        var settings = store.Load().Settings;
        bool Cleared(AppSettings s) => s.ImageEditorPath == "" && s.PdxSearchPaths == "" &&
            s.TVSyntaxPath == "" && s.LeftSortMode == "" && s.RightSortMode == "" &&
            s.ImageFunctionLabels[4] == "" && !s.JumpPaths.ContainsKey(1) && s.TVSyntaxMappings["ini"] == "none";
        check(Cleared(settings), "Empty optional values clear preceding values");
        check(settings.LogRows == 4 && settings.MasterVolumePercent == 65,
            "Empty numeric settings do not become zero or reset the preceding valid value");
        check(store.TrySave(settings, out _) && Cleared(store.Load().Settings),
            "Explicit empty values remain cleared after save and reload");
        check(settings.KeyBindings.Count == 0 && settings.ViewerKeyBindings.Count == 0 && settings.ExtBindings.Count == 0,
            "Empty definitions do not gain implicit key or extension defaults");
    }
}
