//! 소리 엔진: 앱마다 소리를 재고, 얼마나 줄이거나 맞출지 정하고, 볼륨을 바꿈. 화면 코드는 없음.
//! 바깥일(시각, 상태 글, 저장, 타이머, 듣기)은 Hooks 로 받아서 시험에서는 가짜로 돌림.
//! 안에서 "active" 는 말할 때 줄이기, "agc" 는 소리 크기 맞추기
use crate::audio::{self, CaptureMeter, LevelSource, Master, Scanner, Session, Volume, clock, processes, unix_now};
use crate::capture::{DEEP_FLOOR_DB, Loudness, METER_WINDOW_S};
use crate::config::{self, METER_FLOOR_DB, MIC_NAME, SYSTEM_PROCESSES, SYSTEM_SOUNDS, Settings, TargetCfg, TriggerCfg, fold};
use crate::dsp::{self, LatencyEstimator, MAX_GR_DB, Ring, Timed, gain_at, gain_spread, gr_from_factor, windowed_gain};
use crate::json::{Map, V};
use crate::map;
use std::collections::{BTreeMap, BTreeSet, VecDeque};
use std::rc::Rc;
use windows::Win32::Foundation::SYSTEMTIME;
use windows::Win32::Media::Audio::AudioSessionStateActive;
use windows::core::Result;

pub const TICK_MS: u32 = 50;
/// 새 소리 세션을 이만큼마다 찾음
const SCAN_S: f64 = 0.3;
/// 부드럽게: 다음 틱까지 이 시간 동안 미끄러지듯
const RAMP_S: f64 = 0.045;
/// 크게 줄일 때의 가장 긴 시간
const MAX_RAMP_S: f64 = 0.15;
const RAMP_STEP_MS: u32 = 10;
const DEFAULT_LATENCY_S: f64 = 0.07;
/// 바뀐 것이 없는 세션은 이만큼마다만 볼륨 칸을 다시 봄
const RECHECK_S: f64 = 0.25;
const APPS_REFRESH_S: f64 = 10.0;
const APPS_RETRY_S: f64 = 3.0;
const FAMILY_REFRESH_S: f64 = 10.0;
/// 어쩌다 한 번 켜는 앱도 제 볼륨으로 돌아와야 함
const PENDING_KEEP_S: f64 = 365.0 * 24.0 * 3600.0;
const PENDING_MOST: usize = 200;
/// Windows 는 볼륨을 3~5초 늦게 저장함: 그때까지는 앱의 다음 소리가 옛 볼륨으로 열림
const STORE_S: f64 = 15.0;
/// 맞추기를 껐을 때 사용자의 볼륨으로 돌아가는 빠르기 (dB/초)
const NORM_OFF_RATE: f64 = 3.0;
/// 마지막 소리 줄이 멈춘 뒤 이만큼 더 들음
const IDLE_KEEP_S: f64 = 10.0;
/// 없어진 지 이만큼 된 앱은 잊음 (잠깐 껐다 켜면 그대로)
const FORGET_APP_S: f64 = 60.0;
/// 이 시간 안에 이어진 말은 한 기록
pub const DUCK_LOG_GAP_S: f64 = 10.0;
/// %로 줄이기는 이 폭에서 움직임. 그 아래는 어차피 안 들림
const FADE_SPAN_DB: f64 = 40.0;
/// 크기에 비례: 최근 이 시간 중 가장 큰 순간으로 판단
const COMP_PEAK_S: f64 = 0.5;
/// 값을 믿을지 볼 때의 여유: 지연 오차 + 볼륨이 미끄러지는 시간 (배운 지연보다 0.2초 늦게 들린 앱이 0.12 에서는 줄인 소리를 큰 소리로 잘못 읽음)
const SPREAD_MARGIN_S: f64 = 0.25;
/// 가득 찬 신호보다 큼: 어떤 앱도 못 냄
const IMPOSSIBLE_LOUD_DB: f64 = 6.0;
/// 실제로 가장 시끄러운 음악쯤: 여기까지만 믿음
const PLAUSIBLE_MAX_DB: f64 = -5.0;
/// 볼륨이 이보다 많이 움직이는 동안 잰 값은 안 믿음
const SPREAD_MAX_DB: f64 = 3.0;
// 볼륨 흔들기: 0 과 −2 dB 를 번갈아, 거의 안 들림
const PROBE_DIP_DB: f64 = 2.0;
/// 한 걸음의 길이 (게임 소리는 짧은 걸음 사이에도 긴 걸음만큼 흔들림)
const PROBE_STEP_S: f64 = 0.3;
const PROBE_MIN_PAIRS: usize = 20;
const PROBE_MAX_PAIRS: usize = 600;

/// 크기 추정이 더 컸던 소리를 놓아주는 빠르기 (시간 상수, 초). 0 = 곧바로 (1 ms, 0 으로 나누지 않게)
pub fn norm_decay_s(ms: i32) -> f64 { ms.clamp(1, config::MAX_RELEASE_MS) as f64 / 1000.0 }
/// 작은 앱을 키우는 가장 빠른 속도 (dB/초)
pub fn norm_up_rate(release_ms: i32) -> f64 { 7.5 / norm_decay_s(release_ms) }
pub fn norm_down_rate(attack_ms: i32) -> f64 { 4.0 / norm_decay_s(attack_ms) }
/// "걸리는 시간" 설정 → 시간 상수: 필터는 세 배의 시간이 지나면 95 %
fn reach(ms: i32) -> f64 { ms as f64 / 1000.0 / 3.0 }
fn db(x: f64) -> f64 { 20.0 * x.log10() }
fn factor(d: f64) -> f64 { 10f64.powf(d / 20.0) }
fn mean_power(x: impl ExactSizeIterator<Item = f64>) -> f64 { let n = x.len() as f64; 10.0 * (x.map(|v| 10f64.powf(v / 10.0)).sum::<f64>() / n).log10() }

pub trait Hooks {
    fn now(&self) -> f64 { clock() }
    fn set_status(&self, _s: &str) {}
    fn request_save(&self) {}
    /// ms 뒤에 Engine::ramp_step 을 부름
    fn schedule(&self, _ms: u32) {}
    /// Windows 타이머는 보통 15.6 ms 마다라 미끄러짐이 2~3걸음이 됨: 그동안만 1 ms 로 (전기를 더 씀)
    fn fine_timer(&self, _on: bool) {}
    fn make_capture(&self, pid: u32, mode: &str) -> std::result::Result<Rc<dyn LevelSource>, String> { Ok(Rc::new(Loudness::new(pid, mode).begin())) }
    fn make_scanner(&self) -> Box<dyn Scanner> { Box::new(audio::SessionScanner::default()) }
    fn master(&self, device: Option<&str>) -> Result<Rc<dyn Master>> { Ok(Rc::new(audio::MasterVolume::open(device)?)) }
    // true: 이 일을 대신 했음
    fn sync_triggers(&self, _e: &mut Engine) -> bool { false }
    fn sync_selves(&self, _e: &mut Engine, _wanted: &BTreeSet<String>) -> bool { false }
}

pub struct AppState {
    pub name: String,
    /// 이 앱에 대해 알아낸 것을 기억하는 이름
    fader_key: Option<String>,
    pub active_gr: f64, pub gr: f64, pub input: f64,
    pub history: Ring, trace: Ring, recent: Ring,
    pub duck_factor: f64, fade_from: f64, fade_to: f64, fade_start: f64, fade_dur: f64, held_gr: f64, fade_curve: String,
    pub agc_gain: f64, pub headroom: f64, agc_floor: f64, pub agc_ceiling: f64,
    /// 100 % 로 놓았을 때의 크기 추정, 그것의 힘 (0: 아직 아무것도 못 들음)
    pub agc_level: Option<f64>, norm_energy: f64,
    lat_event: Option<f64>, lat_cooldown: f64,
    pub headroom_known: bool, on_master: bool,
    /// 크기에 비례: 판단한 크기와 기준을 넘은 양
    pub comp_level: f64, pub comp_over: f64,
    last_seen: f64,
    /// 볼륨이 가만히 있을 때 마지막으로 읽은 크기
    pub steady_level: f64,
    /// 마지막으로 줄인 때 (맞추기가 기다림)
    ducked_at: f64,
    pub fader_votes: i32, fader_check_at: f64,
    /// 지금 흔들려고 낮춘 양, 지금 쌍이 시작된 때, 그동안 다른 볼륨 움직임의 범위
    pub probe_db: f64, probe_pair: Option<f64>, probe_lo: f64, probe_hi: f64, probe_dip_first: bool, pub probe_done: bool,
    probe_readings: Vec<Timed>, probe_base: Ring, pub probe_diffs: Vec<f64>,
}
impl AppState {
    pub fn new(name: &str) -> AppState {
        AppState { name: name.into(), fader_key: None, active_gr: 0.0, gr: 0.0, input: METER_FLOOR_DB, history: Ring::new(80), trace: Ring::new(40), recent: Ring::new(16),
                   duck_factor: 1.0, fade_from: 1.0, fade_to: 1.0, fade_start: 0.0, fade_dur: 0.0, held_gr: 0.0, fade_curve: "linear".into(), agc_gain: 0.0, headroom: 0.0, agc_floor: -MAX_GR_DB, agc_ceiling: 0.0,
                   agc_level: None, norm_energy: 0.0, lat_event: None, lat_cooldown: 0.0, headroom_known: false, on_master: false, comp_level: METER_FLOOR_DB, comp_over: 0.0, last_seen: 0.0, steady_level: METER_FLOOR_DB,
                   ducked_at: -1e9, fader_votes: 0, fader_check_at: 0.0, probe_db: 0.0, probe_pair: None, probe_lo: 0.0, probe_hi: 0.0, probe_dip_first: false, probe_done: false, probe_readings: vec![], probe_base: Ring::new(40), probe_diffs: vec![] }
    }
    fn key(&self) -> &str { self.fader_key.as_deref().unwrap_or("") }
    /// 볼륨 앞에서 재지나, 뒤에서 재지나: 처음부터 다시 물음
    fn reset_probe(&mut self) {
        self.probe_done = false;
        self.probe_diffs.clear();
        self.probe_readings.clear();
        self.probe_pair = None;
        self.probe_db = 0.0;
        self.fader_votes = 0;
    }
    fn release_active(&mut self) { (self.duck_factor, self.fade_from, self.fade_to, self.fade_dur, self.held_gr) = (1.0, 1.0, 1.0, 0.0, 0.0); }
}

/// 말소리 때문에 앱들이 줄어든 한 번 ("왜 줄었나요?")
pub struct DuckRecord { pub at: SYSTEMTIME, pub start: f64, pub end: f64, /** 들린 앱 */ pub by: Vec<String>, /** 앱마다 가장 많이 줄인 양(dB) */ pub most: Vec<(String, f64)> }

