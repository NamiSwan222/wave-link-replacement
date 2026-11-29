using System.IO;
using System.Text;

namespace WaveFix;

/// <summary>A user-added VST2 effect in the mic chain. Saved in settings.json.</summary>
public sealed class PluginEntry : Observable
{
    /// <summary>Settings this version doesn't know (e.g. from a newer WaveFix): kept, so saving never drops them.</summary>
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? Extra { get; set; }

    public string Name { get; set; } = "";
    public string Path { get; set; } = "";

    bool _enabled = true;
    public bool Enabled { get => _enabled; set { if (Set(ref _enabled, value)) Raise(nameof(StatusText)); } }

    PluginState? _state;
    /// <summary>Settings made in the plugin's window (null = the plugin's defaults).</summary>
    public PluginState? State { get => _state; set { _state = value; Raise(); Raise(nameof(StatusText)); } }

    // ---- For the list only (not saved) ----
    [System.Text.Json.Serialization.JsonIgnore]
    public string StatusText => !Enabled ? "Off" : State == null || State.IsEmpty ? "On · default settings" : "On · your settings";

    bool _expanded;
    [System.Text.Json.Serialization.JsonIgnore] public bool Expanded { get => _expanded; set => Set(ref _expanded, value); }

    int _position;
    /// <summary>1-based place in the chain.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int Position { get => _position; set => Set(ref _position, value); }
}

/// <summary>
/// Adds user VST plugins. WaveFix's engine loads them inside audiodg.exe, and only from its
/// admin-only folder in Program Files, so plugins are copied there (one Windows prompt).
/// </summary>
public static class PluginStore
{
    /// <summary>Program Files\WaveFix\Plugins: admin-only, so nothing else can swap a plugin for other code.</summary>
    public static string Folder => WaveFixEngine.PluginDir;

    /// <summary>Checks the file is a 64-bit VST2 plugin. Returns an error message, or null if OK.</summary>
    public static string? Validate(string file)
    {
        if (file.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase))
            return "That's a VST3 plugin. WaveFix's audio engine only runs VST2 plugins (.dll). Many plugins ship both: look for the .dll version.";
        byte[] bytes;
        try { bytes = File.ReadAllBytes(file); }
        catch (Exception ex) { return $"Couldn't read the file: {ex.Message}"; }

        if (bytes.Length < 0x40 || bytes[0] != 'M' || bytes[1] != 'Z') return "That file isn't a plugin (.dll).";
        int pe = BitConverter.ToInt32(bytes, 0x3C);
        if (pe <= 0 || pe + 6 > bytes.Length || Encoding.ASCII.GetString(bytes, pe, 4) != "PE\0\0") return "That file isn't a valid .dll.";
        ushort machine = BitConverter.ToUInt16(bytes, pe + 4);
        if (machine == 0x014C) return "That's a 32-bit plugin. WaveFix needs the 64-bit version (often in a folder named x64 or VST64).";
        if (machine != 0x8664) return "That plugin isn't built for this PC (it needs to be 64-bit Windows).";

        var text = Encoding.ASCII.GetString(bytes);
        if (!text.Contains("VSTPluginMain") && !text.Contains("\0main\0"))
            return "This .dll doesn't look like a VST2 plugin.";
        return null;
    }

    /// <summary>Where VST2 plugins usually live on Windows, plus the folder set in the registry.</summary>
    public static List<string> DefaultScanFolders()
    {
        var pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles);
        var list = new List<string>
        {
            System.IO.Path.Combine(pf, "VSTPlugins"),
            System.IO.Path.Combine(pf, "Steinberg", "VSTPlugins"),
            System.IO.Path.Combine(pf, "VST"),
            System.IO.Path.Combine(pf, "VST2"),
            System.IO.Path.Combine(pf, "Vstplugins64"),
            System.IO.Path.Combine(common, "VST2"),
            System.IO.Path.Combine(common, "Steinberg", "VST2"),
            System.IO.Path.Combine(pf, "EqualizerAPO", "VSTPlugins"),
        };
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\VST");
            if (key?.GetValue("VSTPluginsPath") is string reg && !string.IsNullOrWhiteSpace(reg)) list.Add(reg);
        }
        catch { }
        return list.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public sealed record Found(string Name, string Path);

    // ---- The last search's results, so the next one is instant ----

    public sealed record ScanCache(DateTime Time, List<Found> Plugins);

    static string CachePath => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WaveFix", "plugin-scan.json");

    /// <summary>Plugins found by earlier searches that are still there, or null if none were saved.</summary>
    public static ScanCache? LoadCache()
    {
        try
        {
            if (!File.Exists(CachePath)) return null;
            var c = System.Text.Json.JsonSerializer.Deserialize<ScanCache>(File.ReadAllText(CachePath));
            if (c?.Plugins == null) return null;
            return c with { Plugins = c.Plugins.Where(f => !string.IsNullOrEmpty(f.Path) && File.Exists(f.Path)).ToList() };
        }
        catch { return null; }
    }

    /// <summary>Adds a search's results to the saved list (a full rescan replaces it).</summary>
    public static void SaveCache(IEnumerable<Found> found, bool replace)
    {
        try
        {
            var all = replace ? new List<Found>() : LoadCache()?.Plugins ?? new List<Found>();
            foreach (var f in found)
                if (!all.Any(a => string.Equals(a.Path, f.Path, StringComparison.OrdinalIgnoreCase))) all.Add(f);
            all = all.OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase).ToList();
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CachePath)!);
            var tmp = CachePath + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(new ScanCache(DateTime.Now, all)));
            File.Move(tmp, CachePath, overwrite: true);
        }
        catch { /* only a convenience */ }
    }

    /// <summary>Finds usable (64-bit VST2) plugins in the given folders. Runs on a background thread.</summary>
    public static List<Found> Scan(IEnumerable<string> folders, IEnumerable<string> skipPaths, CancellationToken ct = default)
    {
        var skip = new HashSet<string>(skipPaths, StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<Found>();
        var opts = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 5, IgnoreInaccessible = true };
        foreach (var folder in folders)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(folder, "*.dll", opts); }
            catch { continue; }
            foreach (var f in files)
            {
                ct.ThrowIfCancellationRequested();
                if (skip.Contains(f)) continue;
                try { if (new FileInfo(f).Length > 200_000_000) continue; } catch { continue; }
                if (Validate(f) != null) continue;
                var name = System.IO.Path.GetFileNameWithoutExtension(f);
                // The same plugin is often installed in two folders; list it once.
                if (!seenNames.Add(name)) continue;
                results.Add(new Found(name, f));
            }
        }
        return results.OrderBy(r => r.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>
    /// Copies a plugin into Program Files by an admin helper (one Windows prompt) and returns its
    /// entry, or null if the prompt was declined.
    /// </summary>
    public static async Task<PluginEntry?> InstallAsync(string file)
    {
        var name = System.IO.Path.GetFileNameWithoutExtension(file);
        var dest = System.IO.Path.Combine(Folder, System.IO.Path.GetFileName(file));
        for (int i = 2; File.Exists(dest) && !SameFile(dest, file); i++)
            dest = System.IO.Path.Combine(Folder, $"{name} ({i}).dll");
        // Already copied and its registration (if any) needs nothing new: no Windows prompt.
        var keys = PluginRegistration.VendorKeys(file);
        if ((!File.Exists(dest) || keys.Count > 0) && await Setup.InstallPluginElevated(file, dest, keys) == null) return null;
        return new PluginEntry { Name = name, Path = dest, Enabled = true };
    }

    static bool SameFile(string a, string b)
    {
        var fa = new FileInfo(a); var fb = new FileInfo(b);
        return fa.Length == fb.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }
}

