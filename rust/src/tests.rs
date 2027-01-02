//! 엔진·설정·계산 시험: 진짜 Engine 을 가짜 시계, 가짜 세션, 가짜 미터로 돌림 (C# 판의 시험을 옮긴 것).
//! 진짜 소리는 건드리지 않고, 설정은 시험용 레지스트리 칸에 (시험마다 따로)
use crate::audio::*;
use crate::capture::*;
use crate::config::{self, *};
use crate::dsp::*;
use crate::engine::*;
use crate::json::{Map, V};
use crate::map;
use crate::sys::{Key, wide};
use std::cell::{Cell, RefCell};
use std::collections::{BTreeMap, BTreeSet};
use std::ops::{Deref, DerefMut};
use std::rc::Rc;
use windows::Win32::Foundation::E_FAIL;
use windows::Win32::System::Registry::*;
use windows::core::{PCWSTR, Result};

fn near(a: f64, want: f64, delta: f64, what: &str) { assert!((a - want).abs() <= delta, "{what}: {a} is not within {delta} of {want}"); }
fn places(a: f64, want: f64, n: i32, what: &str) { near(a, want, 0.5 * 10f64.powi(-n) + 1e-12, what); }
fn less(a: f64, b: f64, what: &str) { assert!(a < b, "{what}: {a} !< {b}"); }
fn greater(a: f64, b: f64, what: &str) { assert!(a > b, "{what}: {a} !> {b}"); }
fn db(v: f64) -> f64 { 20.0 * v.log10() }
struct Rng(u64);
impl Rng {
    fn next(&mut self) -> f64 { self.0 ^= self.0 << 13; self.0 ^= self.0 >> 7; self.0 ^= self.0 << 17; (self.0 >> 11) as f64 / (1u64 << 53) as f64 }
    fn swing(&mut self, size: f64) -> f64 { (self.next() + self.next() + self.next() - 1.5) * size }
}
fn rng(seed: u64) -> Rng { let mut r = Rng(seed.wrapping_mul(0x9E37_79B9_7F4A_7C15)); r.next(); r }

// 시험마다 스레드가 따로: 레지스트리 칸도 따로, 끝나면 지움
struct TestKey(String);
impl Drop for TestKey { fn drop(&mut self) { wipe_key(&self.0); } }
thread_local! { static KEY: TestKey = TestKey(format!(r"Software\SoundBalancerRsUnitTest{}_{:?}", std::process::id(), std::thread::current().id()).replace(['(', ')'], "")); }
fn key() -> String { KEY.with(|k| k.0.clone()) }
fn wipe_key(k: &str) { let _ = unsafe { RegDeleteTreeW(HKEY_CURRENT_USER, PCWSTR(wide(k).as_ptr())) }; }
fn wipe() { wipe_key(&key()); }

// ───────────────────────── 가짜 부품 ─────────────────────────
#[derive(Default)]
struct F {
    t: Cell<f64>, jobs: RefCell<Vec<f64>>, sessions: RefCell<Vec<Rc<Session>>>, own: Cell<Option<f64>>, throw: Cell<bool>, default_id: RefCell<Option<String>>,
    meters: RefCell<BTreeMap<u32, (String, Rc<Meter>)>>, vols: RefCell<Vec<(String, Rc<Vol>)>>, triggers: RefCell<Vec<TriggerTarget>>, statuses: RefCell<Vec<String>>, saves: Cell<usize>,
    master: Cell<f64>, master_log: RefCell<Vec<f64>>, unplugged: Cell<bool>, opens: Cell<usize>,
}
fn broken<T>() -> Result<T> { Err(E_FAIL.into()) }
struct Vol { f: Rc<F>, v: Cell<f64>, log: RefCell<Vec<Timed>>, reads: Cell<usize>, broken: Cell<bool>, /** 앱이 닫힘: 진짜 Windows 처럼 오류 없이 받고 기억하지 않음 */ expired: Cell<bool> }
impl Volume for Vol {
    fn get(&self) -> Result<f32> { if self.broken.get() { return broken(); } self.reads.set(self.reads.get() + 1); Ok(self.v.get() as f32) }
    fn set(&self, v: f32) -> Result<()> {
        if self.broken.get() { return broken(); }
        if !self.expired.get() { self.v.set(v as f64); self.log.borrow_mut().push((self.f.t.get(), v as f64)); }
        Ok(())
    }
}
impl Vol {
    fn v(&self) -> f64 { self.v.get() }
    fn writes(&self) -> usize { self.log.borrow().len() }
    fn gain_at(&self, t: f64) -> f64 { let l = self.log.borrow(); let v = l.iter().rev().find(|p| p.0 <= t).unwrap_or(&l[0]).1; if v > 0.0 { db(v) } else { -120.0 } }
}
/// 볼륨 뒤에서 재는 미터: 앱의 소리 + 걸린 볼륨을 lag 늦게, window 동안의 평균으로, 진짜 듣기처럼 우리 볼륨 칸만큼 바뀐 채로
struct Meter { f: Rc<F>, vol: Rc<Vol>, source: Cell<f64>, lag: f64, window: f64, /** 명조처럼 볼륨 앞에서 잼 */ pre: Cell<bool> }
impl Meter {
    fn raw(&self) -> f64 {
        let end = self.f.t.get() - self.lag;
        let gain = if self.window <= 0.0 { self.vol.gain_at(end) } else { 10.0 * ((0..20).map(|i| 10f64.powf(self.vol.gain_at(end - self.window * (i as f64 + 0.5) / 20.0) / 10.0)).sum::<f64>() / 20.0).log10() };
        self.source.get() + if self.pre.get() { 0.0 } else { gain } + db(self.f.own.get().filter(|o| *o > 0.0).unwrap_or(1.0))
    }
}
impl LevelSource for Meter {
    fn level_db(&self) -> f64 { if self.source.get() <= -60.0 { -60.0 } else { let r = self.raw(); if r.is_nan() { r } else { r.max(-60.0) } } }
    fn deep_db(&self) -> Option<f64> { Some(if self.source.get() <= -60.0 { DEEP_FLOOR_DB } else { let r = self.raw(); if r.is_nan() { r } else { r.max(DEEP_FLOOR_DB) } }) }
    fn is_process(&self) -> bool { true }
}
struct Trig(Cell<f64>);
impl Trig { fn set(&self, v: f64) { self.0.set(v); } }
impl LevelSource for Trig { fn level_db(&self) -> f64 { self.0.get() } fn is_process(&self) -> bool { false } }

struct World(Rc<F>);
impl Scanner for World {
    fn scan(&mut self) -> Result<Vec<Rc<Session>>> { if self.0.throw.get() { broken() } else { Ok(self.0.sessions.borrow().clone()) } }
    fn own_volume(&self) -> Option<f64> { self.0.own.get() }
    fn default_device(&self) -> Option<String> { self.0.default_id.borrow().clone() }
}
impl Master for World {
    fn device(&self) -> String { "dev".into() }
    fn max_db(&self) -> f64 { 0.0 }
    fn get(&self) -> Result<f64> { if self.0.unplugged.get() { broken() } else { Ok(self.0.master.get()) } }
    fn set(&self, v: f64) -> Result<()> { if self.0.unplugged.get() { return broken(); } self.0.master.set(v.clamp(-96.0, 0.0)); self.0.master_log.borrow_mut().push(v); Ok(()) }
}
impl Hooks for World {
    fn now(&self) -> f64 { self.0.t.get() }
    fn set_status(&self, s: &str) { self.0.statuses.borrow_mut().push(s.into()); }
    fn request_save(&self) { self.0.saves.set(self.0.saves.get() + 1); }
    fn schedule(&self, ms: u32) { self.0.jobs.borrow_mut().push(self.0.t.get() + ms as f64 / 1000.0); }
    fn make_scanner(&self) -> Box<dyn Scanner> { Box::new(World(self.0.clone())) }
    fn master(&self, id: Option<&str>) -> Result<Rc<dyn Master>> { if id.is_some_and(|i| i != "dev") { return broken(); } self.0.opens.set(self.0.opens.get() + 1); if self.0.unplugged.get() { broken() } else { Ok(Rc::new(World(self.0.clone()))) } }
    fn sync_triggers(&self, e: &mut Engine) -> bool { e.trigger_targets = self.0.triggers.borrow().clone(); true }
    fn sync_selves(&self, e: &mut Engine, wanted: &BTreeSet<String>) -> bool {
        e.self_captures = self.0.meters.borrow().iter().filter(|m| wanted.contains(&m.1.0)).map(|(p, m)| (*p, (m.0.clone(), m.1.clone() as Rc<dyn LevelSource>))).collect();
        true
    }
}
#[derive(Clone, Copy)]
struct App<'a> { v: f64, db: f64, lag: f64, window: f64, sid: &'a str, device: &'a str, folder: &'a str }
const APP: App = App { v: 1.0, db: -30.0, lag: 0.0, window: 0.0, sid: "", device: "dev", folder: "" };

struct H { e: Engine, f: Rc<F> }
impl Deref for H { type Target = Engine; fn deref(&self) -> &Engine { &self.e } }
impl DerefMut for H { fn deref_mut(&mut self) -> &mut Engine { &mut self.e } }
impl H {
    fn new(setup: impl FnOnce(&mut Settings)) -> H { wipe(); H::again(setup) }
    /// 전에 저장된 것을 그대로 두고 (프로그램을 다시 켬)
    fn again(setup: impl FnOnce(&mut Settings)) -> H {
        let mut s = sanitize(&Map::new());
        s.default_target.active_on = false;
        s.default_target.agc_on = false;
        setup(&mut s);
        let f = Rc::new(F { t: Cell::new(1000.0), own: Cell::new(Some(1.0)), master: Cell::new(-20.0), ..Default::default() });
        let mut e = Engine::new(Rc::new(World(f.clone())), s, &key());
        e.fixed_latency = Some(0.0);
        e.probe_enabled = false;   // 흔들기는 모든 볼륨을 조금씩 바꿈: 제 시험에서만 켬
        e.meter_window = 0.0;
        e.running = true;
        H { e, f }
    }
    fn add(&self, name: &str, pid: u32, a: App) -> (Rc<Vol>, Rc<Meter>) {
        let f = &self.f;
        let vol = Rc::new(Vol { f: f.clone(), v: Cell::new(a.v), log: RefCell::new(vec![(f.t.get(), a.v)]), reads: Cell::new(0), broken: Cell::new(false), expired: Cell::new(false) });
        let m = Rc::new(Meter { f: f.clone(), vol: vol.clone(), source: Cell::new(a.db), lag: a.lag, window: a.window, pre: Cell::new(false) });
        let sid = if a.sid.is_empty() { format!("sid-{name}") } else { a.sid.into() };
        f.sessions.borrow_mut().push(Rc::new(Session { sid: sid.clone(), pid, name: name.into(), ncf: fold(name), persistent: format!("p-{name}"), device: a.device.into(), folder: a.folder.into(), vol: Some(vol.clone()), active: Cell::new(true), ..Default::default() }));
        f.meters.borrow_mut().insert(pid, (fold(name), m.clone()));
        f.vols.borrow_mut().push((sid, vol.clone()));
        (vol, m)
    }
    fn vol(&self, name: &str, pid: u32, v: f64, db: f64) -> Rc<Vol> { self.add(name, pid, App { v, db, ..APP }).0 }
    fn target(&mut self, name: &str, f: impl FnOnce(&mut TargetCfg)) {
        let mut t = TargetCfg { name: Some(name.into()), active_on: false, agc_on: false, agc_release_ms: self.s.default_target.agc_release_ms, ..Default::default() };
        f(&mut t);
        self.s.target_apps.push(t);
    }
    fn percent(&mut self, name: &str, p: i32) { self.target(name, |t| { t.active_on = true; t.active_percent = p; }); }
    fn comp(&mut self, name: &str, threshold: f64, ratio: f64) { self.target(name, |t| { t.active_on = true; t.active_threshold = threshold; t.active_ratio = ratio; }); }
    fn discord(&mut self, threshold: f64, level: f64) -> Rc<Trig> { let t = Rc::new(Trig(Cell::new(level))); self.listen(TriggerCfg::new("Discord.exe", "", threshold), t.clone()); t }
    fn listen(&mut self, cfg: TriggerCfg, cap: Rc<dyn LevelSource>) { self.s.trigger_apps = vec![cfg.clone()]; *self.f.triggers.borrow_mut() = vec![TriggerTarget { cfg, pid: 1, cap }]; }
    fn run(&mut self, seconds: f64) { self.run_with(seconds, 0.05, 0.01); }
    fn run_with(&mut self, seconds: f64, dt: f64, step: f64) {
        let f = self.f.clone();
        let (end, mut next) = (f.t.get() + seconds, f.t.get() + dt);
        while f.t.get() < end - 1e-9 {
            let t = ((f.t.get() + step) * 1e6).round() / 1e6;
            f.t.set(t);
            let due = { let mut j = f.jobs.borrow_mut(); let n = j.len(); j.retain(|x| *x > t + 1e-9); n - j.len() };
            for _ in 0..due { self.e.ramp_step(); }
            if t >= next - 1e-9 { self.e.tick(t, dt); next += dt; }
        }
    }
    fn st(&self, n: &str) -> &AppState { &self.e.state[n] }
    fn gr(&self, n: &str) -> f64 { self.st(n).active_gr }
    /// 앱을 끔. Windows 는 그때의 볼륨을 다음에 켤 때까지 기억함
    fn close(&self, name: &str) -> f64 {
        let gone: Vec<_> = self.f.sessions.borrow().iter().filter(|x| x.name == name).cloned().collect();
        self.f.sessions.borrow_mut().retain(|x| x.name != name);
        let vols = self.f.vols.borrow();
        let mut left = None;
        for x in gone { self.f.meters.borrow_mut().remove(&x.pid); let v = &vols.iter().rev().find(|v| v.0 == x.sid).unwrap().1; v.expired.set(true); left.get_or_insert(v.v()); }
        left.unwrap_or(1.0)
    }
    fn remove(&self, sid: &str) { self.f.sessions.borrow_mut().retain(|x| x.sid != sid); }
    fn clear(&self) { self.f.sessions.borrow_mut().clear(); self.f.meters.borrow_mut().clear(); }
}
fn duck(extra: impl FnOnce(&mut Settings)) -> H { H::new(|s| { s.active_enabled = true; s.smooth_volume = false; s.short_sound_ignore_ms = 0; s.duck_fade_ms = 0; s.restore_fade_ms = 0; extra(s); }) }
fn percent(hold: i32) -> H { duck(|s| { s.active_style = "duck".into(); s.restore_hold_ms = hold; }) }
fn comp(hold: i32, attack: i32, release: i32) -> H { duck(|s| { s.active_style = "comp".into(); s.restore_hold_ms = hold; s.active_attack_ms = attack; s.active_release_ms = release; s.duck_knee_db = 0; }) }
fn agc(extra: impl FnOnce(&mut Settings)) -> H {
    let mut h = H::new(|s| { s.active_enabled = false; s.agc_enabled = true; s.smooth_volume = false; s.agc_min_volume = 5; s.agc_gate_db = -50.0; extra(s); });
    h.s.default_target.agc_on = true;
    h.s.default_target.agc_target = -20.0;
    h
}
fn has(l: &[String], n: &str) -> bool { l.iter().any(|x| x == n) }
fn m(json: &str) -> V { V::List(vec![V::Str(json.into())]) }

