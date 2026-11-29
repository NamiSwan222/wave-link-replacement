//! The effect chain: what the app asks for (a small JSON file per mic), built into processors.
//!
//! Building happens off the audio thread (it can load plugin DLLs and allocate); processing
//! never allocates, locks or panics.

use serde::Deserialize;
use std::collections::HashMap;
use std::f32::consts::PI;
use std::path::Path;
use std::sync::atomic::{AtomicU32, Ordering};

use crate::vst::{PluginState, VstInstance};
use wavefix_fx::dsp::Dsp;
use wavefix_fx::params::{COUNT, PARAMS};

/// The config file the app writes (one per mic).
#[derive(Deserialize, Default, Debug, Clone, PartialEq)]
pub struct Config {
    #[serde(default)]
    pub stages: Vec<Stage>,
}

#[derive(Deserialize, Debug, Clone, PartialEq)]
#[serde(tag = "type", rename_all = "lowercase")]
pub enum Stage {
    /// Biquad filter. kind: hp, lp, pk, ls, hs.
    Filter { kind: String, freq: f32, #[serde(default)] gain: f32, #[serde(default)] q: Option<f32> },
    /// Volume change in dB.
    Gain { db: f32 },
    /// WaveFix's own effects (voice polish, voice changer, soundboard, limiter), by parameter name.
    Fx { #[serde(default)] params: HashMap<String, f32> },
    /// Diagnostics: adds a sine tone (so a test can hear that the engine processes the mic, even
    /// a silent one). Not used by the app's normal settings.
    Tone { freq: f32, #[serde(default = "default_tone_db")] db: f32 },
    /// Strong noise removal (DeepFilterNet 3, built in). limit: most noise removed, in dB.
    Denoise { #[serde(default = "default_denoise_limit")] limit: f32 },
    /// A VST2 plugin from WaveFix's protected plugin folder.
    Vst {
        path: String,
        #[serde(default)] chunk: Option<String>,
        #[serde(default)] params: Option<HashMap<String, f32>>,
    },
}

fn default_tone_db() -> f32 { -20.0 }
fn default_denoise_limit() -> f32 { 100.0 }

impl Config {
    pub fn parse(text: &str) -> Result<Config, String> {
        serde_json::from_str(text).map_err(|e| e.to_string())
    }
}

#[derive(Clone, Copy, Default)]
struct Biquad { b0: f32, b1: f32, b2: f32, a1: f32, a2: f32, z1: f32, z2: f32 }

impl Biquad {
    /// RBJ cookbook filters (the same shapes Equalizer APO's Filter lines describe).
    fn new(kind: &str, sr: f32, freq: f32, gain_db: f32, q: Option<f32>) -> Option<Biquad> {
        let w = 2.0 * PI * (freq / sr).clamp(1e-5, 0.49);
        let (s, c) = w.sin_cos();
        let a = 10f32.powf(gain_db / 40.0);
        let q = q.unwrap_or(0.707).max(0.05);
        let alpha = s / (2.0 * q);
        let (b0, b1, b2, a0, a1, a2) = match kind {
            "hp" => ((1.0 + c) / 2.0, -(1.0 + c), (1.0 + c) / 2.0, 1.0 + alpha, -2.0 * c, 1.0 - alpha),
            "lp" => ((1.0 - c) / 2.0, 1.0 - c, (1.0 - c) / 2.0, 1.0 + alpha, -2.0 * c, 1.0 - alpha),
            "pk" => (1.0 + alpha * a, -2.0 * c, 1.0 - alpha * a, 1.0 + alpha / a, -2.0 * c, 1.0 - alpha / a),
            "ls" | "hs" => {
                // Shelf slope S = 1 (the steepest without overshoot): alpha = sin(w)/2 * sqrt(2).
                let alpha = s / 2.0 * std::f32::consts::SQRT_2;
                let sq = 2.0 * a.sqrt() * alpha;
                if kind == "ls" {
                    (a * ((a + 1.0) - (a - 1.0) * c + sq), 2.0 * a * ((a - 1.0) - (a + 1.0) * c), a * ((a + 1.0) - (a - 1.0) * c - sq),
                     (a + 1.0) + (a - 1.0) * c + sq, -2.0 * ((a - 1.0) + (a + 1.0) * c), (a + 1.0) + (a - 1.0) * c - sq)
                } else {
                    (a * ((a + 1.0) + (a - 1.0) * c + sq), -2.0 * a * ((a - 1.0) + (a + 1.0) * c), a * ((a + 1.0) + (a - 1.0) * c - sq),
                     (a + 1.0) - (a - 1.0) * c + sq, 2.0 * ((a - 1.0) - (a + 1.0) * c), (a + 1.0) - (a - 1.0) * c - sq)
                }
            }
            _ => return None,
        };
        Some(Biquad { b0: b0 / a0, b1: b1 / a0, b2: b2 / a0, a1: a1 / a0, a2: a2 / a0, z1: 0.0, z2: 0.0 })
    }

    #[inline]
    fn run(&mut self, x: f32) -> f32 {
        let y = self.b0 * x + self.z1;
        self.z1 = self.b1 * x - self.a1 * y + self.z2;
        self.z2 = self.b2 * x - self.a2 * y;
        y
    }
}

enum Processor {
    /// One filter per channel.
    Filter(Vec<Biquad>),
    Gain(f32),
    /// One built-in effects instance per channel (it's mono), with its parameter values.
    Fx(Vec<Dsp>, Box<[f32; COUNT]>),
    /// Plugin instances covering all channels (a mono plugin gets one instance per channel), and
    /// how many frames in a row it has turned sound into total silence.
    Vst(Vec<VstInstance>, usize),
    /// Test tone: phase, phase step per sample, amplitude.
    Tone(f32, f32, f32),
    /// DeepFilterNet noise removal (mono; the result goes to every channel).
    Denoise(Box<crate::denoise::Denoiser>),
}

/// A built chain for one channel count and sample rate.
pub struct Chain {
    channels: usize,
    procs: Vec<Processor>,
    /// For each processor, its stage number in the config (1-based), so a plugin settings window
    /// can ask for the audio entering "stage N" even if an earlier stage was skipped.
    stage_of: Vec<u32>,
    rate: f32,
    /// Per-channel scratch, sized for `max_frames`.
    planes: Vec<Vec<f32>>,
    max_frames: usize,
    /// Problems found while building (shown in the app through the status file).
    pub warnings: Vec<String>,
    /// The stage number of a plugin that turned sound into total silence for a few seconds (0 =
    /// none), set by the audio thread and read by the config watcher.
    silent_stage: AtomicU32,
    /// Stage number -> plugin name, for that warning.
    silence_names: Vec<(u32, String)>,
}

impl Chain {
    /// Builds the chain. `plugin_root`: only plugins inside this folder are loaded.
    pub fn build(cfg: &Config, channels: usize, sr: f32, max_frames: usize, plugin_root: Option<&Path>) -> Chain {
        let channels = channels.max(1);
        let mut warnings = Vec::new();
        let mut procs = Vec::new();
        let mut stage_of = Vec::new();
        let mut silence_names = Vec::new();
        crate::vst::set_host_format(sr, max_frames);
        for (index, stage) in cfg.stages.iter().enumerate() {
            let before = procs.len();
            match stage {
                Stage::Filter { kind, freq, gain, q } => match Biquad::new(kind, sr, *freq, *gain, *q) {
                    Some(b) => procs.push(Processor::Filter(vec![b; channels])),
                    None => warnings.push(format!("unknown filter type {kind}")),
                },
                Stage::Gain { db } => procs.push(Processor::Gain(10f32.powf(db.clamp(-60.0, 40.0) / 20.0))),
                Stage::Tone { freq, db } => procs.push(Processor::Tone(0.0, 2.0 * PI * freq.clamp(20.0, 20_000.0) / sr, 10f32.powf(db.clamp(-80.0, -6.0) / 20.0))),
                Stage::Fx { params } => {
                    let mut norm: [f32; COUNT] = std::array::from_fn(|i| PARAMS[i].default_norm());
                    for (i, prm) in PARAMS.iter().enumerate() {
                        if let Some(v) = params.get(prm.name) { norm[i] = v.clamp(0.0, 1.0); }
                    }
                    for name in params.keys() {
                        if !PARAMS.iter().any(|p| p.name == name) { warnings.push(format!("unknown effect setting {name}")); }
                    }
                    let dsps = (0..channels).map(|_| { let mut d = Dsp::new(); d.set_sample_rate(sr); d.reset(); d }).collect();
                    procs.push(Processor::Fx(dsps, Box::new(norm)));
                }
                Stage::Denoise { limit } => {
                    if (sr - crate::denoise::RATE).abs() > 1.0 {
                        warnings.push(format!("strong noise removal needs the mic at 48000 Hz (it's at {sr} Hz)"));
                    } else {
                        match crate::denoise::Denoiser::new(*limit) {
                            Ok(d) => procs.push(Processor::Denoise(Box::new(d))),
                            Err(e) => warnings.push(format!("strong noise removal couldn't start: {e}")),
                        }
                    }
                }
                Stage::Vst { path, chunk, params } => {
                    let state = PluginState { chunk: chunk.clone(), params: params.clone() };
                    match crate::vst::load_for_channels(Path::new(path), plugin_root, channels, sr, max_frames, &state) {
                        Ok(v) => {
                            let name = Path::new(path).file_stem().map(|s| s.to_string_lossy().into_owned()).unwrap_or_else(|| path.clone());
                            // RNNoise silences on purpose between words: not checked.
                            if !path.to_lowercase().contains("rnnoise") { silence_names.push((index as u32 + 1, name)); }
                            procs.push(Processor::Vst(v, 0));
                        }
                        Err(e) => warnings.push(format!("plugin {path} skipped: {e}")),
                    }
                }
            }
            if procs.len() > before { stage_of.push(index as u32 + 1); }
        }
        Chain { channels, procs, stage_of, rate: sr, planes: vec![vec![0.0; max_frames]; channels], max_frames, warnings,
            silent_stage: AtomicU32::new(0), silence_names }
    }

    pub fn channels(&self) -> usize { self.channels }

    /// A warning if a plugin is turning the mic's sound into total silence (often a plugin that
    /// can't find its license under Windows audio's own account).
    pub fn silence_warning(&self) -> Option<String> {
        let stage = self.silent_stage.load(Ordering::Relaxed);
        let name = &self.silence_names.iter().find(|(s, _)| *s == stage)?.1;
        Some(format!("{name} is turning your sound into silence. If it needs a license, add it again in WaveFix (Plugins) so its registration is copied for Windows audio; otherwise check its settings."))
    }

    /// Processes interleaved audio in place.
    pub fn process(&mut self, interleaved: &mut [f32]) {
        let ch = self.channels;
        let total = interleaved.len() / ch;
        let mut done = 0;
        while done < total {
            let n = (total - done).min(self.max_frames);
            let block = &mut interleaved[done * ch..(done + n) * ch];
            for c in 0..ch {
                let plane = &mut self.planes[c][..n];
                for (f, s) in plane.iter_mut().enumerate() { *s = block[f * ch + c]; }
            }
            self.process_planes(n);
            for c in 0..ch {
                let plane = &self.planes[c][..n];
                for (f, s) in plane.iter().enumerate() {
                    block[f * ch + c] = if s.is_finite() { s.clamp(-4.0, 4.0) } else { 0.0 };
                }
            }
            done += n;
        }
    }

    fn process_planes(&mut self, n: usize) {
        // A plugin settings window in the app may want the audio entering one stage (to drive its
        // meters). The bridge is only mapped when the app has created it; checking is cheap.
        let tap = wavefix_fx::bridge::attach_rt().map(|h| (h, h.tap_request())).filter(|(_, s)| *s != 0);
        crate::vst::advance_time(n);
        for (i, proc) in self.procs.iter_mut().enumerate() {
            if let Some((h, stage)) = tap {
                if self.stage_of[i] == stage { h.tap_push(self.rate as u32, &self.planes[0][..n]); }
            }
            match proc {
                Processor::Filter(fs) => {
                    for (f, plane) in fs.iter_mut().zip(self.planes.iter_mut()) {
                        for s in &mut plane[..n] { *s = f.run(*s); }
                    }
                }
                Processor::Gain(g) => {
                    for plane in self.planes.iter_mut() { for s in &mut plane[..n] { *s *= *g; } }
                }
                Processor::Fx(dsps, norm) => {
                    for (d, plane) in dsps.iter_mut().zip(self.planes.iter_mut()) { d.process(norm, &mut plane[..n]); }
                }
                Processor::Tone(phase, step, amp) => {
                    for f in 0..n {
                        let v = phase.sin() * *amp;
                        *phase += *step;
                        if *phase > 2.0 * PI { *phase -= 2.0 * PI; }
                        for plane in self.planes.iter_mut() { plane[f] += v; }
                    }
                }
                Processor::Denoise(d) => d.process(&mut self.planes, n),
                Processor::Vst(instances, silent_frames) => {
                    let loud = |planes: &[Vec<f32>]| planes.iter().map(|p| p[..n].iter().fold(0f32, |m, s| m.max(s.abs()))).fold(0f32, f32::max);
                    let before = loud(&self.planes);
                    let mut first = 0;
                    for inst in instances.iter_mut() {
                        let take = inst.channels().min(self.planes.len() - first);
                        inst.process(&mut self.planes[first..first + take], n);
                        first += take;
                    }
                    // Sound in (above -40 dBFS), exact digital silence out, 3 s in all without a
                    // single sound coming out: say so.
                    let after = loud(&self.planes);
                    if after > 0.0 { *silent_frames = 0; }
                    else if before > 0.01 {
                        *silent_frames += n;
                        if *silent_frames > 3 * self.rate as usize { self.silent_stage.store(self.stage_of[i], Ordering::Relaxed); }
                    }
                }
            }
        }
    }
}