pub struct Original {
    vol: Rc<dyn Volume>, pub base: f64,
    /// 사용자가 0 으로 내림: 그대로 둠 (base 에는 그 전의 볼륨)
    pub muted: bool, name: String, persistent: String, pid: u32,
    // 지난 6~12초 동안 우리가 놓은 볼륨의 범위: Windows 가 그중 하나를 늦게 저장했다가 다음에 그것으로 엶
    now: (f64, f64), old: (f64, f64), since: f64,
}
impl Original {
    fn new(s: &Session, vol: Rc<dyn Volume>, base: f64) -> Original { Original { vol, base, muted: false, name: s.name.clone(), persistent: s.persistent.clone(), pid: s.pid, now: (1.0, 0.0), old: (1.0, 0.0), since: f64::NEG_INFINITY } }
    /// 되돌릴 볼륨
    pub fn volume(&self) -> f64 { if self.muted { 0.0 } else { self.base } }
    fn range(&self) -> (f64, f64) { (self.now.0.min(self.old.0), self.now.1.max(self.old.1)) }
    fn note(&mut self, v: f64, now: f64) {
        if now - self.since > 6.0 { self.old = self.now; self.now = (1.0, 0.0); self.since = now; }
        self.now = (self.now.0.min(v), self.now.1.max(v));
    }
}
#[derive(Clone)]
struct Settled { volume: f64, low: f64, high: f64, until: f64 }
pub struct Ramp { vol: Rc<dyn Volume>, start: f64, pub target: f64, t0: f64, dur: f64, written: f64, pub restore: bool }

#[derive(Clone)]
pub struct TriggerTarget { pub cfg: TriggerCfg, /** 마이크는 0 */ pub pid: u32, pub cap: Rc<dyn LevelSource> }
/// 기능마다 값을 가져오는 줄 (None: 이 앱에는 안 씀)
#[derive(Clone)]
struct CfgEntry { duck: Option<TargetCfg>, norm: Option<TargetCfg>, active: bool, agc: bool }

pub struct Engine {
    pub h: Rc<dyn Hooks>, pub s: Settings, pub reg_path: String, pub running: bool, scanner: Option<Box<dyn Scanner>>,
    pub apps: Vec<processes::WindowApp>, apps_at: f64,
    /// 접은 이름 → 보이는 이름
    pub audio_names: BTreeMap<String, String>,
    pub captures: BTreeMap<u32, Rc<dyn LevelSource>>, pub mic: Option<Rc<CaptureMeter>>, pub trigger_targets: Vec<TriggerTarget>,
    desired: Vec<(TriggerCfg, u32)>, trigger_key: Option<String>, pub protected_pids: BTreeSet<u32>,
    /// 듣는 앱마다: 그 식구들, 그 앱이 켰을 뿐인 다른 앱들
    families: BTreeMap<u32, (BTreeSet<u32>, BTreeSet<u32>)>, family_key: Option<String>, family_at: f64,
    pub self_captures: BTreeMap<u32, (String, Rc<dyn LevelSource>)>, pub capture_fail_until: BTreeMap<u32, f64>,
    pub state: BTreeMap<String, AppState>,
    gate_latched: bool, gate_above: Option<f64>, gate_below: Option<f64>, pub gate_level: f64,
    /// 기준을 넘은 앱 (가장 큰 것)
    pub gate_by: String,
    /// 지금 줄어든 앱의 수
    pub ducked: usize,
    /// 이번 틱에 줄이는 중 (기준을 넘었거나, 되돌리기를 기다림)
    pub gate_on: bool,
    /// 마지막 100개, 메모리에만
    pub duck_log: Vec<DuckRecord>,
    pub trigger_readings: BTreeMap<String, f64>, pub trigger_boost: f64, pub master_boost: f64,
    /// 듣는 앱마다 정말로 걸린 볼륨 (100 % 가 끝)
    boost_given: BTreeMap<String, Ring>,
    pub master: Option<Rc<dyn Master>>, pub master_base: Option<f64>, pub master_last: Option<f64>, master_retry_at: f64, masters_at: f64, master_fail: String,
    /// 되돌림 기록에 있는 사용자의 전체 볼륨
    master_kept: Option<f64>,
    pub sessions: Vec<Rc<Session>>, settled: BTreeMap<String, Settled>, pub originals: BTreeMap<String, Original>,
    last_set: BTreeMap<String, f64>, last_factor: BTreeMap<String, f64>, last_check: BTreeMap<String, f64>, base_cache: BTreeMap<String, (f64, f64)>, active_touched: BTreeSet<String>,
    pub ramps: BTreeMap<String, Ramp>, ramp_job: bool,
    journal: Vec<Map>, pub pending: Vec<Map>, pub journal_writes: usize,
    logged: VecDeque<String>, pub lines: VecDeque<String>,
    pub next_scan: f64, pub own_gain: f64, was_own_muted: bool, own_mute_flag: bool,
    /// 볼륨 믹서에서 이 프로그램이 음소거되어 아무것도 못 들음
    pub own_muted: bool,
    /// 소리를 들을 수 없었던 앱들 (언제까지)
    unheard: BTreeMap<String, f64>,
    look_idle: bool, pub meter_window: f64, pub fixed_latency: Option<f64>, pub latency: LatencyEstimator, pub probe_enabled: bool, random: u64,
}

fn js(d: &Map, k: &str) -> String { d.get(k).map(V::string).unwrap_or_default() }
fn jn(d: &Map, k: &str, or: f64) -> f64 { d.get(k).and_then(V::num).unwrap_or(or) }
fn is_master(d: &Map) -> bool { d.contains_key("master_db") }
fn from_journal(d: &Map, now: f64) -> Settled { Settled { volume: jn(d, "volume", 1.0), low: jn(d, "low", 0.0), high: jn(d, "high", 1.0), until: now + STORE_S } }   // (옛 기록에는 범위가 없음: 언제나 되돌림)
fn match_journal(items: &[Map], s: &Session) -> Option<usize> { items.iter().position(|i| fold(&js(i, "process_name")) == s.ncf && (js(i, "instance_id") == s.sid || js(i, "persistent_id") == s.persistent)) }
/// 알아낸 것은 그 폴더의 그 앱 것: 실행 파일 이름이 같은 게임이 많음 (폴더를 모르면 이름만)
fn fader_key(s: &Session) -> String { if s.folder.is_empty() { s.ncf.clone() } else { format!("{}|{}", s.ncf, s.folder) } }
/// 시각이 적힌 글
pub fn stamp() -> String { let t = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() }; format!("{:04}-{:02}-{:02} {:02}:{:02}:{:02}", t.wYear, t.wMonth, t.wDay, t.wHour, t.wMinute, t.wSecond) }

impl Engine {
    pub fn new(h: Rc<dyn Hooks>, s: Settings, reg_path: &str) -> Engine {
        let mut e = Engine {
            h, reg_path: reg_path.into(), running: false, scanner: None, apps: vec![], apps_at: -1e9, audio_names: BTreeMap::new(), captures: BTreeMap::new(), mic: None, trigger_targets: vec![], desired: vec![], trigger_key: None,
            protected_pids: BTreeSet::new(), families: BTreeMap::new(), family_key: None, family_at: -1e9, self_captures: BTreeMap::new(), capture_fail_until: BTreeMap::new(), state: BTreeMap::new(),
            gate_latched: false, gate_above: None, gate_below: None, gate_level: METER_FLOOR_DB, gate_by: String::new(), ducked: 0, gate_on: false, duck_log: vec![], trigger_readings: BTreeMap::new(), trigger_boost: 0.0, master_boost: 0.0,
            boost_given: BTreeMap::new(), master: None, master_base: None, master_last: None, master_retry_at: -1e9, masters_at: -1e9, master_fail: String::new(), master_kept: None, sessions: vec![], settled: BTreeMap::new(), originals: BTreeMap::new(),
            last_set: BTreeMap::new(), last_factor: BTreeMap::new(), last_check: BTreeMap::new(), base_cache: BTreeMap::new(), active_touched: BTreeSet::new(), ramps: BTreeMap::new(), ramp_job: false, journal: config::load_journal(reg_path), pending: vec![], journal_writes: 0,
            logged: VecDeque::new(), lines: VecDeque::new(), next_scan: 0.0, own_gain: 0.0, was_own_muted: false, own_mute_flag: false, own_muted: false, unheard: BTreeMap::new(), look_idle: false, meter_window: METER_WINDOW_S, fixed_latency: None,
            latency: LatencyEstimator::new(METER_WINDOW_S, 0.0, 0), probe_enabled: true, random: 20261201, s,
        };
        let first = if e.s.latency_samples > 0 { e.s.latency_ms as f64 / 1000.0 } else { e.default_latency() };
        e.latency = LatencyEstimator::new(METER_WINDOW_S, first, e.s.latency_samples);
        e
    }
    fn now(&self) -> f64 { self.h.now() }
    pub fn unheard(&self, ncf: &str) -> bool { self.own_muted || self.unheard.get(ncf).is_some_and(|t| self.now() < *t) }

    // ───────────────────────── 켜고 끄기 ─────────────────────────
    pub fn begin(&mut self) {
        self.state.clear();
        self.ducked = 0;
        self.reset_gate();
        self.next_scan = 0.0;
        self.trigger_key = None;
        self.logged.clear();
        self.running = true;
    }
    pub fn end(&mut self) { self.running = false; self.stop_all_captures(); self.finish_restore(); self.state.clear(); }
    fn scanner(&mut self) -> &mut Box<dyn Scanner> { let h = self.h.clone(); self.scanner.get_or_insert_with(|| h.make_scanner()) }
    pub fn release_scanner(&mut self) { if let Some(mut s) = self.scanner.take() { s.close(); } }
    pub fn any_feature_on(&self) -> bool { self.s.active_enabled || self.s.agc_enabled }
    /// 두 크기의 차이: LUFS 에서는 LU (1 dB 와 같은 크기)
    pub fn change_unit(&self) -> &'static str { if self.s.measure_mode == "lufs" { "LU" } else { "dB" } }
    pub fn level_unit(&self) -> &'static str { if self.s.measure_mode == "lufs" { "LUFS" } else { "dB" } }

    // ───────────────────────── 늦게 들리는 시간 ─────────────────────────
    pub fn default_latency(&self) -> f64 { DEFAULT_LATENCY_S + if self.s.smooth_volume { RAMP_S / 2.0 } else { 0.0 } }
    pub fn latency_s(&self) -> f64 { self.fixed_latency.unwrap_or(if self.latency.learned > 0 { self.latency.latency_s } else { self.default_latency() }) }
    fn learn_latency(&mut self, lag: f64) {
        let ms = (self.latency.add(lag) * 1000.0).round_ties_even() as i32;
        self.write("LATENCY", &format!("measured {:.0} ms -> using {ms} ms ({} samples)", lag * 1000.0, self.latency.learned));
        if (ms - self.s.latency_ms).abs() >= 5 || self.s.latency_samples == 0 {
            self.s.latency_ms = ms;
            self.s.latency_samples = self.latency.learned.min(1000);
            self.h.request_save();
        }
    }
    pub fn reset_latency(&mut self) { self.s.latency_ms = 0; self.s.latency_samples = 0; self.latency = LatencyEstimator::new(self.meter_window, self.default_latency(), 0); }