// ───────────────────────── 계산 ─────────────────────────
#[test] fn knee() {
    near(knee_gain_reduction(-9.0, -20.0, 4.0, 0.0), 8.25, 1e-9, "");
    near(knee_gain_reduction(-50.0, -50.0, 4.0, 6.0), 0.5625, 1e-9, "");
    assert_eq!(knee_gain_reduction(-60.0, -20.0, 4.0, 6.0), 0.0);
    near(knee_gain_reduction(0.0, -60.0, 100.0, 0.0), 60.0, 1e-9, "10:1 위는 리미터");
}
#[test] fn windowed_gain_is_a_power_average() {
    let h = [(0.0, 0.0), (1.0, -20.0)];
    near(windowed_gain(&h, 0.9, 0.0, 0.0), 0.0, 1e-9, "");
    near(windowed_gain(&h, 1.2, 0.0, 0.1), -20.0, 1e-9, "");
    near(windowed_gain(&h, 1.05, 0.0, 0.1), 10.0 * (1.01f64 / 2.0).log10(), 1e-6, "");
}
#[test] fn latency_estimator() {
    let h = [(0.0, 0.0), (1.0, -12.0)];
    let est = LatencyEstimator::new(0.1, 0.05, 0);
    let trace: Vec<Timed> = (12..32).map(|t| t as f64 / 20.0).map(|t| (t, -30.0 + windowed_gain(&h, t, 0.12, 0.1))).collect();
    near(est.analyze(&trace, &h).unwrap(), 0.12, 0.011, "");
    let noisy: Vec<Timed> = trace.iter().enumerate().map(|(i, p)| (p.0, p.1 + if i % 2 == 1 { 5.0 } else { -5.0 })).collect();
    assert!(est.analyze(&noisy, &h).is_none(), "noisy");
}
#[test] fn curves() {
    near(ease(0.5, "linear"), 0.5, 1e-12, "");
    greater(ease(0.25, "fast"), 0.25, ""); less(ease(0.25, "slow"), 0.25, ""); less(ease(0.1, "smooth"), 0.1, ""); greater(ease(0.9, "smooth"), 0.9, "");
    for c in CURVES { assert_eq!((ease(0.0, c), ease(1.0, c)), (0.0, 1.0)); }
}
#[test] fn k_weighting_reference_levels() {
    let tone = |freq: f64, amp: f64, right: f64, weighted| {
        let mut m = KWeighted::new(2, BLOCK_FRAMES, SAMPLE_RATE, weighted);
        let buf: Vec<f32> = (0..96000).flat_map(|i| { let s = amp * (2.0 * std::f64::consts::PI * freq * i as f64 / 48000.0).sin(); [s as f32, (s * right) as f32] }).collect();
        let mut e = vec![];
        m.feed(&buf, &mut e);
        e[4..].iter().sum::<f64>() / (e.len() - 4) as f64
    };
    near(lufs(tone(997.0, 1.0, 1.0, true), -60.0), 0.0, 0.05, "stereo");
    near(lufs(tone(997.0, 1.0, 0.0, true), -60.0), -3.01, 0.05, "one channel");
    less(lufs(tone(50.0, 0.5, 1.0, true), -60.0), lufs(tone(1000.0, 0.5, 1.0, true), -60.0) - 3.0, "bass counts less");
    near(rms_db(tone(440.0, 0.5, 1.0, false), 2, -60.0), -9.03, 0.05, "rms");
}
#[test] fn meter_comes_to_rest_and_silence_costs_nothing() {
    let n = SAMPLE_RATE / 100;
    let (mut a, mut b) = (KWeighted::new(2, BLOCK_FRAMES, SAMPLE_RATE, true), KWeighted::new(2, BLOCK_FRAMES, SAMPLE_RATE, true));
    let (mut oa, mut ob) = (vec![], vec![]);
    for k in 0..50 {
        let buf: Vec<f32> = (0..n).flat_map(|i| { let v = (0.1 * (2.0 * std::f64::consts::PI * 1000.0 * (k * n + i) as f64 / SAMPLE_RATE as f64).sin()) as f32; [v, v] }).collect();
        a.feed(&buf, &mut oa); b.feed(&buf, &mut ob);
    }
    let mut rest = None;
    for k in 0..1500 { a.feed_silence(n, &mut oa); b.feed(&vec![0.0; n * 2], &mut ob); if rest.is_none() && a.at_rest() { rest = Some(k); } }
    assert!(rest.is_some_and(|k| k < 300), "{rest:?}");
    assert_eq!(oa.len(), ob.len());
    for (x, y) in oa.iter().zip(&ob) { near(lufs(*x, -100.0), lufs(*y, -100.0), 0.01, "block"); }
}

