using System.Diagnostics;
using System.IO;
using MirrorFlux.Input;
using MirrorFlux.Models;
using MirrorFlux.Services;

namespace MirrorFlux.ViewModels;

/// <summary>
/// メイン画面のビューモデルのうち、外部アプリの起動を受け持つ部分。
/// </summary>
public sealed partial class MainViewModel
{
    /// <summary>まとめて1回起動するときの起動処理。終わるのを待たない。</summary>
    internal Action<ProcessStartInfo> ExternalProgramLauncher { get; set; } = request => Process.Start(request);

    /// <summary>ファイルごとに起動するときの起動処理。終わるまで待ち、終了コードを返す。</summary>
    internal Func<ProcessStartInfo, Task<int>> ExternalProgramRunner { get; set; } = async request =>
    {
        using var process = Process.Start(request) ?? throw new IOException("起動できませんでした");
        await process.WaitForExitAsync();
        return process.ExitCode;
    };

    /// <summary>
    /// メニューを出して項目を選ばせる処理。メニューと対象の説明を受け取り、選んだ項目（中止なら null）を返す。
    /// 既定はミニウィンドウを操作中のパネルの上に出す。
    /// </summary>
    internal Func<CommandMenu, string, CommandMenuItem?> CommandMenuChooser { get; set; } = (menu, targetText) =>
    {
        if (System.Windows.Application.Current?.MainWindow is not MainWindow mw || mw.DataContext is not MainViewModel vm) return null;
        var dialog = new CommandMenuDialog(menu, targetText);
        dialog.PositionOverPane(mw, ReferenceEquals(vm.ActivePane, vm.LeftPane), topOffset: 24);
        var chosen = dialog.ShowDialog() == true ? dialog.SelectedItem : null;
        mw.FocusActiveList();
        return chosen;
    };

    /// <summary>
    /// [menu.名前] のメニューを開き、選んだ項目のコマンドを外部実行として実行する（&amp;menu 名前;）。
    /// </summary>
    private async Task OpenCommandMenuAsync(string? name)
    {
        if (string.IsNullOrWhiteSpace(name) || !_settings.CommandMenus.TryGetValue(name, out var menu) || menu.Items.Count == 0)
        {
            StatusMessage = $"メニューが見つからないか、項目がありません: {name}";
            AddLog($"メニューが見つからないか、項目がありません: [menu.{name}]", "WARN");
            return;
        }
        // 見出しに、何に対して実行するかを出す。
        var pane = ActivePane;
        int marked = pane.Entries.Count(e => e.IsMarked && !e.IsDirectory && !e.IsParent);
        string targetText = marked > 0 ? $"対象: マークした {marked}件"
            : pane.SelectedItem is { IsParent: false } cursor ? $"対象: {cursor.Name}{(cursor.IsDirectory ? "（フォルダー）" : "")}"
            : "対象: なし";
        var item = CommandMenuChooser(menu, targetText);
        if (item == null) return;
        AddLog($"メニュー: {menu.DisplayTitle} → {item.Label}", "ACT");
        await ExecuteExternalProgramAsync(item.Command, menu.HideConsole, item.Label);
    }

    /// <summary>
    /// 外部アプリに渡す1項目。Source は一覧上のパス、Path は実際に渡すパス（アーカイブの中なら取り出した一時ファイル）、
    /// Directory は %dir・%base の基準（アーカイブの中ならアーカイブのあるフォルダー）。
    /// </summary>
    private sealed record ExternalTarget(string Source, string Path, string Directory)
    {
        /// <summary>%path・%dir などの部分名に当たる値。</summary>
        public string Part(string part) => part switch
        {
            "path" => Path,
            "dir" => Directory,
            "name" => System.IO.Path.GetFileName(Source.TrimEnd('\\', '/')),
            "stem" => System.IO.Path.GetFileNameWithoutExtension(Source.TrimEnd('\\', '/')),
            "ext" => System.IO.Path.GetExtension(Source.TrimEnd('\\', '/')).TrimStart('.'),
            "base" => System.IO.Path.Combine(Directory, System.IO.Path.GetFileNameWithoutExtension(Source.TrimEnd('\\', '/'))),
            _ => throw new ArgumentOutOfRangeException(nameof(part))
        };
    }