    // ───────────────────────── 되돌림 기록 ─────────────────────────
    pub fn save_journal(&mut self) {
        self.journal_writes += 1;
        let now = unix_now();
        let mut items: Vec<Map> = self.originals.iter().map(|(sid, o)| map! { "instance_id": sid.as_str(), "process_name": o.name.as_str(), "persistent_id": o.persistent.as_str(), "volume": o.volume(), "saved_at": now }).collect();
        self.master_kept = self.master_last.and(self.master_base);
        if let (Some(m), Some(base)) = (&self.master, self.master_kept) { items.push(map! { "master_device": m.device(), "master_db": base, "saved_at": now }); }
        items.extend(self.pending.iter().cloned());
        config::write_journal(items, &self.reg_path);
    }
    /// 지난번에 (또는 사라진 장치에) 줄어든 채 남은 볼륨을 되돌림. 되돌린 수
    pub fn recover(&mut self) -> usize {
        let now = unix_now();
        let journal = std::mem::take(&mut self.journal);
        let had = !journal.is_empty();
        // 키운 전체 볼륨의 장치가 지금 없거나 소리가 아직 준비 안 됐으면 나타날 때까지 기다림
        let (masters, mut rest): (Vec<_>, Vec<_>) = journal.into_iter().filter(|i| jn(i, "saved_at", now) >= now - PENDING_KEEP_S).partition(is_master);
        self.pending.extend(masters);
        self.restore_masters();
        if rest.is_empty() { if had { self.save_journal(); } return 0; }
        let sessions = self.scanner().scan().unwrap_or_default();   // 준비 안 됨: 모두 나중에
        self.sessions = sessions.clone();   // 본 것: 첫 찾기가 방금 열린 소리로 여기면 안 됨
        let mut n = 0;
        for s in &sessions {
            let Some(i) = match_journal(&rest, s) else {
                if let Some(was) = self.just_put_back(s, &[]) { n += self.put_back(s, was).unwrap_or(false) as usize; }
                continue;
            };
            let item = rest.remove(i);
            match self.put_back(s, from_journal(&item, self.now())) { Ok(done) => n += done as usize, Err(_) => rest.push(item) }
        }
        for mut i in rest { i.entry("saved_at".into()).or_insert(now.into()); self.pending.push(i); }
        self.save_journal();
        n
    }

    // ───────────────────────── 듣기 ─────────────────────────
    /// 듣기 하나가 멈춤. 시작도 못 했으면 잠시 뒤에 다시 하고 창에 알림
    fn capture_ended(&mut self, pid: u32, ncf: &str, c: &dyn LevelSource, now: f64) { if c.started() == Some(false) { self.capture_failed(pid, ncf, &c.error(), now); } }
    fn capture_failed(&mut self, pid: u32, ncf: &str, why: &str, now: f64) {
        self.capture_fail_until.insert(pid, now + 5.0);
        self.unheard.insert(ncf.into(), now + 12.0);   // 다음 시도 뒤까지
        self.write("CAPTURE_FAIL", &format!("pid={pid} app='{ncf}' {why}"));
    }
    fn capture_works(&mut self, ncf: &str, c: &dyn LevelSource) { if c.started() == Some(true) { self.unheard.remove(ncf); } }
    fn may_try(&self, pid: u32, now: f64) -> bool { self.capture_fail_until.get(&pid).is_none_or(|t| *t <= now) }
    /// 듣는 줄은 우리 세션 안에서 돌아서 우리 볼륨 칸이 모든 값을 바꿈: 그만큼 고침 (마이크는 아님)
    fn own_corrected(&self, c: &dyn LevelSource, level: f64, floor: f64) -> f64 {
        if level.is_nan() { floor }   // 망가진 값은 소리가 아님
        else if level <= floor + 0.5 || !c.is_process() || self.own_gain > -0.05 { level }
        else { (level - self.own_gain).min(12.0) }
    }
    pub fn read_level(&self, c: &dyn LevelSource) -> f64 { self.own_corrected(c, c.level_db(), METER_FLOOR_DB) }
    /// 앱 자신의 크기, 잴 수 있으면 −60 아래까지 (DEEP_FLOOR_DB = 조용함)
    fn read_own_level(&self, c: &dyn LevelSource) -> f64 {
        match c.deep_db() { Some(l) => self.own_corrected(c, l, DEEP_FLOOR_DB), None => { let l = self.read_level(c); if l <= METER_FLOOR_DB + 0.5 { DEEP_FLOOR_DB } else { l } } }
    }
    pub fn stop_all_captures(&mut self) {
        for (_, c) in std::mem::take(&mut self.self_captures).into_values() { c.stop(); }
        self.capture_fail_until.clear();
        self.unheard.clear();
        self.stop_trigger_captures();
    }
    fn stop_trigger_captures(&mut self) {
        for c in std::mem::take(&mut self.captures).into_values() { c.stop(); }
        if let Some(m) = self.mic.take() { m.stop(); }
        self.trigger_targets.clear();
        self.desired.clear();
        self.protected_pids.clear();
        self.family_key = None;
    }
    /// 창 목록(들을 앱 고르기)과 소리 세션 이름들(줄일 앱 고르기)
    pub fn refresh_app_lists(&mut self) {
        self.apps = processes::windowed_apps();
        self.apps_at = self.now();
        let s = if self.running { self.sessions.clone() } else { self.scanner().scan().unwrap_or_default() };
        self.audio_names = s.iter().map(|s| (s.ncf.clone(), s.name.clone())).collect();
    }

    fn refresh_desired(&mut self, now: f64) {
        let triggers: Vec<TriggerCfg> = self.s.trigger_apps.iter().filter(|c| c.on && c.name != MIC_NAME).cloned().collect();
        let id = |c: &TriggerCfg| format!("{}\u{2}{}", fold(&c.name), fold(&c.title));
        let key = triggers.iter().map(id).collect::<Vec<_>>().join("\u{1}");
        let matched: Vec<String> = self.desired.iter().filter(|d| processes::pid_alive(d.1, &d.0.name)).map(|d| id(&d.0)).collect();
        let missing = triggers.iter().any(|c| !matched.contains(&id(c)));
        let age = now - self.apps_at;
        if self.trigger_key.as_ref() == Some(&key) && age < APPS_REFRESH_S && !(missing && age >= APPS_RETRY_S) { return; }
        self.trigger_key = Some(key);
        self.apps = processes::windowed_apps();
        self.apps_at = now;
        let mut used = vec![];
        self.desired = triggers.into_iter().filter_map(|cfg| {
            let m: Vec<_> = self.apps.iter().filter(|a| fold(&a.name) == fold(&cfg.name)).collect();
            let found = m.iter().find(|a| fold(&a.title) == fold(&cfg.title)).or_else(|| m.iter().find(|a| !used.contains(&a.pid))).or(m.first());
            let pid = match found { Some(a) => a.pid, None => processes::main_pid(&cfg.name)? };   // 창이 없음: 트레이로 닫힘
            used.push(pid);
            Some((cfg, pid))   // 한 앱의 두 줄은 듣기를 같이 씀
        }).collect();
    }
    pub fn sync_trigger_captures(&mut self, now: f64) {
        self.refresh_desired(now);
        self.refresh_protected(now);
        let desired: Vec<(TriggerCfg, u32)> = self.desired.iter().flat_map(|d| self.without_strangers(d)).collect();
        for (pid, c) in std::mem::take(&mut self.captures) { if desired.iter().any(|d| d.1 == pid) { self.captures.insert(pid, c); } else { c.stop(); } }
        let mut current = vec![];
        match self.s.trigger_apps.iter().find(|c| c.on && c.name == MIC_NAME) {
            None => if let Some(m) = self.mic.take() { m.stop(); },
            // 녹음하는 앱(통화 중인 디스코드 등)의 미터를 읽음. 우리가 마이크를 여는 일은 없음
            Some(cfg) => current.push(TriggerTarget { cfg: cfg.clone(), pid: 0, cap: self.mic.get_or_insert_with(Rc::default).clone() }),
        }
        for (cfg, pid) in desired {
            let ncf = fold(&cfg.name);
            let mut cap = self.captures.get(&pid).cloned();
            if let Some(c) = cap.take_if(|c| !c.alive()) { self.capture_ended(pid, &ncf, &*c, now); c.stop(); self.captures.remove(&pid); }
            if let Some(c) = &cap { self.capture_works(&ncf, &**c); }
            let cap = match cap {
                Some(c) => c,
                None if !self.may_try(pid, now) => continue,
                None => match self.h.make_capture(pid, &self.s.measure_mode) { Ok(c) => { self.captures.insert(pid, c.clone()); c } Err(e) => { self.capture_failed(pid, &ncf, &e, now); continue; } },
            };
            current.push(TriggerTarget { cfg, pid, cap });
        }
        self.trigger_targets = current;
    }
    /// 듣기는 그 프로그램이 켠 모든 것을 들음. 듣는 앱 밑에서 다른 앱(디스코드 링크로 열린 브라우저)이 소리를 내면
    /// 그 앱이 제 소리로 줄어들게 됨 → 그때는 듣는 앱의 소리 내는 프로그램들만 따로 들음
    fn without_strangers(&self, d: &(TriggerCfg, u32)) -> Vec<(TriggerCfg, u32)> {
        let Some((family, others)) = self.families.get(&d.1).filter(|f| self.sessions.iter().any(|s| f.1.contains(&s.pid))) else { return vec![d.clone()] };
        let _ = others;
        self.sessions.iter().map(|s| s.pid).filter(|p| family.contains(p)).collect::<BTreeSet<_>>().into_iter().map(|p| (d.0.clone(), p)).collect()
    }
    /// 듣는 앱과 그 식구는 절대 안 줄임. 바뀐 때만 다시 찾음
    fn refresh_protected(&mut self, now: f64) {
        let pids: BTreeSet<u32> = self.desired.iter().map(|d| d.1).collect();
        // (새 앱이 소리를 내기 시작할 때도: 듣는 앱이 켠 것일 수 있음)
        let key = format!("{pids:?};{:?}", self.sessions.iter().map(|s| s.pid).collect::<BTreeSet<_>>());
        if self.family_key.as_ref() == Some(&key) && now - self.family_at < FAMILY_REFRESH_S { return; }
        self.family_key = Some(key);
        self.family_at = now;
        self.families = pids.into_iter().map(|p| { let mut others = BTreeSet::new(); (p, (processes::family(p, &mut others), others)) }).collect();
        self.protected_pids = self.families.values().flat_map(|f| f.0.iter().copied()).collect();
    }
    pub fn sync_self_captures(&mut self, names: &BTreeSet<String>) {
        let now = self.now();
        let mut wanted = BTreeMap::new();
        for s in &self.sessions {   // 듣는 것은 조용할 때도 CPU 를 씀
            if names.contains(&s.ncf) && (s.ctl.is_none() || s.active.get() || now - s.active_at.get() < IDLE_KEEP_S) { wanted.entry(s.pid).or_insert(s.ncf.clone()); }
        }
        for (pid, (ncf, c)) in std::mem::take(&mut self.self_captures) {
            if wanted.contains_key(&pid) && c.alive() { self.capture_works(&ncf, &*c); self.self_captures.insert(pid, (ncf, c)); continue; }
            if wanted.contains_key(&pid) { self.capture_ended(pid, &ncf, &*c, now); }
            c.stop();
        }
        for (pid, ncf) in wanted {
            if self.self_captures.contains_key(&pid) || !self.may_try(pid, now) { continue; }
            match self.h.make_capture(pid, &self.s.measure_mode) { Ok(c) => { self.self_captures.insert(pid, (ncf, c)); } Err(e) => self.capture_failed(pid, &ncf, &e, now) }
        }
    }
    /// 찾는 사이에: 쉬던 앱이 소리를 내기 시작했나? 그러면 곧바로 찾음
    fn idle_woke(&self) -> bool { self.sessions.iter().any(|s| !s.active.get() && s.state() == Some(AudioSessionStateActive)) }