// ───────────────────────── 설정 ─────────────────────────
#[test] fn typed_numbers() {
    for (t, neg, want) in [("20", true, -20.0), (" -35 ", true, -35.0), ("0", true, 0.0), ("12.5", true, -12.5), ("20", false, 20.0)] { assert_eq!(parse_typed(t, neg), Some(want), "{t}"); }
    for t in ["", "-", "abc", "NaN", "Infinity"] { assert_eq!(parse_typed(t, true), None, "{t}"); }
}
#[test] fn defaults_and_bad_values() {
    let s = sanitize(&Map::new());
    assert!(s.measure_mode == "lufs" && s.default_target.agc_on && !s.agc_enabled && !s.agc_master_boost && s.active_style == "comp");
    assert_eq!(s.default_target.agc_release_ms, 1500);
    assert_eq!(sanitize(&map! { "smooth_volume": 1 }).active_style, "duck");
    let s = sanitize(&map! { "agc_release": 99999, "agc_gate_db": "-90", "measure_mode": "nonsense", "active_style": "x", "restore_volume": -5 });
    assert_eq!((s.default_target.agc_release_ms, s.agc_gate_db, s.measure_mode.as_str(), s.active_style.as_str(), s.restore_volume), (12000, -60.0, "lufs", "duck", 0));
    assert_eq!(sanitize(&map! { "agc_release": 0 }).default_target.agc_release_ms, 375);
    assert_eq!(sanitize(&map! { "agc_release_ms": 99999 }).default_target.agc_release_ms, 15000);
}
#[test] fn migrates_old_settings() {
    let s = sanitize(&map! { "duck_percent": 25, "threshold_dbfs": -35, "trigger_name": "Discord.exe", "trigger_title": "친구" });
    assert_eq!((s.default_target.active_percent, s.trigger_apps.len(), s.trigger_apps[0].title.as_str(), s.trigger_apps[0].threshold), (25, 1, "친구", -35.0));
    let apps = m(r#"{"name": "Game.exe", "threshold": -22, "ratio": 6, "enabled": true}"#);
    let own = sanitize(&map! { "control_mode": "compressor", "comp_source": "self", "comp_apps": apps.clone() });
    assert!(own.target_apps[0].is("Game.exe"));
    let side = sanitize(&map! { "control_mode": "compressor", "comp_source": "trigger", "comp_apps": apps });
    assert!(side.active_style == "comp" && side.target_apps[0].active_ratio == 6.0);
    let s = sanitize(&map! { "passive_enabled": 1, "comp_knee_db": 6, "target_apps": m(r#"{"name": "Game.exe", "passive_on": true, "passive_threshold": -20, "agc_on": true, "agc_target": -18}"#) });
    let t = &s.target_apps[0];
    assert!(t.is("Game.exe") && t.active_on && t.active_threshold == -30.0 && t.active_ratio == 4.0 && t.active_percent == 30 && t.agc_on && t.agc_target == -18.0);
}
#[test] fn registry_round_trip() {
    let mut s = sanitize(&Map::new());
    s.target_apps.push(TargetCfg { name: Some("Spotify.exe".into()), agc_target: -18.0, ..Default::default() });
    s.trigger_apps.push(TriggerCfg::new(MIC_NAME, "", -45.0));
    (s.agc_gate_db, s.latency_ms, s.latency_samples, s.dark_mode) = (-42.0, 73, 5, true);
    s.default_target.agc_release_ms = 0;
    config::write(&s, &key()).unwrap();
    assert_eq!(config::load(&key()), s);
    // 저장된 모양은 다른 판들의 것 그대로
    let k = Key::open(HKEY_CURRENT_USER, &key()).unwrap();
    assert_eq!(k.string("agc_gate_db").unwrap(), "-42.0");
    for (n, t) in [("agc_gate_db", REG_SZ), ("target_apps", REG_MULTI_SZ), ("agc_enabled", REG_DWORD), ("default_target", REG_SZ)] { assert_eq!(k.typed(n).unwrap().0, t, "{n}"); }
}
#[test] fn release_steps_become_ms() {
    for step in 2..=7 {
        wipe();
        let k = Key::create(&key()).unwrap();
        k.set("agc_release", REG_DWORD, &(step as u32).to_le_bytes()).unwrap();
        k.set_string("default_target", r#"{"agc_on": false}"#).unwrap();
        k.set("target_apps", REG_MULTI_SZ, &wide(r#"{"name": "Music.exe"}"#).into_iter().chain([0]).flat_map(u16::to_le_bytes).collect::<Vec<_>>()).unwrap();
        let mut s = config::load(&key());
        near(norm_decay_s(s.default_target.agc_release_ms), 1.5 * 2f64.powi(step - 4), 1e-9, "decay");
        near(norm_up_rate(s.default_target.agc_release_ms), 5.0 * 2f64.powi(4 - step), 1e-9, "rate");
        s.default_target.agc_release_ms = 2300;
        config::write(&s, &key()).unwrap();
        let s = config::load(&key());
        assert!(s.default_target.agc_release_ms == 2300 && !s.default_target.agc_on);
    }
}
#[test] fn settings_from_4_x() {
    let k = Key::create(&key()).unwrap();
    k.set("agc_enabled", REG_DWORD, &1u32.to_le_bytes()).unwrap();
    k.set_string("agc_profiles", "{}").unwrap();
    k.set_string("default_target", r#"{"agc_on": false, "agc_target": -22}"#).unwrap();
    k.set("target_apps", REG_MULTI_SZ, &wide(r#"{"name": "Music.exe", "agc_on": false, "agc_ref": "loud"}"#).into_iter().chain([0]).flat_map(u16::to_le_bytes).collect::<Vec<_>>()).unwrap();
    let mut s = config::load(&key());
    assert!(s.agc_enabled && s.default_target.agc_on && s.default_target.agc_target == -22.0 && !s.target_apps[0].agc_on);
    s.default_target.agc_on = false;
    config::write(&s, &key()).unwrap();
    assert!(!config::load(&key()).default_target.agc_on, "switching it off later sticks");
    assert!(k.string("agc_profiles").is_some(), "old measurements are not deleted");
}
#[test] fn journal_round_trip() {
    write_journal(vec![map! { "instance_id": "a", "process_name": "x.exe", "volume": 0.4 }], &key());
    near(load_journal(&key())[0]["volume"].num().unwrap(), 0.4, 1e-9, "");
}
#[test] fn removing_every_trigger_app_survives_a_restart() {
    let s = Settings { trigger_name: "Discord.exe".into(), ..sanitize(&Map::new()) };
    config::write(&s, &key()).unwrap();
    assert!(config::load(&key()).trigger_apps.is_empty());
}
#[test] fn two_lists_of_apps() {
    let mut s = sanitize(&map! { "agc_release": 4, "target_apps": m(r#"{"name": "Game.exe", "active_on": false, "active_ratio": 6, "agc_target": -18}"#) });
    let g = &s.target_apps[0];
    assert!(g.in_duck && g.in_agc && !g.active_on);
    assert!(!add_target(&mut s, "game.EXE", true), "already listed");
    remove_target(&mut s, "Game.exe", true);
    config::write(&s, &key()).unwrap();
    s = config::load(&key());
    assert!(!s.target_apps[0].in_duck && s.target_apps[0].in_agc && s.target_apps[0].agc_target == -18.0);
    assert!(add_target(&mut s, "Game.exe", true));
    let g = &s.target_apps[0];
    assert!(s.target_apps.len() == 1 && g.active_on && g.active_ratio == 4.0 && g.agc_target == -18.0);
    remove_target(&mut s, "Game.exe", true); remove_target(&mut s, "Game.exe", false);
    assert!(s.target_apps.is_empty());
}
#[test] fn speeds_per_app_are_saved() {
    let mut s = sanitize(&map! { "agc_release_ms": 1000, "target_apps": m(r#"{"name":"Spotify.exe","agc_target":-18}"#), "default_target": r#"{"agc_target":-20}"# });
    assert_eq!((s.target_apps[0].agc_release_ms, s.default_target.agc_release_ms, s.target_apps[0].agc_attack_ms, s.default_target.agc_attack_ms), (1000, 1000, 200, 200));
    s.default_target.agc_attack_ms = 900;
    add_target(&mut s, "Discord.exe", false);
    assert_eq!((s.target_apps[1].agc_release_ms, s.target_apps[1].agc_attack_ms), (1000, 900), "a new app starts from the default row");
    (s.target_apps[0].agc_release_ms, s.target_apps[0].agc_attack_ms, s.target_apps[1].agc_release_ms) = (5000, 0, 0);
    config::write(&s, &key()).unwrap();
    assert_eq!(config::load(&key()), s);
    let c = sanitize(&map! { "target_apps": m(r#"{"name":"a.exe","agc_release_ms":99999,"agc_attack_ms":99999}"#) });
    assert_eq!((c.target_apps[0].agc_release_ms, c.target_apps[0].agc_attack_ms), (15000, 15000));
    let t = sanitize_target(&TargetCfg { active_min_percent: 35, ..Default::default() }.to_json(), &TargetCfg::default());
    assert_eq!((t.active_min_percent, sanitize_target(&Map::new(), &TargetCfg::default()).active_min_percent), (35, 0));
}
#[test] fn fader_verdicts_are_saved_and_repaired() {
    let mut s = config::load(&key());
    s.prefader_apps = vec!["brave.exe".into(), "client-win64-shipping.exe".into()];
    s.fader_checked_apps = vec!["brave.exe".into()];
    config::write(&s, &key()).unwrap();
    assert_eq!(config::load(&key()).prefader_apps, ["client-win64-shipping.exe"]);
}
#[test] fn every_own_file_name_counts_as_itself() {
    for n in ["Sound Balancer v1.5.1.exe", "Sound.Balancer.v1.5.1.exe", "SoundBalancer-v1.5.0.exe", "SoundBalancerRust-v1.6.2b.exe", "사운드 밸런서 v1.4.0.exe", "사운드 밸런서.exe", "sound_balancer.exe", "audio_ducker.exe", "오디오 더킹 v2.exe"] { assert!(is_self_app(&fold(n)), "{n}"); }
    for n in ["Discord.exe", "SoundVolumeView.exe", "Sound Recorder.exe"] { assert!(!is_self_app(&fold(n)), "{n}"); }
}
#[test] fn shortcut_numbers() {
    use hotkey::*;
    const M: i32 = 'M' as i32;
    for vk in 3..255 { if plain(vk) == vk { assert!(valid(vk) && !name(vk).trim().is_empty(), "{vk}"); if modifier_of(vk) == 0 { assert!(valid(CTRL | ALT | SHIFT | WIN | vk)); } } }
    for k in [0, 1, 2, CTRL | 1, 0xA2, 0x5C, CTRL, CTRL | 0x11, 0x100000 | 0x78, -1, i32::MAX] { assert!(!valid(k), "{k:X}"); }
    for k in [0x78, CTRL | 0x73, CTRL | ALT | M, CTRL | SHIFT | '1' as i32] { assert!(exclusive(k), "{}", name(k)); }
    for k in [M, CTRL | 'C' as i32, 0x1B, 0x2E, 0x15, 0x7B, ALT | 0x73, 5, 0x11, CTRL | ALT | 0x2E] { assert!(!exclusive(k), "{}", name(k)); }
    for (k, n) in [(CTRL | ALT | M, "Ctrl + Alt + M"), (0x78, "F9"), (SHIFT | CTRL | 0x65, "Ctrl + Shift + 숫자판 5"), (alone(CTRL | ALT), "Ctrl + Alt"), (0x15, "한/영"), (6, "마우스 앞으로")] { assert_eq!(name(k), n); }
    let mut s = sanitize(&Map::new());
    assert_eq!(s.hotkeys, [0; 4]);
    s.hotkeys = [0x78, M, alone(CTRL | WIN), 5];
    config::write(&s, &key()).unwrap();
    assert_eq!(config::load(&key()).hotkeys, s.hotkeys);
    assert_eq!(sanitize(&map! { "hotkey_power": 1, "hotkey_duck": -5, "hotkey_pause": "x" }).hotkeys, [0; 4]);
}
#[test] fn what_is_pressed_is_told_apart() {
    use hotkey::*;
    const M: i32 = 'M' as i32;
    let (mut k, mut now) = (KeyTracker::default(), 0.0);
    macro_rules! e { ($vk:expr, $d:expr) => {{ now += 0.05; k.event($vk, $d, now, |_| false) }} }
    assert_eq!([e!(M, true), e!(M, true), e!(M, false)], [M, 0, 0]);
    assert_eq!([e!(0xA2, true), e!(M, true), e!(M, false), e!(0xA2, false)], [0, CTRL | M, 0, 0]);
    assert_eq!([e!(0xA3, true), e!(0xA3, false)], [0, alone(CTRL)]);
    e!(0x11, true); e!(0x12, true);
    assert_eq!([e!(0x11, false), e!(0x12, false)], [alone(CTRL | ALT), 0]);
    e!(0x11, true); assert_eq!(e!(1, true), CTRL | 1); e!(1, false); assert_eq!(e!(0x11, false), 0);
    e!(0x11, true); k.spoil(); assert_eq!(e!(0x11, false), 0);
    assert_eq!(e!(0x76, false), CTRL | 0x76); now += 1.0; assert_eq!(e!(0x76, false), 0x76);
    e!(0x11, true); now += 10.0; assert_eq!(e!(M, true), M, "Ctrl is up again");
}

// ───────────────────────── 말할 때 줄이기 ─────────────────────────
#[test] fn size_proportional() {
    let mut h = comp(1000, 20, 150);
    let trig = h.discord(-36.0, -60.0);
    h.comp("Spotify.exe", -50.0, 4.0);
    let (vol, meter) = h.add("Spotify.exe", 42, APP);
    h.run(1.0); near(vol.v(), 1.0, 1e-6, "");
    trig.set(-40.0); h.run(1.0); near(vol.v(), 1.0, 1e-6, "");
    trig.set(-30.0); h.run(1.0);
    near(h.gr("spotify.exe"), 15.0, 0.15, "gr"); near(h.st("spotify.exe").input, -30.0, 0.2, "own level");
    meter.source.set(-45.0); h.run(1.0); near(h.gr("spotify.exe"), 3.75, 0.15, "");
    meter.source.set(-55.0); h.run(1.0); less(h.gr("spotify.exe"), 0.05, "");
}
#[test] fn return_delay_holds_the_floor() {
    let mut h = comp(1000, 20, 150);
    let trig = h.discord(-36.0, -30.0);
    h.comp("Spotify.exe", -50.0, 4.0);
    h.add("Spotify.exe", 42, APP);
    h.run(1.0);
    trig.set(-60.0); h.run(0.9); greater(h.gr("spotify.exe"), 14.5, "");
    h.run(0.6); less(h.gr("spotify.exe"), 5.0, "");
}
#[test] fn reduction_is_kept_while_the_app_is_silent() {
    let mut h = comp(500, 1, 500);
    let trig = h.discord(-36.0, -20.0);
    h.comp("Game.exe", -40.0, 20.0);
    let (vol, m) = h.add("Game.exe", 42, App { db: -20.0, ..APP });
    h.run(1.0); places(vol.v(), 0.1, 3, "");
    m.source.set(-70.0); h.run(1.5); places(vol.v(), 0.1, 3, "held through the pause");
    m.source.set(-45.0); h.run(2.0); greater(vol.v(), 0.9, "a quiet app is let go");
    trig.set(-60.0); m.source.set(-70.0); h.run(2.0); places(vol.v(), 1.0, 3, "back");
}
#[test] fn zero_times_are_immediate() {
    let mut h = comp(0, 0, 0);
    let trig = h.discord(-36.0, -60.0);
    h.comp("Game.exe", -40.0, 20.0);
    let vol = h.vol("Game.exe", 42, 1.0, -20.0);
    h.run(0.5);
    trig.set(-20.0); h.run(0.15); less(vol.v(), 0.15, "down at once");
    trig.set(-60.0); h.run(0.15); greater(vol.v(), 0.95, "back at once");
}
#[test] fn minimum_volume() {
    let mut h = comp(500, 1, 150);
    let trig = h.discord(-36.0, -30.0);
    h.target("Spotify.exe", |t| { t.active_on = true; t.active_threshold = -40.0; t.active_ratio = 20.0; t.active_min_percent = 20; });
    let vol = h.vol("Spotify.exe", 42, 1.0, -14.0);
    h.run(1.0); places(vol.v(), 0.2, 3, "floor");
    trig.set(-60.0); h.run(0.3); places(vol.v(), 0.2, 3, "floor while holding");
    h.s.target_apps[0].active_min_percent = 0;
    trig.set(-30.0); h.run(1.0); near(vol.v(), 0.05, 0.002, "no floor at 0 %");
}
#[test] fn app_heard_late_is_not_over_ducked() {
    let mut h = H::new(|s| { s.active_enabled = true; s.active_style = "comp".into(); s.restore_hold_ms = 500; s.active_attack_ms = 1; s.active_release_ms = 500; s.duck_knee_db = 0; });
    h.fixed_latency = Some(0.09); h.meter_window = METER_WINDOW_S;
    let trig = h.discord(-36.0, -60.0);
    h.comp("Game.exe", -40.0, 20.0);
    let (vol, _) = h.add("Game.exe", 42, App { db: -20.0, lag: 0.3, window: METER_WINDOW_S, ..APP });
    h.run(2.0);
    let mut min = 1f64;
    for _ in 0..10 { trig.set(-20.0); for _ in 0..15 { h.run(0.1); min = min.min(vol.v()); } trig.set(-60.0); h.run(0.4); }
    greater(min, 0.09, "never far below the 10 %");
}
#[test] fn volume_percent() {
    let mut h = percent(500);
    let trig = h.discord(-36.0, -30.0);
    h.percent("Spotify.exe", 25);
    let vol = h.vol("Spotify.exe", 42, 1.0, -30.0);
    h.run(0.3); places(vol.v(), 0.25, 3, "");
    trig.set(-60.0); h.run(0.3); places(vol.v(), 0.25, 3, "hold");
    h.run(0.5); places(vol.v(), 1.0, 3, "");
}
#[test] fn changed_values_apply_while_running() {
    for smooth in [false, true] {
        let mut h = duck(|s| { s.active_style = "duck".into(); s.restore_hold_ms = 0; s.smooth_volume = smooth; s.duck_fade_ms = 300; s.restore_fade_ms = 300; });
        h.discord(-36.0, -20.0);
        h.percent("Spotify.exe", 50);
        h.s.default_target.active_on = true; h.s.default_target.active_percent = 50;
        let (a, b) = (h.vol("Spotify.exe", 42, 1.0, -30.0), h.vol("Game.exe", 43, 1.0, -30.0));
        h.run(0.6); places(a.v(), 0.5, 2, ""); places(b.v(), 0.5, 2, "");
        h.s.target_apps[0].active_percent = 10; h.s.default_target.active_percent = 20;
        h.run(0.6); places(a.v(), 0.1, 2, "listed"); places(b.v(), 0.2, 2, "default");
    }
    let mut c = comp(0, 30, 300);
    c.discord(-36.0, -20.0);
    c.comp("Game.exe", -40.0, 2.0);
    c.vol("Game.exe", 42, 1.0, -20.0);
    c.run(0.6); near(c.gr("game.exe"), 10.0, 0.3, "2:1"); near(c.st("game.exe").comp_over, 20.0, 0.3, "over");
    c.s.target_apps[0].active_ratio = 4.0; c.run(0.6); near(c.gr("game.exe"), 15.0, 0.3, "ratio");
    c.s.target_apps[0].active_threshold = -30.0; c.run(1.0); near(c.gr("game.exe"), 7.5, 0.3, "threshold");
    assert!(c.gate_on);
}
#[test] fn steady_when_the_reduced_app_measures_below_60() {
    let mut h = comp(0, 30, 300);
    h.discord(-36.0, -20.0);
    h.comp("Quiet.exe", -60.0, LIMITER_RATIO);
    h.vol("Quiet.exe", 42, 1.0, -56.0);
    h.run(1.0);
    for _ in 0..40 { h.run(0.05); greater(h.gr("quiet.exe"), 3.5, "never lets go"); }
}
#[test] fn trigger_family_is_not_ducked() {
    let mut h = percent(0);
    h.discord(-36.0, -20.0);
    h.s.default_target.active_on = true; h.s.default_target.active_percent = 10;
    let vol = h.vol("Helper.exe", 77, 1.0, -30.0);
    h.protected_pids = BTreeSet::from([77]);
    h.run(0.3); near(vol.v(), 1.0, 1e-6, "");
}

// ───────────────────────── 볼륨 움직이기 ─────────────────────────
fn vc(smooth: bool) -> (H, Rc<Trig>, Rc<Vol>) {
    let mut h = H::new(|s| { s.active_enabled = true; s.active_style = "duck".into(); s.smooth_volume = smooth; s.restore_fade_ms = 0; });
    let t = h.discord(-36.0, -60.0);
    h.percent("Spotify.exe", 10);
    let v = h.vol("Spotify.exe", 42, 1.0, -30.0);
    (h, t, v)
}
#[test] fn a_big_cut_glides_in_small_steps() {
    let (mut h, t, v) = vc(true);
    h.run(0.2); t.set(-20.0);
    let start = v.writes();
    h.run(0.4);
    let steps = v.log.borrow()[start..].to_vec();
    greater(steps.iter().find(|p| p.1 <= 0.1005).unwrap().0 - steps[0].0, 0.0899, "20 dB takes a while");
    let mut prev = 1.0;
    for p in steps { less((p.1 - prev).abs(), 0.1201, "one step"); prev = p.1; }
}
#[test] fn smooth_glides_and_stops() {
    let (mut h, t, v) = vc(true);
    h.run(0.2); t.set(-20.0);
    let start = v.writes();
    h.run(0.3);
    let mut values: Vec<f64> = v.log.borrow()[start..].iter().map(|p| p.1).collect();
    assert!(values.len() >= 3 && values.iter().any(|v| *v > 0.15 && *v < 0.95), "{values:?}");
    places(v.v(), 0.1, 3, "");
    let n = values.len();
    values.sort_by(f64::total_cmp); values.dedup();
    assert!(values.len() == n && h.ramps.is_empty());
    t.set(-60.0); h.run(0.3); places(v.v(), 1.0, 3, "");
}
#[test] fn jumps_when_smooth_is_off_and_rarely_reads() {
    let (mut h, t, v) = vc(false);
    t.set(-20.0); h.run(0.5);
    assert_eq!(v.writes(), 2); near(v.v(), 0.1, 1e-6, "");
    let reads = v.reads.get();
    h.run(2.0);
    assert!(v.reads.get() - reads <= 10, "{}", v.reads.get() - reads);
}
#[test] fn slider_move_adopted() {
    let (mut h, t, v) = vc(false);
    t.set(-20.0); h.run(0.3); v.v.set(0.05); h.run(0.6); t.set(-60.0); h.run(0.3);
    places(v.v(), 0.5, 2, "");
}

