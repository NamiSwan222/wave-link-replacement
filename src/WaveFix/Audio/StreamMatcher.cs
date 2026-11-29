using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using NAudio.CoreAudioApi;

namespace WaveFix;

/// <summary>
/// Per-app plugins on headphones. WaveFix's engine runs once per app sound stream (before Windows
/// mixes them), but Windows doesn't tell it which app a stream is from. Each stream reports its
/// loudness every 20 ms; this listens to every app that has plugins (<see cref="AppTap"/>), finds
/// the app whose loudness moves the same way, and gives that stream the app's chain. Until then a
/// stream plays as it is (usually under a second).
/// </summary>
public sealed class StreamMatcher : IDisposable
{
    /// <summary>One app with its own plugins, as the matcher needs it.</summary>
    public sealed record AppChain(string Exe, string ChainJson);

    /// <summary>What the page shows for an app.</summary>
    public sealed record AppState(int Streams, bool Listening, string? Problem);

    readonly Timer _timer;
    readonly object _lock = new();
    string? _device;
    List<AppChain> _apps = new();
    readonly Dictionary<uint, (string Exe, AppTap Tap)> _taps = new();
    readonly Dictionary<string, string> _owner = new();       // stream id -> exe
    readonly Dictionary<string, long> _lastSeen = new();       // stream id -> Unix ms
    Dictionary<string, AppState> _state = new(StringComparer.OrdinalIgnoreCase);
    MMDeviceEnumerator? _enum;
    int _busy;

    public event Action? Changed;

    public StreamMatcher() => _timer = new Timer(_ => Tick(), null, 1000, 500);

    /// <summary>The headphones (render endpoint ID) and the apps with plugins.</summary>
    public void Update(string? deviceId, IEnumerable<AppChain> apps)
    {
        lock (_lock)
        {
            _device = deviceId;
            _apps = apps.ToList();
        }
    }

    public AppState? StateOf(string exe) { lock (_lock) return _state.GetValueOrDefault(exe); }

    static string Norm(string exe) => Path.GetFileNameWithoutExtension(exe).ToLowerInvariant();

    void Tick()
    {
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try { Step(); }
        catch (Exception ex) { ChangeLog.Write($"App plugins: {ex.Message}"); }
        finally { Volatile.Write(ref _busy, 0); }
    }

