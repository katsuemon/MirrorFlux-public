using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
public class StartupHook
{
    public static void Initialize()
    {
        string report = Environment.GetEnvironmentVariable("MF_NATIVE_PROBE_REPORT")!;
        try
        {
            var assembly = Assembly.Load("MirrorFlux.App");
            var loader = assembly.GetType("MirrorFlux.Services.NativeAssetLibrary", true)!;
            var load = loader.GetMethod("Load", BindingFlags.NonPublic | BindingFlags.Static)!;
            foreach (var pair in new[] { ("Gme","gme.dll"), ("Rar","mf_rar.dll"), ("Ymfm","mf_ymfm.dll"), ("Chips","mf_chips.dll"), ("Lha","mf_lha.dll") })
                load.Invoke(null, new object[] { pair.Item1, pair.Item2, Array.Empty<string>() });
            var names = new[] { "gme.dll", "mf_rar.dll", "mf_ymfm.dll", "mf_chips.dll", "mf_lha.dll" };
            var modules = Process.GetCurrentProcess().Modules.Cast<ProcessModule>().Where(m => names.Contains(m.ModuleName, StringComparer.OrdinalIgnoreCase)).Select(m => m.FileName).ToArray();
            string root = Path.GetDirectoryName(Environment.ProcessPath)!;
            bool ok = names.All(name => modules.Any(path =>
                string.Equals(path, Path.Combine(root, name), StringComparison.OrdinalIgnoreCase)));
            File.WriteAllText(report, JsonSerializer.Serialize(new { success=ok, modules }, new JsonSerializerOptions { WriteIndented=true }));
            Environment.Exit(ok ? 0 : 1);
        }
        catch(Exception ex) { File.WriteAllText(report,ex.ToString()); Environment.Exit(1); }
    }
}