// ───────────────────────── 사라진 앱 ─────────────────────────
fn vanish() -> (H, Rc<Trig>, Rc<Vol>) {
    let mut h = percent(0);
    let t = h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20);
    let v = h.add("Game.exe", 5, App { v: 0.8, sid: "headset-session", ..APP }).0;
    (h, t, v)
}
#[test] fn vanished_session_restored_when_reachable() {
    let (mut h, _, v) = vanish();
    h.run(0.3); places(v.v(), 0.16, 3, "");
    h.f.sessions.borrow_mut().clear();
    h.run(1.1); places(v.v(), 0.8, 3, "");
    assert_eq!(h.pending.len(), 1, "kept until the app opens again");
}
#[test] fn vanished_session_restored_when_the_device_comes_back() {
    let (mut h, t, v) = vanish();
    h.run(0.3);
    let old = h.f.sessions.borrow_mut().remove(0);
    v.broken.set(true); h.run(1.1);
    assert_eq!(h.pending.len(), 1);
    near(load_journal(&key())[0]["volume"].num().unwrap(), 0.8, 1e-6, "journal");
    t.set(-60.0); v.broken.set(false);
    h.f.sessions.borrow_mut().push(old);
    h.run(1.1); places(v.v(), 0.8, 3, ""); assert!(h.pending.is_empty());
}

// ───────────────────────── 늦게 들리는 시간 ─────────────────────────
#[test] fn learns_the_meter_delay() {
    let mut h = percent(0);
    h.fixed_latency = None; h.meter_window = 0.1; h.latency.window_s = 0.1;
    let trig = h.discord(-36.0, -60.0);
    h.percent("Spotify.exe", 25);
    h.add("Spotify.exe", 42, App { db: -25.0, lag: 0.08, window: 0.1, ..APP });
    for _ in 0..6 { trig.set(-20.0); h.run(1.5); trig.set(-60.0); h.run(1.5); }
    assert!(h.latency.learned >= 3, "{}", h.latency.learned);
    near(h.latency_s(), 0.08, 0.015, "");
    assert_eq!(h.s.latency_ms, (h.latency_s() * 1000.0).round_ties_even() as i32);
    assert!(h.f.saves.get() > 0);
}
#[test] fn compensation_uses_the_delay() {
    let worst = |lat: f64| {
        let mut h = percent(0);
        h.fixed_latency = Some(lat); h.meter_window = 0.1;
        let trig = h.discord(-36.0, -60.0);
        h.percent("Spotify.exe", 25);
        h.add("Spotify.exe", 42, App { db: -25.0, lag: 0.08, window: 0.1, ..APP });
        h.run(1.0); trig.set(-20.0);
        (0..20).fold(0f64, |w, _| { h.run(0.05); w.max((h.st("spotify.exe").input + 25.0).abs()) })
    };
    less(worst(0.08), 0.5, "right"); greater(worst(0.0), 5.0, "none");
}

// ───────────────────────── 곡선과 듣는 앱 키우기 ─────────────────────────
#[test] fn fades_follow_their_curves() {
    let down = |curve: &str| {
        let mut h = duck(|s| { s.active_style = "duck".into(); s.duck_fade_ms = 1000; s.duck_attack_curve = curve.into(); });
        h.discord(-36.0, -20.0);
        h.percent("Spotify.exe", 10);
        let v = h.vol("Spotify.exe", 42, 1.0, -30.0);
        h.run(0.5); let half = db(v.v());
        h.run(0.6); near(db(v.v()), -20.0, 0.15, curve);
        half
    };
    near(down("linear"), -10.0, 1.2, "linear"); near(down("smooth"), -10.0, 2.0, "smooth"); near(down("fast"), -15.0, 1.5, "fast"); near(down("slow"), -5.0, 1.5, "slow");
    let up = |curve: &str| {
        let mut h = duck(|s| { s.active_style = "duck".into(); s.restore_fade_ms = 1000; s.duck_release_curve = curve.into(); });
        let t = h.discord(-36.0, -20.0);
        h.percent("Spotify.exe", 10);
        let v = h.vol("Spotify.exe", 42, 1.0, -30.0);
        h.run(0.3); t.set(-60.0); h.run(0.25); let q = db(v.v());
        h.run(1.0); places(v.v(), 1.0, 3, curve);
        q
    };
    less(up("slow"), up("linear") - 2.0, "slow release");
}
#[test] fn a_burst_after_a_quiet_moment_is_reduced_at_once() {
    let mut h = comp(300, 30, 500);
    h.discord(-36.0, -20.0);
    h.comp("Game.exe", -40.0, 4.0);
    let m = h.add("Game.exe", 42, App { db: -20.0, ..APP }).1;
    h.run(0.5); near(h.gr("game.exe"), 15.0, 0.3, "loud");
    m.source.set(-45.0); h.run(0.2); greater(h.gr("game.exe"), 14.0, "short gap");
    m.source.set(-20.0); h.run(0.05); greater(h.gr("game.exe"), 14.0, "next burst");
}
#[test] fn ratio_above_10_is_a_limiter() {
    near(knee_gain_reduction(-20.0, -40.0, 10.0, 0.0), 18.0, 1e-9, "10:1");
    for r in [LIMITER_RATIO, 10.5] { near(knee_gain_reduction(-20.0, -40.0, r, 0.0), 20.0, 1e-9, "∞"); }
    let mut h = comp(0, 30, 500);
    h.discord(-36.0, -20.0);
    h.comp("Game.exe", -40.0, LIMITER_RATIO);
    let v = h.vol("Game.exe", 42, 1.0, -20.0);
    h.run(0.5); near(db(v.v()), -20.0, 0.3, "at the threshold");
}
#[test] fn release_finishes_within_its_time() {
    let mut h = comp(0, 30, 500);
    let t = h.discord(-36.0, -20.0);
    h.comp("Game.exe", -40.0, 4.0);
    h.vol("Game.exe", 42, 1.0, -20.0);
    h.run(0.1); greater(h.gr("game.exe"), 14.0, "attack");
    t.set(-60.0); h.run(0.55); less(h.gr("game.exe"), 1.0, "released");
}
#[test] fn trigger_app_raised_while_ducking() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.duck_trigger_boost_db = 6; s.active_attack_ms = 10; s.active_release_ms = 50; });
    let (dv, dm) = h.add("Discord.exe", 1, App { v: 0.5, db: -60.0, ..APP });
    h.listen(TriggerCfg::new("Discord.exe", "", -36.0), dm.clone());
    h.protected_pids = BTreeSet::from([1]);
    h.percent("Spotify.exe", 25);
    let sp = h.vol("Spotify.exe", 42, 1.0, -30.0);
    dm.source.set(-24.0); h.run(1.0);
    near(db(dv.v() / 0.5), 6.0, 0.2, "boost"); places(sp.v(), 0.25, 2, "");
    near(h.trigger_readings["discord.exe"], -30.0, 0.5, "gate ignores our boost");
    dm.source.set(-60.0); h.run(1.0);
    places(dv.v(), 0.5, 2, ""); places(sp.v(), 1.0, 2, "");
}
#[test] fn trigger_app_is_normalized_but_never_ducked() {
    for target in [-45.0, -20.0] { for on in [true, false] {
        let mut h = H::new(|s| { s.active_enabled = true; s.agc_enabled = true; s.active_style = "duck".into(); s.smooth_volume = false; s.agc_min_volume = 1; });
        let d = &mut h.s.default_target;
        (d.agc_on, d.agc_target, d.active_on, d.active_percent) = (true, target, true, 25);
        let source = if target < -36.0 { -24.0 } else { -34.0 };
        let (v, m) = h.add("Discord.exe", 1, App { v: 0.5, db: source, ..APP });
        h.listen(TriggerCfg { on, ..TriggerCfg::new("Discord.exe", "", -36.0) }, m);
        if on { h.protected_pids = BTreeSet::from([1]); } else { h.f.triggers.borrow_mut().clear(); }
        h.run(20.0);
        near(source + db(v.v()), target.min(source), 1.0, "normalized");
        near(h.st("discord.exe").gr, 0.0, 0.01, "never ducked");
        if on { near(h.trigger_readings["discord.exe"], source + db(0.5), 0.5, "own level"); assert_eq!(h.gate_on, target < -36.0); }
    } }
}

// ───────────────────────── 소리 크기 맞추기 ─────────────────────────
#[test] fn app_measured_before_its_volume_is_found() {
    let mut h = agc(|s| { s.smooth_volume = true; s.agc_min_volume = 1; s.loudness_cap = false; });
    let (game, m) = h.add("Game.exe", 1, App { db: -20.0, ..APP });
    m.pre.set(true);
    let n = h.add("Normal.exe", 2, App { db: -20.0, ..APP }).1;
    let (loud, l) = h.add("Loud.exe", 3, App { db: -6.0, ..APP });
    let mut r = rng(11);
    for _ in 0..600 { m.source.set(-20.0 + r.swing(10.0)); n.source.set(-20.0 + r.swing(10.0)); l.source.set(-6.0 + r.swing(10.0)); h.run(0.1); }
    assert_eq!(h.s.prefader_apps, ["game.exe"]);
    greater(db(game.v()), -8.0, "not pushed to the minimum"); less(db(loud.v()), -6.0, "the loud app is still turned down");
    let mut d = comp(500, 1, 150);
    d.s.prefader_apps = vec!["game.exe".into()];
    d.discord(-36.0, -20.0);
    d.comp("Game.exe", -40.0, 20.0);
    let (dv, dm) = d.add("Game.exe", 1, App { db: -20.0, ..APP });
    dm.pre.set(true);
    d.run(3.0); places(dv.v(), 0.1, 3, "limiter: 10 %, not less");
}
#[test] fn a_checked_app_is_never_flagged_later() {
    let mut h = agc(|s| { s.smooth_volume = true; s.agc_min_volume = 1; s.loudness_cap = false; s.fader_checked_apps = vec!["brave.exe".into()]; });
    h.add("brave.exe", 1, App { db: -10.0, ..APP }).1.pre.set(true);
    h.run(30.0);
    assert!(h.s.prefader_apps.is_empty());
}
#[test] fn the_wiggle_tells_them_apart() {
    let mut h = agc(|s| { s.smooth_volume = true; s.agc_min_volume = 1; });
    h.probe_enabled = true; h.fixed_latency = Some(0.08); h.meter_window = 0.1;
    let a = App { db: -20.0, lag: 0.08, window: 0.1, ..APP };
    let ((game, m), (normal, n), (loud, l)) = (h.add("Game.exe", 1, a), h.add("Normal.exe", 2, a), h.add("Loud.exe", 3, App { db: -8.0, ..a }));
    m.pre.set(true);
    let (mut r, mut lowest) = (rng(5), 0f64);
    for _ in 0..3000 { m.source.set(-20.0 + r.swing(8.0)); n.source.set(-20.0 + r.swing(8.0)); l.source.set(-8.0 + r.swing(8.0)); h.run(0.1); lowest = lowest.min(db(game.v())); }
    assert_eq!(h.s.prefader_apps, ["game.exe"]);
    assert!(has(&h.s.fader_checked_apps, "normal.exe") && has(&h.s.fader_checked_apps, "loud.exe"), "{:?}", h.s.fader_checked_apps);
    greater(lowest, -17.0, "never pushed far down"); greater(db(game.v()), -6.0, "back up once known"); less(db(loud.v()), -6.0, "loud still turned down");
    for x in [&m, &n, &l] { x.source.set(-20.0); }
    h.run(5.0); near(db(normal.v()), 0.0, 0.3, "no more wiggling");
}
#[test] fn loudness_safeguard() {
    for on in [true, false] {
        let mut h = agc(|s| { s.smooth_volume = true; s.agc_min_volume = 1; s.loudness_cap = on; });
        let (v, m) = h.add("Game.exe", 1, App { db: -10.0, ..APP });
        m.pre.set(true);
        h.run(3.0);
        if on { near(db(v.v()), -15.0, 1.0, "nothing louder than −5 believed"); } else { less(db(v.v()), -20.0, "without it the app sinks"); }
    }
    let mut h = agc(|_| {});
    let v = h.vol("Real.exe", 1, 1.0, -2.0);
    h.run(3.0); near(db(v.v()), -15.0, 1.0, "known cost");
}
#[test] fn normalize_basics() {
    let mut h = agc(|_| {});
    let (loud, quiet) = (h.vol("Loud.exe", 1, 1.0, -8.0), h.vol("Quiet.exe", 2, 0.5, -32.0));
    h.run(1.0); less(db(loud.v()), -9.0, "most of the way after 1 s");
    h.run(10.0); near(db(loud.v()) - 8.0, -20.0, 0.3, "loud at the target"); places(quiet.v(), 1.0, 2, "quiet raised as far as it goes");
    let mut h = agc(|_| {});
    let (a, b) = (h.vol("GameA.exe", 1, 0.1, -15.0), h.vol("GameB.exe", 2, 1.0, -8.0));
    h.run(20.0); near(db(a.v()) - 15.0, -20.0, 0.3, "a"); near(db(b.v()) - 8.0, -20.0, 0.3, "b");
    let mut h = agc(|s| s.agc_min_volume = 20);
    let (q, l) = (h.vol("Quiet.exe", 1, 0.5, -30.0), h.vol("Loud.exe", 2, 1.0, -5.0));
    h.run(20.0); places(q.v(), 1.0, 2, "headroom"); places(l.v(), 0.2, 2, "minimum");
}
#[test] fn normalize_follows_the_sound() {
    let mut h = agc(|_| {});
    let (v, m) = h.add("Game.exe", 7, APP);
    h.run(15.0); places(v.v(), 1.0, 2, "quiet scene");
    m.source.set(-10.0); h.run(1.5); less(db(v.v()), -7.0, "fight turned down");
    h.run(5.0); near(db(v.v()), -10.0, 0.3, "fight at the target");
    m.source.set(-30.0); h.run(1.0); less(db(v.v()), -5.0, "not raised at once");
    h.run(15.0); places(v.v(), 1.0, 2, "raised after a while");
}
#[test] fn normalize_speeds() {
    let up = |ms: i32, wait: f64| {
        let mut h = agc(|s| s.default_target.agc_release_ms = ms);
        let (v, m) = h.add("Game.exe", 7, App { db: -5.0, ..APP });
        h.run(10.0); let low = db(v.v());
        m.source.set(-25.0); h.run(wait);
        db(v.v()) - low
    };
    greater(up(375, 3.0), up(1500, 3.0) + 2.0, ""); greater(up(1500, 3.0), up(12000, 3.0) + 2.0, "");
    for ms in [1500, 3000, 12000] { near(up(ms, ms as f64 / 1000.0), 4.0, 0.7, "about 4 dB in the time shown"); }
    near(norm_up_rate(99999), norm_up_rate(15000), 1e-9, ""); near(norm_down_rate(DEFAULT_ATTACK_MS), 20.0, 1e-9, "");
    let cut = |ms: i32, wait: f64| {
        let mut h = agc(|s| s.default_target.agc_attack_ms = ms);
        let (v, m) = h.add("Game.exe", 7, App { db: -20.0, ..APP });
        h.run(5.0); m.source.set(-5.0); h.run(wait);
        -db(v.v())
    };
    for ms in [1000, 3000, 8000] { near(cut(ms, ms as f64 / 1000.0), 4.0, 0.7, "down"); }
    for ms in [0, 200, 3000] { near(cut(ms, 20.0), 15.0, 0.5, "gets there"); }
    greater(cut(0, 0.2), 14.0, "0: at once"); less(cut(15000, 1.0), 1.0, "slowly");
}
#[test] fn release_time_0_stays_steady() {
    for smooth in [false, true] {
        let mut h = agc(|s| { s.default_target.agc_release_ms = 0; s.smooth_volume = smooth; });
        let (v, m) = h.add("Game.exe", 7, App { db: -5.0, lag: 0.07, window: 0.1, ..APP });
        h.run(10.0); near(db(v.v()), -15.0, 0.5, "at the target");
        let t = h.f.t.get(); h.tick(t, 0.0);
        m.source.set(-15.0); h.run(1.5);
        for _ in 0..40 { h.run(0.05); near(db(v.v()), -5.0, 0.5, "no pumping"); }
    }
}
#[test] fn pauses_never_raise_the_volume() {
    let mut h = agc(|_| {});
    let (v, m) = h.add("Voice.exe", 7, App { db: -10.0, ..APP });
    h.run(10.0); let talking = v.v();
    m.source.set(-58.0); h.run(30.0); places(v.v(), talking, 3, "held");
    let fresh = h.vol("Silent.exe", 8, 0.7, -60.0);
    h.run(10.0); places(fresh.v(), 0.7, 3, "left alone");
}
#[test] fn steady_sound_settles_without_bouncing() {
    let mut h = agc(|s| s.agc_min_volume = 0);
    let (v, m) = h.add("Game.exe", 7, App { v: 0.3, db: -45.0, lag: 0.25, window: 0.4, ..APP });
    h.fixed_latency = Some(0.25); h.meter_window = 0.4; h.s.default_target.agc_target = -40.0;
    h.run(20.0); m.source.set(-5.0); h.run(2.0);
    let (mut lowest, mut rise) = (9f64, 0f64);
    for _ in 0..300 { h.run(0.05); let d = db(v.v()); rise = rise.max(d - lowest); lowest = lowest.min(d); }
    less(rise, 0.5, "went back up"); near(db(v.v()), -35.0, 0.5, "target");
    let before = db(v.v()); h.run(20.0); near(db(v.v()), before, 0.2, "stays put");
}
#[test] fn normalize_changes_and_switches() {
    let mut h = agc(|_| {});
    h.target("Game.exe", |t| t.agc_on = true);
    let v = h.vol("Game.exe", 7, 1.0, -10.0);
    h.run(10.0); h.s.target_apps[0].agc_target = -26.0; h.run(2.0); near(db(v.v()), -16.0, 0.3, "target change");
    let mut h = agc(|_| {});
    h.f.own.set(Some(0.18));
    let v = h.vol("Game.exe", 7, 0.5, -10.0);
    h.run(15.0); near(h.st("game.exe").agc_level.unwrap(), -10.0, 0.3, "own slider corrected"); places(v.v(), 10f64.powf(-0.5), 2, "");
    h.f.own.set(Some(1.0));
    h.s.agc_enabled = false; h.run(5.0);
    places(v.v(), 0.5, 3, "off restores"); assert!(h.originals.is_empty() && h.state.get("game.exe").is_none_or(|s| s.agc_level.is_none()));
    let mut h = agc(|_| {});
    h.target("Music.exe", |_| {});
    let (a, b) = (h.vol("Music.exe", 1, 0.8, -5.0), h.vol("Game.exe", 2, 0.8, -5.0));
    h.run(10.0); places(a.v(), 0.8, 3, "left alone"); less(b.v(), 0.3, "turned down");
}
#[test] fn each_app_is_raised_at_its_own_speed() {
    let mut h = agc(|_| {});
    h.target("Call.exe", |t| { t.agc_on = true; t.agc_release_ms = 300; });
    h.target("Music.exe", |t| { t.agc_on = true; t.agc_release_ms = 8000; });
    let all = ["Call.exe", "Music.exe", "Other.exe"];
    let ms: Vec<_> = all.iter().zip(1..).map(|(n, p)| h.add(n, p, App { db: -5.0, ..APP }).1).collect();
    h.run(4.0); for n in all { near(h.st(&fold(n)).agc_gain, -15.0, 0.5, n); }
    for m in ms { m.source.set(-15.0); }
    h.run(1.5);
    let g: Vec<f64> = all.iter().map(|n| h.st(&fold(n)).agc_gain).collect();
    greater(g[0], g[2] + 2.0, "call"); greater(g[2], g[1] + 1.0, "music");
    h.run(60.0); for n in all { near(h.st(&fold(n)).agc_gain, -5.0, 0.5, n); }
}