    /// <summary>
    /// INIに書かれた外部実行の設定を解釈し、マークしたファイルやカーソル位置のファイルを引数にして外部アプリを起動する。
    /// ファイルごとの変数（%path・%stem など）を使う設定は、対象のファイルごとに1回ずつ、前のプロセスが終わってから次を起動する。
    /// </summary>
    private async Task ExecuteExternalProgramAsync(string? text, bool hideConsole = false, string? label = null)
    {
        // 設定を解釈できなければ案内だけ出して終わる。
        if (!ExternalCommandTemplate.TryParse(text ?? "", out var template))
        {
            StatusMessage = "外部実行の設定を確認してください。";
            return;
        }
        // 引数で使う変数に応じて、マークしたファイル・対象のファイル・カーソル位置を集める。
        var pane = ActivePane;
        string directory = pane.CurrentPath;
        bool eachFile = template!.RunMode == ExternalRunMode.EachFile;
        bool usesMarked = template.Uses(name => name == "markfiles");
        bool usesFiles = eachFile || template.Uses(name => name == "files");
        bool usesCursor = template.Uses(name => name.StartsWith("cursor", StringComparison.Ordinal));
        string[] markedFiles = pane.Entries.Where(e => e.IsMarked && !e.IsDirectory && !e.IsParent).Select(e => e.FullPath).ToArray();
        var cursor = pane.SelectedItem is { IsParent: false } selected ? selected : null;
        string[] files = !usesFiles ? []
            : markedFiles.Length > 0 ? markedFiles
            : cursor is { IsDirectory: false } ? [cursor.FullPath] : [];
        string what = label ?? template.Executable;
        if (usesFiles && files.Length == 0)
        {
            StatusMessage = $"外部実行の対象のファイルがありません: {what}";
            return;
        }
        if (usesCursor && cursor == null)
        {
            StatusMessage = $"カーソル位置に項目がありません: {what}";
            return;
        }
        // %otherdir・%otherbase は反対側のパネルのフォルダー。アーカイブの中や存在しないフォルダーは出力先にできないので起動しない。
        string? otherDirectory = null;
        if (template.Uses(name => ExternalCommandTemplate.OtherPaneVariables.Contains(name)))
        {
            otherDirectory = (ReferenceEquals(pane, LeftPane) ? RightPane : LeftPane).CurrentPath;
            if (ArchiveService.IsInsideArchive(otherDirectory) || !Directory.Exists(otherDirectory))
            {
                StatusMessage = $"反対側のパネルのフォルダーを使えません: {otherDirectory}";
                AddLog($"外部実行を中止: 反対側のパネルがアーカイブの中か、存在しないフォルダーです ({otherDirectory})", "ERR");
                return;
            }
            otherDirectory = Path.GetFullPath(otherDirectory).TrimEnd('\\', '/');
            if (otherDirectory.EndsWith(':')) otherDirectory += "\\";
        }

        // 起動の準備（実行ファイルの解決とアーカイブの中のファイルの取り出し）をしてから起動する。
        string? executable = null, workingDirectory = null;
        List<ExternalTarget>? fileTargets = null;
        ExternalTarget? cursorTarget = null;
        await RunWithLoadingAsync("外部アプリの起動準備中...", async () =>
        {
            try
            {
                // 実行ファイルの相対パスはアプリのフォルダーを基準に解決する。
                executable = Environment.ExpandEnvironmentVariables(template.Executable);
                if (!Path.IsPathFullyQualified(executable) && (executable.Contains('\\') || executable.Contains('/')))
                    executable = Path.GetFullPath(executable, SettingsStore.AppDirectory);
                // アーカイブ内などで作業フォルダーが実在しないときは、アーカイブのあるフォルダーかアプリのフォルダーを使う。
                workingDirectory = directory;
                if (!Directory.Exists(workingDirectory))
                    workingDirectory = ArchiveService.TrySplitArchivePath(workingDirectory, out var archive, out _)
                        ? Path.GetDirectoryName(archive)! : SettingsStore.AppDirectory;
                // 渡すファイルを確かめ、アーカイブ内のファイルは一時ファイルへ展開する。1件でも失敗したら起動しない。
                var markedTargets = new List<ExternalTarget>();
                foreach (string path in usesMarked ? markedFiles : []) markedTargets.Add(await ResolveExternalTargetAsync(path, workingDirectory, false));
                fileTargets = [];
                foreach (string path in files) fileTargets.Add(await ResolveExternalTargetAsync(path, workingDirectory, false));
                if (usesCursor) cursorTarget = await ResolveExternalTargetAsync(cursor!.FullPath, workingDirectory, cursor.IsDirectory);
                if (eachFile) return;
                // まとめて1回起動し、ログに残す。
                ExternalProgramLauncher(BuildExternalRequest(template, executable, workingDirectory, hideConsole, markedTargets, fileTargets, cursorTarget, null, otherDirectory));
                int count = usesMarked ? markedTargets.Count : fileTargets.Count;
                AddLog($"外部実行: {what} ({executable}、ファイル {count}件)", "ACT");
                StatusMessage = $"外部実行: {what}";
            }
            catch (Exception ex)
            {
                // 失敗は理由をログへ残す。
                fileTargets = null;
                AddLog($"外部実行失敗: {template.Executable} ({ex.Message})", "ERR");
                StatusMessage = $"外部実行できませんでした: {what}";
            }
        });
        if (eachFile && fileTargets != null)
            await RunExternalEachFileAsync(template, executable!, workingDirectory!, hideConsole, fileTargets, cursorTarget, otherDirectory, what);
    }

