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
    /// <summary>What adding it found (shown once), e.g. that it was silent in Windows audio.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Notice { get; set; }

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

        var exports = Exports(bytes, pe);
        if (exports == null)
        {
            // Couldn't read the export list (unusual layout): fall back to looking for the names.
            var text = Encoding.ASCII.GetString(bytes);
            if (!text.Contains("VSTPluginMain") && !text.Contains("\0main\0"))
                return "This .dll doesn't look like a VST2 plugin.";
        }
        else if (!exports.Contains("VSTPluginMain") && !exports.Contains("main"))
            return "This .dll isn't a VST2 plugin (it's probably a helper file that comes with one).";
        return null;
    }

    /// <summary>The names a 64-bit DLL exports (from its PE export table), or null if unreadable.</summary>
    static HashSet<string>? Exports(byte[] b, int pe)
    {
        try
        {
            int opt = pe + 24;
            if (BitConverter.ToUInt16(b, opt) != 0x20B) return null;          // PE32+ only
            int sections = BitConverter.ToUInt16(b, pe + 6);
            int optSize = BitConverter.ToUInt16(b, pe + 20);
            uint expRva = BitConverter.ToUInt32(b, opt + 112);                // data directory 0: exports
            if (expRva == 0) return new HashSet<string>();
            int Offset(uint rva)
            {
                int sec = opt + optSize;
                for (int i = 0; i < sections; i++, sec += 40)
                {
                    uint va = BitConverter.ToUInt32(b, sec + 12), size = Math.Max(BitConverter.ToUInt32(b, sec + 8), BitConverter.ToUInt32(b, sec + 16));
                    if (rva >= va && rva < va + size) return (int)(rva - va + BitConverter.ToUInt32(b, sec + 20));
                }
                return -1;
            }
            int exp = Offset(expRva);
            if (exp < 0) return null;
            int count = (int)BitConverter.ToUInt32(b, exp + 24);
            int names = Offset(BitConverter.ToUInt32(b, exp + 32));
            if (names < 0 || count > 100_000) return null;
            var result = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                int at = Offset(BitConverter.ToUInt32(b, names + 4 * i));
                if (at < 0) continue;
                int end = Array.IndexOf(b, (byte)0, at);
                if (end > at) result.Add(Encoding.ASCII.GetString(b, at, end - at));
            }
            return result;
        }
        catch { return null; }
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
        // Already copied and nothing of its maker's to copy for Windows audio: no Windows prompt.
        var job = PluginRegistration.For(file);
        Setup.PluginCheck? check = null;
        if ((!File.Exists(dest) || !job.IsEmpty) && await Setup.InstallPluginElevated(file, dest, job, c => check = c) == null) return null;
        var entry = new PluginEntry { Name = name, Path = dest, Enabled = true };
        if (check != null) ChangeLog.Write($"Plugin check for {name} (as Windows audio): {check.Result}{(check.Detail != null ? ", " + check.Detail : "")}");
        switch (check?.Result)
        {
            case "crash":
            case "timeout":
                // Inside Windows audio this would stop all sound, every time the chain loads.
                throw new InvalidOperationException($"{name} {(check.Result == "crash" ? "crashed" : "stopped responding")} when WaveFix tried it the way Windows audio runs plugins, " +
                    "so it wasn't added: inside Windows audio it would stop all your sound. It may still work in other programs.");
            case "silent":
                entry.Enabled = false;
                entry.Notice = $"{name} made no sound when WaveFix tried it the way Windows audio runs plugins (it may need a license or files that Windows audio can't reach, " +
                    "or it's an instrument). It's added but switched off: turn it on to try it.";
                break;
        }
        return entry;
    }

    static bool SameFile(string a, string b)
    {
        var fa = new FileInfo(a); var fb = new FileInfo(b);
        return fa.Length == fb.Length && File.ReadAllBytes(a).AsSpan().SequenceEqual(File.ReadAllBytes(b));
    }
}

/// <summary>
/// Plugins run inside Windows audio (audiodg.exe), under its own account (LOCAL SERVICE), which
/// has its own registry and its own AppData and Documents. A plugin there can't see what it saved
/// for you, often its license: ShaperBox 3 and Kickstart 2 (registry) or Manipulator (a key file in
/// AppData) then output silence. This copies the plugin maker's registry key and folders to that
/// account: the same data, on the same PC.
/// </summary>
public static class PluginRegistration
{
    /// <summary>The account Windows audio runs plugins under.</summary>
    public const string AudioAccountSid = "S-1-5-19";
    /// <summary>Bigger folders are caches or sample libraries, not licenses: not copied.</summary>
    const long MaxFolderBytes = 64L << 20;

    /// <summary>What to copy for one plugin (the admin helper reads it from a file).</summary>
    public sealed record Job(string UserSid, List<string> Keys, List<Folder> Folders)
    {
        public bool IsEmpty => Keys.Count == 0 && Folders.Count == 0;
    }

    /// <summary>A folder of the maker's: Kind is Roaming, Local or Documents.</summary>
    public sealed record Folder(string Kind, string Path);

