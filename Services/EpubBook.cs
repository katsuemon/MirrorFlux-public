using System.IO;
using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace MirrorFlux.Services;

internal static partial class EpubBook
{
    public static List<string> ImagesInReadingOrder(ZipArchive zip)
    {
        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in zip.Entries)
            if (!e.FullName.EndsWith('/')) entries.TryAdd(e.FullName, e.FullName);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? name)
        {
            if (name is not null && entries.TryGetValue(name, out var actual) && seen.Add(actual)) result.Add(actual);
        }

        var opfPath = PackagePath(zip, entries);
        if (opfPath is null) return result;
        var opf = LoadXml(zip, entries[opfPath]);
        if (opf is null) return result;

        var manifest = new Dictionary<string, (string Path, string Type)>();
        foreach (var item in opf.Descendants().Where(e => e.Name.LocalName == "item"))
        {
            var id = (string?)item.Attribute("id");
            var href = (string?)item.Attribute("href");
            if (id is null || href is null) continue;
            var path = Resolve(opfPath, href);
            if (path is not null) manifest.TryAdd(id, (path, ((string?)item.Attribute("media-type") ?? "").ToLowerInvariant()));
        }

        foreach (var itemref in opf.Descendants().Where(e => e.Name.LocalName == "itemref"))
        {
            var idref = (string?)itemref.Attribute("idref");
            if (idref is null || !manifest.TryGetValue(idref, out var item)) continue;
            if (item.Type.StartsWith("image/")) { Add(item.Path); continue; }
            if (!entries.TryGetValue(item.Path, out var page)) continue;
            foreach (var src in PageImages(zip, page))
                Add(Resolve(page, src));
        }

        return result;
    }

    private static string? PackagePath(ZipArchive zip, Dictionary<string, string> entries)
    {
        if (entries.TryGetValue("META-INF/container.xml", out var container))
        {
            var xml = LoadXml(zip, container);
            var path = xml?.Descendants().FirstOrDefault(e => e.Name.LocalName == "rootfile")?.Attribute("full-path")?.Value;
            if (path is not null && entries.ContainsKey(path)) return path;
        }
        return entries.Keys.FirstOrDefault(n => n.EndsWith(".opf", StringComparison.OrdinalIgnoreCase));
    }

    private static XDocument? LoadXml(ZipArchive zip, string name)
    {
        try
        {
            using var stream = zip.GetEntry(name)!.Open();
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null, MaxCharactersInDocument = 8 * 1024 * 1024 });
            return XDocument.Load(reader);
        }
        catch (Exception ex) when (ex is XmlException or IOException or InvalidDataException) { return null; }
    }

    private static IEnumerable<string> PageImages(ZipArchive zip, string name)
    {
        string text;
        try
        {
            var entry = zip.GetEntry(name)!;
            if (entry.Length > 8 * 1024 * 1024) yield break;
            using var reader = new StreamReader(entry.Open());
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException) { yield break; }
        foreach (Match tag in ImageTag().Matches(text))
        {
            var attr = SourceAttribute().Match(tag.Value);
            if (attr.Success) yield return System.Net.WebUtility.HtmlDecode(attr.Groups[2].Value);
        }
    }

    private static string? Resolve(string baseEntry, string href)
    {
        href = href.Trim();
        int cut = href.IndexOfAny(['#', '?']);
        if (cut >= 0) href = href[..cut];
        if (href.Length == 0 || href.Contains(':') || href.StartsWith("//", StringComparison.Ordinal)) return null;
        try
        {
            var uri = new Uri(new Uri("http://epub/" + string.Join('/', baseEntry.Split('/').Select(Uri.EscapeDataString))), href);
            return Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        }
        catch (UriFormatException) { return null; }
    }

    [GeneratedRegex(@"<(?:[\w-]+:)?(?:img|image)\b[^>]*>", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex ImageTag();

    [GeneratedRegex(@"\s(?:src|(?:xlink:)?href)\s*=\s*([""'])(.*?)\1", RegexOptions.IgnoreCase, 1000)]
    private static partial Regex SourceAttribute();
}