    /// <summary>
    /// 対象のファイルごとに1回ずつ起動し、終わるのを待ってから次を起動する。ファイル操作の順番待ちに入り、&amp;opcancel; で次からの起動を止められる。
    /// 実行中のプロセスは止めない。各ファイルのフルパスと終了コード、最後に件数のまとめをログに残す。
    /// </summary>
    private async Task RunExternalEachFileAsync(ExternalCommandTemplate template, string executable, string workingDirectory, bool hideConsole,
        IReadOnlyList<ExternalTarget> targets, ExternalTarget? cursorTarget, string? otherDirectory, string what)
    {
        // 外部実行は別の順番待ちで動く。変換の途中でもコピー・移動・削除は待たされない。
        var job = new FileOperationJob("外部実行", workingDirectory, null, targets.Count) { IsExternal = true };
        int succeeded = 0, failed = 0;
        bool cancelled = false;
        AddLog($"外部実行開始: {what} ({executable}、{targets.Count}件を1件ずつ)", "ACT");
        StatusMessage = $"外部実行中: {what}";
        await RunFileOperationAsync(async () =>
        {
            job.SetPlan(targets.Select(target => (target.Source, 0L)).ToList());
            for (int index = 0; index < targets.Count; index++)
            {
                if (job.IsCancellationRequested) { cancelled = true; break; }
                var target = targets[index];
                job.BeginFile(target.Source, 0);
                var request = BuildExternalRequest(template, executable, workingDirectory, hideConsole, [], targets, cursorTarget, target, otherDirectory);
                // 起動前になかった出力先の候補を控える。失敗したら、この起動で作られた途中のファイルだけを消す。
                var newOutputs = NewOutputCandidates(template, request, workingDirectory);
                try
                {
                    int exitCode = await ExternalProgramRunner(request);
                    if (exitCode == 0)
                    {
                        succeeded++;
                        AddLog($"外部実行 {index + 1}/{targets.Count}: {target.Source} (終了コード 0)", "ACT");
                    }
                    else
                    {
                        failed++;
                        AddLog($"外部実行失敗 {index + 1}/{targets.Count}: {target.Source} (終了コード {exitCode})", "ERR");
                        DeletePartialOutputs(newOutputs);
                    }
                }
                catch (Exception ex)
                {
                    failed++;
                    AddLog($"外部実行失敗 {index + 1}/{targets.Count}: {target.Source} ({ex.Message})", "ERR");
                    DeletePartialOutputs(newOutputs);
                }
                finally { job.EndFile(); }
            }
        }, job);
        int skipped = targets.Count - succeeded - failed;
        string summary = $"成功 {succeeded}件・失敗 {failed}件" + (cancelled ? $"・未実行 {skipped}件" : "");
        AddLog($"外部実行{(cancelled ? "中止" : "完了")}: {what} ({summary})", cancelled ? "CANCEL" : failed > 0 ? "ERR" : "ACT");
        StatusMessage = $"外部実行{(cancelled ? "中止" : "完了")}: {what} ({summary})";
    }

