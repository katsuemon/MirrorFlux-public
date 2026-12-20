using System.IO;
using System.IO.Compression;
using System.Windows.Media.Imaging;
using MirrorFlux.Controls;

namespace MirrorFlux.Services;

/// <summary>書庫を展開せずにページ一覧を作り、選んだ画像だけを読み込む。</summary>
internal sealed class ImageBook(string path, string[] pages)
{
    internal static bool Supports(string extension) =>
        extension.ToLowerInvariant() is ".epub" or ".cbz" or ".cbr" or ".cb7" or ".zip" or ".rar" or ".7z";

    internal int Count => pages.Length;
    internal string this[int index] => pages[index];
    private static bool IsImage(string name) =>
        GraphicViewerControl.IsRasterExtension(Path.GetExtension(name));

    private static ZipArchive OpenZip(string path) =>
        ZipFile.Open(path, ZipArchiveMode.Read, Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase)
            ? System.Text.Encoding.UTF8 : ZipNameEncoding.Instance);

    private static bool UsesZip(string path) => Path.GetExtension(path).ToLowerInvariant() is ".zip" or ".cbz" or ".epub";

    internal static ImageBook Open(string path)
    {
        string[] pages;
        if (UsesZip(path))
        {
            using var zip = OpenZip(path);
            if (Path.GetExtension(path).Equals(".epub", StringComparison.OrdinalIgnoreCase))
            {
                pages = EpubBook.ImagesInReadingOrder(zip).Where(IsImage).ToArray();
                if (pages.Length != 0) return new(path, pages);
            }
            pages = zip.Entries.Where(e => e.Length > 0 && IsImage(e.FullName)).Select(e => e.FullName).ToArray();
        }
        else
        {
            using var archive = RarArchiveAdapter.Open(path, ArchiveService.GetReaderOptions(path));
            pages = archive.Entries.Where(e => !e.IsDirectory && e.Size > 0 && e.Key != null && IsImage(e.Key))
                .Select(e => e.Key!).ToArray();
        }
        if (pages.Length == 0) throw new InvalidDataException("表示できる画像がありません。");
        pages = pages.Distinct(StringComparer.Ordinal).ToArray();
        Array.Sort(pages, NaturalStringComparer.Instance);
        return new(path, pages);
    }

    internal BitmapSource Decode(int index, CancellationToken token)
    {
        string name = pages[index];
        byte[] bytes;
        if (UsesZip(path))
        {
            using var zip = OpenZip(path);
            var entry = zip.GetEntry(name) ?? throw new FileNotFoundException("ページが見つかりません。");
            bytes = Read(entry.Length, entry.Open, token);
        }
        else
        {
            using var archive = RarArchiveAdapter.Open(path, ArchiveService.GetReaderOptions(path));
            var entry = archive.Entries.FirstOrDefault(e => e.Key == name)
                ?? throw new FileNotFoundException("ページが見つかりません。");
            bytes = Read(entry.Size, entry.OpenEntryStream, token);
        }
        token.ThrowIfCancellationRequested();
        return ImageFileDecoder.Decode(name, () => new MemoryStream(bytes, writable: false));
    }

    private static byte[] Read(long size, Func<Stream> open, CancellationToken token)
    {
        if (size is <= 0 or > 512 * 1024 * 1024) throw new InvalidDataException("ページのサイズが範囲外です。");
        using var stream = open();
        var data = new byte[(int)size];
        for (int offset = 0; offset < data.Length;)
        {
            token.ThrowIfCancellationRequested();
            int n = stream.Read(data, offset, Math.Min(65536, data.Length - offset));
            if (n == 0) throw new EndOfStreamException();
            offset += n;
        }
        return data;
    }
}