    void Step()
    {
        string? device; List<AppChain> apps;
        lock (_lock) { device = _device; apps = _apps.ToList(); }
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var wanted = apps.ToDictionary(a => Norm(a.Exe), a => a);

        // 1. Streams on these headphones that the engine reports right now.
        var streams = new List<(string Id, long Time, float[] Env)>();
        if (device != null && Directory.Exists(WaveFixEngine.StreamStatusDir))
        {
            var guid = WaveFixEngine.GuidName(device);
            foreach (var f in Directory.EnumerateFiles(WaveFixEngine.StreamStatusDir, "*.json"))
            {
                try
                {
                    // Shared for delete too: the engine replaces this file by renaming over it, and
                    // an ordinary read would make that fail (Access denied) while it's open.
                    string text;
                    using (var fs = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (var rd = new StreamReader(fs)) text = rd.ReadToEnd();
                    var j = JsonNode.Parse(text);
                    var id = j?["id"]?.GetValue<string>();
                    long time = j?["time_ms"]?.GetValue<long>() ?? 0;
                    var ep = j?["endpoint"]?.GetValue<string>() ?? "";
                    if (id == null || now - time > 3000 || WaveFixEngine.GuidName(ep) != guid) continue;
                    var env = j?["env"]?.AsArray().Select(v => v?.GetValue<float>() ?? -100f).ToArray() ?? Array.Empty<float>();
                    streams.Add((id, time, env));
                    _lastSeen[id] = now;
                }
                catch { /* being rewritten: next time */ }
            }
        }

        // 2. Listen to the apps that have plugins (each of their processes that plays sound here).
        var pids = AppPids(device, wanted.Keys);
        foreach (var (pid, (exe, tap)) in _taps.ToList())
            if (!pids.TryGetValue(pid, out var e) || e != exe) { tap.Dispose(); _taps.Remove(pid); }
        foreach (var (pid, exe) in pids)
            if (!_taps.ContainsKey(pid)) _taps[pid] = (exe, new AppTap(pid));

        // 3. Match streams nobody owns yet.
        foreach (var (id, time, env) in streams)
        {
            if (_owner.ContainsKey(id)) continue;
            string? best = null; double bestR = 0, second = 0;
            foreach (var group in _taps.Values.GroupBy(t => t.Exe))
            {
                double r = group.Max(t => Score(env, time, t.Tap.Snapshot()));
                if (r > bestR) { second = bestR; bestR = r; best = group.Key; }
                else if (r > second) second = r;
            }
            if (best != null && bestR >= 0.85 && bestR - second >= 0.05)
            {
                _owner[id] = best;
                ChangeLog.Write($"App plugins: stream {id} is {best} (match {bestR:0.00})");
            }
        }

        // 4. Each owned stream gets its app's chain (an app without plugins any more: none).
        foreach (var (id, _, _) in streams)
        {
            if (!_owner.TryGetValue(id, out var exe)) continue;
            var json = wanted.TryGetValue(exe, out var app) ? app.ChainJson : WaveFixEngine.BuildPluginConfig(Array.Empty<PluginEntry>());
            try { WaveFixEngine.WriteJson(Path.Combine(WaveFixEngine.StreamConfigDir, id + ".json"), json); } catch { }
        }

        // 5. Tidy up streams that ended.
        foreach (var (id, seen) in _lastSeen.ToList())
        {
            if (now - seen < 10_000) continue;
            _lastSeen.Remove(id);
            _owner.Remove(id);
            try { File.Delete(Path.Combine(WaveFixEngine.StreamConfigDir, id + ".json")); } catch { }
        }
        if (Directory.Exists(WaveFixEngine.StreamConfigDir))
            foreach (var f in Directory.EnumerateFiles(WaveFixEngine.StreamConfigDir, "*.json"))
                // Left by an earlier run (WaveFix or Windows audio restarted): gone after a minute.
                if (!_lastSeen.ContainsKey(Path.GetFileNameWithoutExtension(f)) && DateTime.UtcNow - File.GetLastWriteTimeUtc(f) > TimeSpan.FromMinutes(1))
                    try { File.Delete(f); } catch { }

        // 6. What the page shows.
        var live = streams.Select(s => s.Id).ToHashSet();
        var state = new Dictionary<string, AppState>(StringComparer.OrdinalIgnoreCase);
        foreach (var (exe, _) in wanted)
        {
            int count = _owner.Count(o => o.Value == exe && live.Contains(o.Key));
            var taps = _taps.Values.Where(t => t.Exe == exe).ToList();
            state[exe] = new AppState(count, taps.Count > 0, taps.Select(t => t.Tap.Error).FirstOrDefault(e => e != null));
        }
        bool changed;
        lock (_lock)
        {
            changed = state.Count != _state.Count || state.Any(kv => !_state.TryGetValue(kv.Key, out var old) || old != kv.Value);
            _state = state;
        }
        if (changed) Changed?.Invoke();
    }

    /// <summary>Processes of these apps (by .exe name) with a sound session on the device.</summary>
    Dictionary<uint, string> AppPids(string? device, ICollection<string> exes)
    {
        var result = new Dictionary<uint, string>();
        if (device == null || exes.Count == 0) return result;
        try
        {
            _enum ??= new MMDeviceEnumerator();
            using var dev = _enum.GetDevice(device);
            dev.AudioSessionManager.RefreshSessions();
            var sessions = dev.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                try
                {
                    var s = sessions[i];
                    if (s.IsSystemSoundsSession || s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) continue;
                    var pid = s.GetProcessID;
                    if (pid == 0) continue;
                    using var p = Process.GetProcessById((int)pid);
                    var exe = p.ProcessName.ToLowerInvariant();
                    if (exes.Contains(exe)) result[pid] = exe;
                }
                catch { }
            }
        }
        catch { _enum?.Dispose(); _enum = null; }
        return result;
    }

    /// <summary>
    /// How alike a stream's loudness and an app's are (Pearson correlation of the dB values), at the
    /// best time offset within ±0.4 s. 0 when either is too steady to tell (a flat tone, silence).
    /// </summary>
    public static double Score(float[] stream, long streamEndMs, (float[] Db, long[] EndMs) app)
    {
        int n = Math.Min(stream.Length, 100);
        if (n < 40 || app.Db.Length < 40) return 0;
        var s = stream[^n..];
        double best = 0;
        for (int lag = -400; lag <= 400; lag += AppTap.SlotMs)
        {
            var xs = new List<double>(n); var ys = new List<double>(n);
            for (int i = 0; i < n; i++)
            {
                long end = streamEndMs - (long)(n - 1 - i) * AppTap.SlotMs + lag;
                int j = Array.BinarySearch(app.EndMs, end);
                if (j < 0) j = ~j;
                if (j >= app.EndMs.Length || app.EndMs[j] - end > AppTap.SlotMs) continue;
                xs.Add(Math.Clamp(s[i], -80, 0));
                ys.Add(Math.Clamp(app.Db[j], -80, 0));
            }
            if (xs.Count < 40) continue;
            double r = Pearson(xs, ys);
            if (r > best) best = r;
        }
        return best;
    }

    static double Pearson(List<double> x, List<double> y)
    {
        double mx = x.Average(), my = y.Average(), sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < x.Count; i++) { double a = x[i] - mx, b = y[i] - my; sxy += a * b; sxx += a * a; syy += b * b; }
        // Too steady to tell anything apart (under about 3 dB of movement).
        if (sxx / x.Count < 9 || syy / y.Count < 9) return 0;
        return sxy / Math.Sqrt(sxx * syy);
    }

    public void Dispose()
    {
        _timer.Dispose();
        foreach (var (_, t) in _taps.Values) t.Dispose();
        _taps.Clear();
        _enum?.Dispose();
    }
}