    // ───────────────────────── 세션 ─────────────────────────
    pub fn scan_sessions(&mut self) -> Result<()> {
        let sc = self.scanner();
        let cache = sc.scan()?;
        let (own, muted) = (sc.own_volume(), sc.own_muted());
        let before = std::mem::replace(&mut self.sessions, cache.clone());
        let seen = |sid: &str| before.iter().any(|b| b.sid == sid);
        let live = |sid: &str| cache.iter().any(|b| b.sid == sid);
        self.own_mute_flag = muted || own.is_some_and(|o| o <= 0.001);
        if let Some(o) = own {
            let muted = o <= 0.001;
            self.own_gain = if muted { -MAX_GR_DB } else { db(o.min(1.0)).max(-MAX_GR_DB) };
            if muted && !self.was_own_muted { self.write("OWN_MUTED", "this program is muted in the volume mixer: nothing can be measured"); }
            self.was_own_muted = muted;
        }
        self.audio_names = cache.iter().map(|s| (s.ncf.clone(), s.name.clone())).collect();
        let mut dirty = false;
        for s in &cache {
            // 우리가 바꾸고 있는 앱이 소리를 하나 더 엶: Windows 는 사용자의 볼륨이 아니라 우리가 놓은 볼륨으로 시작함
            if seen(&s.sid) || self.originals.contains_key(&s.sid) { continue; }
            let Some(base) = self.same_app(&s.persistent, &s.sid).filter(|o| !o.muted).map(|o| o.base) else { continue };
            let Some(vol) = s.vol.clone() else { continue };
            self.originals.insert(s.sid.clone(), Original::new(s, vol, base));
            dirty = true;
        }
        for sid in self.originals.keys().filter(|k| !live(k)).cloned().collect::<Vec<_>>() {
            // 줄어든 채로 사라짐: 앱이 닫혔거나 장치가 바뀌었거나 뽑힘
            let o = self.originals.remove(&sid).unwrap();
            let target = self.restore_target(&sid, o.volume());
            let restored = o.vol.set(target as f32).is_ok();
            // Windows 는 앱의 볼륨을 다음에 켤 때까지 (장치마다) 기억하지만, 앱이 닫힌 뒤에 놓은 볼륨은 오류 없이 받고도
            // 기억하지 않음: 앱이 줄어든 채 열리고, 다음번에는 그것을 원래 볼륨으로 알아서 매번 조금씩 작아졌음.
            // 그래서 앱(이나 장치)이 돌아오면 언제나 한 번 더 되돌림 (그 앱의 다른 소리가 아직 열려 있으면 그쪽이 되돌려짐)
            if self.same_app(&o.persistent, &sid).is_none() { self.add_pending(&sid, &o, target); }
            self.write_session("VANISHED", o.pid, &o.name, &sid, target, if restored { "restored, kept until it opens again" } else { "pending" });
            self.forget_session(&sid);
            self.ramps.remove(&sid);
            dirty = true;
        }
        if self.waiting_to_put_back() {
            let now = self.now();
            self.settled.retain(|_, s| now <= s.until);
            for s in &cache {
                // 방금 나타난 세션만: 다시 열린 앱(또는 돌아온 장치). 계속 돌던 같은 앱의 다른 세션은 아님
                if self.originals.contains_key(&s.sid) || seen(&s.sid) { continue; }
                let Some(i) = match_journal(&self.pending, s) else {
                    let others: Vec<_> = before.iter().filter(|b| live(&b.sid)).cloned().collect();
                    if let Some(was) = self.just_put_back(s, &others) { let _ = self.put_back(s, was); }
                    continue;
                };
                let item = self.pending.remove(i);
                if self.put_back(s, from_journal(&item, now)).is_err() { self.pending.push(item); }
                dirty = true;
            }
        }
        if self.now() - self.masters_at >= 3.0 { self.restore_masters(); }
        self.base_cache.retain(|k, _| live(k));
        if dirty { self.save_journal(); }
        Ok(())
    }
    /// 같은 장치에서 우리가 바꾸고 있는 같은 앱의 다른 소리
    fn same_app(&self, persistent: &str, except: &str) -> Option<&Original> { if persistent.is_empty() { None } else { self.originals.iter().find(|o| o.0 != except && o.1.persistent == persistent).map(|o| o.1) } }
    fn forget_session(&mut self, sid: &str) { self.last_set.remove(sid); self.last_factor.remove(sid); self.last_check.remove(sid); self.active_touched.remove(sid); }

    /// 이 앱에 쓸 값과 허락된 기능. None: 절대 안 건드리는 앱
    fn config_for(&self, ncf: &str, row: Option<&TargetCfg>, excluded: bool, is_trigger: bool) -> Option<CfgEntry> {
        if SYSTEM_PROCESSES.contains(&ncf) || config::is_self_app(ncf) { return None; }
        let other = (!excluded).then_some(&self.s.default_target);
        let (duck, norm) = (row.filter(|r| r.in_duck).or(other), row.filter(|r| r.in_agc).or(other));
        let active = self.s.active_enabled && !is_trigger && duck.is_some_and(|d| d.active_on);
        let agc = self.s.agc_enabled && norm.is_some_and(|n| n.agc_on);
        (active || agc).then(|| CfgEntry { duck: duck.cloned(), norm: norm.cloned(), active, agc })
    }

    // ───────────────────────── 앱마다의 층 ─────────────────────────
    /// 소리 크기 맞추기: 앱마다 목표 크기 가까이에 둠. 100 % 로 놓았을 때의 크기를 늘 따라가고(커지면 빨리, 작아지면 천천히)
    /// 그것이 목표가 되도록 볼륨을 움직임. 조용할 때와 믿을 수 없는 값(볼륨이 움직이는 중, 줄이는 중)은 추정을 안 바꿈:
    /// 쉬는 동안 볼륨이 커지지 않고, 줄인 소리를 작은 앱으로 알지 않음.
    /// 결과는 사용자의 볼륨에 대한 값 (headroom = 100 % 까지의 여유)
    fn agc_gain(&self, st: &mut AppState, cfg: Option<&TargetCfg>, level: f64, trusted: bool, dt: f64) -> f64 {
        let gain = st.agc_gain;
        let Some(cfg) = cfg else {
            st.agc_level = None;
            st.norm_energy = 0.0;
            let v = gain + (-gain).clamp(-NORM_OFF_RATE * dt, NORM_OFF_RATE * dt);
            return if v.abs() < 0.02 { 0.0 } else { v };
        };
        let at_full = level + st.headroom;
        if trusted && st.headroom_known && level > METER_FLOOR_DB && at_full > self.s.agc_gate_db {
            let e = 10f64.powf(at_full / 10.0);
            if st.norm_energy <= 0.0 { st.norm_energy = e; }
            else {
                let tau = if e > st.norm_energy { 1.5 * norm_decay_s(cfg.agc_attack_ms) } else { norm_decay_s(cfg.agc_release_ms) };
                st.norm_energy += (e - st.norm_energy) * (1.0 - (-dt / tau).exp());
            }
        }
        if st.norm_energy <= 0.0 { st.agc_level = None; return gain.min(st.agc_ceiling); }   // 아직 아무것도 못 들음: 볼륨을 그대로
        let l = 10.0 * st.norm_energy.log10();
        st.agc_level = Some(l);
        let want = (cfg.agc_target - l + st.headroom).min(st.agc_ceiling).max(st.agc_floor);
        gain + (want - gain).min(norm_up_rate(cfg.agc_release_ms) * dt).max(-norm_down_rate(cfg.agc_attack_ms) * dt)
    }

    fn reset_gate(&mut self) {
        (self.gate_latched, self.gate_above, self.gate_below, self.gate_level, self.gate_on) = (false, None, None, METER_FLOOR_DB, false);
        self.trigger_readings.clear();   // 창에 마지막 값이 계속 남아 있게 됨
    }
    /// 듣는 앱 자신의 크기: 우리가 바꾼 만큼을 (미터에 보이는 만큼만) 빼서, 맞추기가 무엇을 하든 기준의 뜻이 같게
    pub fn read_trigger_level(&self, c: &dyn LevelSource, name: &str, now: f64) -> f64 {
        let v = self.read_level(c);
        if v <= METER_FLOOR_DB + 0.5 { return v; }
        // (소리가 이름이 다른 도우미에게서 나오기도 함)
        match self.boost_given.get(&fold(name)).or_else(|| self.boost_given.values().next()) { Some(g) => v - windowed_gain(&g.v, now, self.latency_s(), self.meter_window), None => v }
    }
    /// 줄이기 시작: 듣는 앱 하나라도 제 기준을 넘는 동안 (짧은 소리는 무시, 모두 내려간 뒤에도 restore_hold_ms 동안 유지).
    /// 돌려주는 값: (줄이는 중, 되돌리기를 기다리는 중)
    fn update_gate(&mut self, now: f64) -> (bool, bool) {
        let (mut above, mut level, mut loudest, mut readings) = (false, METER_FLOOR_DB, f64::MIN, BTreeMap::new());
        for t in &self.trigger_targets {
            let v = if t.pid != 0 { self.read_trigger_level(&*t.cap, &t.cfg.name, now) } else { self.read_level(&*t.cap) };
            let r = readings.entry(fold(&t.cfg.name)).or_insert(METER_FLOOR_DB);
            *r = f64::max(*r, v);
            level = level.max(v);
            // 기준은 방금 바꾼 값이라도 곧바로
            let threshold = self.s.trigger_apps.iter().find(|c| c.name == t.cfg.name && c.title == t.cfg.title).map_or(t.cfg.threshold, |c| c.threshold);
            if v <= threshold { continue; }
            above = true;
            if v > loudest { loudest = v; self.gate_by = t.cfg.name.clone(); }
        }
        self.trigger_readings = readings;
        self.gate_level = level;
        if above {
            let since = *self.gate_above.get_or_insert(now);
            // 이미 줄이는 중: 어떤 소리든 되돌리기를 다시 기다리게 함 (끊기는 말이 중간에 놓이지 않게. 짧은 소리 무시는 시작할 때만)
            if self.gate_latched { self.gate_below = None; }
            if now - since >= self.s.short_sound_ignore_ms as f64 / 1000.0 { self.gate_latched = true; self.gate_below = None; }
        } else {
            self.gate_above = None;
            if self.gate_latched {
                let since = *self.gate_below.get_or_insert(now);
                if now - since >= self.s.restore_hold_ms as f64 / 1000.0 { self.gate_latched = false; self.gate_below = None; }
            }
        }
        (self.gate_latched, self.gate_latched && self.gate_below.is_some())
    }

    fn spread_margin(&self) -> f64 { SPREAD_MARGIN_S + if self.s.smooth_volume { MAX_RAMP_S - RAMP_S } else { 0.0 } }   // 긴 미끄러짐은 아직 움직이는 중

