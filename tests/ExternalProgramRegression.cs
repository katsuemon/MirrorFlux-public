using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text.Json;
using System.Windows.Input;
using MirrorFlux.Input;
using MirrorFlux.Models;
using MirrorFlux.Services;
using MirrorFlux.ViewModels;

internal static class ExternalProgramRegression
{
    public static async Task Run(string root, Action<bool, string> check)
    {
        const string example = @">KEY_E -s-- C:\Tools\viewer.exe %markfiles;";
        check(IniKeyParser.TryParseLine(example, out var binding) && binding!.Key == Key.E && binding.Modifiers == ModifierKeys.Shift &&
            binding.Command == AppCommand.ExternalProgram && binding.ExternalCommand == @"C:\Tools\viewer.exe %markfiles", "External executable key syntax parses the requested example");
        const string quoted = """>KEY_F3 -s-- "C:\Tools #1\viewer.exe" --title "a # b; c" "" "C:\trailing\\" "a\"b" %markfiles; # comment""";
        check(IniKeyParser.TryParseLine(quoted, out var fn) && ExternalCommandTemplate.TryParse(fn!.ExternalCommand!, out var parsed) &&
            parsed!.Executable == @"C:\Tools #1\viewer.exe" && parsed.Arguments.SequenceEqual(new[] { "--title", "a # b; c", "", @"C:\trailing\", "a\"b", "%markfiles" }),
            "Executable templates preserve quoted spaces, hash/semicolon, empty arguments and escaped quotes/backslashes");
        foreach (var item in new[] { binding!, fn! })
            check(IniKeyParser.TryParseLine(IniKeyParser.FormatLine(item), out var restored) && restored == item, "External key serialization retains the full command");
        foreach (string invalid in new[] { ">KEY_E -s-- &unknown;", ">KEY_E -s-- \"unterminated.exe", ">KEY_E -s-- x.exe; y.exe", ">KEY_E -s-- x.exe --files=%markfiles;" })
            check(!IniKeyParser.TryParseLine(invalid, out _), "Malformed external/built-in command is rejected");

        string ini = Path.Combine(root, "external-keys.ini");
        File.WriteAllText(ini, "[keys.file]\n" + example + "\n" + quoted + "\n");
        var store = new SettingsStore(ini);
        var settings = store.Load().Settings;
        var keys = new KeyBindingService(); keys.ApplyBindings(settings.KeyBindings);
        check(keys.TryResolve(Key.E, ModifierKeys.Shift, out var command) && command.ExternalCommand == binding!.ExternalCommand, "Keyboard resolution retains the executable and arguments");
        check(keys.TryResolve(Key.F3, ModifierKeys.Shift, out var fkey) && FunctionKeyBindings.TryResolve(settings.KeyBindings, 3, ModifierKeys.Shift, out var button) && fkey == button,
            "External function key and button resolve identically");
        string savedIni = Path.Combine(root, "external-saved.ini");
        var saved = new SettingsStore(savedIni);
        check(saved.TrySave(settings, out _) && saved.Load().Settings.KeyBindings.Any(b => b == fn), "New INI serialization and reload retain quoted external commands");
        check(store.TrySave(settings, out _) && store.Load().Settings.KeyBindings.Any(b => b == binding), "Existing INI session save preserves external commands");

        string folder = Directory.CreateDirectory(Path.Combine(root, "external source")).FullName;
        string first = Path.Combine(folder, "日本語 & one.txt"), second = Path.Combine(folder, "two; #file.txt"), selected = Path.Combine(folder, "selected.txt");
        foreach (string path in new[] { first, second, selected }) File.WriteAllText(path, "generated text");
        Directory.CreateDirectory(Path.Combine(folder, "marked directory"));
        var vm = new MainViewModel(store);
        await vm.ActivePane.LoadAsync(folder);
        vm.ActivePane.SelectedItem = vm.ActivePane.Entries.Single(e => e.FullPath == selected);
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first || entry.FullPath == second || entry.IsDirectory && !entry.IsParent;
        string[] expected = vm.ActivePane.Entries.Where(e => e.IsMarked && !e.IsDirectory).Select(e => e.FullPath).ToArray();
        ProcessStartInfo? launched = null; int launches = 0;
        vm.ExternalProgramLauncher = request => { launched = request; launches++; };
        await vm.ExecuteAsync(command);
        check(launches == 1 && launched!.FileName == @"C:\Tools\viewer.exe" && launched.ArgumentList.SequenceEqual(expected) && !launched.UseShellExecute && launched.WorkingDirectory == folder,
            "Marked files are separate arguments in one launch; directories and unmarked cursor are excluded");
        check(vm.ActivePane.Entries.Count(e => e.IsMarked && !e.IsDirectory) == 2, "External launch preserves file marks");
        vm.ActivePane.ApplySearch("selected");
        await vm.ExecuteAsync(command);
        check(launched!.ArgumentList.SequenceEqual(expected), "Filtered-out marks remain included");
        vm.ActivePane.ApplySearch("");
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = false;
        await vm.ExecuteAsync(command);
        check(launched!.ArgumentList.Count == 0, "No marks launches without file arguments, even with a cursor selection");
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: @".\tools\app.exe --new %markfiles"));
        check(launched!.FileName == Path.GetFullPath(@".\tools\app.exe", SettingsStore.AppDirectory) && launched.ArgumentList.SequenceEqual(new[] { "--new" }),
            "Relative executable resolves beside MF and fixed arguments remain when marks are empty");

        // Launch this test executable as an argument recorder; no editor or shell is started.
        string output = Path.Combine(root, "external arguments.json");
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = expected.Contains(entry.FullPath);
        vm.ExternalProgramLauncher = request =>
        {
            using var process = Process.Start(request)!;
            if (!process.WaitForExit(15000) || process.ExitCode != 0) throw new Exception("Argument recorder failed");
        };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: $"\"{Environment.ProcessPath}\" --external-args-probe \"{output}\" %markfiles;"));
        check(File.Exists(output) && JsonSerializer.Deserialize<string[]>(File.ReadAllText(output))!.SequenceEqual(expected),
            "Real child process receives Japanese/spaces/metacharacter file paths unchanged");

        int beforeFailure = launches;
        vm.ExternalProgramLauncher = _ => { launches++; throw new IOException("simulated launch failure"); };
        await vm.ExecuteAsync(command);
        check(launches == beforeFailure + 1 && vm.StatusMessage.Contains("外部実行できませんでした") && vm.ActivePane.Entries.Count(e => e.IsMarked && !e.IsDirectory) == 2,
            "Launch failure is reported without clearing marks");
        File.Delete(first);
        beforeFailure = launches;
        await vm.ExecuteAsync(command);
        check(launches == beforeFailure, "Missing marked file prevents partial launch");

        string archive = Path.Combine(root, "external.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("entry.txt").Open())) writer.Write("archive content");
        await vm.ActivePane.LoadAsync(archive);
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = !entry.IsDirectory && !entry.IsParent;
        vm.ExternalProgramLauncher = request => launched = request;
        await vm.ExecuteAsync(command);
        check(launched!.ArgumentList.Count == 1 && File.ReadAllText(launched.ArgumentList[0]) == "archive content" && launched.WorkingDirectory == root,
            "Marked archive entries are extracted before passing usable temporary paths");

        await VerifyVariablesAndMenus(root, check);
    }

    /// <summary>ファイルごとの変数・%files・%cursor と、[menu.名前] のメニューからの実行を確かめる。</summary>
    private static async Task VerifyVariablesAndMenus(string root, Action<bool, string> check)
    {
        // 変数の書き方と、受け付けない組み合わせ。
        static string Joined(string argument) => ExternalCommandTemplate.TrySplit(argument, out var s) ? string.Join("|", s.Select(p => p.IsVariable ? "{" + p.Text + "}" : p.Text)) : "!";
        check(Joined(@"%dir\%stem.mp4") == @"{dir}|\|{stem}|.mp4" && Joined("%base%.mov") == "{base}|.mov" && Joined("%{stem}_2.mp4") == "{stem}|_2.mp4" &&
              Joined("%stem_2") == "%stem_2" && Joined("%PATHEXT%") == "%PATHEXT%" && Joined("%cursor.mp4") == "{cursor}|.mp4" &&
              Joined("%CURSOR.Stem") == "{cursor.stem}" && Joined("100%%") == "100%" && Joined("%stem変換.mp4") == "{stem}|変換.mp4" && Joined("%{nope}") == "!",
            "Variables split on longest names with optional closing %, braces, %% and environment-like names left alone");
        check(ExternalCommandTemplate.TryParse("ffmpeg -i %path %base.mp4", out var each) && each!.RunMode == ExternalRunMode.EachFile &&
              ExternalCommandTemplate.TryParse("x.exe %files %cursor.stem", out var once) && once!.RunMode == ExternalRunMode.Once &&
              ExternalCommandTemplate.TryParse("x.exe %markfiles%", out var closed) && ExternalCommandTemplate.IsMarkedFiles(closed!.Arguments[0]),
            "Per-file variables run once per file; list and cursor variables run once");
        foreach (string invalid in new[] { "x.exe %files %stem", "x.exe --o=%files", "x.exe %{nope}", "%path -i a", "x.exe %files.txt" })
            check(!ExternalCommandTemplate.TryParse(invalid, out _), "Rejected variable usage: " + invalid);

        // INI のメニューと &menu 命令。読めない行は警告になり、保存し直しても残る。
        string ini = Path.Combine(root, "menu-keys.ini");
        File.WriteAllText(ini, """
            [keys.file]
            >KEY_V -s-- &menu video; # 動画変換
            [menu.video]
            title=動画変換
            console=hide
            >1 "mp4変換" ffmpeg.exe -hide_banner -i %path "%base.mp4";
            >KEY_2 "mov変換" ffmpeg.exe -i %path %base.mov;
            >A "名前とカーソル" probe.exe %cursor.stem %files;
            >3 "壊れた行" ffmpeg.exe --o=%files;
            [menu.bad name]
            """);
        var store = new SettingsStore(ini);
        var settings = store.Load().Settings;
        var menu = settings.CommandMenus.GetValueOrDefault("VIDEO");
        check(menu != null && menu.DisplayTitle == "動画変換" && menu.HideConsole && menu.Items.Select(i => i.Key).SequenceEqual(new[] { Key.D1, Key.D2, Key.A }) &&
              menu.Items[0].Command == "ffmpeg.exe -hide_banner -i %path \"%base.mp4\"" && settings.MenuWarnings.Count == 2,
            "Menu section parses title, console, item keys and commands; bad lines and names become warnings");
        var binding = settings.KeyBindings.Single(b => b.Key == Key.V);
        check(binding.Command == AppCommand.CommandMenu && binding.ExternalCommand == "video" &&
              IniKeyParser.TryParseLine(IniKeyParser.FormatLine(binding), out var again) && again == binding && !IniKeyParser.TryParseLine(">KEY_V ---- &menu;", out _),
            "&menu name; binds a key and survives formatting");
        string savedIni = Path.Combine(root, "menu-saved.ini");
        var saved = new SettingsStore(savedIni);
        check(saved.TrySave(settings, out _) && saved.Load().Settings.CommandMenus["video"].Items.Select(i => (i.Key, i.Label, i.Command)).SequenceEqual(menu!.Items.Select(i => (i.Key, i.Label, i.Command))),
            "Menus survive new INI serialization and reload");

        // 対象のファイル。ファイル名の「%TEMP%」は環境変数として展開しない。
        string folder = Directory.CreateDirectory(Path.Combine(root, "menu source")).FullName;
        string first = Path.Combine(folder, "clip one.avi"), second = Path.Combine(folder, "a%TEMP%b.mkv"), third = Path.Combine(folder, "third.wav");
        foreach (string path in new[] { first, second, third }) File.WriteAllText(path, "media");
        Directory.CreateDirectory(Path.Combine(folder, "sub folder"));
        var vm = new MainViewModel(store);
        await vm.ActivePane.LoadAsync(folder);
        var requests = new List<ProcessStartInfo>();
        vm.ExternalProgramRunner = request => { requests.Add(request); return Task.FromResult(request.ArgumentList.Last().Contains("a%TEMP%b") ? 1 : 0); };
        CommandMenuItem? choice = null; string? shownTarget = null;
        vm.CommandMenuChooser = (_, target) => { shownTarget = target; return choice; };
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first || entry.FullPath == second;
        vm.ActivePane.SelectedItem = vm.ActivePane.Entries.Single(e => e.FullPath == third);

        // Esc で閉じたら何も起動しない。
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        check(requests.Count == 0 && shownTarget == "対象: マークした 2件", "Cancelled menu launches nothing and shows the marked count");

        // mp4変換：マークした2件を1件ずつ、%base は拡張子なしのフルパス。終了コード1は失敗として数える。
        choice = menu!.Items[0];
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        string[] marked = vm.ActivePane.Entries.Where(e => e.IsMarked && !e.IsDirectory).Select(e => e.FullPath).ToArray();
        check(requests.Count == 2 && requests.Select(r => r.ArgumentList.ToArray()).SequenceEqual(marked.Select(p => new[] { "-hide_banner", "-i", p, Path.Combine(folder, Path.GetFileNameWithoutExtension(p)) + ".mp4" }), new ArrayComparer()) &&
              requests.All(r => r.CreateNoWindow && !r.UseShellExecute && r.WorkingDirectory == folder && r.FileName == "ffmpeg.exe"),
            "Per-file menu item runs once per marked file with path/base and hidden console");
        check(vm.Logs.Any(l => l.Message.Contains("外部実行完了: mp4変換 (成功 1件・失敗 1件)")) &&
              marked.All(p => vm.Logs.Any(l => l.Message.Contains(p))), "Each target is logged by full path with a success/failure summary");

        // マークがなければカーソル位置のファイルだけ。%cursor はマークがあってもカーソル位置。
        requests.Clear();
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = false;
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        check(requests.Count == 1 && requests[0].ArgumentList[2] == third && shownTarget == "対象: third.wav", "Without marks the cursor file is the only target");
        ProcessStartInfo? launched = null;
        vm.ExternalProgramLauncher = request => launched = request;
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first;
        choice = menu.Items[2];
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        check(launched != null && launched.ArgumentList.SequenceEqual(new[] { "third", first }), "%cursor stays on the cursor while %files uses marks");

        // 対象がなければ起動しない（カーソルがフォルダー）。
        requests.Clear();
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = false;
        vm.ActivePane.SelectedItem = vm.ActivePane.Entries.Single(e => e.IsDirectory && !e.IsParent);
        choice = menu.Items[0];
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        check(requests.Count == 0 && vm.StatusMessage.Contains("対象のファイルがありません"), "A folder cursor without marks has no file target");

        // 中止すると、実行中の1件のあとは起動しない。
        requests.Clear();
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = !entry.IsDirectory && !entry.IsParent;
        vm.ExternalProgramRunner = request => { requests.Add(request); vm.RequestCancelFileOperation(_ => true); return Task.FromResult(0); };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.CommandMenu, ExternalCommand: "video"));
        check(requests.Count == 1 && vm.Logs.Any(l => l.Message.Contains("外部実行中止: mp4変換 (成功 1件・失敗 0件・未実行 2件)")),
            "Cancel stops before the next file and reports skipped items");

        // 実際の子プロセス：1件ずつ終わるのを待ち、%base で別々の出力先を受け取る。
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first || entry.FullPath == third;
        vm.ExternalProgramRunner = async request =>
        {
            using var process = Process.Start(request)!;
            await process.WaitForExitAsync();
            return process.ExitCode;
        };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: $"\"{Environment.ProcessPath}\" --external-args-probe %base.json %path;"));
        check(new[] { first, third }.All(p => File.Exists(Path.ChangeExtension(p, ".json")) &&
              JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.ChangeExtension(p, ".json")))!.SequenceEqual(new[] { p })),
            "Real child processes run per file and receive embedded %base and %path unchanged");

        // 反対側のパネル：%otherdir はそのフォルダー、%otherbase はそのフォルダー＋拡張子なしの名前。
        check(Joined("%{otherbase}_h265.mp4") == "{otherbase}|_h265.mp4" && Joined(@"%otherdir\a.txt") == @"{otherdir}|\a.txt" &&
              ExternalCommandTemplate.TryParse("x.exe %otherdir %files", out var otherOnce) && otherOnce!.RunMode == ExternalRunMode.Once &&
              ExternalCommandTemplate.TryParse("x.exe %otherbase.mp4", out var otherEach) && otherEach!.RunMode == ExternalRunMode.EachFile &&
              !ExternalCommandTemplate.TryParse("x.exe %otherbase %files", out _),
            "%otherdir is a fixed value while %otherbase runs per file");
        string outDir = Directory.CreateDirectory(Path.Combine(root, "menu output")).FullName;
        check(ReferenceEquals(vm.ActivePane, vm.LeftPane), "Left pane is active for the opposite-pane checks");
        await vm.RightPane.LoadAsync(outDir);
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first;
        requests.Clear();
        vm.ExternalProgramRunner = request => { requests.Add(request); return Task.FromResult(0); };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: @"ffmpeg.exe -i %path %{otherbase}_h265.mp4 -report %otherdir\log.txt"));
        check(requests.Count == 1 && requests[0].ArgumentList.SequenceEqual(new[] { "-i", first, Path.Combine(outDir, "clip one_h265.mp4"), "-report", Path.Combine(outDir, "log.txt") }),
            "%otherbase and %otherdir point into the opposite pane's folder");
        string opposite = Path.Combine(root, "opposite.zip");
        using (var zip = ZipFile.Open(opposite, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("x.txt").Open())) writer.Write("x");
        await vm.RightPane.LoadAsync(opposite);
        requests.Clear();
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: "ffmpeg.exe -i %path %{otherbase}.mp4"));
        check(requests.Count == 0 && vm.StatusMessage.Contains("反対側のパネルのフォルダーを使えません"), "An opposite pane inside an archive is refused before launching");

        // アーカイブの中：%path は取り出した一時ファイル、%base はアーカイブのあるフォルダー。
        string archive = Path.Combine(root, "menu.zip");
        using (var zip = ZipFile.Open(archive, ZipArchiveMode.Create))
        using (var writer = new StreamWriter(zip.CreateEntry("inner.avi").Open())) writer.Write("archive media");
        await vm.ActivePane.LoadAsync(archive);
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = !entry.IsDirectory && !entry.IsParent;
        requests.Clear();
        vm.ExternalProgramRunner = request => { requests.Add(request); return Task.FromResult(0); };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: "ffmpeg.exe -i %path %base.mp4"));
        check(requests.Count == 1 && File.ReadAllText(requests[0].ArgumentList[1]) == "archive media" && requests[0].ArgumentList[2] == Path.Combine(root, "inner.mp4"),
            "Archive entries pass an extracted path while %base points beside the archive");

        // 外部実行の途中でも、ファイル操作（削除など）は待たずに実行し、中止の対象もファイル操作を優先する。
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.ExternalProgramRunner = _ => { started.TrySetResult(); return release.Task; };
        var external = vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: "ffmpeg.exe -i %path %base.mp4"));
        check(await Task.WhenAny(started.Task, Task.Delay(10000)) == started.Task, "Per-file external run starts");
        FileOperationJob? primary = null;
        var deletion = vm.RunFileOperationAsync(() => { primary = vm.RunningFileJob; return Task.CompletedTask; }, new FileOperationJob("削除", root, null, 1));
        bool deletionFinished = await Task.WhenAny(deletion, Task.Delay(10000)) == deletion;
        check(deletionFinished && primary?.Kind == "削除", "A file operation runs while an external batch is still running and is the cancel target");
        check(vm.RunningFileJob?.Kind == "外部実行", "With no file operation running, the external batch is the cancel target");
        release.SetResult(0);
        await external;
        check(vm.RunningFileJob == null, "No operation remains after the external batch finishes");

        // 失敗した起動の途中のファイルは消す。起動前からあったファイルと、成功したときの出力は残す。
        await vm.ActivePane.LoadAsync(folder);
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first || entry.FullPath == third;
        string partialFirst = Path.Combine(folder, "clip one_part.mp4"), existingThird = Path.Combine(folder, "third_part.mp4");
        File.WriteAllText(existingThird, "existing output");
        vm.ExternalProgramRunner = request =>
        {
            File.WriteAllText(request.ArgumentList[2], "partial");
            return request.ArgumentList[1] == first ? throw new IOException("terminal closed") : Task.FromResult(-1073741510);
        };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: "ffmpeg.exe -i %path %{base}_part.mp4"));
        check(!File.Exists(partialFirst) && File.Exists(existingThird) && vm.Logs.Any(l => l.Message.Contains("途中のファイルを削除しました: " + partialFirst)),
            "A failed run deletes only the output it newly created");
        foreach (var entry in vm.ActivePane.Entries) entry.IsMarked = entry.FullPath == first;
        vm.ExternalProgramRunner = request => { File.WriteAllText(request.ArgumentList[2], "complete"); return Task.FromResult(0); };
        await vm.ExecuteAsync(new ResolvedCommand(AppCommand.ExternalProgram, ExternalCommand: "ffmpeg.exe -i %path %{base}_part.mp4"));
        check(File.ReadAllText(partialFirst) == "complete", "A successful run keeps its output");

        // 進行欄：ファイル操作を詳しく出し、並んで動く外部実行は「Running」の行で件数を出す。
        var externalJob = new FileOperationJob("外部実行", @"D:\video", null, 3) { IsExternal = true };
        externalJob.MarkRunning();
        externalJob.SetPlan([(@"D:\video\a.avi", 0), (@"D:\video\b.avi", 0), (@"D:\video\c.avi", 0)]);
        externalJob.BeginFile(@"D:\video\a.avi", 0); externalJob.EndFile();
        var deleteJob = new FileOperationJob("削除", @"D:\work", null, 2);
        deleteJob.MarkRunning();
        var lines = MainViewModel.BuildOperationPanel([externalJob, deleteJob], "Esc");
        check(lines.Header.StartsWith("Deleting 2/2") && lines.Waiting.Count == 1 &&
              lines.Waiting[0] == @"Running 1/2  External program  D:\video (1 / 3 files)",
            "Operation panel details the file operation and lists the parallel external batch as running");
    }

    private sealed class ArrayComparer : IEqualityComparer<string[]>
    {
        public bool Equals(string[]? x, string[]? y) => x != null && y != null && x.SequenceEqual(y);
        public int GetHashCode(string[] obj) => obj.Length;
    }
}