// ───────────────────────── 전체 볼륨으로 키우기 ─────────────────────────
type Mb = (H, (Rc<Vol>, Rc<Meter>), (Rc<Vol>, Rc<Meter>));
fn mb(on: bool) -> Mb {
    let mut h = agc(|s| { s.agc_min_volume = 1; s.agc_master_boost = on; });
    h.s.agc_gate_db = -50.0;
    let (q, l) = (h.add("Quiet.exe", 1, APP), h.add("Loud.exe", 2, App { db: -14.0, ..APP }));
    (h, q, l)
}
#[test] fn quiet_app_reaches_the_target_through_the_master() {
    let (mut h, q, l) = mb(true);
    h.run(45.0);
    let m = h.f.master.get();
    near(m, -10.0, 0.3, "master +10"); near(q.1.level_db() + m + 20.0, -20.0, 0.5, "quiet"); near(l.1.level_db() + m + 20.0, -20.0, 0.5, "loud");
    assert!(load_journal(&key()).iter().any(|i| i.get("master_db").is_some_and(|d| (d.num().unwrap() + 20.0).abs() < 1e-9)));
    h.end(); places(h.f.master.get(), -20.0, 3, ""); places(q.0.v(), 1.0, 3, ""); places(l.0.v(), 1.0, 3, "");
    let (mut h, q, _) = mb(false);
    h.run(45.0); assert!(h.f.master_log.borrow().is_empty()); near(q.1.level_db(), -30.0, 0.3, "off");
}
#[test] fn user_moving_the_master_is_respected() {
    let (mut h, ..) = mb(true);
    h.run(45.0); h.f.master.set(h.f.master.get() - 6.0); h.run(5.0);
    near(h.master_base.unwrap(), -26.0, 0.3, ""); h.end(); places(h.f.master.get(), -26.0, 3, "");
}
fn raised_then_gone(stop: bool) -> H {
    let (mut h, ..) = mb(true);
    h.run(45.0); near(h.f.master.get(), -10.0, 0.3, "raised");
    h.f.unplugged.set(true); h.run(1.0);
    if stop { h.end(); }
    h.f.unplugged.set(false);
    h
}
#[test] fn headphones_unplugged_while_the_master_is_raised() {
    let mut h = raised_then_gone(false);
    h.end(); near(h.f.master.get(), -20.0, 0.01, "stopped right after");
    let mut h = raised_then_gone(false);
    h.run(45.0); near(h.master_base.unwrap(), -20.0, 0.01, "the user's"); near(h.f.master.get(), -10.0, 0.3, "raised again");
    h.end(); near(h.f.master.get(), -20.0, 0.01, "stopped later");
    raised_then_gone(true);
    let mut h = H::again(|_| {});
    h.f.unplugged.set(true); h.recover(); assert_eq!(load_journal(&key()).len(), 1, "device not here yet");
    let mut h = H::again(|_| {});
    h.f.master.set(-10.0); h.recover(); near(h.f.master.get(), -20.0, 0.01, ""); assert!(load_journal(&key()).is_empty());
}
#[test] fn no_output_device_is_a_quiet_retry() {
    let (mut h, ..) = mb(true);
    h.f.unplugged.set(true); h.run(30.0);
    assert!(h.f.opens.get() <= 16, "{}", h.f.opens.get());
    assert_eq!(h.lines.iter().filter(|l| l.contains("MASTER_FAIL")).count(), 1);
}
#[test] fn raised_master_few_writes() {
    let mut h = H::new(|s| { s.agc_enabled = true; s.active_enabled = false; s.agc_master_boost = true; let d = &mut s.default_target; (d.agc_on, d.agc_target, d.agc_release_ms) = (true, -20.0, 1000); });
    let loud = h.add("music.exe", 1, App { sid: "m", ..APP }).1;
    let silent = h.add("steam.exe", 2, App { v: 0.8, db: -80.0, sid: "s", ..APP }).0;
    let s = h.f.sessions.borrow()[1].clone();
    s.active.set(false);
    *h.f.default_id.borrow_mut() = Some("dev".into());
    h.run(10.0);
    let (moves, steps, writes, mut r) = (silent.writes(), h.f.master_log.borrow().len(), h.journal_writes, rng(3));
    for _ in 0..60 { loud.source.set(-34.0 + (r.next() * 9.0).floor()); h.run(0.5); less((db(silent.v() / 0.8) + h.master_boost).abs(), 1.6, "kept level"); }
    assert!(h.f.master_log.borrow().len() - steps > 200 && h.journal_writes - writes <= 4 && silent.writes() - moves < 360, "{} {} {}", h.f.master_log.borrow().len() - steps, h.journal_writes - writes, silent.writes() - moves);
    h.f.master.set(h.f.master.get() - 5.0); h.run(0.2);
    near(load_journal(&key()).iter().find_map(|x| x.get("master_db")?.num()).unwrap(), -25.0, 0.6, "on record at once");
    s.active.set(true); h.run(0.3); less((db(silent.v() / 0.8) + h.master_boost).abs(), 1.6, "level when it starts");
    h.end(); places(silent.v(), 0.8, 3, ""); near(h.f.master.get(), -25.0, 0.6, ""); assert!(load_journal(&key()).is_empty());
}
#[test] fn raised_master_does_not_make_a_trigger_app_louder() {
    for device in ["dev", "headset"] {
        let (mut h, ..) = mb(true);
        h.s.active_enabled = true; h.s.active_style = "duck".into();
        let trig = h.discord(-36.0, -60.0);
        let own = h.add("Discord.exe", 9, App { db: -60.0, device, ..APP }).0;
        h.target("Discord.exe", |_| {});
        h.protected_pids = BTreeSet::from([9]);
        h.run(45.0); near(h.master_boost, 10.0, 0.3, "");
        trig.set(-42.0 + db(own.v())); h.run(1.0);
        near(h.gate_level, -42.0, 0.3, device); assert!(!h.gate_on);
    }
}

