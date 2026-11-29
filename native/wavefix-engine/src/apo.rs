//! The Windows audio effect (APO) itself: what audiodg.exe creates for the mic.
//!
//! Lifecycle: Initialize (learns which mic) -> format checks -> LockForProcess (learns channels,
//! sample rate, buffer size; starts the config watcher) -> APOProcess on the real-time thread,
//! many times a second -> UnlockForProcess (stops the watcher).

use std::cell::UnsafeCell;
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, AtomicPtr, AtomicU32, Ordering};
use std::sync::{Arc, Mutex};
use std::thread::JoinHandle;
use std::time::{Duration, SystemTime};

use windows::Win32::Media::Audio::Apo::*;
use windows::Win32::Media::Multimedia::KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
use windows::Win32::System::Com::CoTaskMemAlloc;
use windows::core::{implement, Ref, Result, GUID};

use crate::chain::{Chain, Config};
use crate::diag;
use std::sync::atomic::AtomicU64;

pub const CLSID_WAVEFIX_ENGINE: GUID = GUID::from_u128(0x1F0E0A0C_41EE_4E1A_B2C4_0681D5344BDD);
/// The same engine as an app-stream effect: one instance per app's sound stream on a device.
pub const CLSID_WAVEFIX_STREAM: GUID = GUID::from_u128(0x6B3E2C51_8F4A_4D1B_9C7E_2A5D0F81C3A7);

/// Sound fingerprint of an app stream: its loudness every 20 ms, so the app can tell which app
/// a stream belongs to by comparing it with each app's own sound. Windows doesn't say.
pub const ENV_SLOTS: usize = 256;
const ENV_REPORT: usize = 150; // 3 s

/// What the real-time thread and the config watcher share.
struct Shared {
    /// The chain the audio thread runs (null = pass through).
    current: AtomicPtr<Chain>,
    /// Audio-thread calls in progress (the watcher waits for 0 before freeing an old chain).
    busy: AtomicU32,
    stop: AtomicBool,
    // Counters the audio thread bumps (it never logs itself); the watcher reports them.
    blocks: AtomicU64,
    silent_blocks: AtomicU64,
    last_frames: AtomicU32,
    channel_mismatch: AtomicU64,
    /// App streams only: loudness (RMS, f32 bits) per 20 ms, a ring of ENV_SLOTS, and how many
    /// have been written in all.
    env: Box<[AtomicU32]>,
    env_count: AtomicU64,
}

impl Shared {
    /// Swaps in a new chain and frees the old one once the audio thread can't be using it.
    fn publish(&self, chain: Option<Box<Chain>>) {
        let new = chain.map_or(std::ptr::null_mut(), Box::into_raw);
        let old = self.current.swap(new, Ordering::AcqRel);
        if old.is_null() { return; }
        // Any call that saw `old` has incremented `busy` before loading it; wait until those finish.
        while self.busy.load(Ordering::Acquire) != 0 { std::thread::sleep(Duration::from_millis(1)); }
        drop(unsafe { Box::from_raw(old) });
    }
}

struct Control {
    endpoint: Option<String>,
    watcher: Option<JoinHandle<()>>,
    channels: u32,
    /// App streams: this instance's ID (names its config and status files).
    stream_id: Option<String>,
}

/// Running fingerprint sums (audio thread only).
#[derive(Default)]
struct EnvAcc { sum: f64, frames: usize, slot: usize }

#[implement(IAudioProcessingObject, IAudioProcessingObjectRT, IAudioProcessingObjectConfiguration, IAudioSystemEffects, IAudioSystemEffects2)]
pub struct Apo {
    /// An app-stream instance (CLSID_WAVEFIX_STREAM), not a whole device.
    stream: bool,
    control: Mutex<Control>,
    shared: Arc<Shared>,
    /// Only touched by the audio thread (between LockForProcess and UnlockForProcess).
    rt_channels: UnsafeCell<usize>,
    rt_env: UnsafeCell<EnvAcc>,
    rt_rate: UnsafeCell<usize>,
}

unsafe impl Sync for Apo {}

