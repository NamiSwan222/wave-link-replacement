//! Checks one VST2 plugin the way the engine runs it: stereo, 48 kHz, 480-frame blocks, default
//! settings, a speech-like input. Prints one JSON line: whether it loaded, and how loud the input
//! and each output channel were. Run it under different accounts (yours, LOCAL SERVICE like
//! Windows audio) to see whether a plugin goes silent there.
//! Usage: plugin_check <in.f32> <plugin.dll> [seconds]
use wavefix_engine::chain::{Chain, Config};

fn main() {
    let args: Vec<String> = std::env::args().collect();
    let bytes = std::fs::read(&args[1]).expect("input file");
    let once: Vec<f32> = bytes.chunks_exact(4).map(|b| f32::from_le_bytes([b[0], b[1], b[2], b[3]])).collect();
    let secs: usize = args.get(3).and_then(|s| s.parse().ok()).unwrap_or(6);
    let input: Vec<f32> = once.iter().cycle().take(secs * 48_000).copied().collect();
    let path = &args[2];
    // Optional: settings saved by WaveFix's plugin window (PluginState JSON: ChunkData or Params).
    let mut stage = serde_json::json!({ "type": "vst", "path": path });
    if let Some(state) = args.get(4).and_then(|p| std::fs::read_to_string(p).ok()).and_then(|t| serde_json::from_str::<serde_json::Value>(&t).ok()) {
        if let Some(c) = state.get("ChunkData").and_then(|c| c.as_str()).filter(|c| !c.is_empty()) { stage["chunk"] = c.into(); }
        else if let Some(p) = state.get("Params").filter(|p| p.is_object()) { stage["params"] = p.clone(); }
    }
    let cfg = Config::parse(&serde_json::json!({ "stages": [stage] }).to_string()).unwrap();
    let t = std::time::Instant::now();
    let mut chain = Chain::build(&cfg, 2, 48_000.0, 480, None);
    let load_ms = t.elapsed().as_millis();
    let (mut i, mut l, mut r, mut nonfinite) = (0f64, 0f64, 0f64, 0u64);
    let mut pos = 0;
    let t = std::time::Instant::now();
    while pos < input.len() {
        let n = 480.min(input.len() - pos);
        let mut buf: Vec<f32> = input[pos..pos + n].iter().flat_map(|&s| [s, s]).collect();
        for s in &input[pos..pos + n] { i += (*s as f64).powi(2); }
        chain.process(&mut buf);
        for c in buf.chunks_exact(2) {
            if !c[0].is_finite() || !c[1].is_finite() { nonfinite += 1; }
            l += (c[0] as f64).powi(2); r += (c[1] as f64).powi(2);
        }
        pos += n;
    }
    let db = |e: f64| ((10.0 * (e / input.len() as f64 + 1e-20).log10()) * 10.0).round() / 10.0;
    println!("{}", serde_json::json!({
        "plugin": path, "loaded": chain.warnings.is_empty(), "warnings": chain.warnings, "load_ms": load_ms,
        "run_ms": t.elapsed().as_millis(), "in_db": db(i), "left_db": db(l), "right_db": db(r), "nonfinite": nonfinite,
        "silence_warning": chain.silence_warning(),
        "user": std::env::var("USERNAME").unwrap_or_default(),
    }));
    // Closing matters too: the engine closes plugins whenever settings change, inside Windows audio.
    if std::env::var("CHECK_CLOSE").is_ok() {
        eprintln!("closing");
        drop(chain);
        eprintln!("closed");
        std::thread::sleep(std::time::Duration::from_millis(1500));
        eprintln!("still alive");
    }
}