// ───────────────────────── 이상한 앱, 이상한 때 ─────────────────────────
fn sane(v: &Vol, what: &str) { for p in v.log.borrow().iter() { assert!((0.0..=1.0).contains(&p.1), "{what}: wrote {}", p.1); } }
#[test] fn broken_readings_never_reach_a_volume() {
    for style in ["duck", "comp"] {
        let mut h = duck(|s| { s.active_style = style.into(); s.duck_knee_db = 0; s.agc_enabled = true; });
        let trig = h.discord(-36.0, -20.0);
        h.target("Game.exe", |t| { t.active_on = true; t.active_threshold = -40.0; t.agc_on = true; });
        let (vol, m) = h.add("Game.exe", 42, App { db: -20.0, ..APP });
        h.run(1.0);
        for bad in [f64::NAN, f64::INFINITY, f64::NEG_INFINITY] { m.source.set(bad); h.run(0.5); m.source.set(-20.0); h.run(0.5); }
        trig.set(f64::NAN); h.run(0.5); trig.set(-20.0); h.run(1.0);
        sane(&vol, "game");
        assert!(!h.gr("game.exe").is_nan() && !h.st("game.exe").agc_gain.is_nan());
        if style == "comp" { near(h.gr("game.exe"), 15.0, 0.5, "works afterwards"); } else { places(vol.v(), 0.3, 2, "works afterwards"); }
        trig.set(-60.0); h.run(1.0); h.end(); places(vol.v(), 1.0, 3, "restored");
    }
}
#[test] fn app_closes_while_ducked_and_opens_again() {
    let mut h = percent(0);
    let trig = h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20);
    let first = h.vol("Game.exe", 5, 0.6, -30.0);
    h.run(0.5); places(first.v(), 0.12, 3, "");
    h.clear(); h.run(0.5); places(first.v(), 0.6, 3, "put back");
    let second = h.add("Game.exe", 9, App { v: 0.6, sid: "new", ..APP }).0;
    h.run(0.5); places(second.v(), 0.12, 3, "ducked from its own volume");
    trig.set(-60.0); h.run(0.5); places(second.v(), 0.6, 3, ""); assert!(h.originals.is_empty());
}
#[test] fn closed_app_opens_again_at_its_own_volume() {
    for mode in ["original", "fixed"] {
        let mut h = duck(|s| { s.active_style = "duck".into(); s.restore_mode = mode.into(); s.restore_volume = 60; });
        let trig = h.discord(-36.0, -20.0);
        h.percent("Game.exe", 20);
        h.vol("Game.exe", 5, 0.6, -30.0);
        for round in 1..=3 {
            trig.set(-20.0); h.run(0.5);
            let left = h.close("Game.exe"); places(left, 0.12, 3, "ducked when it closed");
            h.run(0.5); trig.set(-60.0);
            let again = h.add("Game.exe", 10 + round, App { v: left, sid: &format!("s{round}"), ..APP }).0;
            h.run(0.5); places(again.v(), 0.6, 3, "put back");
            trig.set(-20.0); h.run(0.5); places(again.v(), 0.12, 3, "ducked from 60 %");
            trig.set(-60.0); h.run(0.5); places(again.v(), 0.6, 3, "back");
        }
        assert!(h.pending.is_empty());
    }
}
#[test] fn another_stream_keeps_the_apps_own_volume() {
    for same_scan in [false, true] {
        let mut h = H::new(|s| { s.agc_enabled = true; s.default_target.agc_on = true; });
        let first = h.add("brave.exe", 5, App { db: -15.4, sid: "old", ..APP }).0;
        h.run(8.0); let cut = first.v(); less(cut, 0.7, "turned down");
        if same_scan { h.close("brave.exe"); }
        let second = h.add("brave.exe", 6, App { v: cut, db: -15.4, sid: "new", ..APP }).0;
        h.run(1.0); places(h.originals["new"].base, 1.0, 3, "the user's volume is known");
        if !same_scan { h.remove("old"); h.f.meters.borrow_mut().remove(&5); }
        h.run(5.0); places(second.v(), cut, 1, "still turned down"); assert!(h.pending.is_empty());
        h.restore(); places(second.v(), 1.0, 3, "");
    }
}
fn to_twenty() -> H { duck(|s| { s.active_style = "duck".into(); s.default_target.active_on = true; s.default_target.active_percent = 20; }) }
#[test] fn stream_that_opens_at_the_old_volume_is_put_back() {
    let mut h = to_twenty();
    let trig = h.discord(-36.0, -20.0);
    let first = h.add("Game.exe", 5, App { sid: "s1", ..APP }).0;
    h.run(20.0); let low = first.v();
    trig.set(-60.0); h.run(1.0); places(first.v(), 1.0, 3, "");
    let second = h.add("Game.exe", 5, App { v: low, sid: "s2", ..APP }).0;
    h.run(1.0); places(second.v(), 1.0, 3, "second stream");
    first.v.set(0.5); h.run(0.5);
    let third = h.add("Game.exe", 5, App { v: low, sid: "s3", ..APP }).0;
    h.run(1.0); places(third.v(), 0.5, 3, "the slider just moved counts");
    trig.set(-20.0); h.run(3.0); h.end();
    places(second.v(), 1.0, 3, ""); places(first.v(), 0.5, 3, ""); places(third.v(), 0.5, 3, "");
}
#[test] fn closed_app_opens_again_with_two_streams() {
    for running in [true, false] { for gap in [0.0, 1.0] {
        let mut h = to_twenty();
        let trig = h.discord(-36.0, -20.0);
        h.add("Game.exe", 5, App { sid: "s1", ..APP });
        h.run(6.0); let low = h.close("Game.exe");
        h.run(1.0); trig.set(-60.0); h.run(2.0);
        if !running { h.end(); }
        let pass = |h: &mut H, s: f64| if running { h.run(s) } else { h.f.t.set(h.f.t.get() + s); assert!(h.waiting_to_put_back()); h.scan_sessions().unwrap(); };
        let a = h.add("Game.exe", 6, App { v: low, sid: "s2", ..APP }).0;
        if gap > 0.0 { pass(&mut h, gap); }
        let b = h.add("Game.exe", 6, App { v: low, sid: "s3", ..APP }).0;
        pass(&mut h, 1.0);
        places(a.v(), 1.0, 3, "first"); places(b.v(), 1.0, 3, "second"); assert!(h.pending.is_empty());
    } }
}
#[test] fn next_start_puts_back_after_weeks() {
    for opened in [0.2, 0.4] {
        let mut h = to_twenty();
        h.discord(-36.0, -20.0);
        h.add("Game.exe", 5, App { sid: "s1", ..APP });
        h.run(20.0); h.close("Game.exe"); h.run(1.0); h.end();
        let mut saved = load_journal(&key());
        assert_eq!(saved.len(), 1);
        saved[0].insert("saved_at".into(), (unix_now() - 60.0 * 86400.0).into());
        write_journal(saved, &key());
        let mut next = H::again(|_| {});
        let app = next.add("Game.exe", 6, App { v: opened, sid: "s2", ..APP }).0;
        next.recover(); places(app.v(), if opened == 0.2 { 1.0 } else { 0.4 }, 3, ""); assert!(next.pending.is_empty());
    }
}
#[test] fn after_a_crash_two_streams_get_their_own() {
    let mut h = to_twenty();
    h.discord(-36.0, -20.0);
    let (a, b) = (h.add("Game.exe", 5, App { sid: "s1", ..APP }).0, h.add("Game.exe", 5, App { v: 0.5, sid: "s2", ..APP }).0);
    h.run(6.0);
    let mut next = H::again(|_| {});
    next.f.sessions.borrow_mut().extend(h.f.sessions.borrow().iter().cloned());
    next.recover(); next.run(1.0);
    places(a.v(), 1.0, 3, ""); places(b.v(), 0.5, 3, "");
}
#[test] fn slider_moved_while_the_app_is_raised() {
    let mut h = H::new(|s| { s.agc_enabled = true; s.default_target.agc_on = true; s.default_target.agc_target = -10.0; });
    let app = h.add("Game.exe", 5, App { v: 0.4, sid: "s1", ..APP }).0;
    h.run(20.0); places(app.v(), 1.0, 2, "raised");
    app.v.set(0.8); h.run(0.5); places(h.originals["s1"].base, 0.8, 3, "");
    h.end(); places(app.v(), 0.8, 3, "");
}
#[test] fn windows_shutting_down_game_quit_first() {
    let mut h = percent(0);
    h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20);
    h.vol("Game.exe", 5, 0.6, -30.0);
    h.run(0.5); let left = h.close("Game.exe"); h.end();
    let mut next = H::again(|s| { s.active_style = "duck".into(); s.smooth_volume = false; s.restore_fade_ms = 0; });
    assert_eq!(next.recover(), 0);
    let t = next.discord(-36.0, -60.0);
    next.percent("Game.exe", 20);
    let again = next.add("Game.exe", 7, App { v: left, sid: "after-reboot", ..APP }).0;
    next.run(0.5); places(again.v(), 0.6, 3, "put back");
    t.set(-20.0); next.run(0.5); places(again.v(), 0.12, 3, "ducked from 60 %");
    t.set(-60.0); next.run(0.5); places(again.v(), 0.6, 3, "");
}
#[test] fn several_sessions_of_one_app() {
    let mut h = percent(0);
    let trig = h.discord(-36.0, -60.0);
    h.percent("chrome.exe", 50);
    let [a, b, c] = [(10, 1.0, "c1"), (11, 0.4, "c2"), (12, 0.0, "c3")].map(|(p, v, sid)| h.add("chrome.exe", p, App { v, sid, ..APP }).0);
    trig.set(-20.0); h.run(0.5); places(a.v(), 0.5, 3, ""); places(b.v(), 0.2, 3, ""); places(c.v(), 0.0, 3, "muted stays muted");
    trig.set(-60.0); h.run(0.5); places(a.v(), 1.0, 3, ""); places(b.v(), 0.4, 3, ""); places(c.v(), 0.0, 3, "");
    trig.set(-20.0); h.run(0.5); h.remove("c1"); a.expired.set(true); h.run(0.5); trig.set(-60.0); h.run(1.0);
    places(b.v(), 0.4, 3, "a closed one does not overwrite the others");
}
#[test] fn session_that_stops_answering() {
    let mut h = percent(0);
    h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20); h.percent("Music.exe", 50);
    let (v, ok) = (h.vol("Game.exe", 5, 0.8, -30.0), h.vol("Music.exe", 6, 1.0, -30.0));
    h.run(0.5); v.broken.set(true); h.run(0.5); places(ok.v(), 0.5, 3, "others keep working");
    h.remove("sid-Game.exe"); h.run(0.5); assert_eq!(h.pending.len(), 1);
}
#[test] fn audio_service_hiccup_does_not_drop_the_ducking() {
    let mut h = percent(0);
    let trig = h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20);
    let v = h.vol("Game.exe", 5, 1.0, -30.0);
    h.run(0.5); h.f.throw.set(true); h.run(1.0); places(v.v(), 0.2, 3, "held");
    h.f.throw.set(false); trig.set(-60.0); h.run(0.5); places(v.v(), 1.0, 3, "recovers");
}
#[test] fn special_apps_are_left_alone() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.excluded_process_names = vec!["Obs64.exe".into()]; });
    h.discord(-36.0, -20.0);
    h.s.default_target.active_on = true; h.s.default_target.active_percent = 10;
    h.percent("Discord.exe", 10);
    let all = ["Discord.exe", "obs64.exe", SYSTEM_SOUNDS, "SoundBalancer.exe", "Game.exe"].map(|n| h.vol(n, n.len() as u32 + 100, 1.0, -30.0));
    h.run(0.5);
    for (v, want) in all.iter().zip([1.0, 1.0, 1.0, 1.0, 0.1]) { places(v.v(), want, 3, ""); }
}
#[test] fn flickering_trigger() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.short_sound_ignore_ms = 200; s.restore_hold_ms = 500; });
    let trig = h.discord(-36.0, -60.0);
    h.percent("Game.exe", 20);
    let v = h.vol("Game.exe", 5, 1.0, -30.0);
    for i in 0..40 { trig.set(if i % 2 == 0 { -10.0 } else { -60.0 }); h.run(0.1); }
    places(v.v(), 1.0, 3, "clicks ignored");
    trig.set(-10.0); h.run(0.5); let n = v.writes();
    for i in 0..20 { trig.set(if i % 2 == 0 { -10.0 } else { -60.0 }); h.run(0.15); }
    assert_eq!(v.writes(), n, "held through short gaps");
}
#[test] fn settings_changed_while_ducked() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.duck_knee_db = 0; });
    h.discord(-36.0, -20.0);
    let t = |t: &mut TargetCfg| { t.active_on = true; t.active_percent = 20; t.active_threshold = -40.0; t.active_ratio = 2.0; };
    h.target("Game.exe", t);
    let v = h.vol("Game.exe", 5, 1.0, -20.0);
    h.run(0.5); places(v.v(), 0.2, 3, "");
    h.s.active_style = "comp".into(); h.run(2.0); near(db(v.v()), -10.0, 0.5, "style");
    h.s.target_apps[0].active_on = false; h.run(2.0); places(v.v(), 1.0, 2, "off for the app");
    h.s.target_apps[0].active_on = true; h.run(2.0); h.s.target_apps.clear(); h.run(2.0); places(v.v(), 1.0, 2, "removed");
    h.target("Game.exe", t); h.s.active_style = "duck".into(); h.run(0.5); h.s.active_enabled = false; h.run(3.0); places(v.v(), 1.0, 3, "ducking off");
    h.s.active_enabled = true; h.run(0.5); places(v.v(), 0.2, 3, ""); h.s.trigger_apps.clear(); h.run(3.0); places(v.v(), 1.0, 3, "trigger removed");
}
#[test] fn fixed_restore_volume() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.restore_mode = "fixed".into(); s.restore_volume = 70; });
    let t = h.discord(-36.0, -20.0);
    h.percent("Game.exe", 20);
    let v = h.vol("Game.exe", 5, 0.3, -30.0);
    h.run(0.5); t.set(-60.0); h.run(0.5); places(v.v(), 0.7, 3, "");
}
#[test] fn long_random_run_comes_back_exactly() {
    let mut r = rng(7);
    for i in 0..8 {
        let (style, smooth, norm) = (if i & 1 == 0 { "duck" } else { "comp" }, i & 2 != 0, i & 4 != 0);
        let mut h = H::new(|s| { s.active_style = style.into(); s.smooth_volume = smooth; s.agc_enabled = norm; s.short_sound_ignore_ms = 100; s.restore_hold_ms = 300; s.duck_fade_ms = 200; s.restore_fade_ms = 400; s.default_target.agc_release_ms = 375; });
        let trig = h.discord(-36.0, -60.0);
        let d = &mut h.s.default_target;
        (d.active_on, d.active_percent, d.agc_on) = (true, 25, norm);
        h.target("Spotify.exe", |t| { t.active_on = true; t.active_threshold = -45.0; t.active_ratio = LIMITER_RATIO; t.active_percent = 5; t.agc_on = norm; });
        let bases = [1.0, 0.35, 0.02, 0.8];
        let apps: Vec<_> = ["Spotify.exe", "Game.exe", "Video.exe", "Browser.exe"].iter().zip(bases).zip(100..).map(|((n, v), p)| h.add(n, p, App { v, lag: 0.08, window: 0.1, ..APP })).collect();
        h.fixed_latency = Some(0.08); h.meter_window = 0.1;
        for _ in 0..600 {
            if r.next() < 0.15 { trig.set(if r.next() < 0.5 { -60.0 } else { -70.0 + r.next() * 70.0 }); }
            for a in &apps { if r.next() < 0.2 { a.1.source.set(if r.next() < 0.2 { -120.0 } else { -70.0 + r.next() * 75.0 }); } }
            h.run(0.2);
        }
        h.end();
        for (a, b) in apps.iter().zip(bases) { sane(&a.0, style); places(a.0.v(), b, 3, "restored"); }
        assert!(h.originals.is_empty());
    }
}
#[test] fn apps_coming_and_going_leave_nothing_behind() {
    let mut h = duck(|s| { s.active_style = "comp".into(); s.agc_enabled = true; });
    h.discord(-36.0, -20.0);
    let d = &mut h.s.default_target;
    (d.active_on, d.active_threshold, d.agc_on) = (true, -50.0, true);
    for i in 0..300 { h.add(&format!("App{}.exe", i % 40), 1000 + i, App { sid: &format!("s{i}"), ..APP }); h.run(0.4); h.f.sessions.borrow_mut().remove(0); h.f.meters.borrow_mut().remove(&(1000 + i)); }
    h.clear(); h.run(65.0);
    assert_eq!(h.leftovers(), 0); assert!(h.lines.len() <= 500);
}
#[test] fn many_apps_stay_cheap() {
    let mut h = duck(|s| { s.active_style = "comp".into(); s.agc_enabled = true; s.smooth_volume = true; });
    h.discord(-36.0, -20.0);
    let d = &mut h.s.default_target;
    (d.active_on, d.active_threshold, d.agc_on) = (true, -50.0, true);
    for i in 0..150 { h.vol(&format!("App{i}.exe"), 2000 + i, 1.0, -20.0 - (i % 30) as f64); }
    h.run(2.0);
    let sw = std::time::Instant::now();
    for _ in 0..200 { let t = h.f.t.get() + 0.05; h.f.t.set(t); h.tick(t, 0.05); }
    let ms = sw.elapsed().as_secs_f64() * 5.0;
    println!("150 apps: {ms:.3} ms per tick");
    less(ms, 10.0, "ms per tick");
}
#[test] fn ducking_and_normalize_together() {
    for style in ["comp", "duck"] { for lat in [0.12, 0.05, 0.25] {
        let mut h = H::new(|s| { s.active_style = style.into(); s.agc_enabled = true; s.restore_hold_ms = 300; s.duck_knee_db = 0; s.active_attack_ms = 20; s.active_release_ms = 300; s.duck_fade_ms = 100; s.restore_fade_ms = 300; });
        let trig = h.discord(-36.0, -60.0);
        h.target("Game.exe", |t| { t.active_on = true; t.active_threshold = -50.0; t.active_ratio = 10.0; t.agc_on = true; t.agc_target = -30.0; });
        let (v, _) = h.add("Game.exe", 7, App { db: -20.0, lag: 0.12, window: 0.1, ..APP });
        h.fixed_latency = Some(lat); h.meter_window = 0.1;
        h.run(10.0);
        let (mut gr, mut lo, mut hi) = (0f64, 99f64, -99f64);
        for i in 0..40 { trig.set(if i % 2 == 0 { -10.0 } else { -60.0 }); for _ in 0..30 { h.run(0.05); let s = h.st("game.exe"); gr = gr.max(s.active_gr); if let Some(l) = s.agc_level { lo = lo.min(l); hi = hi.max(l); } } }
        trig.set(-60.0); h.run(10.0);
        less(gr, 28.5, "never deeper than the ratio"); near(lo, -20.0, 1.0, "low"); near(hi, -20.0, 1.0, "high"); near(h.st("game.exe").agc_gain, -10.0, 1.0, "gain");
        trig.set(-10.0); h.run(2.0); near(db(v.v()), if style == "comp" { -28.0 } else { -10.0 + db(0.3) }, 1.0, "total");
    } }
}
#[test] fn normalize_never_raises_a_ducked_app() {
    for style in ["duck", "comp"] {
        let mut h = H::new(|s| { s.active_style = style.into(); s.agc_enabled = true; s.restore_hold_ms = 300; s.duck_knee_db = 0; s.duck_fade_ms = 300; s.restore_fade_ms = 600; });
        let trig = h.discord(-36.0, -60.0);
        h.target("Game.exe", |t| { t.active_on = true; t.active_threshold = -50.0; t.active_ratio = LIMITER_RATIO; t.active_percent = 5; t.agc_on = true; t.agc_target = -30.0; });
        h.add("Game.exe", 7, App { db: -20.0, lag: 0.05, window: 0.1, ..APP });
        h.fixed_latency = Some(0.5); h.meter_window = 0.1;
        h.run(10.0); let before = h.st("game.exe").agc_level.unwrap();
        trig.set(-10.0); h.run(6.0); near(h.st("game.exe").agc_level.unwrap(), before, 0.3, "estimate left alone"); near(h.st("game.exe").agc_gain, -10.0, 0.5, "did not move");
        for i in 0..30 { trig.set(if i % 3 == 2 { -60.0 } else { -10.0 }); h.run(1.5); }
        trig.set(-60.0); h.run(10.0); near(h.st("game.exe").agc_level.unwrap(), -20.0, 0.5, "own loudness"); near(h.st("game.exe").agc_gain, -10.0, 0.5, "gain");
    }
}
#[test] fn own_slider_at_0_or_tiny() {
    let mut h = duck(|s| { s.active_style = "comp".into(); s.agc_enabled = true; });
    h.discord(-36.0, -20.0);
    h.target("Game.exe", |t| { t.active_on = true; t.active_threshold = -40.0; t.agc_on = true; });
    let v = h.vol("Game.exe", 5, 1.0, -20.0);
    for own in [0.0, 0.0005, 0.01, 1.0] { h.f.own.set(Some(own)); h.run(2.0); }
    sane(&v, "game");
    assert!(h.lines.iter().filter(|l| l.contains("OWN_MUTED")).count() <= 2);
}
#[test] fn trigger_boost_that_does_not_fit_does_not_flutter() {
    for start in [1.0, 0.8, 0.3] {
        let mut h = H::new(|s| { s.active_style = "duck".into(); s.duck_trigger_boost_db = 6; });
        h.percent("Game.exe", 30);
        let m = h.add("Discord.exe", 1, App { v: start, db: -33.0 - db(start), lag: 0.05, window: 0.1, ..APP }).1;
        h.fixed_latency = Some(0.05); h.meter_window = 0.1;
        h.protected_pids = BTreeSet::from([1]);
        h.listen(TriggerCfg::new("Discord.exe", "", -36.0), m.clone());
        h.vol("Game.exe", 7, 1.0, -30.0);
        let (mut flips, mut last) = (0, false);
        for _ in 0..200 { h.run(0.05); if h.gate_on != last { flips += 1; last = h.gate_on; } }
        assert_eq!(flips, 1);
        m.source.set(-40.0 - db(start)); h.run(2.0); assert!(!h.gate_on, "lets go");
    }
}
fn leveled() -> (H, Rc<Vol>) {
    let mut h = H::new(|s| { s.active_enabled = false; s.agc_enabled = true; });
    h.target("Game.exe", |t| t.agc_on = true);
    let v = h.vol("Game.exe", 7, 1.0, -10.0);
    h.run(10.0);
    (h, v)
}
#[test] fn slider_pulled_to_0() {
    let (mut h, v) = leveled();
    v.v.set(0.0); h.run(15.0); assert_eq!(v.v(), 0.0, "stays at 0");
    v.v.set(0.5); h.run(5.0); near(v.v(), 0.316, 0.01, "normalized again");
    h.finish_restore(); near(v.v(), 1.0, 0.02, "after stop");
    let (mut h, v) = leveled();
    v.v.set(0.0); h.run(1.0); v.v.set(0.01); h.run(0.3); less(v.v(), 0.05, "small step"); assert!(!h.ramps.is_empty(), "gliding");
    v.v.set(0.316); h.run(5.0); h.finish_restore(); greater(v.v(), 0.8, "the last position counts");
    let (mut h, v) = leveled();
    v.v.set(0.0); h.run(2.0); h.finish_restore(); assert_eq!(v.v(), 0.0);
}
#[test] fn stop_during_the_glide_back_finishes_it() {
    let (mut h, t, v) = vc(true);
    t.set(-10.0); h.run(2.0); t.set(-60.0); h.run(0.05); h.run(0.02);
    less(v.v(), 0.9, "still gliding"); h.finish_restore(); near(v.v(), 1.0, 1e-6, "");
}
#[test] fn no_wiggle_verdict_on_an_app_we_leave_alone() {
    let mut h = H::new(|s| { s.agc_enabled = true; s.default_target.agc_on = true; });
    h.discord(-36.0, -60.0);
    h.probe_enabled = true; h.meter_window = 0.1; h.fixed_latency = Some(0.05);
    h.add("Browser.exe", 7, App { db: -8.0, lag: 0.05, window: 0.1, ..APP });
    h.protected_pids.insert(7); h.run(60.0); assert_eq!(h.s.prefader_apps.len() + h.s.fader_checked_apps.len(), 0);
    h.protected_pids.clear(); h.run(60.0); assert_eq!(h.s.fader_checked_apps, ["browser.exe"]);
    let mut h = percent(0);
    h.probe_enabled = true; h.meter_window = 0.1;
    h.percent("Music.exe", 30);
    let v = h.vol("Music.exe", 7, 1.0, -20.0);
    h.discord(-36.0, -60.0); h.run(10.0); assert_eq!(v.writes(), 1, "volume % alone: nothing to wiggle for");
}
#[test] fn each_list_falls_back_to_the_default_row() {
    let mut h = percent(0);
    h.discord(-36.0, -10.0);
    h.s.default_target.active_on = true; h.s.default_target.active_percent = 50;
    h.target("Game.exe", |t| { t.active_on = true; t.active_percent = 20; t.in_duck = false; });
    let v = h.vol("Game.exe", 7, 1.0, -30.0);
    h.run(2.0); near(v.v(), 0.5, 0.01, "default row");
    h.s.target_apps[0].in_duck = true; h.run(2.0); near(v.v(), 0.2, 0.01, "own row");
    h.s.target_apps[0].in_duck = false; h.s.excluded_process_names.push("game.exe".into()); h.run(2.0); near(v.v(), 1.0, 0.01, "excluded");
}
#[test] fn microphone_off_is_remembered_and_never_heard() {
    let mut s = sanitize(&Map::new());
    s.trigger_apps.push(TriggerCfg { on: false, ..TriggerCfg::new(MIC_NAME, "", -33.0) });
    config::write(&s, &key()).unwrap();
    let s = config::load(&key());
    assert!(!s.trigger_apps[0].on && s.trigger_apps[0].threshold == -33.0);
    let mut h = percent(0);
    h.discord(-36.0, -10.0);
    h.percent("Game.exe", 20);
    let v = h.vol("Game.exe", 7, 1.0, -30.0);
    h.run(1.0); assert!(h.gate_on && h.trigger_readings.len() == 1);
    h.s.trigger_apps[0].on = false; h.run(2.0); near(v.v(), 1.0, 0.01, ""); assert!(!h.gate_on && h.trigger_readings.is_empty());
}
#[test] fn status_counts_only_apps_that_are_there() {
    let mut h = percent(0);
    for n in ["Music.exe", "closed1.exe", "closed2.exe"] { h.percent(n, 30); }
    h.vol("Music.exe", 7, 1.0, -20.0);
    h.discord(-36.0, -20.0); h.run(3.0);
    let s = h.f.statuses.borrow().last().unwrap().clone();
    assert!(s.contains("앱 1개를 줄이고"), "{s}");
}

