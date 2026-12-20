using System.Diagnostics;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Iris.Imaging;
using MirrorFlux.Services;

internal static class WindowsImageCodecRegression
{
    internal static void Run(Action<bool, string> check) => OnSta(() =>
    {
        string directory = Path.Combine(Path.GetTempPath(), "mf-wic-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            byte[] pixels = [0,0,255,255,255,0,0,255];
            var source = BitmapSource.Create(2, 1, 96, 96, PixelFormats.Bgra32, null, pixels, 8);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(source));
            string disguised = Path.Combine(directory, "sample.HEIC");
            using (var file = File.Create(disguised)) encoder.Save(file);
            bool loadedBefore = NativeImageLoaded();
            var bitmap = ImageFileDecoder.Decode(disguised);
            check(bitmap.PixelWidth == 2 && bitmap.PixelHeight == 1 && bitmap.IsFrozen, "Windows codec route recognizes content and returns a frozen HEIC-named bitmap");
            byte[] actual = new byte[8]; new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0).CopyPixels(actual, 8, 0);
            check(actual.SequenceEqual(pixels), "Windows image route retains exact generated pixels");
            File.Delete(disguised);
            check(!File.Exists(disguised) && bitmap.PixelWidth == 2, "Windows image route releases its file before returning");
            string invalid = Path.Combine(directory, "invalid.heif"); File.WriteAllText(invalid, "not an image");
            bool explained = false;
            try { ImageFileDecoder.Decode(invalid); }
            catch (NotSupportedException ex) { explained = ex.Message == ImageFileDecoder.WindowsCodecMessage && ex.InnerException != null; }
            check(explained, "Unavailable or invalid HEIC decode explains the Windows codec requirement");
            check(loadedBefore == NativeImageLoaded(), "HEIC routes never fall back to the bundled native image decoder");
            bool missing = false;
            try { ImageFileDecoder.Decode(Path.Combine(directory, "missing.heic")); }
            catch (FileNotFoundException) { missing = true; }
            check(missing, "Missing HEIC keeps its file-not-found error");
        }
        finally { Directory.Delete(directory, true); }
    });

    internal static void Audit(string path, string reportPath) => OnSta(() =>
    {
        BitmapSource? windows = null;
        try { using var stream = File.OpenRead(path); windows = ImageDecoder.FromStream(stream); }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException or System.Runtime.InteropServices.COMException or InvalidDataException or EndOfStreamException) { }
        BitmapSource? actual = null;
        try { actual = ImageFileDecoder.Decode(path); }
        catch (NotSupportedException ex) when (windows == null && ex.Message == ImageFileDecoder.WindowsCodecMessage) { }
        if (windows?.PixelWidth != actual?.PixelWidth || windows?.PixelHeight != actual?.PixelHeight)
            throw new Exception("HEVC result differs from the Windows codec.");
        File.WriteAllText(reportPath, JsonSerializer.Serialize(new { windowsSucceeded = windows != null,
            width = actual?.PixelWidth, height = actual?.PixelHeight, matchesWindows = true }));
        Console.WriteLine(windows != null ? "HEIC decoded by Windows." : "Windows codec unavailable; MF showed the codec requirement.");
    });

    private static bool NativeImageLoaded() => Process.GetCurrentProcess().Modules.Cast<ProcessModule>()
        .Any(m => string.Equals(m.ModuleName, "FreeImage.dll", StringComparison.OrdinalIgnoreCase));

    private static void OnSta(Action action)
    {
        Exception? error = null;
        var thread = new Thread(() => { try { action(); } catch (Exception ex) { error = ex; } });
        thread.SetApartmentState(ApartmentState.STA); thread.Start(); thread.Join();
        if (error != null) ExceptionDispatchInfo.Capture(error).Throw();
    }
}