impl Apo {
    pub fn new(stream: bool) -> Self {
        Apo {
            stream,
            control: Mutex::new(Control { endpoint: None, watcher: None, channels: 0, stream_id: None }),
            shared: Arc::new(Shared {
                current: AtomicPtr::new(std::ptr::null_mut()), busy: AtomicU32::new(0), stop: AtomicBool::new(false),
                blocks: AtomicU64::new(0), silent_blocks: AtomicU64::new(0), last_frames: AtomicU32::new(0), channel_mismatch: AtomicU64::new(0),
                env: (0..ENV_SLOTS).map(|_| AtomicU32::new(0)).collect(), env_count: AtomicU64::new(0),
            }),
            rt_channels: UnsafeCell::new(0),
            rt_env: UnsafeCell::new(EnvAcc::default()),
            rt_rate: UnsafeCell::new(48_000),
        }
    }
}

impl Drop for Apo {
    fn drop(&mut self) { stop_watcher(&self.shared, &mut self.control.lock().unwrap()); }
}

fn stop_watcher(shared: &Arc<Shared>, c: &mut Control) {
    shared.stop.store(true, Ordering::Release);
    if let Some(t) = c.watcher.take() { let _ = t.join(); }
    shared.publish(None);
    shared.stop.store(false, Ordering::Release);
}

/// Where the app keeps settings and the engine reports back (ProgramData\WaveFix\Engine).
pub fn data_dir() -> PathBuf {
    if let Ok(d) = std::env::var("WAVEFIX_ENGINE_DATA") { return PathBuf::from(d); }
    let base = std::env::var("ProgramData").unwrap_or_else(|_| r"C:\ProgramData".into());
    PathBuf::from(base).join("WaveFix").join("Engine")
}

/// The folder plugins may be loaded from: the install folder above the engine DLL
/// (Program Files\WaveFix), which only administrators can write to.
pub fn plugin_root() -> Option<PathBuf> {
    crate::module_path().and_then(|p| p.parent()?.parent().map(|p| p.to_path_buf()))
}

fn config_path(endpoint: Option<&str>, stream: Option<&str>) -> PathBuf {
    if let Some(id) = stream { return data_dir().join("config").join("streams").join(format!("{id}.json")); }
    let name = endpoint.map(|g| g.trim_matches(|c| c == '{' || c == '}').to_lowercase()).unwrap_or_else(|| "default".into());
    data_dir().join("config").join(format!("{name}.json"))
}

fn status_path(endpoint: Option<&str>, stream: Option<&str>) -> PathBuf {
    if let Some(id) = stream { return data_dir().join("status").join("streams").join(format!("{id}.json")); }
    let name = endpoint.map(|g| g.trim_matches(|c| c == '{' || c == '}').to_lowercase()).unwrap_or_else(|| "default".into());
    data_dir().join("status").join(format!("{name}.json"))
}

/// A new app-stream ID: unique across audiodg restarts and instances.
fn new_stream_id() -> String {
    static NEXT: AtomicU32 = AtomicU32::new(1);
    format!("{}-{}-{}", std::process::id(), now_ms(), NEXT.fetch_add(1, Ordering::Relaxed))
}

fn now_ms() -> u128 { SystemTime::now().duration_since(SystemTime::UNIX_EPOCH).map(|d| d.as_millis()).unwrap_or(0) }