/// <summary>
/// Plugins run inside Windows audio (audiodg.exe), under its own account (LOCAL SERVICE), so they
/// can't see what they saved in your part of the registry, often their license: ShaperBox 3, for
/// one, then outputs silence. This copies the plugin maker's key (HKCU\Software\&lt;maker&gt;) to
/// that account, the same data on the same PC.
/// </summary>
public static class PluginRegistration
{
    /// <summary>The account Windows audio runs plugins under.</summary>
    public const string AudioAccountSid = "S-1-5-19";

    static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Clients", "Policies", "Wow6432Node", "RegisteredApplications", "AppDataLow", "WaveFix",
    };

    static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>HKCU\Software keys named after the plugin's maker or product (from the file's own details).</summary>
    public static List<string> VendorKeys(string dll)
    {
        var names = new HashSet<string>();
        try
        {
            var v = System.Diagnostics.FileVersionInfo.GetVersionInfo(dll);
            foreach (var raw in new[] { v.CompanyName, v.ProductName })
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                names.Add(Norm(raw));
                var first = raw.Split(',')[0];                           // "iZotope, Inc." -> iZotope
                names.Add(Norm(first));
                foreach (var suffix in new[] { " Inc.", " Inc", " Ltd.", " Ltd", " LLC", " GmbH", " AB", " Oy", " Limited" })
                    if (first.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) names.Add(Norm(first[..^suffix.Length]));
            }
        }
        catch { }
        names.RemoveWhere(n => n.Length < 3);
        if (names.Count == 0) return new();
        try
        {
            using var sw = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software");
            return (sw?.GetSubKeyNames() ?? Array.Empty<string>())
                .Where(k => !Never.Contains(k) && names.Contains(Norm(k))).ToList();
        }
        catch { return new(); }
    }

    /// <summary>
    /// Admin helper: copies HKEY_USERS\&lt;user&gt;\Software\&lt;key&gt; to the audio account, replacing what
    /// it had there. Returns what was copied, for the log.
    /// </summary>
    public static List<string> CopyToAudioAccount(string userSid, IEnumerable<string> keys)
    {
        var done = new List<string>();
        if (!System.Text.RegularExpressions.Regex.IsMatch(userSid, @"^S-1-5-21(-\d+)+$")) throw new InvalidOperationException("not a user account");
        using var target = Microsoft.Win32.Registry.Users.OpenSubKey($@"{AudioAccountSid}\Software", writable: true)
            ?? throw new InvalidOperationException("Windows audio's account has no registry loaded");
        foreach (var key in keys)
        {
            if (key.Length == 0 || key.Contains('\\') || Never.Contains(key)) continue;
            using var src = Microsoft.Win32.Registry.Users.OpenSubKey($@"{userSid}\Software\{key}");
            if (src == null) continue;
            target.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
            using var dst = target.CreateSubKey(key);
            Copy(src, dst, 0);
            done.Add(key);
        }
        return done;
    }

    static void Copy(Microsoft.Win32.RegistryKey src, Microsoft.Win32.RegistryKey dst, int depth)
    {
        if (depth > 8) return;
        foreach (var name in src.GetValueNames())
            dst.SetValue(name, src.GetValue(name, null, Microsoft.Win32.RegistryValueOptions.DoNotExpandEnvironmentNames)!, src.GetValueKind(name));
        foreach (var sub in src.GetSubKeyNames())
        {
            using var s = src.OpenSubKey(sub);
            if (s == null) continue;
            using var d = dst.CreateSubKey(sub);
            Copy(s, d, depth + 1);
        }
    }
}