    /// 정한 %까지 줄이기. 움직임과 곡선은 들리는 크기인 dB 로: 볼륨 숫자로 하면 모든 곡선이 비슷하게 들렸음
    fn active_duck(&self, st: &mut AppState, cfg: &TargetCfg, latched: bool, now: f64) -> f64 {
        let target = if latched { cfg.active_percent as f64 / 100.0 } else { 1.0 };
        if (target - st.fade_to).abs() > 1e-9 {
            // 새 움직임은 지금 볼륨에서 시작: 튀지 않게
            let down = target < st.duck_factor;
            (st.fade_from, st.fade_to, st.fade_start) = (st.duck_factor, target, now);
            st.fade_dur = if down { self.s.duck_fade_ms } else { self.s.restore_fade_ms } as f64 / 1000.0;
            st.fade_curve = if down { &self.s.duck_attack_curve } else { &self.s.duck_release_curve }.clone();
        }
        let p = if st.fade_dur > 0.0 { (now - st.fade_start) / st.fade_dur } else { 1.0 };
        st.duck_factor = if p >= 1.0 { st.fade_to } else {
            let f = |x| gr_from_factor(x).min(FADE_SPAN_DB);
            let (a, b) = (f(st.fade_from), f(st.fade_to));
            factor(-(a + (b - a) * dsp::ease(p, &st.fade_curve)))
        };
        if st.duck_factor >= 0.9995 { 0.0 } else { gr_from_factor(st.duck_factor) }
    }
    /// 크기에 비례해 줄이기: 이 앱의 소리 중 기준을 넘는 만큼을 비율대로. 되돌리기를 기다리는 동안은 바닥을 지킴.
    /// 최근 COMP_PEAK_S 중 가장 큰 순간으로 판단: 크기는 미터가 들은 뒤에야 알 수 있어서, 터질 때마다 따라가면 매번 앞부분이 새어 나왔음
    #[allow(clippy::too_many_arguments)]
    fn active_comp(&self, st: &mut AppState, cfg: &TargetCfg, latched: bool, holding: bool, level: f64, now: f64, dt: f64, attack: f64, release: f64) -> f64 {
        st.recent.push(now, level);
        if !latched { st.held_gr = 0.0; return dsp::smooth(st.active_gr, 0.0, dt, attack, release); }
        let peak = st.recent.v.iter().filter(|p| now - p.0 <= COMP_PEAK_S).fold(level, |a, p| a.max(p.1));
        // 줄이는 중에 앱이 조용해짐 (게임의 멈춤): 줄인 채로. 놓으면 다음 소리가 미터에 들릴 때까지 그대로 나왔음
        if peak <= METER_FLOOR_DB { return st.active_gr; }
        st.comp_level = peak;
        st.comp_over = peak - cfg.active_threshold;
        // 이 앱의 가장 작은 볼륨 (0 % = 끝까지)
        let cap = if cfg.active_min_percent > 0 { gr_from_factor(cfg.active_min_percent as f64 / 100.0) } else { MAX_GR_DB };
        let target = dsp::knee_gain_reduction(peak, cfg.active_threshold, cfg.active_ratio, self.s.duck_knee_db as f64).min(cap);
        if holding {
            if st.held_gr <= 0.0 { st.held_gr = st.active_gr.max(1e-6); }
            st.held_gr = st.held_gr.min(cap);
            if target <= st.held_gr { return st.held_gr; }
        } else { st.held_gr = 0.0; }
        dsp::smooth(st.active_gr, target, dt, attack, release).min(cap)
    }

    /// 자연스러운 볼륨 변화로 늦게 들리는 시간을 배움
    fn track_latency(&mut self, st: &mut AppState, level: f64, now: f64) {
        if level <= METER_FLOOR_DB + 6.0 { st.trace.v.clear(); st.lat_event = None; return; }
        st.trace.push(now, level);
        let h = &st.history.v;
        let Some(evt) = st.lat_event else {
            if now >= st.lat_cooldown && h.len() > 3 && (h[h.len() - 1].1 - gain_at(h, now - 0.15)).abs() >= 3.0 { st.lat_event = Some(now); }
            return;
        };
        if now - evt < 0.6 { return; }
        st.lat_event = None;
        st.lat_cooldown = now + 2.0;
        // 볼륨 앞에서 재지는 앱은 가르쳐 줄 수 없음
        if self.fixed_latency.is_some() || self.prefader(st) { return; }
        let part: Vec<Timed> = st.trace.v.iter().filter(|p| evt - 0.4 <= p.0 && p.0 <= evt + 0.6).copied().collect();
        if let Some(lag) = self.latency.analyze(&part, h) { self.learn_latency(lag); }
    }

    /// 이 이름이 이제 다른 앱의 것 (실행 파일 이름이 같은 다른 게임), 또는 처음 봄
    fn set_fader_key(&mut self, st: &mut AppState, key: String) {
        if st.fader_key.as_ref() == Some(&key) { return; }
        if st.fader_key.is_some() { st.reset_probe(); }
        st.fader_key = Some(key.clone());
        // 폴더 없이 저장된 이름: "볼륨을 따른다"는 거의 모든 앱이 그러니 그 이름의 첫 앱이 이어받음.
        // (다른 쪽 판정은 바로 이 앱을 확인할 때까지만 침: prefader)
        let ncf = fold(&st.name);
        if key == ncf || self.s.prefader_apps.contains(&key) { return; }
        let Some(i) = self.s.fader_checked_apps.iter().position(|a| *a == ncf) else { return };
        self.s.fader_checked_apps.remove(i);
        if !self.s.fader_checked_apps.contains(&key) { self.s.fader_checked_apps.push(key); }
        self.h.request_save();
    }
    /// 시험용: 앱이 모두 사라진 뒤에도 남아 있는 것
    #[cfg(test)]
    pub fn leftovers(&self) -> usize {
        self.state.len() + self.originals.len() + self.ramps.len() + self.self_captures.len() + self.last_set.len() + self.last_factor.len() + self.last_check.len() + self.base_cache.len() + self.active_touched.len()
            + self.sessions.len() + self.boost_given.len() + self.unheard.len() + self.capture_fail_until.len()
    }
    /// 이 앱은 볼륨 앞에서 재지나?
    fn prefader(&self, st: &AppState) -> bool {
        let (s, k) = (&self.s, st.key());
        s.prefader_apps.iter().any(|a| a == k) || s.prefader_apps.contains(&fold(&st.name)) && !s.fader_checked_apps.iter().any(|a| a == k)
    }
    fn set_prefader(&mut self, st: &AppState) {
        let n = fold(&st.name);
        if let Some(i) = self.s.prefader_apps.iter().position(|a| *a == n) { self.s.prefader_apps.remove(i); }   // 폴더 없는 옛 기록이 이 앱이었음
        self.s.prefader_apps.push(st.key().into());
        self.h.request_save();
    }
    /// 앱에 대해 알아낸 것을 잊음: 다시 확인함
    pub fn forget_verdict(&mut self, key: &str) {
        self.s.prefader_apps.retain(|a| a != key);
        self.s.fader_checked_apps.retain(|a| a != key);
        for st in self.state.values_mut() { if st.key() == key || fold(&st.name) == key { st.reset_probe(); } }
    }
    /// 어떤 앱(명조에서 봄)은 볼륨이 걸리기 전에 미터에 들림. 그런 값에서 우리 볼륨을 빼면 줄일수록 커 보여서 끝까지 내려갔음.
    /// 확실한 것 하나: 그런 앱이 낮아지면 고친 값이 어떤 앱도 낼 수 없는 크기가 됨. 볼륨이 가만히 있는 동안 세 번 (1.5초) 이어지면
    /// 그 앱을 기억하고 값을 그대로 씀
    fn vote_fader(&mut self, st: &mut AppState, now: f64) {
        if now < st.fader_check_at { return; }
        st.fader_check_at = now + 0.5;
        // 흔들기로 볼륨을 따르는 것이 증명됨: 이 거친 시험은 브라우저를 잘못 읽었음 (새 탭은 가득 찬 볼륨으로 시작)
        if self.prefader(st) || self.s.fader_checked_apps.iter().any(|a| a == st.key()) { return; }
        let part: Vec<f64> = st.trace.v.iter().filter(|p| p.0 >= now - 1.0).map(|p| p.1).collect();
        let lag = self.latency_s();
        let impossible = part.len() >= 10 && gain_spread(&st.history.v, now, lag, 1.0, self.spread_margin()) <= SPREAD_MAX_DB
            && mean_power(part.iter().copied()) - gain_at(&st.history.v, now - lag) > IMPOSSIBLE_LOUD_DB;
        st.fader_votes = if impossible { st.fader_votes + 1 } else { 0 };
        if st.fader_votes < 3 { return; }
        self.write("PREFADER", &format!("app='{}' is measured before its volume: our gain is no longer taken off", st.name));
        self.set_prefader(st);
    }

    /// 아직 확인 안 한 앱은 소리를 내고 줄이지 않는 동안 볼륨을 두 걸음씩 흔듦 (0 과 −2 dB, 무작위 순서). 값이 따라 내려가면
    /// 볼륨 뒤에서, 아니면 앞에서 재지는 것. 무늬를 우리가 고르므로 게임 소리의 흔들림이 흉내 낼 수 없음.
    /// 수십에서 수백 쌍 (소리 1분에서 몇 분)이면 정해지고, 기억해서 다시 안 물음
    fn probe_step(&mut self, st: &mut AppState, level: Option<f64>, now: f64, lag: f64) {
        st.probe_db = 0.0;
        if !self.probe_enabled || st.probe_done || self.s.prefader_apps.iter().chain(&self.s.fader_checked_apps).any(|a| a == st.key()) { return; }
        let base = st.agc_gain - st.gr;
        st.probe_base.push(now, base);
        let usable = level.filter(|l| *l > METER_FLOOR_DB + 6.0 && st.gr < 0.05);
        let settle = lag + self.meter_window + 0.03;   // 값은 이만큼 뒤에야 한 걸음만 보여 줌
        if let Some(at) = st.probe_pair {
            match usable {
                None => st.probe_pair = None,   // 이 쌍은 버림
                Some(l) => {
                    st.probe_lo = st.probe_lo.min(base);
                    st.probe_hi = st.probe_hi.max(base);
                    // 맞추기가 볼륨을 계속 조금씩 움직임: 그만큼 뺌 (볼륨 앞에서 재지는 앱에는 잡음이 되지만 한쪽으로 쏠리지 않음)
                    st.probe_readings.push((now, l - windowed_gain(&st.probe_base.v, now, lag, self.meter_window)));
                    if now >= at + 2.0 * PROBE_STEP_S + lag {
                        if st.probe_hi - st.probe_lo <= 3.0 {   // 큰 움직임(줄이기 시작)은 제대로 뺄 수 없음
                            let step = |k: f64| st.probe_readings.iter().filter(|p| p.0 >= at + k * PROBE_STEP_S + settle && p.0 < at + (k + 1.0) * PROBE_STEP_S + lag).map(|p| p.1).collect::<Vec<_>>();
                            let (a, b) = (step(0.0), step(1.0));
                            if a.len() >= 2 && b.len() >= 2 {
                                let d = mean_power(a.into_iter()) - mean_power(b.into_iter());
                                st.probe_diffs.push(if st.probe_dip_first { d } else { -d });
                                self.probe_decide(st);
                            }
                        }
                        st.probe_pair = None;
                    }
                }
            }
        }
        if st.probe_done { return; }
        if st.probe_pair.is_none() && usable.is_some() {
            self.random ^= self.random << 13; self.random ^= self.random >> 7; self.random ^= self.random << 17;
            st.probe_pair = Some(now);
            st.probe_dip_first = self.random >> 40 & 1 == 0;
            st.probe_readings.clear();
            (st.probe_lo, st.probe_hi) = (base, base);
        }
        let Some(at) = st.probe_pair else { return };
        let into = now - at;
        if into < 2.0 * PROBE_STEP_S && (into < PROBE_STEP_S) == st.probe_dip_first { st.probe_db = -PROBE_DIP_DB; }
    }
    fn probe_decide(&mut self, st: &mut AppState) {
        let n = st.probe_diffs.len();
        if n >= PROBE_MIN_PAIRS {
            // 양쪽 20 % 를 뺀 평균: 게임 소리는 갑자기 터져서 그냥 평균은 흔들림
            let mut s = st.probe_diffs.clone();
            s.sort_by(f64::total_cmp);
            let core = &s[n / 5..n - n / 5];
            let mean = core.iter().sum::<f64>() / core.len() as f64;
            let (lo, hi) = (core[0], core[core.len() - 1]);
            let w: Vec<f64> = s.iter().map(|x| x.clamp(lo, hi)).collect();
            let wm = w.iter().sum::<f64>() / n as f64;
            let sd = (w.iter().map(|x| (x - wm) * (x - wm)).sum::<f64>() / (n - 1) as f64).sqrt();
            let se = sd.max(0.3) / (0.6 * (n as f64).sqrt());
            let (mid, how) = (-PROBE_DIP_DB / 2.0, format!("({n} pairs, {mean:.1} dB)"));
            if mean + 2.5 * se < mid {
                st.probe_done = true;
                self.s.fader_checked_apps.push(st.key().into());
                self.write("PROBE", &format!("app='{}' follows its volume {how}", st.name));
                self.h.request_save();
            } else if mean - 2.5 * se > mid {
                st.probe_done = true;
                self.write("PREFADER", &format!("app='{}' is measured before its volume (wiggle {how})", st.name));
                self.set_prefader(st);
            }
        }
        if n >= PROBE_MAX_PAIRS { st.probe_done = true; }   // 못 정함: 다음에 켤 때 다시
    }