// ───────────────────────── 이름이 같은 두 게임 ─────────────────────────
const SAME: &str = "client-win64-shipping.exe";
/// a 는 볼륨 앞에서, b 는 뒤에서 재짐
fn play(h: &mut H, a: bool, seconds: f64) {
    h.clear();
    let m = h.add("Client-Win64-Shipping.exe", if a { 1 } else { 2 }, App { db: -14.0, lag: 0.08, window: 0.1, sid: if a { "a" } else { "b" }, folder: if a { r"d:\a\" } else { r"d:\b\" }, ..APP }).1;
    m.pre.set(a);
    let mut r = rng(5);
    for _ in 0..(seconds * 10.0) as usize { m.source.set(-14.0 + r.swing(4.0)); h.run(0.1); }
}
fn probing(extra: impl FnOnce(&mut Settings)) -> H { let mut h = agc(|s| { s.smooth_volume = true; s.agc_min_volume = 1; extra(s); }); h.probe_enabled = true; h.fixed_latency = Some(0.08); h.meter_window = 0.1; h }
fn at(f: &str) -> String { format!(r"{SAME}|d:\{f}\") }
#[test] fn two_games_with_one_exe_name_get_their_own_verdict() {
    for first in [true, false] {
        let mut h = probing(|_| {});
        play(&mut h, first, 120.0); play(&mut h, !first, 120.0);
        assert_eq!((&h.s.prefader_apps[..], &h.s.fader_checked_apps[..]), (&[at("a")][..], &[at("b")][..]));
        play(&mut h, true, 10.0); let a = h.st(SAME).agc_gain;
        play(&mut h, false, 10.0); let b = h.st(SAME).agc_gain;
        near(a, -8.0, 1.5, "a"); near(b, a, 0.5, "b alike");
    }
}
#[test] fn verdicts_saved_without_a_folder() {
    let mut h = probing(|s| s.prefader_apps = vec![SAME.into()]);
    play(&mut h, false, 120.0); assert!(has(&h.s.fader_checked_apps, &at("b")) && has(&h.s.prefader_apps, SAME));
    play(&mut h, true, 120.0); assert_eq!(h.s.prefader_apps, [at("a")]);
    let mut k = probing(|s| s.fader_checked_apps = vec!["steam.exe".into(), SAME.into()]);
    play(&mut k, false, 5.0);
    assert_eq!(k.s.fader_checked_apps, ["steam.exe".to_string(), at("b")]);
    assert!(k.f.saves.get() > 0 && k.st(SAME).probe_diffs.is_empty());
    config::write(&h.s, &key()).unwrap(); assert_eq!(config::load(&key()).prefader_apps, [at("a")]);
}
#[test] fn a_deleted_verdict_is_found_out_again() {
    let mut h = probing(|s| s.fader_checked_apps = vec![at("a")]);
    play(&mut h, true, 10.0); assert!(h.s.prefader_apps.is_empty(), "believed");
    for _ in 0..2 { h.forget_verdict(&at("a")); assert!(h.s.fader_checked_apps.is_empty() && h.s.prefader_apps.is_empty()); play(&mut h, true, 120.0); assert_eq!(h.s.prefader_apps, [at("a")]); }
}
#[test] fn why_it_was_reduced() {
    let mut h = duck(|s| { s.active_style = "duck".into(); s.protected_audio_session_ids = vec!["kept.exe|p-Kept.exe".into()]; });
    h.s.default_target.active_on = true; h.s.default_target.active_percent = 25;
    let trig = h.discord(-36.0, -60.0);
    h.vol("Music.exe", 7, 1.0, -20.0); h.vol("Kept.exe", 8, 1.0, -20.0);
    h.run(5.0); assert!(h.duck_log.is_empty());
    for (l, s) in [(-20.0, 4.0), (-60.0, 3.0), (-20.0, 2.0)] { trig.set(l); h.run(s); }
    assert_eq!(h.ducked, 1);
    trig.set(-60.0); h.run(1.0);
    assert_eq!(h.duck_log.len(), 1, "a short pause is the same talk");
    let r = &h.duck_log[0];
    assert!(r.by == ["Discord.exe"] && r.most.len() == 1 && r.most[0].0 == "Music.exe");
    near(r.most[0].1, 12.04, 0.1, "25 %"); near(r.end - r.start, 9.0, 0.3, "seconds");
    h.run(DUCK_LOG_GAP_S + 1.0); trig.set(-20.0); h.run(1.0); assert_eq!(h.duck_log.len(), 2);
    h.end(); h.begin(); assert_eq!(h.duck_log.len(), 2, "kept");
    for _ in 0..120 { trig.set(-60.0); h.run_with(11.0, 0.25, 0.25); trig.set(-20.0); h.run_with(0.5, 0.25, 0.25); }
    assert_eq!(h.duck_log.len(), 100);
}

// ───────────────────────── 듣기, 프로그램 찾기 (진짜 Windows) ─────────────────────────
struct RealSync(bool);
impl Hooks for RealSync { fn make_capture(&self, pid: u32, _: &str) -> std::result::Result<Rc<dyn LevelSource>, String> { if self.0 { Ok(Rc::new(Trig(Cell::new(-20.0)))) } else { Ok(Rc::new(Loudness::new(pid, "lufs"))) } } }
struct Plain;
impl Hooks for Plain {}
fn real(h: impl Hooks + 'static) -> Engine { Engine::new(Rc::new(h), sanitize(&Map::new()), &key()) }
fn me() -> String { std::env::current_exe().unwrap().file_name().unwrap().to_string_lossy().into() }
fn ping() -> std::process::Child { use std::os::windows::process::CommandExt; std::process::Command::new("ping").args(["-n", "30", "127.0.0.1"]).creation_flags(0x0800_0000).stdout(std::process::Stdio::null()).spawn().unwrap() }
#[test] fn trigger_app_closed_to_the_tray_is_still_heard() {
    let mut e = real(RealSync(true));
    for t in ["one", "two"] { e.s.trigger_apps.push(TriggerCfg::new(&me(), t, -40.0)); }
    e.sync_trigger_captures(1000.0);
    assert_eq!((e.trigger_targets.len(), e.captures.len(), e.trigger_targets[0].pid), (2, 1, std::process::id()));
}
#[test] fn an_app_started_by_the_trigger_app_is_not_part_of_it() {
    use processes::is_other_app as other;
    let d = Some(r"C:\Discord\app-1\");
    assert!(other(d, Some(r"C:\Brave\"), "brave.exe") && !other(Some(r"C:\Discord\"), d, "Discord.exe") && !other(d, Some(r"C:\Discord\"), "Update.exe"));
    assert!(!other(Some(r"C:\App\"), Some(r"C:\Edge\"), "msedgewebview2.exe") && !other(Some(r"C:\App\"), None, "x.exe"));
    let mut child = ping();
    let mut e = real(RealSync(true));
    e.s.trigger_apps.push(TriggerCfg::new(&me(), "", -40.0));
    e.sync_trigger_captures(1000.0);
    let (pids, n) = (e.protected_pids.clone(), e.trigger_targets.len());
    e.sessions.push(Rc::new(Session { pid: child.id(), ncf: "ping.exe".into(), ..Default::default() }));
    e.sync_trigger_captures(1001.0);
    let _ = child.kill(); let _ = child.wait();
    assert!(!pids.contains(&child.id()) && pids.contains(&std::process::id()) && n == 1);
    assert!(e.trigger_targets.is_empty(), "never hears the child");
}
#[test] fn an_app_just_started_has_a_name() {
    std::thread::sleep(std::time::Duration::from_millis(250));
    processes::name(std::process::id(), 0.0);
    let mut p = ping();
    let n = processes::name(p.id(), 0.5);
    let _ = p.kill(); let _ = p.wait();
    assert_eq!(fold(&n.unwrap()), "ping.exe");
}
#[test] fn folders_tell_apps_apart() {
    use processes::{folder, folder_key as k};
    assert_eq!(k(r"D:\Games\WW\Client\"), r"d:\games\ww\client\");
    assert_eq!(k(r"C:\Discord\app-1.0.9175\"), k(r"C:\Discord\app-1.0.9180\"));
    assert_eq!(k(r"C:\a1.b\2.3.\x"), r"c:\a1.b\#.\x");
    assert_ne!(k(r"D:\Game1\"), k(r"D:\Game2\"));
    assert_eq!((k(r"C:\Users\a\AppData\Local\Temp\x81\").as_str(), k("").as_str()), ("", ""));
    assert_eq!(fold(&folder(std::process::id()).unwrap()), fold(&format!(r"{}\", std::env::current_exe().unwrap().parent().unwrap().display())));
}
#[test] fn idle_apps_are_not_listened_to() {
    use windows::Win32::Media::Audio::IAudioSessionControl2;
    let ctl: IAudioSessionControl2 = com::Ctl(Rc::default()).into();
    let mut e = real(RealSync(true));
    let s = Rc::new(Session { pid: 5, ncf: "g.exe".into(), ctl: Some(ctl), active_at: Cell::new(-100.0), ..Default::default() });
    e.sessions.push(s.clone());
    let w = BTreeSet::from(["g.exe".to_string()]);
    let mut n = |active, ago: f64| { s.active.set(active); s.active_at.set(clock() - ago); e.sync_self_captures(&w); e.self_captures.len() };
    assert_eq!([n(false, 100.0), n(true, 0.0), n(false, 0.0), n(false, 11.0)], [0, 1, 1, 0]);
}
#[test] fn a_capture_that_cannot_start() {
    let mut e = real(RealSync(false));
    e.sessions.push(Rc::new(Session { pid: 5, ncf: "g.exe".into(), ..Default::default() }));
    let w = BTreeSet::from(["g.exe".to_string()]);
    e.sync_self_captures(&w); e.sync_self_captures(&w);
    assert!(e.unheard("g.exe") && e.self_captures.is_empty());
}
#[test] fn turning_ducking_off_forgets_an_app_that_could_not_be_heard() {
    struct Deaf(Rc<F>);
    impl Hooks for Deaf {
        fn make_capture(&self, _: u32, _: &str) -> std::result::Result<Rc<dyn LevelSource>, String> { Err("no".into()) }
        fn make_scanner(&self) -> Box<dyn Scanner> { Box::new(World(self.0.clone())) }
    }
    let mut e = real(Deaf(Rc::default()));
    e.running = true;
    e.s.active_enabled = true;
    e.s.trigger_apps.push(TriggerCfg::new(&me(), "", -40.0));
    e.tick(1000.0, 0.05);
    assert!(e.protected_pids.contains(&std::process::id()) && e.captures.is_empty());
    e.s.active_enabled = false;
    for i in 1..100 { e.tick(1000.0 + i as f64 * 0.05, 0.05); }
    assert!(e.protected_pids.is_empty());
}
#[test] fn starting_a_capture_does_not_hold_up_the_window() {
    let mut e = real(Plain);
    e.sessions.push(Rc::new(Session { pid: std::process::id(), ncf: "g.exe".into(), ..Default::default() }));
    let t = std::time::Instant::now();
    e.sync_self_captures(&BTreeSet::from(["g.exe".to_string()]));
    let ms = t.elapsed().as_millis();
    e.stop_all_captures();
    assert!(ms < 100, "{ms} ms");
}
#[test] fn sessions_come_back() {
    use windows::Win32::Media::Audio::eRender;
    thread_local! { static ASKED: Cell<u32> = const { Cell::new(0) }; }
    let watch = |make: Make| { let f: com::Shared = Rc::default(); f.0.borrow_mut().replace(Rc::default()); let mut w = Watcher::new(eRender, make); w.en = Some(com::En(f.clone()).into()); (w, f) };
    let (mut a, fa) = watch(|_| Some(Session { pid: 5, ..Default::default() }));
    let (mut b, fb) = watch(|_| Some(Session { pid: 5, ..Default::default() }));
    assert_eq!((a.refresh().len(), b.refresh().len()), (1, 1));
    fa.mgr().fail.set(true); a.dirty(); a.refresh(); fa.mgr().fail.set(false);
    fb.mgr().fail.set(true); fb.mgr().dead.set(true); fb.0.borrow_mut().replace(Rc::default());   // 소리 서비스가 다시 시작됨
    b.refresh(); b.refresh();
    (a.devices_at, b.devices_at) = (-1e9, -1e9);
    assert_eq!((a.refresh().len(), b.refresh().len()), (1, 1));
    let (mut c, _f) = watch(|_| { ASKED.set(ASKED.get() + 1); (ASKED.get() >= 3).then(Session::default) });
    assert_eq!((0..5).map(|_| c.refresh().len()).last(), Some(1), "asked again");
}
/// 세션 목록 시험용 가짜 Core Audio
mod com {
    use super::*;
    use std::ffi::c_void;
    use windows::Win32::Foundation::{E_NOTIMPL};
    use windows::Win32::Media::Audio::*;
    use windows::Win32::System::Com::{CLSCTX, CoTaskMemAlloc, STGM, StructuredStorage::PROPVARIANT};
    use windows::Win32::UI::Shell::PropertiesSystem::IPropertyStore;
    use windows::core::{BOOL, GUID, Interface, PWSTR, Ref, implement};
    #[derive(Default)] pub struct Mgr { pub fail: Cell<bool>, pub dead: Cell<bool> }
    #[derive(Default)] pub struct Now(pub RefCell<Option<Rc<Mgr>>>);
    pub type Shared = Rc<Now>;
    impl Now { pub fn mgr(&self) -> Rc<Mgr> { self.0.borrow().clone().unwrap() } }
    fn text(s: &str) -> Result<PWSTR> { let w = wide(s); unsafe { let p = CoTaskMemAlloc(w.len() * 2) as *mut u16; p.copy_from(w.as_ptr(), w.len()); Ok(PWSTR(p)) } }
    fn no<T>() -> Result<T> { Err(E_NOTIMPL.into()) }
    #[implement(IAudioSessionControl2)] pub struct Ctl(pub Rc<Mgr>);
    impl IAudioSessionControl_Impl for Ctl_Impl {
        fn GetState(&self) -> Result<AudioSessionState> { if self.0.dead.get() { broken() } else { Ok(AudioSessionStateActive) } }
        fn GetDisplayName(&self) -> Result<PWSTR> { no() }
        fn SetDisplayName(&self, _: &PCWSTR, _: *const GUID) -> Result<()> { no() }
        fn GetIconPath(&self) -> Result<PWSTR> { no() }
        fn SetIconPath(&self, _: &PCWSTR, _: *const GUID) -> Result<()> { no() }
        fn GetGroupingParam(&self) -> Result<GUID> { no() }
        fn SetGroupingParam(&self, _: *const GUID, _: *const GUID) -> Result<()> { no() }
        fn RegisterAudioSessionNotification(&self, _: Ref<IAudioSessionEvents>) -> Result<()> { no() }
        fn UnregisterAudioSessionNotification(&self, _: Ref<IAudioSessionEvents>) -> Result<()> { no() }
    }
    impl IAudioSessionControl2_Impl for Ctl_Impl {
        fn GetSessionIdentifier(&self) -> Result<PWSTR> { text("p") }
        fn GetSessionInstanceIdentifier(&self) -> Result<PWSTR> { text("sid") }
        fn GetProcessId(&self) -> Result<u32> { Ok(5) }
        fn IsSystemSoundsSession(&self) -> windows::core::HRESULT { windows::Win32::Foundation::S_FALSE }
        fn SetDuckingPreference(&self, _: BOOL) -> Result<()> { no() }
    }
    #[implement(IAudioSessionEnumerator)] struct List(Rc<Mgr>);
    impl IAudioSessionEnumerator_Impl for List_Impl {
        fn GetCount(&self) -> Result<i32> { Ok(1) }
        fn GetSession(&self, _: i32) -> Result<IAudioSessionControl> { let c: IAudioSessionControl2 = Ctl(self.0.clone()).into(); c.cast() }
    }
    #[implement(IAudioSessionManager2)] struct Manager(Rc<Mgr>);
    impl IAudioSessionManager_Impl for Manager_Impl {
        fn GetAudioSessionControl(&self, _: *const GUID, _: u32) -> Result<IAudioSessionControl> { no() }
        fn GetSimpleAudioVolume(&self, _: *const GUID, _: u32) -> Result<ISimpleAudioVolume> { no() }
    }
    impl IAudioSessionManager2_Impl for Manager_Impl {
        fn GetSessionEnumerator(&self) -> Result<IAudioSessionEnumerator> { if self.0.fail.get() { broken() } else { Ok(List(self.0.clone()).into()) } }
        fn RegisterSessionNotification(&self, _: Ref<IAudioSessionNotification>) -> Result<()> { no() }
        fn UnregisterSessionNotification(&self, _: Ref<IAudioSessionNotification>) -> Result<()> { no() }
        fn RegisterDuckNotification(&self, _: &PCWSTR, _: Ref<IAudioVolumeDuckNotification>) -> Result<()> { no() }
        fn UnregisterDuckNotification(&self, _: Ref<IAudioVolumeDuckNotification>) -> Result<()> { no() }
    }
    #[implement(IMMDevice)] struct Dev(Shared);
    impl IMMDevice_Impl for Dev_Impl {
        fn Activate(&self, iid: *const GUID, _: CLSCTX, _: *const PROPVARIANT, out: *mut *mut c_void) -> Result<()> { let m: IAudioSessionManager2 = Manager(self.0.mgr()).into(); unsafe { m.query(iid, out).ok() } }
        fn OpenPropertyStore(&self, _: STGM) -> Result<IPropertyStore> { no() }
        fn GetId(&self) -> Result<PWSTR> { text("fake") }
        fn GetState(&self) -> Result<DEVICE_STATE> { Ok(DEVICE_STATE_ACTIVE) }
    }
    #[implement(IMMDeviceCollection)] struct Devs(Shared);
    impl IMMDeviceCollection_Impl for Devs_Impl { fn GetCount(&self) -> Result<u32> { Ok(1) } fn Item(&self, _: u32) -> Result<IMMDevice> { Ok(Dev(self.0.clone()).into()) } }
    #[implement(IMMDeviceEnumerator)] pub struct En(pub Shared);
    impl IMMDeviceEnumerator_Impl for En_Impl {
        fn EnumAudioEndpoints(&self, _: EDataFlow, _: DEVICE_STATE) -> Result<IMMDeviceCollection> { Ok(Devs(self.0.clone()).into()) }
        fn GetDefaultAudioEndpoint(&self, _: EDataFlow, _: ERole) -> Result<IMMDevice> { no() }
        fn GetDevice(&self, _: &PCWSTR) -> Result<IMMDevice> { no() }
        fn RegisterEndpointNotificationCallback(&self, _: Ref<IMMNotificationClient>) -> Result<()> { no() }
        fn UnregisterEndpointNotificationCallback(&self, _: Ref<IMMNotificationClient>) -> Result<()> { no() }
    }
}
