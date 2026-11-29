//! A plugin check that runs the way Windows audio runs plugins: WaveFix's setup helper starts it
//! as LOCAL SERVICE (Windows audio's account) through `rundll32 <engine>,CheckPluginW "<plugin>"
//! "<result.json>"` before a plugin joins a chain. A plugin that crashes here would take Windows
//! audio down with it (all sound stops); one that only outputs silence usually can't find its
//! license or data under that account.

use crate::chain::{Chain, Config};

/// rundll32 entry point (the W form gets the command line as UTF-16).
#[unsafe(no_mangle)]
pub extern "system" fn CheckPluginW(_hwnd: isize, _inst: isize, cmdline: *const u16, _show: i32) {
    if cmdline.is_null() { return; }
    let len = (0..).take_while(|&i| unsafe { *cmdline.add(i) } != 0).count();
    let line = String::from_utf16_lossy(unsafe { std::slice::from_raw_parts(cmdline, len) });
    let args = split_args(&line);
    if args.len() < 2 { return; }
    let result = check(&args[0]);
    let _ = std::fs::write(&args[1], result.to_string());
}

/// Splits `"a b" "c"` style arguments (paths in quotes).
fn split_args(line: &str) -> Vec<String> {
    let mut out = Vec::new();
    let mut cur = String::new();
    let mut quoted = false;
    for c in line.chars() {
        match c {
            '"' => quoted = !quoted,
            ' ' | '\t' if !quoted => { if !cur.is_empty() { out.push(std::mem::take(&mut cur)); } }
            _ => cur.push(c),
        }
    }
    if !cur.is_empty() { out.push(cur); }
    out
}

/// Loads the plugin (only from WaveFix's plugin folder, like the engine), plays 3 s of
/// speech-like sound through it at default settings and reports how loud the result is.
pub fn check(plugin: &str) -> serde_json::Value {
    let cfg = Config::parse(&serde_json::json!({ "stages": [{ "type": "vst", "path": plugin }] }).to_string()).unwrap_or_default();
    let root = crate::apo::plugin_root();
    let mut chain = Chain::build(&cfg, 2, 48_000.0, 480, root.as_deref());
    if !chain.warnings.is_empty() {
        return serde_json::json!({ "result": "refused", "detail": chain.warnings.join("; ") });
    }
    // Noise in bursts of 60-300 ms at speech level (about -20 dBFS), a fixed pattern.
    let mut seed = 0x1234_5678u32;
    let mut rnd = move || { seed ^= seed << 13; seed ^= seed >> 17; seed ^= seed << 5; (seed as f32 / u32::MAX as f32) * 2.0 - 1.0 };
    let total = 3 * 48_000;
    let (mut e_in, mut e_out, mut pos, mut on, mut left) = (0f64, 0f64, 0usize, true, 4800usize);
    while pos < total {
        let n = 480.min(total - pos);
        let mut buf = vec![0f32; n * 2];
        for f in 0..n {
            if left == 0 { on = !on; left = 2880 + ((rnd() + 1.0) * 6000.0) as usize; }
            left -= 1;
            let v = if on { rnd() * 0.15 } else { 0.0 };
            buf[2 * f] = v; buf[2 * f + 1] = v;
            e_in += 2.0 * (v as f64) * (v as f64);
        }
        chain.process(&mut buf);
        e_out += buf.iter().map(|&v| (v as f64) * (v as f64)).sum::<f64>();
        pos += n;
    }
    let db = |e: f64| 10.0 * (e / (2 * total) as f64 + 1e-20).log10();
    let (din, dout) = (db(e_in), db(e_out));
    let result = if dout < -90.0 { "silent" } else { "ok" };
    serde_json::json!({ "result": result, "in_db": (din * 10.0).round() / 10.0, "out_db": (dout * 10.0).round() / 10.0 })
}