/// Watches the mic's config file and rebuilds the chain when it changes.
fn watch(shared: Arc<Shared>, endpoint: Option<String>, stream: Option<String>, channels: usize, rate: f32, max_frames: usize) {
    let path = config_path(endpoint.as_deref(), stream.as_deref());
    let status = status_path(endpoint.as_deref(), stream.as_deref());
    let started = now_ms();
    let root = plugin_root();
    let mut last: Option<(SystemTime, u64)> = None;
    let mut first = true;
    let mut beat = std::time::Instant::now() - Duration::from_secs(60);
    let mut warnings: Vec<String> = Vec::new();
    let mut reported_flowing = false;
    let mut reported_mismatch = false;
    let mut status_error_logged = false;
    if stream.is_none() {
        diag::info(&format!("Processing started for device {}: {channels} channel(s), {rate} Hz, up to {max_frames} frames; config {}",
            endpoint.as_deref().unwrap_or("(unknown, using default)"), path.display()));
    }
    while !shared.stop.load(Ordering::Acquire) {
        let stamp = std::fs::metadata(&path).ok().and_then(|m| Some((m.modified().ok()?, m.len())));
        if first || stamp != last {
            first = false;
            last = stamp;
            let mut parse_error = None;
            let cfg = match std::fs::read_to_string(&path) {
                Ok(text) => Config::parse(&text).unwrap_or_else(|e| { parse_error = Some(format!("config: {e}")); Config::default() }),
                Err(e) => {
                    // No config yet: pass the sound through untouched (an app stream waits for the
                    // app to say whose it is; that's normal).
                    if stream.is_some() {}
                    else if e.kind() == std::io::ErrorKind::NotFound { diag::warn(&format!("No config yet at {} (the mic passes through untouched)", path.display())); }
                    else { diag::error(&format!("Can't read the config {}: {e} (the mic passes through untouched)", path.display())); }
                    Config::default()
                }
            };
            let chain = Chain::build(&cfg, channels, rate, max_frames, root.as_deref());
            warnings = chain.warnings.clone();
            if let Some(e) = parse_error { warnings.insert(0, e); }
            if stamp.is_some() && stream.is_none() {
                diag::info(&format!("Config loaded: {} stage(s), plugin folder {}{}", cfg.stages.len(),
                    root.as_ref().map(|r| r.display().to_string()).unwrap_or_else(|| "(unknown)".into()),
                    if warnings.is_empty() { String::new() } else { format!("; problems: {}", warnings.join("; ")) }));
            }
            shared.publish(Some(Box::new(chain)));
            beat = std::time::Instant::now() - Duration::from_secs(60);
        }
        if !reported_flowing && stream.is_none() && shared.blocks.load(Ordering::Relaxed) > 0 {
            reported_flowing = true;
            diag::info(&format!("Audio is flowing through the engine ({} frames per block{})", shared.last_frames.load(Ordering::Relaxed),
                if shared.silent_blocks.load(Ordering::Relaxed) > 0 { ", some blocks marked silent" } else { "" }));
        }
        if !reported_mismatch && shared.channel_mismatch.load(Ordering::Relaxed) > 0 {
            reported_mismatch = true;
            diag::error("Audio blocks don't match the chain's channel count, so effects are skipped");
        }
        // Only this thread swaps or frees the chain, so reading it here is safe.
        if let Some(w) = unsafe { shared.current.load(Ordering::Acquire).as_ref() }.and_then(|c| c.silence_warning()) {
            if !warnings.contains(&w) {
                diag::warn(&w);
                warnings.push(w);
                beat = std::time::Instant::now() - Duration::from_secs(60);
            }
        }
        // An app stream reports its fingerprint often (the app matches it within a second);
        // a device reports every 5 s.
        let every = if stream.is_some() { Duration::from_millis(400) } else { Duration::from_secs(5) };
        if beat.elapsed() > every {
            beat = std::time::Instant::now();
            let env = stream.as_ref().map(|id| fingerprint(&shared, id, started));
            if let Err(e) = write_status(&status, endpoint.as_deref(), channels, rate, &warnings, env) {
                if !status_error_logged { status_error_logged = true; diag::warn(&format!("Can't write the status file {}: {e}", status.display())); }
            }
        }
        std::thread::sleep(Duration::from_millis(200));
    }
    // An app stream's status goes when it ends (the app tidies any left by a crash).
    if stream.is_some() { let _ = std::fs::remove_file(&status); }
}

/// The last 3 s of an app stream's loudness (dB, oldest first), for its status file.
fn fingerprint(shared: &Shared, id: &str, started: u128) -> serde_json::Value {
    let count = shared.env_count.load(Ordering::Acquire);
    let n = (count as usize).min(ENV_REPORT);
    let env: Vec<f32> = (0..n).map(|k| {
        let slot = ((count as usize) - n + k) % ENV_SLOTS;
        let rms = f32::from_bits(shared.env[slot].load(Ordering::Relaxed));
        ((20.0 * rms.max(1e-5).log10()) * 10.0).round() / 10.0
    }).collect();
    serde_json::json!({ "id": id, "started_ms": started as u64, "env_count": count, "env_ms": 20, "env": env })
}

