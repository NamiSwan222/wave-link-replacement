using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.ServiceProcess;
using Microsoft.Win32;

namespace WaveFix;

/// <summary>
/// One-click first-time setup. The same WaveFix.exe runs in three roles:
///   normal app      -> shows progress, starts the admin helper with one UAC prompt
///   --setup         -> admin helper: installs WaveFix's audio engine + RNNoise, attaches, restarts audio
///   --system-attach -> runs briefly as SYSTEM (the owner of the mic's effect settings) to write them
/// Progress goes to a log file as lines like "STEP 2 DONE message", which the app reads.
/// Every download is checked against a pinned SHA-256 before it's used.
/// With --migrate (people who set WaveFix up on Equalizer APO before it had its own engine), the
/// same run also moves their plugins, takes Equalizer APO off the mic and uninstalls it.
/// </summary>
/// <summary>One row of the setup checklist.</summary>
public sealed class SetupStepRow : Observable
{
    public string Title { get; }
    public SetupStepRow(string title) => Title = title;

    string _state = "WAIT";
    public string State
    {
        get => _state;
        set { if (Set(ref _state, value)) { Raise(nameof(Glyph)); Raise(nameof(Color)); } }
    }

    string _message = "";
    public string Message { get => _message; set => Set(ref _message, value); }

    public string Glyph => _state switch { "RUN" => "", "DONE" or "SKIP" => "", "FAIL" => "", _ => "" };
    public string Color => _state switch { "RUN" => "#D5DFE5", "DONE" or "SKIP" => "#22C55E", "FAIL" => "#EF4444", _ => "#737D86" };
}

public static class Setup
{
    // Pinned download. To update a version, change the URL and its SHA-256 together.
    const string RnnoiseUrl = "https://github.com/werman/noise-suppression-for-voice/releases/download/v1.10/win-rnnoise.zip";
    const string RnnoiseSha256 = "E4DCC186102850F8DCEBEB766AD1BF34C24F6280BD614EF84B72DAE4783FC517";
    const string RnnoiseEntry = "win-rnnoise/vst/rnnoise_mono.dll";
    const string RnnoiseDllSha256 = "7DEBDFC4843461C47B23AC7A736B4663FE581643563AE764CDE395E006004080";
    public const string RnnoiseReleasePage = "https://github.com/werman/noise-suppression-for-voice/releases/tag/v1.10";

    /// <summary>The last setup run's log, kept so it can be copied and sent for help.</summary>
    public static string LastLogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WaveFix", "setup.log");

    const string TaskName = "WaveFix Setup";

    /// <summary>Switching an Equalizer APO setup (WaveFix 0.8.0 and older) to WaveFix's engine.</summary>
    public static bool Migrate { get; set; }

    public static string[] StepTitles => Migrate
        ? new[] { "Install the WaveFix audio engine", "Move noise removal and your plugins", "Switch your mic and remove Equalizer APO", "Restart Windows audio" }
        : new[] { "Install the WaveFix audio engine", "Add the noise removal plugin", "Connect the engine to your mic", "Restart Windows audio" };

    static string WorkDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WaveFix", "Setup");
    static string NoisePlugin => WaveFixEngine.NoisePlugin;

    public static string GuidOf(string endpointId) => endpointId[(endpointId.LastIndexOf('.') + 1)..];

    /// <summary>What still needs doing for this mic (for the checklist and the status banner).</summary>
    public static bool[] DoneSteps(string endpointId) => new[]
    {
        WaveFixEngine.IsInstalled && !WaveFixEngine.NeedsUpdate,
        File.Exists(NoisePlugin) && !Migrate,
        WaveFixEngine.IsAttached(endpointId) && !EqualizerApo.IsOnMic(endpointId) && !WaveFixEngine.HasJunk(endpointId),
        false,
    };

    public static bool IsComplete(string endpointId) => DoneSteps(endpointId).Take(3).All(d => d);

    // ======================= Normal app: start the helper =======================

