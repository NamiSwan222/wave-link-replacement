using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace WaveFix;

/// <summary>
/// Listens to one app's own sound (Windows' process loopback, Windows 10 2004 and later) and keeps
/// its loudness every 20 ms: the same fingerprint the engine reports for each app stream, so
/// <see cref="StreamMatcher"/> can tell which stream is whose. Nothing is recorded or kept beyond
/// the last few seconds of loudness numbers.
/// </summary>
public sealed class AppTap : IDisposable
{
    public const int SlotMs = 20;
    const int Slots = 256;
    const int Rate = 48000;

    public uint Pid { get; }
    readonly float[] _db = new float[Slots];
    readonly long[] _endMs = new long[Slots];
    long _count;
    readonly object _lock = new();
    readonly Thread _thread;
    volatile bool _stop;
    public string? Error { get; private set; }

    public AppTap(uint pid)
    {
        Pid = pid;
        _thread = new Thread(Run) { IsBackground = true, Name = $"WaveFix app tap {pid}" };
        _thread.Start();
    }

    /// <summary>The last loudness values (dB, oldest first) with the time each 20 ms slot ended (Unix ms).</summary>
    public (float[] Db, long[] EndMs) Snapshot(int max = 150)
    {
        lock (_lock)
        {
            int n = (int)Math.Min(_count, Math.Min(max, Slots));
            var db = new float[n]; var end = new long[n];
            for (int k = 0; k < n; k++)
            {
                long slot = (_count - n + k) % Slots;
                db[k] = _db[slot]; end[k] = _endMs[slot];
            }
            return (db, end);
        }
    }

    void Run()
    {
        try
        {
            var client = new AudioClient(Activate(Pid));
            var fmt = WaveFormat.CreateIeeeFloatWaveFormat(Rate, 2);
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback | AudioClientStreamFlags.EventCallback, 200_0000, 0, fmt, Guid.Empty);
            using var ev = new AutoResetEvent(false);
            client.SetEventHandle(ev.SafeWaitHandle.DangerousGetHandle());
            var cap = client.AudioCaptureClient;
            client.Start();
            double sum = 0; int frames = 0; const int per = Rate * SlotMs / 1000;
            var buf = new float[4096];
            while (!_stop)
            {
                ev.WaitOne(100);
                while (!_stop && cap.GetNextPacketSize() > 0)
                {
                    var p = cap.GetBuffer(out int n, out var flags);
                    bool silent = (flags & AudioClientBufferFlags.Silent) != 0;
                    if (!silent)
                    {
                        if (buf.Length < n * 2) buf = new float[n * 2];
                        Marshal.Copy(p, buf, 0, n * 2);
                    }
                    cap.ReleaseBuffer(n);
                    for (int f = 0; f < n; f++)
                    {
                        if (!silent) { float m = (buf[2 * f] + buf[2 * f + 1]) * 0.5f; sum += m * m; }
                        if (++frames < per) continue;
                        float db = (float)(20 * Math.Log10(Math.Max(Math.Sqrt(sum / frames), 1e-5)));
                        lock (_lock)
                        {
                            long slot = _count % Slots;
                            _db[slot] = db; _endMs[slot] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            _count++;
                        }
                        sum = 0; frames = 0;
                    }
                }
            }
            client.Stop();
            client.Dispose();
        }
        catch (Exception ex) { Error = ex.Message; }
    }

    public void Dispose() { _stop = true; _thread.Join(500); }

    // ---- Process loopback activation (ActivateAudioInterfaceAsync with VAD\Process_Loopback) ----

    [StructLayout(LayoutKind.Sequential)] struct LoopbackParams { public int Type; public uint Pid; public int Mode; }
    [StructLayout(LayoutKind.Sequential)] struct PropBlob { public ushort vt, r1, r2, r3; public int cb; public IntPtr p; }

    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceAsyncOperation { void GetActivateResult(out int hr, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }

    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IActivateAudioInterfaceCompletionHandler { void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op); }

    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAgileObject { }

    sealed class Handler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        public readonly TaskCompletionSource<IAudioClient> Done = new();
        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation op)
        {
            try
            {
                op.GetActivateResult(out int hr, out object o);
                if (hr != 0) Done.TrySetException(Marshal.GetExceptionForHR(hr)!); else Done.TrySetResult((IAudioClient)o);
            }
            catch (Exception ex) { Done.TrySetException(ex); }
        }
    }

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = false)]
    static extern void ActivateAudioInterfaceAsync([MarshalAs(UnmanagedType.LPWStr)] string path, [MarshalAs(UnmanagedType.LPStruct)] Guid iid,
        IntPtr activationParams, IActivateAudioInterfaceCompletionHandler handler, out IActivateAudioInterfaceAsyncOperation op);

    static IAudioClient Activate(uint pid)
    {
        var prm = new LoopbackParams { Type = 1 /* process loopback */, Pid = pid, Mode = 0 /* include its child processes */ };
        IntPtr pp = Marshal.AllocHGlobal(Marshal.SizeOf<LoopbackParams>()), bp = Marshal.AllocHGlobal(Marshal.SizeOf<PropBlob>());
        try
        {
            Marshal.StructureToPtr(prm, pp, false);
            Marshal.StructureToPtr(new PropBlob { vt = 65 /* VT_BLOB */, cb = Marshal.SizeOf<LoopbackParams>(), p = pp }, bp, false);
            var h = new Handler();
            ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", typeof(IAudioClient).GUID, bp, h, out _);
            if (!h.Done.Task.Wait(5000)) throw new TimeoutException("Windows didn't start listening to the app");
            return h.Done.Task.Result;
        }
        finally { Marshal.FreeHGlobal(bp); Marshal.FreeHGlobal(pp); }
    }
}