    // ───────────────────────── 100 % 넘게 키우기 (전체 볼륨을 올리고 다른 앱은 그만큼 내림) ─────────────────────────
    fn master_room(&mut self) -> f64 {
        if !self.s.agc_master_boost { if self.master.is_some() { self.release_master(); } return 0.0; }
        let def = self.scanner.as_ref().and_then(|s| s.default_device()).unwrap_or_default();
        if self.master.as_ref().is_some_and(|m| !def.is_empty() && def != m.device()) { self.release_master(); }   // 출력이 바뀜
        if self.master.is_none() {
            if self.now() < self.master_retry_at { return 0.0; }
            self.restore_masters();   // 키운 채로 뽑혔다가 돌아옴: 먼저 제 볼륨으로
        }
        let h = self.h.clone();
        let got = match &self.master { Some(m) => Ok(m.clone()), None => h.master(None) }.and_then(|m| { let v = m.get(); self.master = Some(m); v });
        let current = match got {
            Ok(v) => { self.master_fail.clear(); v }
            Err(e) => {
                self.release_master();
                self.master_retry_at = self.now() + 2.0;   // 출력 장치가 없음: 1초에 20번씩 묻지 않게
                let m = e.message();
                if self.master_fail != m { self.write("MASTER_FAIL", &m); self.master_fail = m; }
                return 0.0;
            }
        };
        match self.master_last {
            None => self.master_base = Some(current),   // 안 키웠음: 사용자의 것을 따름
            Some(l) if (current - l).abs() > 0.5 => { self.master_base = Some(current - self.master_boost); self.master_last = Some(current); }   // 사용자가 움직임: 새 기준
            _ => {}
        }
        let room = self.master.as_ref().map_or(0.0, |m| m.max_db()) - self.master_base.unwrap_or(0.0);
        (self.s.agc_master_boost_max_db as f64).min(room).max(0.0)
    }
    fn update_master(&mut self, room: f64) {
        let Some(m) = self.master.clone() else { return };
        self.keep_master();   // 사용자가 움직였을 수 있음
        let need = self.state.values().filter(|s| s.on_master).fold(0.0, |n: f64, s| n.max(s.agc_gain - s.headroom));
        let mut target = need.min(room).max(0.0);
        if target < 0.05 { target = 0.0; }
        if (target - self.master_boost).abs() < 0.05 && !(target == 0.0 && self.master_boost > 0.0) { return; }
        self.master_boost = target;
        let base = self.master_base.unwrap_or(0.0);
        let r = if target == 0.0 { if self.master_last.take().is_some() { m.set(base) } else { Ok(()) } } else { self.master_last = Some(base + target); m.set(base + target) };
        if let Err(e) = r { self.write("MASTER_FAIL", &e.message()); }
        self.keep_master();
    }
    /// 되돌리는 데 필요할 때만 씀: 걸음마다 쓰면 1초에 17번이었음
    fn keep_master(&mut self) { if self.master_last.and(self.master_base) != self.master_kept { self.save_journal(); } }
    fn release_master(&mut self) {
        if let (Some(m), Some(_), Some(base)) = (self.master.clone(), self.master_last, self.master_base) {
            let back = m.set(base).is_ok() && m.get().is_ok_and(|v| (v - base).abs() < 3.0);
            if !back {   // 키운 채로 뽑힘: Windows 는 키운 볼륨을 기억함
                let id = m.device();
                self.pending.retain(|i| !(is_master(i) && js(i, "master_device") == id));
                self.pending.push(map! { "master_device": id, "master_db": base, "saved_at": unix_now() });
                self.master_last = None;
                self.save_journal();
            }
        }
        (self.master, self.master_boost, self.master_base, self.master_last) = (None, 0.0, None, None);
    }
    /// 되돌리지 못한 전체 볼륨 (장치가 뽑혔거나 갑자기 꺼짐): 그 장치가 있을 때
    fn restore_masters(&mut self) {
        self.masters_at = self.now();
        let mut changed = false;
        for i in std::mem::take(&mut self.pending) {
            if !is_master(&i) { self.pending.push(i); continue; }
            let want = jn(&i, "master_db", 0.0);
            let done = self.h.master(Some(&js(&i, "master_device"))).and_then(|m| if m.get()? > want { m.set(want) } else { Ok(()) });   // 더 낮음: 사용자가 이미 내림
            if done.is_err() { self.pending.push(i); continue; }
            changed = true;
            self.write("RECOVER", &format!("master volume {want:.1} dB"));
        }
        if changed { self.save_journal(); }
    }

