using System.Diagnostics;
using System.IO;

namespace MirrorFlux.Services;

/// <summary>INIで指定した実行ファイルへ、表示中の画像を1つの引数として渡す。</summary>
public static class ImageEditorLauncher
{
    public static bool TryOpen(string configuredPath, string imagePath, out string error)
    {
        error = string.Empty;
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            error = "mf.ini の %imageEditorPath にエディタの実行ファイルを指定してください。";
            return false;
        }
        try
        {
            string executable = Path.GetFullPath(
                Environment.ExpandEnvironmentVariables(configuredPath.Trim().Trim('"')), AppContext.BaseDirectory);
            if (!string.Equals(Path.GetExtension(executable), ".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(executable))
            {
                error = $"エディタの実行ファイルが見つかりません。\n{executable}";
                return false;
            }
            string image = Path.GetFullPath(imagePath);
            if (!File.Exists(image))
            {
                error = $"画像ファイルが見つかりません。\n{image}";
                return false;
            }
            var start = new ProcessStartInfo(executable) { UseShellExecute = false };
            start.ArgumentList.Add(image);
            using var process = Process.Start(start);
            if (process is not null) return true;
            error = "エディタを起動できませんでした。";
        }
        catch (Exception ex)
        {
            error = $"エディタを起動できませんでした。\n{ex.Message}";
        }
        return false;
    }
}