/// Tells the app the engine is running on this mic (and any problems), so it can show it.
fn write_status(path: &PathBuf, endpoint: Option<&str>, channels: usize, rate: f32, warnings: &[String], stream: Option<serde_json::Value>) -> std::io::Result<()> {
    let secs = SystemTime::now().duration_since(SystemTime::UNIX_EPOCH).map(|d| d.as_secs()).unwrap_or(0);
    let mut body = serde_json::json!({
        "engine": env!("CARGO_PKG_VERSION"),
        "endpoint": endpoint,
        "pid": std::process::id(),
        "channels": channels,
        "rate": rate,
        "time": secs,
        "warnings": warnings,
        "time_ms": now_ms() as u64,
    });
    if let (Some(serde_json::Value::Object(extra)), Some(b)) = (stream, body.as_object_mut()) { b.extend(extra); }
    if let Some(dir) = path.parent() { std::fs::create_dir_all(dir)?; }
    let tmp = path.with_extension("tmp");
    std::fs::write(&tmp, body.to_string())?;
    std::fs::rename(&tmp, path)
}

/// Float32 PCM (what Windows' audio engine runs on internally) is the only format accepted.
fn float_format(t: &IAudioMediaType) -> Option<UNCOMPRESSEDAUDIOFORMAT> {
    let mut f = UNCOMPRESSEDAUDIOFORMAT::default();
    unsafe { t.GetUncompressedAudioFormat(&mut f).ok()?; }
    (f.guidFormatType == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT && f.dwBytesPerSampleContainer == 4 && f.dwSamplesPerFrame >= 1).then_some(f)
}

fn describe(t: Option<&IAudioMediaType>) -> String {
    let Some(t) = t else { return "none".into() };
    let mut f = UNCOMPRESSEDAUDIOFORMAT::default();
    if unsafe { t.GetUncompressedAudioFormat(&mut f) }.is_err() { return "unreadable".into(); }
    let kind = if f.guidFormatType == KSDATAFORMAT_SUBTYPE_IEEE_FLOAT { "float" } else { "pcm/other" };
    format!("{kind} {}-byte, {} ch, {} Hz", f.dwBytesPerSampleContainer, f.dwSamplesPerFrame, f.fFramesPerSecond)
}

static FORMAT_LOGS: AtomicU32 = AtomicU32::new(0);

fn check_format_logged(what: &str, opposite: Ref<IAudioMediaType>, requested: Ref<IAudioMediaType>) -> Result<IAudioMediaType> {
    let log = FORMAT_LOGS.fetch_add(1, Ordering::Relaxed) < 40;
    let (req, opp) = if log { (describe(requested.ok().ok()), describe(opposite.ok().ok())) } else { (String::new(), String::new()) };
    let r = check_format(opposite, requested);
    if log { diag::info(&format!("{what}: requested {req}, opposite {opp} -> {}", if r.is_ok() { "accepted" } else { "refused" })); }
    r
}

fn check_format(opposite: Ref<IAudioMediaType>, requested: Ref<IAudioMediaType>) -> Result<IAudioMediaType> {
    let req = requested.ok().map_err(|_| windows::core::Error::from(APOERR_FORMAT_NOT_SUPPORTED))?;
    let rf = float_format(req).ok_or_else(|| windows::core::Error::from(APOERR_FORMAT_NOT_SUPPORTED))?;
    if let Ok(opp) = opposite.ok() {
        // In place: input and output must match exactly.
        if let Some(of) = float_format(opp) {
            if of.dwSamplesPerFrame != rf.dwSamplesPerFrame || of.fFramesPerSecond != rf.fFramesPerSecond {
                return Err(APOERR_FORMAT_NOT_SUPPORTED.into());
            }
        }
    }
    Ok(req.clone())
}

impl IAudioProcessingObject_Impl for Apo_Impl {
    fn Reset(&self) -> Result<()> { Ok(()) }
    fn GetLatency(&self) -> Result<i64> { Ok(0) }

    fn GetRegistrationProperties(&self) -> Result<*mut APO_REG_PROPERTIES> {
        unsafe {
            let p = CoTaskMemAlloc(std::mem::size_of::<APO_REG_PROPERTIES>()) as *mut APO_REG_PROPERTIES;
            if p.is_null() { return Err(windows::Win32::Foundation::E_OUTOFMEMORY.into()); }
            p.write(crate::registration_properties(self.stream));
            Ok(p)
        }
    }