    static readonly HashSet<string> Never = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft", "Classes", "Clients", "Policies", "Wow6432Node", "RegisteredApplications", "AppDataLow", "WaveFix",
        "Packages", "Temp", "Programs", "CrashDumps", "Google", "Mozilla", "My Games",
    };

    static string Norm(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    /// <summary>The plugin's maker and product names (from the file's own details), normalised.</summary>
    static HashSet<string> Names(string dll)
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
                foreach (var suffix in new[] { " Inc.", " Inc", " Ltd.", " Ltd", " LLC", " GmbH", " AB", " Oy", " Limited", " Co." })
                    if (first.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) names.Add(Norm(first[..^suffix.Length]));
            }
        }
        catch { }
        names.RemoveWhere(n => n.Length < 3);
        return names;
    }

    /// <summary>
    /// A registry key or folder named after the maker: the same name, or the start of it with at
    /// least 5 letters ("Polyverse" for "Polyverse Music Inc").
    /// </summary>
    static bool Matches(string candidate, HashSet<string> names)
    {
        if (Never.Contains(candidate)) return false;
        var n = Norm(candidate);
        return n.Length >= 3 && names.Any(x => x == n || (n.Length >= 5 && x.StartsWith(n)));
    }

    /// <summary>HKCU\Software keys named after the plugin's maker or product.</summary>
    public static List<string> VendorKeys(string dll)
    {
        var names = Names(dll);
        if (names.Count == 0) return new();
        try
        {
            using var sw = Microsoft.Win32.Registry.CurrentUser.OpenSubKey("Software");
            return (sw?.GetSubKeyNames() ?? Array.Empty<string>()).Where(k => Matches(k, names)).ToList();
        }
        catch { return new(); }
    }

    /// <summary>The maker's folders in your AppData (Roaming, Local) and Documents, if small enough.</summary>
    public static List<Folder> VendorFolders(string dll)
    {
        var names = Names(dll);
        var result = new List<Folder>();
        if (names.Count == 0) return result;
        foreach (var (kind, root) in new[]
        {
            ("Roaming", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData)),
            ("Local", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)),
            ("Documents", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
        })
        {
            try
            {
                foreach (var dir in Directory.GetDirectories(root))
                {
                    if (!Matches(System.IO.Path.GetFileName(dir), names)) continue;
                    if (Size(dir) > MaxFolderBytes) { ChangeLog.Write($"Plugin data not copied (too big for a license): {dir}"); continue; }
                    result.Add(new Folder(kind, dir));
                }
            }
            catch { }
        }
        return result;
    }

    static long Size(string dir)
    {
        long total = 0;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 }))
            {
                try { total += new FileInfo(f).Length; } catch { }
                if (total > MaxFolderBytes) break;
            }
        }
        catch { }
        return total;
    }

    /// <summary>Everything to copy for this plugin, for the current user.</summary>
    public static Job For(string dll) =>
        new(System.Security.Principal.WindowsIdentity.GetCurrent().User?.Value ?? "", VendorKeys(dll), VendorFolders(dll));

    /// <summary>Windows audio's account's profile (C:\Windows\ServiceProfiles\LocalService).</summary>
    static string AudioProfile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "ServiceProfiles", "LocalService");

    /// <summary>
    /// Admin helper: copies the job's registry keys (HKEY_USERS\&lt;user&gt;\Software\&lt;key&gt;) and
    /// folders to the audio account, replacing what it had there. Folders must be in the user's own
    /// profile. Returns what was copied, for the log.
    /// </summary>
    public static List<string> CopyToAudioAccount(Job job)
    {
        var done = new List<string>();
        if (!System.Text.RegularExpressions.Regex.IsMatch(job.UserSid, @"^S-1-5-21(-\d+)+$")) throw new InvalidOperationException("not a user account");
        if (job.Keys.Count > 0)
        {
            using var target = Microsoft.Win32.Registry.Users.OpenSubKey($@"{AudioAccountSid}\Software", writable: true)
                ?? throw new InvalidOperationException("Windows audio's account has no registry loaded");
            foreach (var key in job.Keys)
            {
                if (key.Length == 0 || key.Contains('\\') || Never.Contains(key)) continue;
                using var src = Microsoft.Win32.Registry.Users.OpenSubKey($@"{job.UserSid}\Software\{key}");
                if (src == null) continue;
                target.DeleteSubKeyTree(key, throwOnMissingSubKey: false);
                using var dst = target.CreateSubKey(key);
                Copy(src, dst, 0);
                done.Add($@"HKCU\Software\{key}");
            }
        }
        if (job.Folders.Count > 0)
        {
            using var profiles = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{job.UserSid}");
            var home = profiles?.GetValue("ProfileImagePath") as string ?? throw new InvalidOperationException("couldn't find the user's profile");
            home = System.IO.Path.GetFullPath(Environment.ExpandEnvironmentVariables(home)).TrimEnd('\\') + "\\";
            foreach (var f in job.Folders)
            {
                var src = System.IO.Path.GetFullPath(f.Path);
                var name = System.IO.Path.GetFileName(src.TrimEnd('\\'));
                if (!src.StartsWith(home, StringComparison.OrdinalIgnoreCase) || Never.Contains(name) || !Directory.Exists(src)) continue;
                var root = f.Kind switch
                {
                    "Roaming" => System.IO.Path.Combine(AudioProfile, "AppData", "Roaming"),
                    "Local" => System.IO.Path.Combine(AudioProfile, "AppData", "Local"),
                    "Documents" => System.IO.Path.Combine(AudioProfile, "Documents"),
                    _ => null,
                };
                if (root == null) continue;
                CopyDir(src, System.IO.Path.Combine(root, name), 0);
                done.Add(src);
            }
        }
        return done;
    }

    static void CopyDir(string src, string dst, int depth)
    {
        if (depth > 12) return;
        Directory.CreateDirectory(dst);
        foreach (var file in Directory.GetFiles(src))
            try { File.Copy(file, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(file)), overwrite: true); } catch { }
        foreach (var dir in Directory.GetDirectories(src))
        {
            // Junctions and links stay behind (they could point anywhere).
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0) continue;
            CopyDir(dir, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(dir)), depth + 1);
        }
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