    // ───────────────────────── 한 틱 ─────────────────────────
    pub fn tick(&mut self, now: f64, dt: f64) {
        let h = self.h.clone();
        let listed: BTreeMap<String, TargetCfg> = self.s.target_apps.iter().map(|a| (fold(a.name.as_deref().unwrap_or("")), a.clone())).collect();
        let excluded: BTreeSet<String> = self.s.excluded_process_names.iter().map(|n| fold(n)).collect();
        let triggers: BTreeSet<String> = self.s.trigger_apps.iter().map(|a| fold(&a.name)).collect();
        let active_on = self.s.active_enabled && self.s.trigger_apps.iter().any(|t| t.on);
        let agc_on = self.s.agc_enabled;

        self.look_idle = now < self.next_scan && !self.look_idle;
        let scanning = now >= self.next_scan || self.look_idle && self.idle_woke();
        if scanning {
            // 찾기에 실패하면 (소리 서비스가 다시 시작, 장치 바꾸는 중) 이번에는 지난 목록 그대로:
            // 여기서 그만두면 모든 볼륨이 돌아왔다가 다시 줄어서 출렁였음
            if let Err(e) = self.scan_sessions() { self.write("SCAN_FAIL", &e.message()); }
            if active_on { if !h.sync_triggers(self) { self.sync_trigger_captures(now); } }
            else if !self.desired.is_empty() || !self.captures.is_empty() || self.mic.is_some() { self.stop_trigger_captures(); }
        }
        let sessions = self.sessions.clone();
        // (접은 이름, 보이는 이름, 알아낸 것을 기억하는 이름)
        let mut names: Vec<(String, String, Option<String>)> = vec![];
        for s in &sessions { if !names.iter().any(|n| n.0 == s.ncf) { names.push((s.ncf.clone(), s.name.clone(), Some(fader_key(s)))); } }
        for (k, t) in &listed { if !names.iter().any(|n| n.0 == *k) { names.push((k.clone(), t.name.clone().unwrap_or_default(), None)); } }
        let configs: BTreeMap<String, CfgEntry> = names.iter().filter_map(|n| Some((n.0.clone(), self.config_for(&n.0, listed.get(&n.0), excluded.contains(&n.0), triggers.contains(&n.0))?))).collect();
        let duck_style = self.s.active_style == "duck";
        if scanning {
            let wanted: BTreeSet<String> = configs.iter().filter(|(_, c)| c.active && active_on || c.agc && agc_on).map(|c| c.0.clone()).collect();
            if !h.sync_selves(self, &wanted) { self.sync_self_captures(&wanted); }
            self.next_scan = now + SCAN_S;
        }

        let (latched, holding) = if active_on { self.update_gate(now) } else { self.reset_gate(); (false, false) };
        let (attack, release) = (reach(self.s.active_attack_ms), reach(self.s.active_release_ms));
        self.trigger_boost = dsp::smooth(self.trigger_boost, if latched { self.s.duck_trigger_boost_db as f64 } else { 0.0 }, dt, attack, release);
        let master_room = if agc_on { self.master_room() } else { 0.0 };
        let mut measured: BTreeMap<String, f64> = BTreeMap::new();
        for (ncf, c) in self.self_captures.values() { let l = self.read_own_level(&**c); measured.entry(ncf.clone()).and_modify(|m| *m = m.max(l)).or_insert(l); }
        self.own_muted = self.own_mute_flag && self.gate_level <= METER_FLOOR_DB && !measured.values().any(|v| *v > DEEP_FLOOR_DB + 1.0);

        let lag = self.latency_s();
        let protected_ids = self.s.protected_audio_session_ids.clone();
        // 사용자가 뺀 세션은 그 앱이 목록에 있는 기능만 바꿈. 그대로 두는 세션이 있는 앱의 볼륨은 우리 기록을 따르지 않으니 아무것도 증명하지 못함
        let leave = |x: &Session, duck: bool| protected_ids.contains(&format!("{}|{}", x.ncf, x.persistent)) && !listed.get(&x.ncf).is_some_and(|r| if duck { r.in_duck } else { r.in_agc });
        let untouched: BTreeSet<&str> = sessions.iter().filter(|x| self.protected_pids.contains(&x.pid) || leave(x, true) || leave(x, false)).map(|x| x.ncf.as_str()).collect();
        let margin = self.spread_margin();
        let mut state = std::mem::take(&mut self.state);
        for (ncf, name, key) in &names {
            let entry = configs.get(ncf);
            if entry.is_none() && !state.contains_key(ncf) { continue; }
            let st = state.entry(ncf.clone()).or_insert_with(|| AppState::new(name));
            let key = key.clone().or(st.fader_key.clone()).unwrap_or(ncf.clone());   // (안 켜져 있음: 전과 같이)
            self.set_fader_key(st, key);
            let active = entry.filter(|e| e.active && active_on).and_then(|e| e.duck.as_ref());
            let agc = entry.filter(|e| e.agc && agc_on).and_then(|e| e.norm.as_ref());

            // 이 앱 자신의 크기: 미터는 볼륨 뒤에서 재므로 미터에 보이는 동안 걸려 있던 볼륨을 뺌.
            // (−60 아래까지: 많이 줄인 앱을 조용하다고 알면 놓았다 다시 잡았다 했음. 볼륨 앞에서 재지는 앱은 뺄 것이 없음)
            let prefader = self.prefader(st);
            let raw = measured.get(ncf).copied();
            let mut level = match raw {
                Some(r) if r > DEEP_FLOOR_DB + 1.0 => (r - if prefader { 0.0 } else { windowed_gain(&st.history.v, now, lag, self.meter_window) }).min(12.0).max(METER_FLOOR_DB),
                _ => METER_FLOOR_DB,
            };
            // 어떤 앱보다도 큰 값은 미터가 우리 볼륨을 못 들었다는 뜻: 거기까지만 믿어서 더 내리지 않게
            if let Some(r) = raw.filter(|_| self.s.loudness_cap && !prefader) { level = level.min(r.max(PLAUSIBLE_MAX_DB)); }
            let raw = raw.map(|r| r.max(METER_FLOOR_DB));
            st.input = if raw.is_some() { level } else { METER_FLOOR_DB };
            // 볼륨이 빨리 움직이는 동안(줄이기 시작)은 미터와 우리 기록이 몇 ms 어긋나서 18 dB 걸음이 18 dB 큰 앱으로 읽힘: 안 씀
            let steady = prefader || gain_spread(&st.history.v, now, lag, self.meter_window, margin) <= SPREAD_MAX_DB;
            if steady || level <= METER_FLOOR_DB { st.steady_level = level; }
            // 맞추기는 줄인 소리에서 배우지 않음: 줄이는 동안과 미터에 줄인 소리가 보일 수 있는 동안은 추정을 그대로
            if st.gr > 0.05 { st.ducked_at = now; }   // 지난 틱에 줄인 것이 아직 들림
            let clean = now - st.ducked_at > lag + self.meter_window + margin;

            // 맞추기가 먼저. 크기에 비례해 줄이기는 그 뒤의 크기를 봄
            st.agc_gain = self.agc_gain(st, agc, level, steady && clean, dt);
            let judged = if st.steady_level <= METER_FLOOR_DB { st.steady_level } else { (st.steady_level + st.agc_gain).min(12.0) };
            st.active_gr = match active {
                Some(d) if duck_style => self.active_duck(st, d, latched, now),
                Some(d) => self.active_comp(st, d, latched, holding, judged, now, dt, attack, release),
                None => { st.release_active(); dsp::smooth(st.active_gr, 0.0, dt, attack, release) }
            };
            st.gr = st.active_gr.min(MAX_GR_DB);
            // (듣는 앱은 아님: 그 프로그램들은 안 바꾸므로 흔들기가 종이 위에만 있음. %로 줄이기는 앱의 크기와 상관없으니 알아낼 것이 없음)
            if (active.is_some() && !duck_style || agc.is_some()) && !triggers.contains(ncf) && !untouched.contains(ncf.as_str()) { self.probe_step(st, raw, now, lag); }
            else { st.probe_db = 0.0; st.probe_pair = None; }
            // 흔들기는 기록에서 뺌: 맞추기와 줄이기가 따라 움직이면 답이 흐려짐. 나머지는 정말로 걸린 볼륨 (전체 볼륨을 키운 만큼은 도로 뺌)
            st.history.push(now, st.agc_gain - st.gr - if st.on_master { self.master_boost } else { 0.0 });
            if let Some(r) = raw {
                self.track_latency(st, r, now);
                if !untouched.contains(ncf.as_str()) { self.vote_fader(st, now); }
            }
        }
        self.state = state;

        self.update_master(master_room);
        let master_id = self.master.as_ref().map(|m| m.device());
        let master_cut = if master_id.as_ref().is_some_and(|i| !i.is_empty()) && self.master_boost > 0.0 { -self.master_boost } else { 0.0 };
        let mut dirty = false;
        let (mut headroom, mut given): (BTreeMap<String, f64>, BTreeMap<String, f64>) = Default::default();
        let (mut on_master, mut cut) = (BTreeSet::new(), vec![]);   // 말소리 때문에 지금 줄어든 앱과 그 양
        for s in &sessions {
            let on_device = master_id.as_ref() == Some(&s.device);
            let extra = if on_device { master_cut } else { 0.0 };
            if on_device { on_master.insert(s.ncf.clone()); }
            if SYSTEM_PROCESSES.contains(&s.ncf.as_str()) {
                if s.ncf == SYSTEM_SOUNDS && (extra != 0.0 || self.originals.contains_key(&s.sid)) { dirty |= self.set_session_factor(s, factor(extra), now); }   // 크기만 그대로 지킴
                continue;
            }
            let family = self.protected_pids.contains(&s.pid);
            let (no_duck, no_agc) = (leave(s, true), leave(s, false));
            let st = self.state.get(&s.ncf);
            let has_state = st.is_some();
            let (gr, boost, active_part) = match st {
                Some(st) if !(no_duck && no_agc) => if family { (0.0, st.agc_gain + self.trigger_boost, 0.0) }   // 듣는 앱의 식구: 절대 안 줄임
                    else { (if no_duck { 0.0 } else { st.gr }, if no_agc { 0.0 } else { st.agc_gain + st.probe_db }, if no_duck { 0.0 } else { st.active_gr }) },
                _ => (0.0, if family { self.trigger_boost } else { 0.0 }, 0.0),
            };
            if gr >= 0.5 { match cut.iter_mut().find(|c: &&mut (String, f64)| c.0 == s.name) { Some(c) => c.1 = gr, None => cut.push((s.name.clone(), gr)) } }
            let f = if gr >= MAX_GR_DB - 0.01 { 0.0 } else { factor(boost - gr + extra) };
            if family {
                let own = self.base_volume(s, now);
                let fits = if own <= 0.001 { 0.0 } else { (boost + extra).min(-db(own.min(1.0))) };
                given.entry(s.ncf.clone()).and_modify(|g| *g = g.min(fits)).or_insert(fits);
            }
            if active_part > 0.05 { self.active_touched.insert(s.sid.clone()); }
            dirty |= self.set_session_factor(s, f, now);
            if has_state && agc_on {
                let b = self.base_volume(s, now);
                let room = if b <= 0.001 { MAX_GR_DB } else { -db(b.min(1.0)) };
                headroom.entry(s.ncf.clone()).and_modify(|h| *h = h.min(room)).or_insert(room);
            }
        }
        self.boost_given.retain(|k, _| given.contains_key(k));
        for (k, g) in given { self.boost_given.entry(k).or_insert_with(|| Ring::new(40)).push(now, g); }
        let min = self.s.agc_min_volume as f64 / 100.0;
        let floor = if min > 0.001 { db(min) } else { -MAX_GR_DB };
        for (k, st) in &mut self.state {
            let h = headroom.get(k);
            st.headroom_known = h.is_some();
            st.headroom = h.copied().unwrap_or(0.0);   // 100 % 까지의 여유
            st.agc_ceiling = st.headroom + master_room;   // 전체 볼륨을 올려서 더할 수 있는 만큼도
            st.agc_floor = st.headroom.min(floor + st.headroom);
            st.on_master = on_master.contains(k);
        }
        if dirty { self.save_journal(); }

        self.state.retain(|k, st| {
            if names.iter().any(|n| n.0 == *k) { st.last_seen = now; return true; }
            !(st.gr == 0.0 && st.agc_gain == 0.0 || now - st.last_seen > FORGET_APP_S)
        });
        self.gate_on = active_on && latched;
        self.ducked = cut.len();
        if self.gate_on && !cut.is_empty() { self.log_duck(now, cut); }
        self.update_status(active_on, latched, holding);
    }

    fn log_duck(&mut self, now: f64, cut: Vec<(String, f64)>) {
        if self.duck_log.last().is_none_or(|r| now - r.end > DUCK_LOG_GAP_S) {
            self.duck_log.push(DuckRecord { at: unsafe { windows::Win32::System::SystemInformation::GetLocalTime() }, start: now, end: now, by: vec![], most: vec![] });
            if self.duck_log.len() > 100 { self.duck_log.remove(0); }
        }
        let r = self.duck_log.last_mut().unwrap();
        r.end = now;
        if !r.by.contains(&self.gate_by) { r.by.push(self.gate_by.clone()); }
        for (n, g) in cut { match r.most.iter_mut().find(|m| m.0 == n) { Some(m) => m.1 = m.1.max(g), None => r.most.push((n, g)) } }
    }

    /// 창에 보일 쉬운 말 한 줄. 숫자는 앱마다의 줄에 있음
    fn update_status(&self, active_on: bool, latched: bool, holding: bool) {
        if self.own_muted { self.h.set_status("볼륨 믹서에서 사운드 밸런서가 음소거되어 소리를 잴 수 없습니다. 음소거를 풀어 주세요."); return; }
        let mut parts = vec![];
        if active_on {
            parts.push(if self.trigger_targets.is_empty() { "소리를 들을 앱이 켜지기를 기다리는 중".into() } else if holding { "말이 끝나서 곧 되돌립니다".into() }
                else if latched { (if self.gate_by == MIC_NAME { "내가 말하는 중".into() } else { config::show(&self.gate_by) + "에서 말하는 중" }) + &if self.ducked > 0 { format!(" · 앱 {}개를 줄이고 있어요", self.ducked) } else { String::new() } }
                else { "소리가 나기를 기다리는 중".to_string() });
        }
        // (목록에 있지만 안 켜진 앱도 state 가 있음)
        let leveled = self.state.iter().filter(|(k, s)| s.agc_gain.abs() >= 0.3 && self.sessions.iter().any(|x| x.ncf == **k)).count();
        if self.s.agc_enabled && !latched { parts.push(if leveled > 0 { format!("앱 {leveled}개의 크기를 맞추는 중") } else { "소리가 나는 앱의 크기를 맞춥니다".into() }); }
        if self.master_boost > 0.05 { parts.push(format!("Windows 전체 볼륨 +{:.1} {}", self.master_boost, self.change_unit())); }
        self.h.set_status(&parts.join(" · "));
    }