    /// <summary>
    /// 変数を含む引数のうち、ファイルのパスに見えて、起動前にはファイルもフォルダーもないものを出力先の候補とする。
    /// 「-」で始まる引数は除く。相対パスは作業フォルダーを基準にする。
    /// </summary>
    private static List<string> NewOutputCandidates(ExternalCommandTemplate template, ProcessStartInfo request, string workingDirectory)
    {
        var result = new List<string>();
        for (int i = 0; i < template.Arguments.Count && i < request.ArgumentList.Count; i++)
        {
            if (!ExternalCommandTemplate.TrySplit(template.Arguments[i], out var segments) || !segments.Any(s => s.IsVariable)) continue;
            string value = request.ArgumentList[i];
            if (value.Length == 0 || value.StartsWith('-') || value.IndexOfAny(Path.GetInvalidPathChars()) >= 0) continue;
            try
            {
                string full = Path.IsPathFullyQualified(value) ? value : Path.GetFullPath(value, workingDirectory);
                if (!File.Exists(full) && !Directory.Exists(full)) result.Add(full);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { }
        }
        return result;
    }

    /// <summary>失敗した起動が作った途中のファイル（起動前になかったもの）を削除し、1件ずつログに残す。</summary>
    private void DeletePartialOutputs(IEnumerable<string> candidates)
    {
        foreach (string path in candidates)
        {
            if (!File.Exists(path)) continue;
            try
            {
                File.Delete(path);
                AddLog($"外部実行の途中のファイルを削除しました: {path}", "ACT");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AddLog($"外部実行の途中のファイルを削除できませんでした: {path} ({ex.Message})", "ERR");
            }
        }
    }

    /// <summary>一覧上のパスを、外部アプリへ渡せる実在のパスにする。アーカイブの中のファイルは一時ファイルへ取り出す。</summary>
    private static async Task<ExternalTarget> ResolveExternalTargetAsync(string path, string workingDirectory, bool isDirectory)
    {
        if (await Task.Run(() => ArchiveService.IsArchiveEntry(path)))
        {
            if (isDirectory) throw new IOException("アーカイブの中のフォルダーは渡せません: " + path);
            string extracted = await ArchiveService.ExtractEntryToTempFileAsync(path) ?? throw new IOException("展開できませんでした: " + path);
            if (!File.Exists(extracted)) throw new FileNotFoundException("展開したファイルが見つかりません。", path);
            return new ExternalTarget(path, Path.GetFullPath(extracted), workingDirectory);
        }
        if (isDirectory ? !Directory.Exists(path) : !File.Exists(path)) throw new FileNotFoundException("渡す項目が見つかりません。", path);
        string full = Path.GetFullPath(path);
        return new ExternalTarget(full, full, Path.GetDirectoryName(full.TrimEnd('\\', '/')) ?? workingDirectory);
    }

    /// <summary>
    /// 起動の指定を作る。%markfiles・%files は1件ずつ別の引数に広げ、ほかの変数は文字列の中で置き換える。
    /// 変数以外の部分だけ環境変数を展開するので、ファイル名に「%」があっても展開されない。シェルは通さない。
    /// </summary>
    private static ProcessStartInfo BuildExternalRequest(ExternalCommandTemplate template, string executable, string workingDirectory, bool hideConsole,
        IReadOnlyList<ExternalTarget> marked, IReadOnlyList<ExternalTarget> files, ExternalTarget? cursor, ExternalTarget? current, string? otherDirectory)
    {
        var request = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = workingDirectory, CreateNoWindow = hideConsole };
        foreach (string argument in template.Arguments)
        {
            ExternalCommandTemplate.TrySplit(argument, out var segments);
            if (ExternalCommandTemplate.IsListVariable(argument, out string list))
            {
                foreach (var target in list == "markfiles" ? marked : files) request.ArgumentList.Add(target.Path);
                continue;
            }
            var value = new System.Text.StringBuilder();
            foreach (var segment in segments)
            {
                if (!segment.IsVariable) { value.Append(Environment.ExpandEnvironmentVariables(segment.Text)); continue; }
                if (segment.Text == "otherdir") value.Append(otherDirectory);
                else if (segment.Text == "otherbase") value.Append(Path.Combine(otherDirectory!, current!.Part("stem")));
                else if (segment.Text.StartsWith("cursor", StringComparison.Ordinal))
                    value.Append(cursor!.Part(segment.Text == "cursor" ? "path" : segment.Text["cursor.".Length..]));
                else value.Append(current!.Part(segment.Text));
            }
            request.ArgumentList.Add(value.ToString());
        }
        return request;
    }
}
