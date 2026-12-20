using System.IO;
using System.IO.Compression;
using MirrorFlux.Models;
using MirrorFlux.Services;

/// <summary>
/// ZIP への追加を、通常のファイル・日本語名・フォルダー・同名の上書き・深い階層・ZIP の範囲外の日時などで確かめる。
/// 失敗するときは元の ZIP を変えないことも確かめる。
/// </summary>
internal static class ZipAddRegression
{
    private static FileEntry Entry(string path) => new(path, Path.GetFileName(path), Directory.Exists(path), false,
        File.Exists(path) ? new FileInfo(path).Length : 0, Directory.Exists(path) ? Directory.GetLastWriteTime(path) : File.GetLastWriteTime(path));
    private static Task<ConflictResolution> Overwrite(ConflictInfo _) => Task.FromResult(new ConflictResolution(ConflictAction.Overwrite, false));

    private static string MakeZip(string path, params (string Name, string Text)[] files)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var file in files)
        {
            using var writer = new StreamWriter(zip.CreateEntry(file.Name).Open());
            writer.Write(file.Text);
        }
        return path;
    }

    private static Dictionary<string, string> ReadAll(string path)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Read, ZipNameEncodingForTests.Instance);
        return zip.Entries.Where(e => !e.FullName.EndsWith('/')).ToDictionary(e => e.FullName, e =>
        {
            using var reader = new StreamReader(e.Open());
            return reader.ReadToEnd();
        });
    }

    /// <summary>1件の追加を試し、例外の内容を返す（成功なら null）。</summary>
    private static async Task<string?> TryAdd(string zip, string internalDest, params FileEntry[] entries)
    {
        try
        {
            await ArchiveService.AddEntriesToArchiveAsync(zip, internalDest, entries, Overwrite, (_, _) => { });
            return null;
        }
        catch (Exception ex) { return ex.GetType().Name + ": " + ex.Message; }
    }

    public static async Task Run(string root, Action<bool, string> check)
    {
        string area = Directory.CreateDirectory(Path.Combine(root, "zip-add")).FullName;
        string source = Directory.CreateDirectory(Path.Combine(area, "src")).FullName;

        // 通常のファイル。
        string plain = Path.Combine(source, "plain.txt");
        File.WriteAllText(plain, "plain");
        string zip1 = MakeZip(Path.Combine(area, "plain.zip"), ("keep.txt", "keep"));
        string? error = await TryAdd(zip1, "", Entry(plain));
        check(error == null && ReadAll(zip1) is { } p1 && p1["plain.txt"] == "plain" && p1["keep.txt"] == "keep",
            $"ZIP add: plain file ({error})");

        // 日本語名のファイルと、ZIP 内の日本語名のフォルダーへの追加。
        string japanese = Path.Combine(source, "日本語の曲名.txt");
        File.WriteAllText(japanese, "jp");
        string zip2 = MakeZip(Path.Combine(area, "日本語.zip"), ("フォルダー/既存.txt", "old"));
        error = await TryAdd(zip2, "", Entry(japanese));
        error ??= await TryAdd(zip2, "フォルダー", Entry(japanese));
        check(error == null && ReadAll(zip2) is { } p2 && p2["日本語の曲名.txt"] == "jp" && p2["フォルダー/日本語の曲名.txt"] == "jp" &&
            p2["フォルダー/既存.txt"] == "old", $"ZIP add: Japanese names ({error})");

        // フォルダーと深い階層。
        string folder = Path.Combine(source, "dir");
        string deep = Directory.CreateDirectory(Path.Combine(folder, "a", "b", "c", "d", "e")).FullName;
        File.WriteAllText(Path.Combine(folder, "top.txt"), "top");
        File.WriteAllText(Path.Combine(deep, "deep.txt"), "deep");
        string zip3 = MakeZip(Path.Combine(area, "folder.zip"), ("x/y.txt", "y"));
        error = await TryAdd(zip3, "x", Entry(folder));
        check(error == null && ReadAll(zip3) is { } p3 && p3["x/dir/top.txt"] == "top" && p3["x/dir/a/b/c/d/e/deep.txt"] == "deep",
            $"ZIP add: folder and deep path ({error})");

        // 同名の上書き。
        string same = Path.Combine(source, "keep.txt");
        File.WriteAllText(same, "new");
        string zip4 = MakeZip(Path.Combine(area, "same.zip"), ("keep.txt", "old"), ("other.txt", "other"));
        error = await TryAdd(zip4, "", Entry(same));
        check(error == null && ReadAll(zip4) is { } p4 && p4["keep.txt"] == "new" && p4["other.txt"] == "other" && p4.Count == 2,
            $"ZIP add: overwrite same name ({error})");

        // ZIP の日時で表せない更新日時（1980 年より前）のファイル。
        string old = Path.Combine(source, "old.txt");
        File.WriteAllText(old, "old-time");
        File.SetLastWriteTime(old, new DateTime(1970, 1, 1, 9, 0, 0));
        string zip5 = MakeZip(Path.Combine(area, "old-time.zip"), ("keep.txt", "keep"));
        error = await TryAdd(zip5, "", Entry(old));
        check(error == null && ReadAll(zip5).ContainsKey("old.txt"), $"ZIP add: file dated before 1980 ({error})");

        // 日時のないアーカイブ内の項目（DateTime.MinValue）や遠い未来の日時も、範囲内に収めて追加する。
        check(ArchiveService.ToZipTimestamp(DateTime.MinValue).Year == 1980 && ArchiveService.ToZipTimestamp(DateTime.MaxValue).Year == 2107 &&
            ArchiveService.ToZipTimestamp(new DateTime(2024, 5, 6, 7, 8, 10)).DateTime == new DateTime(2024, 5, 6, 7, 8, 10),
            "ZIP add: timestamps are clamped to the ZIP range");

        // 読み取り専用の ZIP は、理由を示して止め、原本も一時ファイルも変えない。
        string zip6 = MakeZip(Path.Combine(area, "readonly.zip"), ("keep.txt", "keep"));
        byte[] readOnlyBefore = File.ReadAllBytes(zip6);
        File.SetAttributes(zip6, FileAttributes.ReadOnly);
        error = await TryAdd(zip6, "", Entry(plain));
        File.SetAttributes(zip6, FileAttributes.Normal);
        check(error != null && error.Contains("読み取り専用") && File.ReadAllBytes(zip6).SequenceEqual(readOnlyBefore) &&
            !Directory.EnumerateFiles(area, "readonly.zip.tmp.*").Any(), $"ZIP add: read-only zip is refused with a reason ({error})");

        // 開いたままの追加元があっても（他のプログラムが読み取り共有で開いている）追加できる。
        string zip7 = MakeZip(Path.Combine(area, "shared.zip"), ("keep.txt", "keep"));
        using (new FileStream(plain, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            error = await TryAdd(zip7, "", Entry(plain));
        check(error == null && ReadAll(zip7).ContainsKey("plain.txt"), $"ZIP add: source opened by another program ({error})");

        // 古い日本語の ZIP（UTF-8 フラグなし・CP932 の名前）へ、「\」区切りの追加先で追加する。
        string zip8 = Path.Combine(area, "cp932.zip");
        using (var legacy = ZipFile.Open(zip8, ZipArchiveMode.Create, ZipNameEncodingForTests.Instance))
        {
            legacy.CreateEntry("古い/");
            using var writer = new StreamWriter(legacy.CreateEntry("古い/曲.txt").Open());
            writer.Write("legacy");
        }
        error = await TryAdd(zip8, "古い", Entry(japanese));
        check(error == null && ReadAll(zip8) is { } p8 && p8["古い/曲.txt"] == "legacy" && p8["古い/日本語の曲名.txt"] == "jp",
            $"ZIP add: legacy CP932 zip ({error})");

        // 別の ZIP の中のファイルとフォルダーを追加する。
        string sourceZip = MakeZip(Path.Combine(area, "source.zip"), ("in/inner.txt", "inner"), ("in/sub/more.txt", "more"));
        string zip9 = MakeZip(Path.Combine(area, "from-archive.zip"), ("keep.txt", "keep"));
        var archiveFile = new FileEntry(sourceZip + "\\in\\inner.txt", "inner.txt", false, false, 5, DateTime.Now);
        var archiveFolder = new FileEntry(sourceZip + "\\in", "in", true, false, 0, DateTime.Now);
        error = await TryAdd(zip9, "", archiveFile, archiveFolder);
        check(error == null && ReadAll(zip9) is { } p9 && p9["inner.txt"] == "inner" && p9["in/sub/more.txt"] == "more",
            $"ZIP add: files from another archive ({error})");

        // アーカイブ内に同名の項目があるとき、確認ダイアログに出す名前とサイズを読める（ダイアログが出る）。
        // 以前は確認ダイアログがディスク上にない FileInfo の Length を読み、FileNotFoundException で追加全体が失敗していた。
        string conflictDir = Directory.CreateDirectory(Path.Combine(area, "conflict-src")).FullName;
        string conflictFile = Path.Combine(conflictDir, "同名.txt");
        File.WriteAllText(conflictFile, "replacement-content");
        foreach (string ext in new[] { ".zip", ".7z", ".lzh", ".tar" })
        {
            string archive = Path.Combine(area, "conflict" + ext);
            await ArchiveService.CreateArchiveFromEntriesAsync(archive, [Entry(conflictFile)], 6, (_, _) => { });
            File.WriteAllText(conflictFile, "replacement-content-longer");
            var shown = new List<string>();
            Exception? failure = null;
            try
            {
                await ArchiveService.AddEntriesToArchiveAsync(archive, "", [Entry(conflictFile)], info =>
                {
                    // 確認ダイアログ（CopyConflictDialog）が表示する値を同じ順に読む。
                    shown.Add($"{info.DisplaySourceName} ({info.DisplaySourceLength}) -> {info.DisplayDestinationName} ({info.DisplayDestinationLength})");
                    return Overwrite(info);
                }, (_, _) => { });
            }
            catch (Exception ex) { failure = ex; }
            check(failure == null && shown.Count == 1 && shown[0] == "同名.txt (26) -> 同名.txt (19)",
                $"Archive add: same-name entry shows the conflict dialog values in {ext} ({failure?.Message ?? string.Join(" | ", shown)})");
            File.WriteAllText(conflictFile, "replacement-content");
        }
    }
}

/// <summary>
/// テストで古い日本語の ZIP を作り・読むための名前の文字コード（CP932）。UTF-8 フラグのある名前は .NET が UTF-8 で読む。
/// </summary>
internal static class ZipNameEncodingForTests
{
    internal static readonly System.Text.Encoding Instance = CreateShiftJis();
    private static System.Text.Encoding CreateShiftJis()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        return System.Text.Encoding.GetEncoding(932);
    }
}