    /// <summary>Starts the admin helper (one UAC prompt) and reports "STEP n STATE message" lines.</summary>
    public static async Task<bool> RunAsync(string endpointId, IProgress<(int step, string state, string message)> progress, string? localPlugin = null,
        IReadOnlyList<string>? pluginsToMove = null, CancellationToken ct = default)
    {
        var log = LastLogPath;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "");
        var args = $"--setup {GuidOf(endpointId)} \"{log}\"" + (Migrate ? " --migrate" : "");
        if (pluginsToMove is { Count: > 0 })
        {
            // Plugins from the old shared folder, copied into Program Files by the admin helper.
            var list = Path.Combine(Path.GetDirectoryName(log)!, "plugins-to-move.txt");
            File.WriteAllLines(list, pluginsToMove);
            args += $" --plugins \"{list}\"";
        }
        if (localPlugin != null) args += $" \"{localPlugin}\"";
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, args)
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
        }
        catch (System.ComponentModel.Win32Exception) // UAC "No"
        {
            progress.Report((0, "FAIL", "Windows permission was declined, so nothing was changed. Click Set it up for me to try again."));
            return false;
        }
        if (p == null) return false;

        int seen = 0; bool ok = false;
        while (true)
        {
            bool exited = p.HasExited;
            string[] lines;
            try { using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); lines = new StreamReader(fs).ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries); }
            catch { lines = Array.Empty<string>(); }
            for (; seen < lines.Length; seen++)
            {
                var parts = lines[seen].Trim().Split(' ', 4);
                if (parts.Length >= 3 && parts[0] == "STEP" && int.TryParse(parts[1], out var n))
                    progress.Report((n, parts[2], parts.Length > 3 ? parts[3] : ""));
                if (lines[seen].StartsWith("RESULT OK")) ok = true;
            }
            if (exited) break;
            await Task.Delay(400, ct);
        }
        return ok; // the log stays at LastLogPath for "Copy details"
    }

    // ======================= Admin helper (--setup) =======================

    static StreamWriter? _log;
    static void Log(string line) { _log?.WriteLine(line); _log?.Flush(); }
    static void Step(int n, string state, string msg = "") => Log($"STEP {n} {state} {msg}".TrimEnd());

    public static int RunElevated(string micGuid, string logPath, string? localPlugin = null, string? pluginList = null)
    {
        using var w = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        _log = w;
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("The setup helper needs administrator rights.");
            Directory.CreateDirectory(WorkDir);
            Log($"LOG WaveFix {Updater.Current} setup, Windows {Environment.OSVersion.Version}, mic {micGuid}, migrate: {Migrate}, local plugin: {localPlugin ?? "none"}");
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan }; // our own watchdogs handle stalls
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"WaveFix-Setup/{Updater.Current}");
            bool changed = false;
            var guid = micGuid.Trim('{', '}');

            // 1. WaveFix's audio engine
            if (WaveFixEngine.IsInstalled && !WaveFixEngine.NeedsUpdate) Step(0, "SKIP", "Already installed");
            else
            {
                Step(0, "RUN", WaveFixEngine.IsInstalled ? "Updating the WaveFix audio engine…" : "Installing the WaveFix audio engine…");
                WaveFixEngine.Install();
                if (!WaveFixEngine.IsInstalled) throw new InvalidOperationException("Windows didn't accept the audio engine's registration.");
                Step(0, "DONE", "Installed");
                changed = true;
            }

            // 2. RNNoise (and, when switching, the user's own plugins) into Program Files\WaveFix\Plugins
            if (File.Exists(NoisePlugin) && pluginList == null) Step(1, "SKIP", "Already there");
            else
            {
                if (!File.Exists(NoisePlugin))
                {
                    if (localPlugin != null) { Step(1, "RUN", "Checking the file you picked…"); InstallNoisePlugin(localPlugin); }
                    else if (EqualizerApo.NoisePlugin is { } old && File.Exists(old) && TryInstallNoisePlugin(old))
                        Log("LOG reused the noise removal plugin from Equalizer APO's folder");
                    else
                    {
                        Step(1, "RUN", "Downloading the noise removal plugin…");
                        InstallNoisePlugin(Download(http, RnnoiseUrl, RnnoiseSha256, "win-rnnoise.zip", 1, "Downloading the noise removal plugin"));
                    }
                }
                if (pluginList != null && File.Exists(pluginList))
                {
                    Step(1, "RUN", "Moving your plugins…");
                    MovePlugins(File.ReadAllLines(pluginList));
                }
                Step(1, "DONE", pluginList != null ? "Moved" : "Added");
                changed = true;
            }

            // 3. Attach to the mic's endpoint effects (taking Equalizer APO off when switching)
            // Also redone when the mic's settings hold junk (e.g. "!KEY" from an Equalizer APO backup),
            // which stops Windows from running any of the mic's effects.
            bool attached() => WaveFixEngine.IsAttached(guid) && !EqualizerApo.IsOnMic("x.{" + guid + "}") && !WaveFixEngine.HasJunk(guid);
            if (attached()) Step(2, "SKIP", "Already connected");
            else
            {
                Step(2, "RUN", Migrate ? "Switching your mic to WaveFix's engine…" : "Connecting the engine to your mic…");
                // Whatever the app thought: if Equalizer APO is on this mic, it comes off first.
                bool eapoOnMic = EqualizerApo.IsOnMic("x.{" + guid + "}");
                if (eapoOnMic && !Migrate) Log("LOG Equalizer APO is on this mic: taking it off");
                WaveFixEngine.BackupMic(guid, fromEqualizerApo: eapoOnMic);
                var result = RunAsSystem($"--system-attach {{{guid}}} \"{logPath}\"" + (eapoOnMic ? " --migrate" : ""));
                if (!attached())
                {
                    Log($"LOG mic settings now: {DescribeMic(guid)}");
                    Log($"LOG engine attached: {WaveFixEngine.IsAttached(guid)}, Equalizer APO still on mic: {EqualizerApo.IsOnMic("x.{" + guid + "}")}");
                    throw new InvalidOperationException(result.StartsWith("FAIL") ? result[5..] : "Windows didn't accept the mic setting.");
                }
                changed = true;
                if ((Migrate || eapoOnMic) && EqualizerApo.Installed)
                {
                    if (EqualizerApo.UsedElsewhere(guid))
                        Log("LOG Equalizer APO is still used by another device, so it was left installed");
                    else
                    {
                        Step(2, "RUN", "Removing Equalizer APO…");
                        EqualizerApo.Uninstall(m => Log($"LOG {m}"));
                    }
                }
                Step(2, "DONE", Migrate || eapoOnMic ? (EqualizerApo.Installed ? "Switched (Equalizer APO kept for your other devices)" : "Switched") : "Connected");
            }

            // 4. Restart Windows Audio (only if something changed)
            if (!changed) Step(3, "SKIP", "Not needed");
            else
            {
                Step(3, "RUN", "Restarting Windows audio (sound drops for a few seconds)…");
                Step(3, "DONE", RestartAudio() ? "Audio is back" : "Windows audio is still starting; give it a moment");
            }
            Log("RESULT OK");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"LOG {ex}");
            Log($"STEP -1 FAIL {ex.Message}");
            Log("RESULT FAIL");
            return 1;
        }
        finally { _log = null; try { Directory.Delete(WorkDir, true); } catch { } }
    }

    /// <summary>Copies plugins from the old shared folder into Program Files\WaveFix\Plugins (same file names).</summary>
    static void MovePlugins(IEnumerable<string> sources)
    {
        var oldFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "WaveFix", "Plugins");
        Directory.CreateDirectory(WaveFixEngine.PluginDir);
        foreach (var src in sources.Where(l => l.Length > 0))
        {
            var full = Path.GetFullPath(src);
            // Only files from WaveFix's own old plugin folder, and only real 64-bit VST2 plugins.
            if (!full.StartsWith(oldFolder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(full))
            { Log($"LOG skipped plugin {src}"); continue; }
            if (PluginStore.Validate(full) is { } problem) { Log($"LOG skipped plugin {src}: {problem}"); continue; }
            File.Copy(full, Path.Combine(WaveFixEngine.PluginDir, Path.GetFileName(full)), overwrite: true);
            Log($"LOG moved plugin {Path.GetFileName(full)}");
        }
    }

    /// <summary>
    /// Downloads with live progress, a stall watchdog (no data for 30 s = drop and retry) and up to
    /// three tries, then checks the SHA-256. HttpClient.Timeout doesn't cover reading the body once
    /// headers arrived, so without the watchdog a stalled connection would hang setup forever.
    /// </summary>
    static string Download(HttpClient http, string url, string sha256, string fileName, int step, string label)
    {
        var path = Path.Combine(WorkDir, fileName); // admin-only folder: can't be swapped by other users
        Exception? last = null;
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                Task.Run(() => DownloadOnce(http, url, path, step, label, attempt)).GetAwaiter().GetResult();
                last = null;
                break;
            }
            catch (Exception ex)
            {
                last = ex;
                Log($"LOG download try {attempt} failed: {ex.GetType().Name}: {ex.Message}");
                if (attempt < 3) { Step(step, "RUN", $"Connection trouble, trying again ({attempt + 1} of 3)…"); Thread.Sleep(2000 * attempt); }
            }
        }
        if (last != null)
            throw new InvalidOperationException($"Couldn't download {label.ToLowerInvariant()}: {Friendly(last)}");

        string actual;
        using (var fs = File.OpenRead(path)) actual = Convert.ToHexString(SHA256.HashData(fs));
        if (!actual.Equals(sha256, StringComparison.OrdinalIgnoreCase))
        {
            File.Delete(path);
            throw new InvalidOperationException($"{fileName} didn't match its expected fingerprint, so it wasn't used.");
        }
        return path;
    }

    static async Task DownloadOnce(HttpClient http, string url, string path, int step, string label, int attempt)
    {
        using var overall = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(overall.Token);
        stall.CancelAfter(TimeSpan.FromSeconds(30));
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, stall.Token);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        await using var src = await resp.Content.ReadAsStreamAsync(stall.Token);
        await using var dst = File.Create(path);
        var buf = new byte[1 << 16];
        long done = 0; var lastReport = DateTime.MinValue;
        string tryText = attempt > 1 ? $" (try {attempt} of 3)" : "";
        while (true)
        {
            stall.CancelAfter(TimeSpan.FromSeconds(30)); // reset the watchdog for every chunk
            int n;
            try { n = await src.ReadAsync(buf, stall.Token); }
            catch (OperationCanceledException) when (!overall.IsCancellationRequested)
            { throw new System.TimeoutException("the download stopped receiving data for 30 seconds"); }
            if (n == 0) break;
            await dst.WriteAsync(buf.AsMemory(0, n), overall.Token);
            done += n;
            if (DateTime.Now - lastReport > TimeSpan.FromMilliseconds(700))
            {
                lastReport = DateTime.Now;
                Step(step, "RUN", total > 0
                    ? $"{label}… {done / 1048576.0:0.0} of {total / 1048576.0:0.0} MB{tryText}"
                    : $"{label}… {done / 1048576.0:0.0} MB{tryText}");
            }
        }
        if (total > 0 && done != total) throw new IOException($"the download ended early ({done} of {total} bytes)");
    }

    static string Friendly(Exception ex) => ex switch
    {
        System.TimeoutException t => t.Message + ". Your internet connection, a VPN or antivirus may be interrupting it",
        HttpRequestException h when h.StatusCode != null => $"the server answered {(int)h.StatusCode} {h.StatusCode}",
        HttpRequestException => "couldn't reach the website. Check your internet connection, VPN or firewall",
        TaskCanceledException => "it took too long",
        _ => ex.Message,
    };

    /// <summary>
    /// Puts rnnoise_mono.dll in place from a zip or dll (downloaded or user-picked). Whatever the
    /// source, the DLL itself must match its pinned SHA-256.
    /// </summary>
    static void InstallNoisePlugin(string source)
    {
        var staged = Path.Combine(WorkDir, "rnnoise_mono.dll");
        if (source.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            var copy = Path.Combine(WorkDir, "picked.zip");
            if (!string.Equals(source, copy, StringComparison.OrdinalIgnoreCase)) File.Copy(source, copy, true);
            using var archive = ZipFile.OpenRead(copy);
            var entry = archive.GetEntry(RnnoiseEntry)
                        ?? archive.Entries.FirstOrDefault(e => e.FullName.Replace('\\', '/').EndsWith("/vst/rnnoise_mono.dll", StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException("That zip doesn't contain the noise removal plugin (vst/rnnoise_mono.dll). Use win-rnnoise.zip from the RNNoise v1.10 release.");
            entry.ExtractToFile(staged, overwrite: true);
        }
        else File.Copy(source, staged, true); // copy first so the checked file is the one we install

        string actual;
        using (var fs = File.OpenRead(staged)) actual = Convert.ToHexString(SHA256.HashData(fs));
        if (!actual.Equals(RnnoiseDllSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("That plugin file isn't the expected RNNoise v1.10 version, so it wasn't used.");

        Directory.CreateDirectory(Path.GetDirectoryName(NoisePlugin)!);
        try { File.Copy(staged, NoisePlugin, overwrite: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException($"Couldn't copy the plugin into place ({ex.Message}). Antivirus may be blocking it."); }
    }

    static bool TryInstallNoisePlugin(string source)
    {
        try { InstallNoisePlugin(source); return true; }
        catch (Exception ex) { Log($"LOG couldn't reuse {source}: {ex.Message}"); return false; }
    }

    /// <summary>Runs this exe once as SYSTEM through a temporary scheduled task, then deletes the task.</summary>
    /// <summary>Where the SYSTEM step reports "OK" or "FAIL reason" (admin-only folder).</summary>
    static string SystemResultPath => Path.Combine(WorkDir, "system-result.txt");

    /// <summary>
    /// Runs the SYSTEM step and waits for its own result file. The task's state alone isn't enough:
    /// it can still be queued a second or two after Run (slow PC, or the first start of a new
    /// WaveFix version under SYSTEM), and deleting it then means the step never runs.
    /// </summary>
    static string RunAsSystem(string args)
    {
        Directory.CreateDirectory(WorkDir);
        try { File.Delete(SystemResultPath); } catch { }
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't available.");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        dynamic folder = svc.GetFolder("\\");
        dynamic def = svc.NewTask(0);
        def.Settings.Enabled = true;
        def.Settings.Hidden = true;
        def.Settings.ExecutionTimeLimit = "PT2M";
        def.Principal.RunLevel = 1; // highest
        dynamic action = def.Actions.Create(0); // exec
        action.Path = Environment.ProcessPath!;
        action.Arguments = args + $" --result \"{SystemResultPath}\"";
        // 6 = create or update, 5 = run as service account (SYSTEM)
        dynamic task = folder.RegisterTaskDefinition(TaskName, def, 6, "SYSTEM", null, 5);
        try
        {
            task.Run(null);
            var started = DateTime.Now;
            int lastState = -1;
            while (DateTime.Now - started < TimeSpan.FromSeconds(90))
            {
                if (File.Exists(SystemResultPath))
                {
                    string result;
                    try { result = File.ReadAllText(SystemResultPath).Trim(); } catch { Thread.Sleep(200); continue; }
                    if (result.Length == 0) { Thread.Sleep(200); continue; }
                    Log($"LOG SYSTEM step result after {(DateTime.Now - started).TotalSeconds:0.0} s: {result}");
                    return result;
                }
                int state = -1;
                try { state = (int)task.State; } catch { }
                if (state != lastState) { Log($"LOG SYSTEM task state {state} after {(DateTime.Now - started).TotalSeconds:0.0} s"); lastState = state; }
                Thread.Sleep(250);
            }
            string last = "";
            try { last = $" (task state {(int)task.State}, last result 0x{(int)task.LastTaskResult:X8})"; } catch { }
            Log($"LOG SYSTEM step didn't report within 90 s{last}");
            return "FAIL The step that changes the mic's settings didn't run" + last;
        }
        finally { try { folder.DeleteTask(TaskName, 0); } catch { } }
    }

    /// <summary>What the mic's effect settings hold right now (for the setup log when something fails).</summary>
    static string DescribeMic(string guid, bool render = false)
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var fx = hklm.OpenSubKey(WaveFixEngine.FxPath(guid, render));
            if (fx == null) return "no FxProperties key";
            return string.Join("; ", fx.GetValueNames().Where(n => n.StartsWith("{d04e05a6", StringComparison.OrdinalIgnoreCase) || n.StartsWith("{d3993a3f", StringComparison.OrdinalIgnoreCase))
                .Select(n => $"{n}={(fx.GetValue(n) is string[] a ? "[" + string.Join(", ", a) + "]" : fx.GetValue(n))}"));
        }
        catch (Exception ex) { return "couldn't read: " + ex.Message; }
    }

    // ======================= Undo (WaveFix engine) =======================

    /// <summary>Starts the admin helper that takes the engine off this mic (one UAC prompt).</summary>
    public static async Task<bool> UndoAsync(string endpointId)
    {
        var log = LastLogPath;
        Directory.CreateDirectory(Path.GetDirectoryName(log)!);
        File.WriteAllText(log, "");
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--setup-undo {GuidOf(endpointId)} \"{log}\"")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // UAC "No"
    }

    /// <summary>Admin helper: puts the mic's original effect settings back and restarts audio.</summary>
    public static int RunUndoElevated(string micGuid, string logPath)
    {
        using var w = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        _log = w;
        try
        {
            var guid = micGuid.Trim('{', '}');
            Log($"LOG WaveFix {Updater.Current} undo, mic {guid}");
            var result = RunAsSystem($"--system-attach {{{guid}}} \"{logPath}\" --undo");
            if (WaveFixEngine.IsAttached(guid))
            {
                Log($"LOG mic settings now: {DescribeMic(guid)}");
                throw new InvalidOperationException(result.StartsWith("FAIL") ? result[5..] : "Windows didn't accept the change.");
            }
            WaveFixEngine.ForgetBackup(guid);
            RestartAudio();
            Log("RESULT OK");
            return 0;
        }
        catch (Exception ex) { Log($"LOG {ex}"); Log("RESULT FAIL"); return 1; }
        finally { _log = null; }
    }

    // ======================= Admin helper: plugins in the protected folder =======================

    /// <summary>
    /// Copies a plugin into Program Files\WaveFix\Plugins (admin-only, so nothing else can swap it
    /// for other code running inside Windows audio). Returns the installed path, or null if declined.
    /// </summary>
    /// <summary>What the plugin check (run as Windows audio's account) found: ok, silent, crash, timeout, refused or skipped.</summary>
    public sealed record PluginCheck(string Result, string? Detail);

    public static async Task<string?> InstallPluginElevated(string source, string dest, PluginRegistration.Job? registration = null, Action<PluginCheck>? checkedAs = null)
    {
        var log = Path.Combine(Path.GetTempPath(), $"wavefix-plugin-{Guid.NewGuid():N}.log");
        // The helper may run as another (admin) account, so it's told whose data to copy (a job file).
        string? jobFile = null, reg = "";
        if (registration is { IsEmpty: false })
        {
            jobFile = Path.Combine(Path.GetTempPath(), $"wavefix-plugin-{Guid.NewGuid():N}.json");
            File.WriteAllText(jobFile, System.Text.Json.JsonSerializer.Serialize(registration));
            reg = $" \"{jobFile}\"";
        }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--plugin-install \"{source}\" \"{dest}\" \"{log}\"{reg}")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return null;
            await p.WaitForExitAsync();
            if (p.ExitCode != 0) throw new InvalidOperationException(File.Exists(log) ? File.ReadAllText(log).Trim() : "the copy failed");
            try
            {
                if (File.Exists(log + ".check") && System.Text.Json.JsonSerializer.Deserialize<PluginCheck>(File.ReadAllText(log + ".check")) is { } c)
                    checkedAs?.Invoke(c);
            }
            catch { }
            return dest;
        }
        catch (System.ComponentModel.Win32Exception) { return null; } // UAC "No"
        finally
        {
            try { File.Delete(log); } catch { }
            try { File.Delete(log + ".check"); } catch { }
            if (jobFile != null) try { File.Delete(jobFile); } catch { }
        }
    }

    public static int PluginInstall(string source, string dest, string logPath, string? jobFile = null)
    {
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("needs administrator rights");
            var full = Path.GetFullPath(dest);
            if (!full.StartsWith(WaveFixEngine.PluginDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("plugins can only go in WaveFix's plugin folder");
            if (PluginStore.Validate(source) is { } problem) throw new InvalidOperationException(problem);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (!File.Exists(full) || !File.ReadAllBytes(full).AsSpan().SequenceEqual(File.ReadAllBytes(source)))
                File.Copy(source, full, overwrite: true);
            // Its registration (license, settings) for Windows audio's account. A failure here
            // doesn't undo the copy: the plugin may not need it.
            if (!string.IsNullOrEmpty(jobFile) && File.Exists(jobFile))
                try
                {
                    var job = System.Text.Json.JsonSerializer.Deserialize<PluginRegistration.Job>(File.ReadAllText(jobFile));
                    if (job != null) PluginRegistration.CopyToAudioAccount(job);
                }
                catch (Exception ex) { try { File.WriteAllText(logPath, $"registration not copied: {ex.Message}"); } catch { } }
            // Try it the way Windows audio will run it, so a plugin that crashes there (which would
            // stop all sound) or goes silent is caught now.
            try { File.WriteAllText(logPath + ".check", System.Text.Json.JsonSerializer.Serialize(CheckAsAudioAccount(full))); } catch { }
            return 0;
        }
        catch (Exception ex) { try { File.WriteAllText(logPath, ex.Message); } catch { } return 1; }
    }

    /// <summary>
    /// Admin helper: runs the engine's plugin check (rundll32 &lt;engine&gt;,CheckPlugin) as LOCAL
    /// SERVICE through a temporary scheduled task, and waits up to 45 s for its result.
    /// </summary>
    static PluginCheck CheckAsAudioAccount(string plugin)
    {
        if (WaveFixEngine.RegisteredPath is not { } engine || !File.Exists(engine)) return new PluginCheck("skipped", "the audio engine isn't installed yet");
        // An older engine has no check in it (every plugin would look like it crashed).
        if (WaveFixEngine.NeedsUpdate) return new PluginCheck("skipped", "the audio engine needs updating first");
        // The status folder is the one place both this helper and Windows audio's account can write.
        var result = Path.Combine(WaveFixEngine.DataDir, "status", $"check-{Guid.NewGuid():N}.json");
        var type = Type.GetTypeFromProgID("Schedule.Service") ?? throw new InvalidOperationException("Task Scheduler isn't available.");
        dynamic svc = Activator.CreateInstance(type)!;
        svc.Connect();
        dynamic folder = svc.GetFolder("\\");
        dynamic def = svc.NewTask(0);
        def.Settings.Enabled = true;
        def.Settings.Hidden = true;
        def.Settings.ExecutionTimeLimit = "PT1M";
        dynamic action = def.Actions.Create(0);
        action.Path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "rundll32.exe");
        action.Arguments = $"\"{engine}\",CheckPlugin \"{plugin}\" \"{result}\"";
        const string name = "WaveFix Plugin Check";
        // 6 = create or update, 5 = run as a service account (LOCAL SERVICE)
        dynamic task = folder.RegisterTaskDefinition(name, def, 6, "NT AUTHORITY\\LOCALSERVICE", null, 5);
        try
        {
            task.Run(null);
            var started = DateTime.Now;
            while (DateTime.Now - started < TimeSpan.FromSeconds(45))
            {
                Thread.Sleep(250);
                if (File.Exists(result))
                {
                    try
                    {
                        var j = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(result));
                        var r = j?["result"]?.GetValue<string>() ?? "crash";
                        string? detail = j?["detail"]?.GetValue<string>() ?? (j?["out_db"] is { } o ? $"{o.GetValue<double>():0.0} dB out" : null);
                        return new PluginCheck(r, detail);
                    }
                    catch { continue; } // still being written
                }
                int state = 0;
                try { state = (int)task.State; } catch { }
                // 3 = ready again: it ended without a result, so the plugin took the check down.
                if (state == 3 && DateTime.Now - started > TimeSpan.FromSeconds(2))
                {
                    Thread.Sleep(500);
                    if (!File.Exists(result)) return new PluginCheck("crash", null);
                }
            }
            return new PluginCheck("timeout", null);
        }
        finally
        {
            try { task.Stop(0); } catch { }
            try { folder.DeleteTask(name, 0); } catch { }
            try { File.Delete(result); } catch { }
        }
    }

    /// <summary>Restarts Windows Audio. False if it's still starting after 90 s (not an error: it gets there).</summary>
    static bool RestartAudio()
    {
        using var sc = new ServiceController("Audiosrv");
        try { if (sc.Status != ServiceControllerStatus.Stopped) { sc.Stop(); sc.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(12)); } }
        catch (System.ServiceProcess.TimeoutException)
        {
            // Sometimes Windows Audio hangs while stopping: end its process and carry on.
            using var q = new System.Management.ManagementObjectSearcher("SELECT ProcessId FROM Win32_Service WHERE Name='Audiosrv'");
            foreach (System.Management.ManagementObject o in q.Get())
                if (Convert.ToInt32(o["ProcessId"]) is int pid and > 0) try { Process.GetProcessById(pid).Kill(); } catch { }
            Thread.Sleep(2000);
        }
        sc.Refresh();
        if (sc.Status == ServiceControllerStatus.Running) return true;
        if (sc.Status != ServiceControllerStatus.StartPending) sc.Start();
        // Some PCs take a while to bring audio back (many devices, slow drivers): wait up to 90 s.
        try { sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(90)); return true; }
        catch (System.ServiceProcess.TimeoutException) { Log("LOG Windows Audio was still starting after 90 s"); return false; }
    }

    // ======================= Headphones (--setup-headphones) =======================

    /// <summary>
    /// Puts WaveFix's engine on an output device (or takes it off), one UAC prompt: the whole
    /// device's chain, plus one engine per app stream for per-app plugins. Returns null when it
    /// worked, else what went wrong.
    /// </summary>
    public static async Task<string?> HeadphonesAsync(string endpointId, bool undo)
    {
        var log = LastLogPath;
        try { Directory.CreateDirectory(Path.GetDirectoryName(log)!); File.WriteAllText(log, ""); } catch { }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--setup-headphones {GuidOf(endpointId)} \"{log}\"" + (undo ? " --undo" : ""))
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return "it didn't start";
            await p.WaitForExitAsync();
            if (p.ExitCode == 0) return null;
            string text = "";
            try { using var fs = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite); text = new StreamReader(fs).ReadToEnd(); } catch { }
            var fail = text.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith("STEP -1 FAIL "));
            return fail?["STEP -1 FAIL ".Length..] ?? "something went wrong (see Copy details on the Setup page)";
        }
        catch (System.ComponentModel.Win32Exception) { return "Windows permission was declined, so nothing was changed."; }
    }

    /// <summary>Admin helper: engine installed or updated, put on (or taken off) the output device, audio restarted.</summary>
    public static int RunHeadphonesElevated(string deviceGuid, string logPath, bool undo)
    {
        using var w = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        _log = w;
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new InvalidOperationException("The setup helper needs administrator rights.");
            Directory.CreateDirectory(WorkDir);
            var guid = deviceGuid.Trim('{', '}');
            Log($"LOG WaveFix {Updater.Current} headphones {(undo ? "undo" : "setup")}, device {guid}");
            if (undo)
            {
                var result = RunAsSystem($"--system-attach {{{guid}}} \"{logPath}\" --undo --render");
                if (WaveFixEngine.AttachedHeadphones().Any(g => g.Trim('{', '}').Equals(guid, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException(result.StartsWith("FAIL") ? result[5..] : "Windows didn't accept the change.");
                WaveFixEngine.ForgetBackup(guid);
            }
            else
            {
                if (!WaveFixEngine.IsInstalled || WaveFixEngine.NeedsUpdate)
                {
                    Log("LOG installing or updating the audio engine");
                    WaveFixEngine.Install();
                    if (!WaveFixEngine.IsInstalled) throw new InvalidOperationException("Windows didn't accept the audio engine's registration.");
                }
                // Always (re)applied: cheap, and it brings an older attach up to date.
                {
                    WaveFixEngine.BackupMic(guid, render: true);
                    var result = RunAsSystem($"--system-attach {{{guid}}} \"{logPath}\" --render");
                    if (!WaveFixEngine.IsAttached(guid, render: true))
                    {
                        Log($"LOG device settings now: {DescribeMic(guid, render: true)}");
                        throw new InvalidOperationException(result.StartsWith("FAIL") ? result[5..] : "Windows didn't accept the device setting.");
                    }
                }
            }
            Log(RestartAudio() ? "LOG audio is back" : "LOG Windows audio is still starting");
            Log("RESULT OK");
            return 0;
        }
        catch (Exception ex)
        {
            Log($"LOG {ex}");
            Log($"STEP -1 FAIL {ex.Message}");
            Log("RESULT FAIL");
            return 1;
        }
        finally { _log = null; try { Directory.Delete(WorkDir, true); } catch { } }
    }

    // ======================= SYSTEM step (--system-attach) =======================

    /// <summary>
    /// Puts WaveFix's engine in the mic's endpoint effects (applied to every stream, including the
    /// raw mode Discord uses), or takes it off (undo). When switching from Equalizer APO, takes that
    /// off first. The key belongs to SYSTEM: grant write access, change, restore exactly.
    /// </summary>
    public static int SystemAttach(string guid, string logPath, bool undo = false, bool migrate = false, string? resultPath = null, bool render = false)
    {
        StreamWriter? w = null;
        try { w = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true }; } catch { }
        void Say(string line) { try { w?.WriteLine(line); } catch { } }
        void Result(string r) { if (resultPath != null) try { File.WriteAllText(resultPath, r); } catch { } }
        Say($"LOG SYSTEM step started as {WindowsIdentity.GetCurrent().Name} ({(undo ? "undo" : migrate ? "switch" : "attach")})");
        try
        {
            if (guid == "ALL" && undo)
            {
                // Removing WaveFix: every mic that has the engine gets its original effects back.
                foreach (var g in WaveFixEngine.AttachedMics())
                {
                    EditMicFx(g, wk => WaveFixEngine.Detach(wk, g));
                    Say($"LOG SYSTEM: engine taken off {g}");
                }
                foreach (var g in WaveFixEngine.AttachedHeadphones())
                {
                    EditMicFx(g, wk => WaveFixEngine.Detach(wk, g, render: true), render: true);
                    Say($"LOG SYSTEM: engine taken off output {g}");
                }
            }
            else
                EditMicFx(guid, wk =>
                {
                    if (undo) WaveFixEngine.Detach(wk, guid, render);
                    else
                    {
                        if (migrate && !render) EqualizerApo.RemoveFromMic(wk, guid);
                        WaveFixEngine.Attach(wk, render);
                    }
                }, render);
            Say(undo ? "LOG SYSTEM detach done" : "LOG SYSTEM attach done");
            Result("OK");
            return 0;
        }
        catch (Exception ex)
        {
            Say($"LOG SYSTEM step failed: {ex}");
            Result($"FAIL {ex.Message}");
            return 1;
        }
        finally { w?.Dispose(); }
    }

    /// <summary>
    /// SYSTEM: opens a mic's effect settings (owned by SYSTEM), grants itself write access, runs
    /// <paramref name="edit"/>, and puts the key's permissions back exactly as they were.
    /// </summary>
    static void EditMicFx(string guid, Action<RegistryKey> edit, bool render = false)
    {
        var path = WaveFixEngine.FxPath(guid, render);
        using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var check = RegistryKeyPermissionCheck.ReadWriteSubTree;
        RegistryKey? key = hklm.OpenSubKey(path, check, RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
        if (key == null)
        {
            // Some mics have no FxProperties yet: create it (SYSTEM can).
            using var parent = hklm.OpenSubKey(Path.GetDirectoryName(path)!, check, RegistryRights.CreateSubKey | RegistryRights.ReadKey);
            parent?.CreateSubKey("FxProperties")?.Dispose();
            key = hklm.OpenSubKey(path, check, RegistryRights.ReadPermissions | RegistryRights.ChangePermissions);
        }
        if (key == null) throw new InvalidOperationException("couldn't open the mic's settings");
        using (key)
        {
            var acl = key.GetAccessControl();
            var original = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            try
            {
                acl.AddAccessRule(new RegistryAccessRule(WindowsIdentity.GetCurrent().User!, RegistryRights.SetValue | RegistryRights.QueryValues, AccessControlType.Allow));
                key.SetAccessControl(acl);
                using var wk = hklm.OpenSubKey(path, check, RegistryRights.SetValue | RegistryRights.QueryValues)
                    ?? throw new InvalidOperationException("couldn't get write access to the mic's settings");
                edit(wk);
            }
            finally
            {
                var restore = key.GetAccessControl();
                restore.SetSecurityDescriptorSddlForm(original, AccessControlSections.Access);
                key.SetAccessControl(restore);
            }
        }
    }

    // ======================= Removing the engine (uninstall, or the Setup page link) =======================

    /// <summary>Anything of the engine is on this PC (registered, files, or on a mic).</summary>
    public static bool EngineLeftovers =>
        WaveFixEngine.RegisteredPath != null || Directory.Exists(WaveFixEngine.InstallDir) || WaveFixEngine.AttachedMics().Count > 0
        || WaveFixEngine.AttachedHeadphones().Count > 0;

    /// <summary>Starts the admin helper that removes the engine everywhere (one UAC prompt).</summary>
    public static async Task<bool> RemoveEngineAsync()
    {
        var log = LastLogPath;
        try { Directory.CreateDirectory(Path.GetDirectoryName(log)!); File.WriteAllText(log, ""); } catch { }
        try
        {
            using var p = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--remove-engine \"{log}\"")
            { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            if (p == null) return false;
            await p.WaitForExitAsync();
            return p.ExitCode == 0;
        }
        catch (System.ComponentModel.Win32Exception) { return false; } // UAC "No"
    }

    /// <summary>
    /// Admin helper: takes the engine off every mic (original effects back), unregisters it,
    /// restarts Windows audio so it lets go of the DLL, and deletes WaveFix's files.
    /// </summary>
    public static int RunRemoveElevated(string logPath)
    {
        using var w = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite));
        _log = w;
        try
        {
            Log($"LOG WaveFix {Updater.Current} removing the audio engine");
            if (WaveFixEngine.AttachedMics().Count > 0 || WaveFixEngine.AttachedHeadphones().Count > 0)
            {
                var result = RunAsSystem($"--system-attach ALL \"{logPath}\" --undo");
                var left = WaveFixEngine.AttachedMics().Concat(WaveFixEngine.AttachedHeadphones()).ToList();
                if (left.Count > 0) throw new InvalidOperationException($"the engine is still on {left.Count} device(s): {result}");
            }
            WaveFixEngine.Unregister(m => Log($"LOG {m}"));
            RestartAudio();
            WaveFixEngine.DeleteFiles(m => Log($"LOG {m}"));
            Log("RESULT OK");
            return 0;
        }
        catch (Exception ex) { Log($"LOG {ex}"); Log("RESULT FAIL"); return 1; }
        finally { _log = null; }
    }
}