    fn Initialize(&self, cbdatasize: u32, pbydata: *const u8) -> Result<()> {
        let mut c = self.control.lock().unwrap();
        c.endpoint = None;
        if !pbydata.is_null() && cbdatasize as usize >= std::mem::size_of::<APOInitSystemEffects>() {
            // APOInitSystemEffects and ...2/3 share this layout up to the device collection.
            let init = unsafe { &*(pbydata as *const APOInitSystemEffects) };
            if let Some(devices) = init.pDeviceCollection.as_ref() {
                c.endpoint = crate::endpoint_guid(devices);
            }
        }
        let discovery = !pbydata.is_null() && cbdatasize as usize >= std::mem::size_of::<APOInitSystemEffects2>()
            && unsafe { (*(pbydata as *const APOInitSystemEffects2)).InitializeForDiscoveryOnly.as_bool() };
        if !self.stream {
            diag::info(&format!("Initialize: device {}, {cbdatasize} bytes of init data{}",
                c.endpoint.as_deref().unwrap_or("(not identified)"), if discovery { ", discovery only" } else { "" }));
        }
        Ok(())
    }

    fn IsInputFormatSupported(&self, opposite: Ref<IAudioMediaType>, requested: Ref<IAudioMediaType>) -> Result<IAudioMediaType> {
        check_format_logged("Input format check", opposite, requested)
    }

    fn IsOutputFormatSupported(&self, opposite: Ref<IAudioMediaType>, requested: Ref<IAudioMediaType>) -> Result<IAudioMediaType> {
        check_format_logged("Output format check", opposite, requested)
    }

    fn GetInputChannelCount(&self) -> Result<u32> {
        Ok(self.control.lock().unwrap().channels)
    }
}

impl IAudioProcessingObjectConfiguration_Impl for Apo_Impl {
    fn LockForProcess(&self, nin: u32, ins: *const *const APO_CONNECTION_DESCRIPTOR, nout: u32, outs: *const *const APO_CONNECTION_DESCRIPTOR) -> Result<()> {
        if nin != 1 || nout != 1 || ins.is_null() || outs.is_null() {
            diag::error(&format!("LockForProcess refused: {nin} input(s), {nout} output(s)"));
            return Err(windows::Win32::Foundation::E_INVALIDARG.into());
        }
        let input = unsafe { &**ins };
        let Some(fmt) = input.pFormat.as_ref().and_then(float_format) else {
            diag::error("LockForProcess refused: the stream format isn't 32-bit float");
            return Err(APOERR_FORMAT_NOT_SUPPORTED.into());
        };
        let channels = fmt.dwSamplesPerFrame as usize;
        let rate = fmt.fFramesPerSecond;
        let max_frames = (input.u32MaxFrameCount as usize).clamp(64, 1 << 16);

        let mut c = self.control.lock().unwrap();
        stop_watcher(&self.shared, &mut c);
        c.channels = channels as u32;
        unsafe { *self.rt_channels.get() = channels; *self.rt_rate.get() = rate as usize; }
        let shared = self.shared.clone();
        let endpoint = c.endpoint.clone();
        if self.stream && c.stream_id.is_none() { c.stream_id = Some(new_stream_id()); }
        let stream = c.stream_id.clone();
        if let Some(id) = &stream {
            static LOGGED: AtomicU32 = AtomicU32::new(0);
            if LOGGED.fetch_add(1, Ordering::Relaxed) < 50 {
                diag::info(&format!("App stream {id} started on device {}: {channels} channel(s), {rate} Hz",
                    c.endpoint.as_deref().unwrap_or("(not identified)")));
            }
        }
        unsafe { *self.rt_env.get() = EnvAcc::default(); }
        self.shared.env_count.store(0, Ordering::Release);
        c.watcher = Some(std::thread::Builder::new().name("WaveFix engine config".into())
            .spawn(move || watch(shared, endpoint, stream, channels, rate, max_frames))
            .map_err(|_| windows::core::Error::from(windows::Win32::Foundation::E_FAIL))?);
        Ok(())
    }