    // ───────────────────────── 볼륨 ─────────────────────────
    /// 세션의 원래 볼륨에 f 를 곱해 놓음. true: 되돌림 기록이 바뀜
    pub fn set_session_factor(&mut self, s: &Session, f: f64, now: f64) -> bool {
        let Some(vol) = &s.vol else { return false };
        let sid = &s.sid;
        // (1 % 안쪽은 아래의 쉬는 폭 안: 시작했다가 곧 놓고 기록만 다시 쓰게 됨)
        if (f - 1.0).abs() < if self.originals.contains_key(sid) { 0.0005 } else { 0.01 } {
            let Some(o) = self.originals.remove(sid) else { return false };   // 되돌릴 것이 없음 (되돌리는 미끄러짐이 아직 있을 수는 있음)
            let target = self.restore_target(sid, o.volume());
            let cur = vol.get().map_or(target, |v| v as f64);
            if self.s.smooth_volume && (cur - target).abs() > 0.002 {
                self.move_volume(sid, vol, cur, target, true);
                if let Some(r) = self.ramps.get_mut(sid) { r.restore = true; }
            } else { self.ramps.remove(sid); let _ = vol.set(target as f32); }
            self.settle(&o, target);
            self.forget_session(sid);
            return true;
        }
        let previous = self.last_factor.get(sid).copied();
        if let Some(o) = self.originals.get_mut(sid) && previous.is_some_and(|p| (p - f).abs() < 1e-4) && !self.ramps.contains_key(sid) && now - self.last_check.get(sid).copied().unwrap_or(-1e9) < RECHECK_S {
            if let Some(l) = self.last_set.get(sid) { o.note(*l, now); }
            return false;   // 지난번 뒤로 바뀐 것이 없음. 볼륨 칸은 잠시 뒤에 다시 봄
        }
        let Ok(current) = vol.get().map(|v| v as f64) else { return false };
        self.last_check.insert(sid.clone(), now);
        let mut dirty = false;
        if let Some(o) = self.originals.get_mut(sid) {
            let (last, prev) = (self.last_set.get(sid).copied(), previous.unwrap_or(f));
            if o.muted && current <= 0.001 { return false; }
            if current <= 0.001 && prev > 0.01 && last.is_some_and(|l| l > 0.015) {
                // 사용자가 0 으로 내림. 기준으로 삼으면 쓸모없음: 맞추기가 끝없는 여유를 보게 되고, 다시 올렸을 때 기준이 1 % 쯤으로 남았음
                o.muted = true;
                self.ramps.remove(sid);
                self.last_set.insert(sid.clone(), current);
                return true;
            }
            if o.muted || prev > 0.01 && last.is_some_and(|l| (current - l).abs() > 0.015) {
                // 바꾸는 중에 사용자가 볼륨 칸을 움직임: 새 기준. 키운 앱이면 그 칸이 바로 돌아가고 싶은 볼륨
                o.muted = false;
                o.base = (current / prev.min(1.0)).min(1.0);
                dirty = true;
            }
        } else {
            // 아직 원래 볼륨으로 미끄러지는 중이면 그 원래 볼륨이 기준
            let base = self.ramps.get(sid).filter(|r| r.restore).map_or(current, |r| r.target);
            self.originals.insert(sid.clone(), Original::new(s, vol.clone(), base));
            self.write_session("ADJUST", s.pid, &s.name, sid, current, "");
            dirty = true;
        }
        let target = (self.originals[sid].base * f).clamp(0.0, 1.0);
        // 0.1 dB 쯤은 안 움직임 (정해진 숫자로는 작은 볼륨에서 몇 dB 였음). 조용한 앱은 아무도 못 들으니 미끄러짐 없이 0.5 dB 걸음만
        let mut set = current;
        if (current - target).abs() > (target * if s.active.get() { 0.01 } else { 0.06 }).max(0.0003) { set = self.move_volume(sid, vol, current, target, s.active.get()); } else { self.ramps.remove(sid); }
        self.last_set.insert(sid.clone(), set);
        self.last_factor.insert(sid.clone(), f);
        let o = self.originals.get_mut(sid).unwrap();
        o.note(set, now);
        o.note(target, now);
        dirty
    }
    /// 볼륨을 놓음. 부드럽게면 다음 틱까지 작은 걸음으로 미끄러짐 (틱마다 한 번에 뛰면 딱딱 소리가 들림). 지금 놓인 값
    fn move_volume(&mut self, sid: &str, vol: &Rc<dyn Volume>, current: f64, target: f64, heard: bool) -> f64 {
        if !self.s.smooth_volume || !heard { self.ramps.remove(sid); return if vol.set(target as f32).is_ok() { target } else { current }; }
        if self.ramps.get(sid).is_some_and(|r| (r.target - target).abs() < 0.0005) { return current; }   // 이미 미끄러지는 중
        // 큰 소리를 몇 걸음에 크게 줄이면 "쿵" 함: 0.15초까지 (1 dB 에 5 ms)
        let cut = if target >= current { 0.0 } else if target > 0.0001 { db(current / target) } else { 30.0 };
        self.ramps.insert(sid.into(), Ramp { vol: vol.clone(), start: current, target, t0: self.now(), dur: (cut * 0.005).clamp(RAMP_S, MAX_RAMP_S), written: current, restore: false });
        if !self.ramp_job { self.h.fine_timer(true); self.ramp_job = true; self.h.schedule(RAMP_STEP_MS); }
        current
    }
    pub fn ramp_step(&mut self) {
        self.ramp_job = false;
        if !self.running { self.ramps.clear(); self.h.fine_timer(false); return; }
        let (now, last_set) = (self.now(), &mut self.last_set);
        self.ramps.retain(|sid, r| {
            let p = ((now - r.t0) / r.dur).min(1.0);
            let v = r.start + (r.target - r.start) * p;
            if (v - r.written).abs() >= 0.0005 || p >= 1.0 {
                // 미끄러지는 중에 사용자가 움직임: 사용자의 것이 이김 (다음 틱이 받아들임)
                if !r.vol.get().is_ok_and(|g| (g as f64 - r.written).abs() <= 0.015) || r.vol.set(v as f32).is_err() { return false; }
                r.written = v;
            }
            if let Some(l) = last_set.get_mut(sid) { *l = v; }
            p < 1.0
        });
        if self.ramps.is_empty() { self.h.fine_timer(false); } else { self.ramp_job = true; self.h.schedule(RAMP_STEP_MS); }
    }
    /// 사용자가 이 세션에 놓은 볼륨 (우리가 바꾸기 전)
    fn base_volume(&mut self, s: &Session, now: f64) -> f64 {
        if let Some(o) = self.originals.get(&s.sid) { return o.base; }
        if let Some((v, at)) = self.base_cache.get(&s.sid) && now - at < 1.0 { return *v; }
        let v = s.vol.as_ref().and_then(|v| v.get().ok()).map_or(1.0, |v| v as f64);
        self.base_cache.insert(s.sid.clone(), (v, now));
        v
    }
    fn restore_target(&self, sid: &str, original: f64) -> f64 { if self.s.restore_mode == "fixed" && self.active_touched.contains(sid) { self.s.restore_volume as f64 / 100.0 } else { original } }

    /// 앱(이나 장치)이 다시 나타나면 볼륨을 되돌리도록 기억. 앱 세션마다 하나라 닫을 때마다 늘지 않음
    fn add_pending(&mut self, sid: &str, o: &Original, volume: f64) {
        let ncf = fold(&o.name);
        self.pending.retain(|i| !(fold(&js(i, "process_name")) == ncf && (js(i, "instance_id") == sid || !o.persistent.is_empty() && js(i, "persistent_id") == o.persistent)));
        let (low, high) = o.range();
        self.pending.push(map! { "instance_id": sid, "process_name": o.name.as_str(), "persistent_id": o.persistent.as_str(), "volume": volume, "low": low, "high": high, "saved_at": unix_now() });
        if self.pending.len() > PENDING_MOST && let Some(i) = self.pending.iter().position(|i| !is_master(i)) { self.pending.remove(i); }
    }
    /// 방금 되돌렸지만 Windows 는 그 앱의 다음 소리를 우리가 놓았던 볼륨으로 열 수 있음
    fn settle(&mut self, o: &Original, volume: f64) {
        if o.persistent.is_empty() || o.muted { return; }
        let (low, high) = o.range();
        self.settled.insert(o.persistent.clone(), Settled { volume, low, high, until: self.now() + STORE_S });
    }
    /// 우리 볼륨으로 막 열린 소리를 사용자의 볼륨으로. 그 뒤에 사용자가 놓은 것은 그대로 둠
    fn put_back(&mut self, s: &Session, was: Settled) -> Result<bool> {
        self.settled.insert(s.persistent.clone(), was.clone());
        let Some(vol) = &s.vol else { return Ok(false) };
        let current = vol.get()? as f64;
        if was.high >= was.low && (current < was.low - 0.015 || current > was.high + 0.015) { return Ok(false); }
        vol.set(was.volume as f32)?;
        self.write_session("RECOVER", s.pid, &s.name, &s.sid, was.volume, &format!("opened at {current:.4}"));
        Ok(true)
    }
    /// 조금 전에 되돌린 앱의 새 소리가 가져야 할 볼륨
    fn just_put_back(&mut self, s: &Session, before: &[Rc<Session>]) -> Option<Settled> {
        let now = self.now();
        let was = self.settled.get_mut(&s.persistent).filter(|w| !s.persistent.is_empty() && now <= w.until)?;
        // 이미 열려 있던 소리의 볼륨 칸을 사용자가 움직였을 수 있음
        if let Some(v) = before.iter().find(|x| x.persistent == s.persistent && !self.ramps.contains_key(&x.sid)).and_then(|x| x.vol.as_ref()?.get().ok()) { was.volume = v as f64; }
        Some(was.clone())
    }
    pub fn waiting_to_put_back(&self) -> bool { !self.pending.is_empty() || !self.settled.is_empty() }

    /// 줄인 세션을 모두 되돌림. 앱이 이미 꺼졌으면 (Windows 를 끌 때 게임이 이 프로그램보다 먼저 닫힘) 볼륨이 안 남으므로 다음에 켤 때
    fn put_back_all(&mut self, to_target: bool) {
        // 되돌아가는 미끄러짐은 originals 에 없음: 중간에 멈추지 말고 끝냄
        for r in std::mem::take(&mut self.ramps).into_values().filter(|r| r.restore) { let _ = r.vol.set(r.target as f32); }
        self.release_master();
        self.restore_masters();
        let live: Option<Vec<String>> = if self.originals.is_empty() { None } else { self.scanner().scan().ok().map(|l| l.iter().map(|s| s.sid.clone()).collect()) };
        for (sid, o) in std::mem::take(&mut self.originals) {
            let target = if to_target { self.restore_target(&sid, o.volume()) } else { o.volume() };
            let ok = o.vol.set(target as f32).is_ok();
            self.settle(&o, target);
            if !ok || !live.as_ref().is_some_and(|l| l.contains(&sid)) {
                self.add_pending(&sid, &o, target);
                self.write_session("VANISHED", o.pid, &o.name, &sid, target, "closed before this program: put back at its next start");
            }
        }
        self.last_set.clear();
        self.last_factor.clear();
        self.last_check.clear();
        self.active_touched.clear();
        self.save_journal();
    }
    pub fn restore(&mut self) { self.put_back_all(false); }
    pub fn finish_restore(&mut self) { self.trigger_boost = 0.0; self.put_back_all(true); }

    // ───────────────────────── 진단 기록 ─────────────────────────
    fn write_session(&mut self, action: &str, pid: u32, name: &str, sid: &str, volume: f64, detail: &str) {
        let key = format!("{action}|{pid}|{sid}");
        if self.logged.contains(&key) { return; }
        self.logged.push_back(key);
        if self.logged.len() > 500 { self.logged.pop_front(); }
        self.write(action, &format!("pid={pid} app='{name}' volume={volume:.4} session='{sid}' {detail}"));
    }
    pub fn write(&mut self, action: &str, details: &str) {
        self.lines.push_back(format!("{} [{action}] {details}", stamp()));
        if self.lines.len() > 500 { self.lines.pop_front(); }
    }
}
