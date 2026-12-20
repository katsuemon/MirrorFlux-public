using System.IO;
using System.IO.Compression;
using System.Windows.Input;
using MirrorFlux.Input;
using MirrorFlux.Services;
using MirrorFlux.ViewModels;

internal static class PaneNavigationRegression
{
    public static async Task Run()
    {
        void Check(bool ok,string name){if(!ok)throw new Exception(name);Console.WriteLine("PASS "+name);}
        var keys=new KeyBindingService();
        keys.ApplyBindings(new MirrorFlux.Models.AppSettings().KeyBindings);
        Check(keys.TryResolve(Key.Left,ModifierKeys.None,out var left)&&left.Command==AppCommand.ParentLeft,"Default left key");
        Check(keys.TryResolve(Key.Right,ModifierKeys.None,out var right)&&right.Command==AppCommand.ParentRight,"Default right key");
        var combinedLeft = left; var combinedRight = right;
        Check(left.FollowingCommands?.Single().Command == AppCommand.ActivateLeftPane && right.FollowingCommands?.Single().Command == AppCommand.ActivateRightPane, "Default sequences");
        left = left with { FollowingCommands = null }; right = right with { FollowingCommands = null };
        Check(!keys.TryResolve(Key.Left,ModifierKeys.Shift,out _) && !keys.TryResolve(Key.Right,ModifierKeys.Shift,out _), "No implicit Shift arrow binding");
        var settings = SettingsIniReader.Parse("[keys.file]\n>KEY_LEFT ---- &parentleft;&paneleft;\n>KEY_RIGHT ---- &parentright; &paneright; # comment\n");
        var roundtrip = SettingsIniReader.Parse(SettingsIniWriter.Serialize(settings));
        keys.ApplyBindings(roundtrip.KeyBindings);
        Check(keys.TryResolve(Key.Left,ModifierKeys.None,out combinedLeft) && combinedLeft.FollowingCommands?.Single().Command == AppCommand.ActivateLeftPane, "INI left sequence survives save");
        Check(keys.TryResolve(Key.Right,ModifierKeys.None,out combinedRight) && combinedRight.FollowingCommands?.Single().Command == AppCommand.ActivateRightPane, "INI right sequence survives save");
        Check(IniKeyParser.TryParseLine(">KEY_H -s-- &paneleft;&parent;&paneright;", out var triple) && triple!.FollowingCommands?.Length == 2, "Three commands");
        Check(IniKeyParser.TryParseLine(IniKeyParser.FormatLine(triple!), out var tripleSaved) && tripleSaved!.FollowingCommands?.Length == 2, "Three commands survive save");
        foreach (string invalid in new[] { "&parentleft;&unknown;", "&parentleft;;", "&parentleft;garbage", "&parentleft &paneleft;" })
            Check(!IniKeyParser.TryParseLine(">KEY_LEFT ---- " + invalid, out _), "Reject invalid sequence " + invalid);
        var overrides = SettingsIniReader.Parse("[keys.file]\n>KEY_LEFT ---- &parentleft;&paneleft;\n>KEY_LEFT ---- &paneleft;\n");
        keys.ApplyBindings(overrides.KeyBindings);
        Check(keys.TryResolve(Key.Left,ModifierKeys.None,out var single) && single.Command == AppCommand.ActivateLeftPane && single.FollowingCommands == null, "Duplicate key last definition wins");
        Check(IniKeyParser.TryParseLine(">KEY_H ---- &parentleft;",out var binding),"INI accepts custom key");
        keys.ApplyBindings([binding!]);Check(keys.TryResolve(Key.H,ModifierKeys.None,out var custom)&&custom.Command==AppCommand.ParentLeft,"Custom binding resolves");
        Check(IniKeyParser.TryParseLine(IniKeyParser.FormatLine(binding!),out _),"Binding roundtrip");
        Check(IniKeyParser.TryParseLine(">KEY_F3 -s-- &parentleft;&paneleft;", out var functionSequence), "Function sequence parses");
        Check(FunctionKeyBindings.TryResolve([functionSequence!], 3, ModifierKeys.Shift, out var functionCommand) && functionCommand.FollowingCommands?.Single().Command == AppCommand.ActivateLeftPane, "Function button retains sequence");
        var tabSettings = SettingsIniReader.Parse(SettingsIniWriter.Serialize(new MirrorFlux.Models.AppSettings()));
        var tabKeys = new KeyBindingService(); tabKeys.ApplyBindings(tabSettings.KeyBindings);
        Check(tabKeys.TryResolve(Key.Tab, ModifierKeys.None, out var tab) && tab.Command == AppCommand.SwitchPane, "Tab INI default roundtrip");
        Check(!tabKeys.TryResolve(Key.Tab, ModifierKeys.Shift, out _), "Shift Tab is not assigned by default");
        // Compare explicit template entries without SettingsIniReader's compatibility additions.
        var explicitBindings = new List<MirrorFlux.Models.KeyBindingItem>();
        bool fileSection = false;
        foreach (var line in File.ReadLines("mf.default.ini"))
        {
            string text = line.Trim();
            if (text.StartsWith('[')) fileSection = text == "[keys.file]";
            else if (fileSection && IniKeyParser.TryParseLine(text, out var parsed)) explicitBindings.Add(parsed!);
        }
        Dictionary<(Key, ModifierKeys), ResolvedCommand> ExplicitMap(IEnumerable<MirrorFlux.Models.KeyBindingItem> bindings)
        {
            var service = new KeyBindingService();
            var map = (Dictionary<(Key, ModifierKeys), ResolvedCommand>)typeof(KeyBindingService)
                .GetField("_bindings", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(service)!;
            map.Clear(); service.ApplyBindings(bindings); return map;
        }
        var templateMap = ExplicitMap(explicitBindings);
        var modelMap = ExplicitMap(new MirrorFlux.Models.AppSettings().KeyBindings);
        var baseline = new KeyBindingService();
        baseline.ApplyBindings(new MirrorFlux.Models.AppSettings().KeyBindings);
        bool Same(ResolvedCommand a, ResolvedCommand b) => a.Command == b.Command &&
            (a.FollowingCommands ?? []).Select(c => c.Command).SequenceEqual((b.FollowingCommands ?? []).Select(c => c.Command));
        foreach (var key in Enum.GetValues<Key>().Distinct())
        foreach (int flags in Enumerable.Range(0, 8))
        {
            var modifiers = (ModifierKeys)flags;
            if (!baseline.TryResolve(key, modifiers, out var expected)) continue;
            Check(templateMap.TryGetValue((key, modifiers), out var actual) && Same(actual, expected), $"Template explicitly covers {key}/{modifiers}");
        }
        Check(templateMap.Count == modelMap.Count && templateMap.All(pair => modelMap.TryGetValue(pair.Key, out var other) && Same(pair.Value, other)), "Template and model defaults match");
        foreach (var cmd in new[] { AppCommand.MoveUp, AppCommand.MoveDown, AppCommand.MovePageUp, AppCommand.MovePageDown, AppCommand.MoveHome, AppCommand.MoveEnd })
        {
            var movement = new MirrorFlux.Models.KeyBindingItem(Key.H, ModifierKeys.Control, cmd, cmd.ToString().ToLowerInvariant());
            Check(IniKeyParser.TryParseLine(IniKeyParser.FormatLine(movement), out var parsed) && parsed!.Command == cmd, $"Movement command roundtrip {cmd}");
        }
        IniKeyParser.TryParseLine(">KEY_\\ ---- &none;", out var disabledYen);
        var aliasMap = ExplicitMap([disabledYen!]);
        Check(aliasMap[(Key.OemBackslash, ModifierKeys.None)].Command == AppCommand.None && !aliasMap.ContainsKey((Key.Oem5, ModifierKeys.None)), "Backslash mapping does not implicitly bind OEM5");
        string root=Path.Combine(Path.GetTempPath(),"mf-pane-"+Guid.NewGuid().ToString("N"));
        string child=Path.Combine(root,"child");Directory.CreateDirectory(child);File.WriteAllText(Path.Combine(child,"file.txt"),"test");
        try
        {
            var strictPath = Path.Combine(root, "strict.ini");
            string sparse = "# keep my comments\n[keys.file]\n>KEY_ENTER ---- &extexec;\n>KEY_F2 ---- &mark;\n# >KEY_SPACE ---- &mark;\n";
            File.WriteAllText(strictPath, sparse);
            var strictStore = new SettingsStore(strictPath);
            var sparseSettings = strictStore.Load().Settings;
            Check(File.ReadAllText(strictPath) == sparse && sparseSettings.KeyBindings.Count == 2, "Load does not append missing keys or rewrite INI");
            var sparseKeys = new KeyBindingService(); sparseKeys.ApplyBindings(sparseSettings.KeyBindings);
            Check(!sparseKeys.TryResolve(Key.Space, ModifierKeys.None, out _) && !sparseKeys.TryResolve(Key.Up, ModifierKeys.None, out _), "Commented and undefined keys remain disabled");
            Check(!sparseKeys.TryResolve(Key.Enter, ModifierKeys.Control, out _) && !sparseKeys.TryResolve(Key.Enter, ModifierKeys.Shift, out _), "Enter does not fall back for undefined modifiers");
            Check(!FunctionKeyBindings.TryResolve(sparseSettings.KeyBindings, 4, ModifierKeys.None, out _), "Unassigned function button has no fallback");
            Check(strictStore.TrySave(sparseSettings, out _), "Sparse settings save");
            Check(strictStore.Load().Settings.KeyBindings.Count == 2, "Save and reload do not restore deleted bindings");
            foreach (string empty in new[] { "", "[keys.file]\n", "[keys.file]\n# >KEY_F2 ---- &mark;\n", "[keys.file]\n>KEY_F2 ---- &invalid;\n" })
                Check(SettingsIniReader.Parse(empty).KeyBindings.Count == 0, "Empty or invalid file mappings stay empty");
            Check(new SettingsStore(Path.Combine(root, "missing.ini")).Load().Settings.KeyBindings.Count == 0, "Missing INI does not activate implicit bindings");
            Check(!new KeyBindingService().TryResolve(Key.Up, ModifierKeys.None, out _), "Empty resolver has no built-in keys");
            var noKeys = new MainViewModel(new SettingsStore(Path.Combine(root, "missing.ini")));
            noKeys.StatusMessage = "unchanged"; await noKeys.ExecuteFunctionKeyAsync(4);
            Check(noKeys.Fn04Label == "" && noKeys.StatusMessage == "unchanged", "Unassigned function button is blank and inert");
            var vm=new MainViewModel(new SettingsStore(Path.Combine(root,"mf.ini")));
            await vm.LeftPane.LoadAsync(child);await vm.RightPane.LoadAsync(child);vm.ActivateLeftPane();
            await vm.ExecuteAsync(tab);Check(vm.ActivePane == vm.RightPane && vm.RightPane.CurrentPath == child, "Tab switches right without navigation");
            await vm.ExecuteAsync(tab);Check(vm.ActivePane == vm.LeftPane && vm.LeftPane.CurrentPath == child, "Tab switches left without navigation");
            vm.LeftPane.SelectedItem=vm.LeftPane.Entries.First(e=>!e.IsParent);
            await vm.ExecuteAsync(right);Check(vm.ActivePane==vm.LeftPane&&vm.LeftPane.CurrentPath==child,"ParentRight does nothing in left pane");
            Check(IniKeyParser.TryParseCommand("paneright",out var switchRight),"Parse right switch");
            await vm.ExecuteAsync(new(switchRight));Check(vm.ActivePane==vm.RightPane&&vm.RightPane.CurrentPath==child,"Separate right switch preserves path");
            vm.RightPane.SelectedItem=vm.RightPane.Entries.First(e=>!e.IsParent);
            await vm.ExecuteAsync(right);Check(vm.ActivePane==vm.RightPane&&vm.RightPane.CurrentPath==root,"Outward right goes up from file selection");
            await vm.ExecuteAsync(left);Check(vm.ActivePane==vm.RightPane&&vm.RightPane.CurrentPath==root,"ParentLeft does nothing in right pane");
            Check(IniKeyParser.TryParseCommand("paneleft",out var switchLeft),"Parse left switch");
            await vm.ExecuteAsync(new(switchLeft));Check(vm.ActivePane==vm.LeftPane&&vm.LeftPane.CurrentPath==child,"Separate left switch preserves path");
            await vm.ExecuteAsync(left);Check(vm.LeftPane.CurrentPath==root,"Outward left goes up from file selection");
            await vm.LeftPane.LoadAsync(child);await vm.RightPane.LoadAsync(child);vm.ActivateLeftPane();
            await vm.ExecuteAsync(combinedRight);
            Check(vm.ActivePane == vm.RightPane && vm.RightPane.CurrentPath == child, "Combined inward right switches only");
            await vm.ExecuteAsync(combinedRight);
            Check(vm.ActivePane == vm.RightPane && vm.RightPane.CurrentPath == root, "Combined outward right goes up");
            await vm.ExecuteAsync(combinedLeft);
            Check(vm.ActivePane == vm.LeftPane && vm.LeftPane.CurrentPath == child, "Combined inward left switches only");
            await vm.ExecuteAsync(combinedLeft);
            Check(vm.ActivePane == vm.LeftPane && vm.LeftPane.CurrentPath == root, "Combined outward left goes up");
            keys.ApplyBindings([triple!]);keys.TryResolve(Key.H, ModifierKeys.Shift, out var sequence);
            await vm.LeftPane.LoadAsync(child);vm.ActivateRightPane();await vm.ExecuteAsync(sequence);
            Check(vm.LeftPane.CurrentPath == root && vm.ActivePane == vm.RightPane, "Three commands execute in order");
            vm.ActivateLeftPane();
            string zip=Path.Combine(root,"test.zip");using(var z=ZipFile.Open(zip,ZipArchiveMode.Create)){using var w=new StreamWriter(z.CreateEntry("nested/file.txt").Open());w.Write("test");}
            await vm.LeftPane.LoadAsync(zip);var nested=vm.LeftPane.Entries.First(e=>e.IsDirectory&&!e.IsParent);await vm.LeftPane.LoadAsync(nested.FullPath);
            vm.LeftPane.SelectedItem=vm.LeftPane.Entries.First(e=>!e.IsParent);await vm.ExecuteAsync(left);
            Check(vm.LeftPane.Entries.Any(e=>e.Name=="nested"),"Archive child returns to archive root");
            await vm.ExecuteAsync(left);Check(vm.LeftPane.CurrentPath==root&&vm.LeftPane.SelectedItem?.FullPath==zip,"Archive exit restores archive selection");
            string drive=Path.GetPathRoot(root)!;await vm.LeftPane.LoadAsync(drive);await vm.ExecuteAsync(left);Check(vm.LeftPane.CurrentPath==drive,"Drive root stays put");
        }
        finally { Directory.Delete(root,true); }
    }
}