    fn UnlockForProcess(&self) -> Result<()> {
        stop_watcher(&self.shared, &mut self.control.lock().unwrap());
        diag::info(&format!("Processing stopped after {} block(s)", self.shared.blocks.load(Ordering::Relaxed)));
        Ok(())
    }
}

impl IAudioProcessingObjectRT_Impl for Apo_Impl {
    fn APOProcess(&self, nin: u32, ins: *const *const APO_CONNECTION_PROPERTY, nout: u32, outs: *mut *mut APO_CONNECTION_PROPERTY) {
        if nin == 0 || nout == 0 || ins.is_null() || outs.is_null() { return; }
        let (input, output) = unsafe { (&**ins, &mut **outs) };
        let channels = unsafe { *self.rt_channels.get() }.max(1);
        let frames = input.u32ValidFrameCount as usize;
        let n = frames * channels;
        let src = input.pBuffer as *const f32;
        let dst = output.pBuffer as *mut f32;
        if dst.is_null() { return; }
        let buf = unsafe { std::slice::from_raw_parts_mut(dst, n) };
        self.shared.blocks.fetch_add(1, Ordering::Relaxed);
        self.shared.last_frames.store(frames as u32, Ordering::Relaxed);
        let silent_in = input.u32BufferFlags == BUFFER_SILENT || src.is_null();
        if self.stream {
            // Fingerprint of what the app sent (before its plugins), 20 ms at a time.
            let acc = unsafe { &mut *self.rt_env.get() };
            let per = (unsafe { *self.rt_rate.get() } / 50).max(1);
            let samples = if silent_in { None } else { Some(unsafe { std::slice::from_raw_parts(src, n) }) };
            for f in 0..frames {
                if let Some(s) = samples {
                    let mut m = 0f32;
                    for c in 0..channels { m += s[f * channels + c]; }
                    let m = m / channels as f32;
                    acc.sum += (m * m) as f64;
                }
                acc.frames += 1;
                if acc.frames >= per {
                    let rms = (acc.sum / acc.frames as f64).sqrt() as f32;
                    self.shared.env[acc.slot % ENV_SLOTS].store(rms.to_bits(), Ordering::Relaxed);
                    acc.slot += 1;
                    self.shared.env_count.store(acc.slot as u64, Ordering::Release);
                    acc.sum = 0.0;
                    acc.frames = 0;
                }
            }
        }
        if input.u32BufferFlags == BUFFER_SILENT { self.shared.silent_blocks.fetch_add(1, Ordering::Relaxed); }
        if silent_in {
            // A silent buffer's contents are undefined; the chain may still add sound (soundboard).
            buf.fill(0.0);
        } else if src != dst as *const f32 {
            buf.copy_from_slice(unsafe { std::slice::from_raw_parts(src, n) });
        }

        self.shared.busy.fetch_add(1, Ordering::AcqRel);
        let chain = self.shared.current.load(Ordering::Acquire);
        if !chain.is_null() {
            // Never let a panic cross into the audio engine: the mic just passes through.
            let _ = std::panic::catch_unwind(std::panic::AssertUnwindSafe(|| {
                let chain = unsafe { &mut *chain };
                if chain.channels() == channels { chain.process(buf); }
                else { self.shared.channel_mismatch.fetch_add(1, Ordering::Relaxed); }
            }));
        }
        self.shared.busy.fetch_sub(1, Ordering::AcqRel);

        output.u32ValidFrameCount = frames as u32;
        output.u32BufferFlags = BUFFER_VALID;
    }

    fn CalcInputFrames(&self, frames: u32) -> u32 { frames }
    fn CalcOutputFrames(&self, frames: u32) -> u32 { frames }
}

impl IAudioSystemEffects_Impl for Apo_Impl {}

impl IAudioSystemEffects2_Impl for Apo_Impl {
    fn GetEffectsList(&self, ids: *mut *mut GUID, count: *mut u32, _event: windows::Win32::Foundation::HANDLE) -> Result<()> {
        unsafe {
            if !ids.is_null() { *ids = std::ptr::null_mut(); }
            if !count.is_null() { *count = 0; }
        }
        Ok(())
    }
}
