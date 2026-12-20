using System.Buffers.Binary;
using System.IO;
using Microsoft.Data.Sqlite;

namespace Iris.Imaging;

/// <summary>
/// CLIP STUDIO PAINT (.clip). The file is a chain of chunks ("CSFCHUNK" header, then "CHNK" + 4-character type +
/// big-endian 64-bit length). Layer pixels live in CHNKExta chunks; the CHNKSQLi chunk is an SQLite database
/// whose CanvasPreview table holds the flattened canvas as a PNG, saved at the canvas size. Iris shows that image
/// rather than compositing the layers.
/// </summary>
public static class ClipStudioReader
{
    private static ReadOnlySpan<byte> Signature => "CSFCHUNK"u8;
    private static ReadOnlySpan<byte> DatabaseChunk => "CHNKSQLi"u8;

    public static bool IsClip(ReadOnlySpan<byte> data) => data.Length >= 24 && data[..8].SequenceEqual(Signature);

    /// <summary>The stored flattened canvas as PNG bytes.</summary>
    public static byte[] ReadPreviewPng(byte[] data, CancellationToken token = default)
    {
        if (!IsClip(data)) throw new InvalidDataException("CLIP STUDIO のファイルではありません。");
        var database = FindDatabase(data);
        if (database.IsEmpty) throw new InvalidDataException("CLIP STUDIO のファイルにキャンバスの情報が見つかりません。");
        token.ThrowIfCancellationRequested();

        string folder = Path.Combine(Path.GetTempPath(), "Iris", "clip");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                file.Write(database);
            var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ImageData FROM CanvasPreview ORDER BY ImageWidth * ImageHeight DESC LIMIT 1";
            if (command.ExecuteScalar() is byte[] png && png.Length > 8) return png;
            throw new NotSupportedException("この CLIP STUDIO のファイルには完成画像（キャンバスのプレビュー）が保存されていません。");
        }
        catch (SqliteException ex)
        {
            throw new InvalidDataException("CLIP STUDIO のファイルのキャンバス情報を読めませんでした。", ex);
        }
        finally
        {
            TryDelete(path);
            TryDelete(path + "-journal");
        }
    }

    private static ReadOnlySpan<byte> FindDatabase(byte[] data)
    {
        long position = 24;
        while (position + 16 <= data.Length)
        {
            var tag = data.AsSpan((int)position, 8);
            ulong length = BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)position + 8, 8));
            long start = position + 16;
            if (length > (ulong)(data.Length - start)) return default;
            if (tag.SequenceEqual(DatabaseChunk)) return data.AsSpan((int)start, (int)length);
            position = start + (long)length;
        }
        return default;
    }

    private const long MaxVersionDatabase = 64L * 1024 * 1024;

    /// <summary>
    /// Project.ProjectInternalVersion: the version of the file format (CLIP STUDIO does not store its own version).
    /// Null when the database is missing or larger than 64 MiB.
    /// </summary>
    public static string? ReadFormatVersion(Stream file)
    {
        Span<byte> header = stackalloc byte[16];
        file.Position = 0;
        file.ReadExactly(header[..8]);
        if (!header[..8].SequenceEqual(Signature)) return null;
        long position = 24;
        while (position + 16 <= file.Length)
        {
            file.Position = position;
            file.ReadExactly(header);
            ulong length = BinaryPrimitives.ReadUInt64BigEndian(header[8..]);
            long start = position + 16;
            if (length > (ulong)(file.Length - start)) return null;
            if (header[..8].SequenceEqual(DatabaseChunk))
            {
                if ((long)length > MaxVersionDatabase) return null;
                var database = new byte[length];
                file.Position = start;
                file.ReadExactly(database);
                return QueryVersion(database);
            }
            position = start + (long)length;
        }
        return null;
    }

    private static string? QueryVersion(byte[] database)
    {
        string folder = Path.Combine(Path.GetTempPath(), "Iris", "clip");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, Guid.NewGuid().ToString("N") + ".sqlite");
        try
        {
            File.WriteAllBytes(path, database);
            var builder = new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false };
            using var connection = new SqliteConnection(builder.ToString());
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT ProjectInternalVersion FROM Project LIMIT 1";
            return command.ExecuteScalar() as string;
        }
        finally
        {
            TryDelete(path);
            TryDelete(path + "-journal");
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
