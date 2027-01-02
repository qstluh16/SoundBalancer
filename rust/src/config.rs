//! 설정: 기본값, 확인, 옛 버전에서 옮기기, 레지스트리 저장.
//! 레지스트리 모양이 C# 판과 똑같아서 설정이 양쪽으로 그대로 이어짐
use crate::json::{self, Map, V};
use crate::map;
use crate::sys::{Key, from_wide, wide};
use std::collections::HashSet;
use windows::Win32::System::Registry::*;

pub const NAME: &str = "사운드 밸런서";
/// 시맨틱 버전. 깃허브에 올리지 않은 동안은 마지막으로 낸 번호 + b
pub const VERSION: &str = "1.7.0";
pub const RUN_VALUE_NAME: &str = "SoundBalancer";
pub const LEGACY_RUN_VALUE_NAMES: [&str; 1] = ["SoundDucker"];
/// "내 마이크"를 뜻하는 이름
pub const MIC_NAME: &str = "__mic__";
/// Windows 알림음
pub const SYSTEM_SOUNDS: &str = "#system";
pub const SYSTEM_PROCESSES: [&str; 3] = ["audiodg.exe", "system", SYSTEM_SOUNDS];
pub const DEFAULT_TRIGGER_THRESHOLD: f64 = -40.0;
pub const DEFAULT_MIC_THRESHOLD: f64 = -45.0;
pub const METER_FLOOR_DB: f64 = -60.0;
pub const MIN_RELEASE_MS: i32 = 0;
pub const MAX_RELEASE_MS: i32 = 15000;
pub const DEFAULT_RELEASE_MS: i32 = 1500;
pub const DEFAULT_ATTACK_MS: i32 = 200;
/// 이 프로그램의 어느 판이든 (옛 판, 파이썬, C#, 러스트) "이 프로그램"으로 침.
/// 빈칸 . _ - 를 빼고 비교: 깃허브가 파일 이름의 빈칸을 점으로 바꿈
const SELF_NAME_PREFIXES: [&str; 4] = ["오디오더킹", "사운드밸런서", "audioducker", "soundbalancer"];
pub const CURVES: [&str; 4] = ["linear", "fast", "slow", "smooth"];

pub fn title() -> String { format!("{NAME} v{VERSION}") }
/// 기존 설정이 이어지도록 옛 이름 그대로
pub fn reg_path() -> String { std::env::var("SOUNDDUCKER_REG_PATH").ok().filter(|p| !p.is_empty()).unwrap_or_else(|| r"Software\SoundDucker".into()) }
pub fn is_self_app(folded: &str) -> bool { let p = folded.replace([' ', '.', '_', '-'], ""); SELF_NAME_PREFIXES.iter().any(|s| p.starts_with(s)) }
/// "Spotify.exe" → "Spotify"
pub fn show(exe: &str) -> String { let n = exe.len().saturating_sub(4); if exe.get(n..).is_some_and(|e| e.eq_ignore_ascii_case(".exe")) { exe[..n].into() } else { exe.into() } }
pub fn fold(s: &str) -> String { s.to_lowercase() }

// ───────────────────────── 단축키 번호 ─────────────────────────
/// 단축키 하나 = 숫자 하나: 키 번호(또는 마우스 버튼) + Shift/Ctrl/Alt/Windows.
/// 그 네 키만으로 된 것은 마지막 것이 키 번호. 0: 없음
pub mod hotkey {
    pub const SHIFT: i32 = 0x10000;
    pub const CTRL: i32 = 0x20000;
    pub const ALT: i32 = 0x40000;
    pub const WIN: i32 = 0x80000;
    const MODS: [(i32, i32, &str); 4] = [(CTRL, 0x11, "Ctrl"), (ALT, 0x12, "Alt"), (SHIFT, 0x10, "Shift"), (WIN, 0x5B, "Windows")];
    const NAMES: &[(i32, &str)] = &[
        (3, "Break"), (4, "마우스 가운데"), (5, "마우스 뒤로"), (6, "마우스 앞으로"), (8, "Backspace"), (9, "Tab"), (0x0C, "숫자판 5"), (0x0D, "Enter"),
        (0x13, "Pause"), (0x14, "Caps Lock"), (0x15, "한/영"), (0x19, "한자"), (0x1B, "Esc"), (0x20, "스페이스"), (0x21, "Page Up"), (0x22, "Page Down"),
        (0x23, "End"), (0x24, "Home"), (0x25, "←"), (0x26, "↑"), (0x27, "→"), (0x28, "↓"), (0x2C, "Print Screen"), (0x2D, "Insert"), (0x2E, "Delete"),
        (0x5D, "메뉴"), (0x5F, "절전"), (0x6A, "숫자판 *"), (0x6B, "숫자판 +"), (0x6D, "숫자판 −"), (0x6E, "숫자판 ."), (0x6F, "숫자판 /"), (0x90, "Num Lock"),
        (0x91, "Scroll Lock"), (0xAD, "음소거"), (0xAE, "볼륨 작게"), (0xAF, "볼륨 크게"), (0xB0, "다음 곡"), (0xB1, "이전 곡"), (0xB2, "정지"), (0xB3, "재생/일시정지"),
        (0xBA, ";"), (0xBB, "="), (0xBC, ","), (0xBD, "-"), (0xBE, "."), (0xBF, "/"), (0xC0, "`"), (0xDB, "["), (0xDC, "\\"), (0xDD, "]"), (0xDE, "'")];

    fn key_name(vk: i32) -> String {
        if let Some(m) = MODS.iter().find(|m| m.1 == vk) { return m.2.into(); }
        match vk {
            0x41..=0x5A | 0x30..=0x39 => (vk as u8 as char).to_string(),
            0x60..=0x69 => format!("숫자판 {}", vk - 0x60),
            0x70..=0x87 => format!("F{}", vk - 0x6F),
            _ => NAMES.iter().find(|n| n.0 == vk).map_or_else(|| format!("키 {vk}"), |n| n.1.into()),
        }
    }
    /// 왼쪽·오른쪽 Shift/Ctrl/Alt/Windows 는 같은 키
    pub fn plain(vk: i32) -> i32 { match vk { 0xA0..=0xA5 => 0x10 + (vk - 0xA0) / 2, 0x5C => 0x5B, _ => vk } }
    pub fn modifier_of(vk: i32) -> i32 { MODS.iter().find(|m| m.1 == vk).map_or(0, |m| m.0) }
    /// 이 네 키들만으로 된 단축키
    pub fn alone(modifiers: i32) -> i32 { MODS.iter().rev().find(|m| modifiers & m.0 != 0).map_or(0, |m| modifiers & !m.0 | m.1) }
    /// 모든 키와, 왼쪽·오른쪽이 아닌 마우스 버튼 (누르기는 누르기로 남아야 함)
    pub fn valid(key: i32) -> bool {
        let vk = key & 0xFFFF;
        key > 0 && key >> 16 <= 15 && vk > 2 && vk < 255 && plain(vk) == vk && (modifier_of(vk) == 0 || alone(key & !0xFFFF | modifier_of(vk)) == key)
    }
    /// 다른 프로그램이 이 키를 못 받아도 되나? 그러면 Windows 가 우리에게만 줌. 글을 쓰거나 게임하는 키는 안 되고(제 일을 계속 하고 우리는 듣기만 함),
    /// F12(Windows 가 디버거용으로 둠)와 Alt+F4 도 안 됨
    pub fn exclusive(key: i32) -> bool {
        let (vk, mods) = (key & 0xFFFF, key >> 16);
        if vk == 0x7B || vk == 0x73 && key & ALT != 0 { return false; }
        matches!(vk, 0x70..=0x87) || matches!(vk, 0x41..=0x5A | 0x30..=0x39 | 0x60..=0x69 | 0x21..=0x24 | 0x2D) && mods & (mods - 1) != 0
    }
    /// 마우스 버튼이거나 Ctrl 등 하나만 누르는 것 (Ctrl 과 클릭은 Ctrl 하나가 아님): 마우스도 들어야 함
    pub fn needs_mouse(key: i32) -> bool { let vk = key & 0xFFFF; (4..=6).contains(&vk) || modifier_of(vk) != 0 }
    pub fn name(key: i32) -> String {
        if key == 0 { return "없음".into(); }
        MODS.iter().filter(|m| key & m.0 != 0).map(|m| format!("{} + ", m.2)).collect::<String>() + &key_name(key & 0xFFFF)
    }
}

/// 지금 눌려 있는 키를 따라가며 단축키가 눌렸는지 알려 줌: 다른 키와 함께 누른 키, 또는 Ctrl 등만 눌렀다가 사이에 아무것도 없이 뗀 것
pub struct KeyTracker { down: HashSet<i32>, held: i32, recent: i32, alone: bool, last: f64, let_go: f64 }
impl Default for KeyTracker { fn default() -> Self { Self { down: HashSet::new(), held: 0, recent: 0, alone: false, last: f64::NEG_INFINITY, let_go: f64::NEG_INFINITY } } }
impl KeyTracker {
    pub fn sync(&mut self, is_down: impl Fn(i32) -> bool, except: i32) {
        use hotkey::*;
        self.alone = false;
        self.down = (1..255).filter(|vk| plain(*vk) != except && is_down(*vk)).map(plain).collect();
        self.held = self.down.iter().fold(0, |m, vk| m | modifier_of(*vk));
        self.recent = self.held;
    }
    /// 휠을 돌림: 그동안 누르고 있던 Ctrl 등은 혼자 누른 것이 아님
    pub fn spoil(&mut self) { self.alone = false; }
    /// 이 입력으로 완성된 단축키, 또는 0
    pub fn event(&mut self, vk: i32, is_down: bool, now: f64, state: impl Fn(i32) -> bool) -> i32 {
        let vk = hotkey::plain(vk);
        // 관리자 권한 프로그램이 앞에 있는 동안은 아무것도 안 들림: 뗀 것을 놓쳤을 수 있음
        if now - self.last > 2.0 { self.sync(state, vk); }
        self.last = now;
        let m = hotkey::modifier_of(vk);
        if is_down {
            if !self.down.insert(vk) { return 0; }   // 누르고 있는 동안의 반복
            self.alone = m != 0 && (self.held == 0 || self.alone);
            if m == 0 { return self.held | vk; }
            self.recent = if self.held == 0 { m } else { self.recent | m };
            self.held |= m;
            return 0;
        }
        let seen = self.down.remove(&vk);
        if m == 0 {
            self.alone = false;
            // 다른 프로그램이 독차지한 키: 떼는 것만 들림
            return if seen { 0 } else { (if self.held != 0 || now - self.let_go < 0.5 { self.recent } else { 0 }) | vk };
        }
        self.held &= !m;
        self.let_go = now;
        if std::mem::take(&mut self.alone) { hotkey::alone(self.recent) } else { 0 }
    }
}

// ───────────────────────── 설정 모양 ─────────────────────────
#[derive(Clone, Debug, PartialEq)]
pub struct TargetCfg {
    /// "그 밖의 모든 앱" 줄은 None
    pub name: Option<String>,
    pub active_on: bool, pub active_threshold: f64, pub active_ratio: f64, pub active_percent: i32,
    /// 크기에 비례해 줄일 때 이 % 밑으로는 안 줄임 (0 = 끝까지)
    pub active_min_percent: i32,
    pub agc_on: bool, pub agc_target: f64,
    /// 작은 앱을 4 dB 쯤 키우는 데, 큰 앱을 4 dB 쯤 줄이는 데 걸리는 시간
    pub agc_release_ms: i32, pub agc_attack_ms: i32,
    /// 두 목록 중 어디에 나오는지. 안 나오는 쪽에서는 "그 밖의 앱"과 같음
    pub in_duck: bool, pub in_agc: bool,
}
impl Default for TargetCfg {
    fn default() -> Self {
        Self { name: None, active_on: true, active_threshold: -30.0, active_ratio: 4.0, active_percent: 30, active_min_percent: 0, agc_on: true, agc_target: -20.0,
               agc_release_ms: DEFAULT_RELEASE_MS, agc_attack_ms: DEFAULT_ATTACK_MS, in_duck: true, in_agc: true }
    }
}
impl TargetCfg {
    pub fn is(&self, name: &str) -> bool { self.name.as_deref().is_some_and(|n| fold(n) == fold(name)) }
    pub fn to_json(&self) -> Map {
        let mut d = map! { "active_on": self.active_on, "active_threshold": self.active_threshold, "active_ratio": self.active_ratio, "active_percent": self.active_percent, "active_min_percent": self.active_min_percent,
                           "agc_on": self.agc_on, "agc_target": self.agc_target, "agc_attack_ms": self.agc_attack_ms, "in_duck": self.in_duck, "in_agc": self.in_agc };
        // "그 밖의 앱"의 시간은 따로 저장되는 설정
        if let Some(n) = &self.name { d.insert("name".into(), n.as_str().into()); d.insert("agc_release_ms".into(), self.agc_release_ms.into()); }
        d
    }
}

#[derive(Clone, Debug, PartialEq)]
pub struct TriggerCfg { pub name: String, pub title: String, pub threshold: f64, /** 마이크만 끌 수 있음 */ pub on: bool }
impl TriggerCfg {
    pub fn new(name: &str, title: &str, threshold: f64) -> Self { Self { name: name.into(), title: title.into(), threshold, on: true } }
    pub fn to_json(&self) -> Map { map! { "name": self.name.as_str(), "title": self.title.as_str(), "threshold": self.threshold, "on": self.on } }
}

#[derive(Clone, Debug, PartialEq)]
pub struct Settings {
    pub trigger_name: String, pub trigger_title: String, pub startup_enabled: bool, pub background_enabled: bool,
    pub excluded_process_names: Vec<String>, pub protected_audio_session_ids: Vec<String>, pub trigger_apps: Vec<TriggerCfg>,
    pub duck_fade_ms: i32, pub restore_fade_ms: i32, pub short_sound_ignore_ms: i32, pub restore_hold_ms: i32,
    pub restore_mode: String, pub restore_volume: i32, pub duck_attack_curve: String, pub duck_release_curve: String,
    pub duck_trigger_boost_db: i32, pub agc_master_boost: bool, pub agc_master_boost_max_db: i32, pub duck_knee_db: i32, pub measure_mode: String,
    pub dark_mode: bool, pub smooth_volume: bool, pub latency_ms: i32, pub latency_samples: i32,
    /// 배운 것: 볼륨 앞에서 재지는 앱과, 흔들어 보고 볼륨을 따르는 것을 확인한 앱 ("이름.exe|폴더", 1.5.2 까지는 이름만)
    pub prefader_apps: Vec<String>, pub fader_checked_apps: Vec<String>,
    /// 어떤 앱도 낼 수 없는 크기로 계산된 값은 무시
    pub loudness_cap: bool,
    pub agc_enabled: bool, pub agc_min_volume: i32, pub agc_gate_db: f64, pub active_enabled: bool, pub active_style: String,
    pub target_apps: Vec<TargetCfg>, pub default_target: TargetCfg, pub active_attack_ms: i32, pub active_release_ms: i32,
    /// HOTKEY_VALUES 순서
    pub hotkeys: [i32; 4],
}
impl Default for Settings {
    fn default() -> Self {
        Self { trigger_name: String::new(), trigger_title: String::new(), startup_enabled: false, background_enabled: false, excluded_process_names: vec![], protected_audio_session_ids: vec![], trigger_apps: vec![],
               duck_fade_ms: 0, restore_fade_ms: 500, short_sound_ignore_ms: 0, restore_hold_ms: 0, restore_mode: "original".into(), restore_volume: 50, duck_attack_curve: "fast".into(), duck_release_curve: "smooth".into(),
               duck_trigger_boost_db: 0, agc_master_boost: false, agc_master_boost_max_db: 20, duck_knee_db: 6, measure_mode: "lufs".into(), dark_mode: false, smooth_volume: true, latency_ms: 0, latency_samples: 0,
               prefader_apps: vec![], fader_checked_apps: vec![], loudness_cap: true, agc_enabled: false, agc_min_volume: 5, agc_gate_db: -50.0, active_enabled: true, active_style: "duck".into(),
               target_apps: vec![], default_target: TargetCfg::default(), active_attack_ms: 30, active_release_ms: 500, hotkeys: [0; 4] }
    }
}

// ───────────────────────── 확인과 옮기기 ─────────────────────────
const KEYS: &[&str] = &[
    "trigger_name", "trigger_title", "startup_enabled", "background_enabled", "excluded_process_names", "protected_audio_session_ids", "trigger_apps", "duck_fade_ms", "restore_fade_ms", "short_sound_ignore_ms",
    "restore_hold_ms", "restore_mode", "restore_volume", "duck_attack_curve", "duck_release_curve", "duck_trigger_boost_db", "agc_master_boost", "agc_master_boost_max_db", "duck_knee_db", "measure_mode",
    "dark_mode", "smooth_volume", "latency_ms", "latency_samples", "agc_enabled", "agc_release", "agc_release_ms", "agc_min_volume", "agc_gate_db", "active_enabled", "active_style", "target_apps", "default_target",
    "active_attack_ms", "active_release_ms", "prefader_apps", "fader_checked_apps", "loudness_cap", "hotkey_power", "hotkey_duck", "hotkey_norm", "hotkey_pause"];
/// 켜기/끄기, 기능 둘, 잠시 쉬기
const HOTKEY_VALUES: [&str; 4] = ["hotkey_power", "hotkey_duck", "hotkey_norm", "hotkey_pause"];
const LEGACY_KEYS: &[&str] = &["duck_percent", "threshold_dbfs", "control_mode", "comp_source", "comp_apps", "comp_default_enabled", "comp_default_threshold", "comp_default_ratio", "comp_attack_ms", "comp_release_ms", "knee_db"];

/// 칸에 쓴 숫자. 음수만 되는 곳(dB, LUFS)에서는 양수도 음수로 봄: "20" 은 −20
pub fn parse_typed(text: &str, negative_only: bool) -> Option<f64> {
    let v: f64 = text.trim().parse().ok().filter(|v: &f64| v.is_finite())?;
    Some(if negative_only && v > 0.0 { -v } else { v })
}
fn clamp_d(v: Option<&V>, lo: f64, hi: f64, fallback: f64) -> f64 { v.and_then(V::num).map_or(fallback, |d| d.clamp(lo, hi)) }
fn clamp_i(v: Option<&V>, lo: i32, hi: i32, fallback: i32) -> i32 { v.and_then(V::num).map_or(fallback, |d| d.clamp(lo as f64, hi as f64) as i32) }
fn switch(v: Option<&V>, fallback: bool) -> bool { v.and_then(V::num).map_or(fallback, |d| d as i64 != 0) }
fn text(v: Option<&V>) -> String { v.map(V::string).unwrap_or_default() }
fn truthy(d: &Map, k: &str, fallback: bool) -> bool { d.get(k).map_or(fallback, V::truthy) }
fn strings(v: Option<&V>) -> Vec<String> { let mut l = vec![]; for s in v.map(V::list).unwrap_or_default().iter().map(V::string) { if !s.is_empty() && !l.contains(&s) { l.push(s); } } l }
fn dicts(v: Option<&V>) -> Vec<Map> {
    v.map(V::list).unwrap_or_default().into_iter().filter_map(|raw| match raw { V::Str(s) => json::parse(&s)?.map().cloned(), V::Map(m) => Some(m), _ => None }).filter(|d| truthy(d, "name", false)).collect()
}

pub fn sanitize_target(item: &Map, b: &TargetCfg) -> TargetCfg {
    // 값이 없으면 b 의 것, 값이 있는데 숫자가 아니면 가장 작은 값 (시간은 b 의 것)
    let d = |k: &str, have: f64, lo, hi| item.get(k).map_or(have, |v| clamp_d(Some(v), lo, hi, lo));
    let i = |k: &str, have: i32| item.get(k).map_or(have, |v| clamp_i(Some(v), 0, 100, 0));
    TargetCfg {
        name: item.get("name").map(V::string),
        active_on: truthy(item, "active_on", b.active_on), active_threshold: d("active_threshold", b.active_threshold, -60.0, 0.0), active_ratio: d("active_ratio", b.active_ratio, 1.0, 20.0),
        active_percent: i("active_percent", b.active_percent), active_min_percent: i("active_min_percent", b.active_min_percent),
        agc_on: truthy(item, "agc_on", b.agc_on), agc_target: d("agc_target", b.agc_target, -60.0, 0.0),
        agc_release_ms: clamp_i(item.get("agc_release_ms"), MIN_RELEASE_MS, MAX_RELEASE_MS, b.agc_release_ms), agc_attack_ms: clamp_i(item.get("agc_attack_ms"), MIN_RELEASE_MS, MAX_RELEASE_MS, b.agc_attack_ms),
        in_duck: truthy(item, "in_duck", true), in_agc: truthy(item, "in_agc", true),
    }
}

/// 두 목록 중 하나에 앱을 넣음 ("그 밖의 앱" 줄의 값으로 시작). false: 이미 있음
pub fn add_target(s: &mut Settings, name: &str, duck: bool) -> bool {
    let d = s.default_target.clone();
    let i = s.target_apps.iter().position(|t| t.is(name)).unwrap_or_else(|| { s.target_apps.push(TargetCfg { name: Some(name.into()), in_duck: false, in_agc: false, ..d.clone() }); s.target_apps.len() - 1 });
    let t = &mut s.target_apps[i];
    if if duck { t.in_duck } else { t.in_agc } { return false; }
    *t = if duck { TargetCfg { in_duck: true, active_on: true, active_threshold: d.active_threshold, active_ratio: d.active_ratio, active_percent: d.active_percent, active_min_percent: d.active_min_percent, ..t.clone() } }
         else { TargetCfg { in_agc: true, agc_on: true, agc_target: d.agc_target, agc_release_ms: d.agc_release_ms, agc_attack_ms: d.agc_attack_ms, ..t.clone() } };
    true
}
/// 한 목록에서만 뺌. 거기서는 이제 "그 밖의 앱" 줄을 따름
pub fn remove_target(s: &mut Settings, name: &str, duck: bool) {
    if let Some(t) = s.target_apps.iter_mut().find(|t| t.is(name)) { if duck { t.in_duck = false; } else { t.in_agc = false; } }
    s.target_apps.retain(|t| t.in_duck || t.in_agc);
}

/// 저장된 값(어느 버전이든) → 빠짐없이 올바른 설정
pub fn sanitize(values: &Map) -> Settings {
    let mut s = Settings::default();
    let v = |k: &str| values.get(k);
    let has = |k: &str| values.contains_key(k);
    let i = |k: &str, lo, hi, d| clamp_i(v(k), lo, hi, d);
    s.restore_volume = i("restore_volume", 0, 100, 50);
    s.duck_fade_ms = i("duck_fade_ms", 0, 5000, 0);
    s.restore_fade_ms = i("restore_fade_ms", 0, 5000, 500);
    s.short_sound_ignore_ms = i("short_sound_ignore_ms", 0, 5000, 0);
    s.restore_hold_ms = i("restore_hold_ms", 0, 5000, 0);
    s.duck_knee_db = clamp_i(v("duck_knee_db").or(v("knee_db")), 0, 24, 6);   // 2.4 에서는 하나를 같이 썼음
    s.measure_mode = if text(v("measure_mode")) == "rms" { "rms" } else { "lufs" }.into();
    s.latency_ms = i("latency_ms", 0, 300, 0);
    s.latency_samples = i("latency_samples", 0, 1000, 0);
    let (ac, rc) = (text(v("duck_attack_curve")), text(v("duck_release_curve")));
    if CURVES.contains(&ac.as_str()) { s.duck_attack_curve = ac; }
    if CURVES.contains(&rc.as_str()) { s.duck_release_curve = rc; }
    s.duck_trigger_boost_db = i("duck_trigger_boost_db", 0, 12, 0);
    s.agc_master_boost_max_db = i("agc_master_boost_max_db", 0, 40, 20);
    let release = if has("agc_release_ms") { i("agc_release_ms", MIN_RELEASE_MS, MAX_RELEASE_MS, DEFAULT_RELEASE_MS) }
                  else if has("agc_release") { 375 << (i("agc_release", 2, 7, 4) - 2) }   // 1.3.3 까지: 2(375 ms)…7(12초), 한 칸에 두 배
                  else { DEFAULT_RELEASE_MS };
    s.agc_min_volume = i("agc_min_volume", 0, 100, 5);
    s.agc_gate_db = clamp_d(v("agc_gate_db"), -60.0, -20.0, -50.0);
    s.active_attack_ms = i("active_attack_ms", 0, 2000, 30);
    s.active_release_ms = i("active_release_ms", 0, 5000, 500);
    s.startup_enabled = switch(v("startup_enabled"), false);
    s.background_enabled = switch(v("background_enabled"), false);
    s.active_enabled = switch(v("active_enabled"), true);
    s.agc_enabled = switch(v("agc_enabled"), false);
    s.dark_mode = switch(v("dark_mode"), false);
    s.smooth_volume = switch(v("smooth_volume"), true);
    s.loudness_cap = switch(v("loudness_cap"), true);
    s.agc_master_boost = switch(v("agc_master_boost"), false);
    s.restore_mode = if text(v("restore_mode")) == "fixed" { "fixed" } else { "original" }.into();
    // 처음 켤 때만 크기에 비례해 줄이기가 기본: 방식 없이 저장된 설정은 정한 %까지 줄이기였음
    s.active_style = if values.is_empty() || text(v("active_style")) == "comp" { "comp" } else { "duck" }.into();
    s.trigger_name = text(v("trigger_name"));
    s.trigger_title = text(v("trigger_title"));
    s.excluded_process_names = strings(v("excluded_process_names"));
    s.excluded_process_names.sort_by_key(|n| fold(n));
    s.protected_audio_session_ids = strings(v("protected_audio_session_ids"));
    s.protected_audio_session_ids.sort();
    let folded = |k: &str| { let mut l: Vec<String> = vec![]; for n in strings(v(k)).iter().map(|n| fold(n)) { if !l.contains(&n) { l.push(n); } } l };
    (s.prefader_apps, s.fader_checked_apps) = (folded("prefader_apps"), folded("fader_checked_apps"));
    let checked = s.fader_checked_apps.clone();
    s.prefader_apps.retain(|a| !checked.contains(a));   // 둘 다에 있음: 흔들기를 통과한 뒤 잘못 표시된 것 (1.2.1 까지)
    for (n, k) in HOTKEY_VALUES.iter().enumerate() { let key = i(k, 0, i32::MAX, 0); if hotkey::valid(key) { s.hotkeys[n] = key; } }

    let mut raw: Vec<Option<V>> = vec![];
    for d in dicts(v("trigger_apps")) {
        s.trigger_apps.push(TriggerCfg { on: truthy(&d, "on", true), ..TriggerCfg::new(&text(d.get("name")), &text(d.get("title")), 0.0) });
        raw.push(d.get("threshold").filter(|t| **t != V::Null).cloned());
    }
    // 목록이 생기기 전의 설정만: 비어 있게 저장된 목록은 사용자가 모두 지운 것
    if s.trigger_apps.is_empty() && !has("trigger_apps") && !s.trigger_name.is_empty() { s.trigger_apps.push(TriggerCfg::new(&s.trigger_name, &s.trigger_title, 0.0)); raw.push(None); }

    let (targets, def) = if has("target_apps") {
        let d = match v("default_target") { Some(V::Str(t)) => json::parse(t), d => d.cloned() };
        (dicts(v("target_apps")), d.and_then(|d| d.map().cloned()).unwrap_or_default())
    } else { migrate_legacy(values, &mut s) };
    s.default_target = TargetCfg { name: None, agc_release_ms: release, ..sanitize_target(&def, &TargetCfg::default()) };
    // 5.0 이 자동 레벨(기본 꺼짐)을 모든 앱에 쓰는 소리 크기 맞추기로 바꿈: 그 전의 설정은 켜진 채로 시작
    if !has("agc_release") && !has("agc_release_ms") { s.default_target.agc_on = true; }
    let base = TargetCfg { agc_release_ms: release, ..Default::default() };   // 1.5.2 까지는 모든 앱이 한 속도
    let mut seen = HashSet::new();
    for item in targets {
        if !seen.insert(fold(&text(item.get("name")))) { continue; }
        let t = sanitize_target(&item, &base);
        if t.in_duck || t.in_agc { s.target_apps.push(t); }
    }
    // 2.4 전에는 줄이는 기준이 줄어드는 앱 쪽에 있었음
    let fallback = V::Num(s.default_target.active_threshold);
    for (t, r) in s.trigger_apps.iter_mut().zip(raw) { t.threshold = clamp_d(Some(&r.unwrap_or(fallback.clone())), -60.0, 0.0, DEFAULT_TRIGGER_THRESHOLD); }
    s
}

/// 1.15 (줄이기)와 2.0 (압축기 방식)의 설정을 지금 모양으로
fn migrate_legacy(values: &Map, s: &mut Settings) -> (Vec<Map>, Map) {
    let v = |k: &str| values.get(k);
    let (percent, threshold) = (clamp_i(v("duck_percent"), 0, 100, 30), clamp_d(v("threshold_dbfs"), -60.0, 0.0, -30.0));
    let mut def = TargetCfg { active_percent: percent, active_threshold: threshold, ..Default::default() };
    let mut targets = vec![];
    if text(v("control_mode")) == "compressor" {
        let by_trigger = text(v("comp_source")) == "trigger";
        for item in dicts(v("comp_apps")) {
            let mut t = TargetCfg { name: Some(text(item.get("name"))), ..Default::default() };
            if by_trigger {
                t.active_on = truthy(&item, "enabled", true);
                t.active_threshold = clamp_d(item.get("threshold"), -60.0, 0.0, -20.0);
                t.active_ratio = clamp_d(item.get("ratio"), 1.0, 20.0, 4.0);
            } else { t.active_threshold = threshold; t.active_percent = percent; }
            targets.push(t.to_json());
        }
        if by_trigger {
            s.active_style = "comp".into();
            s.active_enabled = true;
            def.active_on = switch(v("comp_default_enabled"), false);
            def.active_threshold = clamp_d(v("comp_default_threshold"), -60.0, 0.0, -20.0);
            def.active_ratio = clamp_d(v("comp_default_ratio"), 1.0, 20.0, 4.0);
            if let Some(a) = v("comp_attack_ms") { s.active_attack_ms = clamp_i(Some(a), 1, 2000, 30); }
            if let Some(r) = v("comp_release_ms") { s.active_release_ms = clamp_i(Some(r), 10, 5000, 500); }
        } else { s.active_enabled = values.contains_key("trigger_apps") || !text(v("trigger_name")).is_empty(); }
    }
    (targets, def.to_json())
}

// ───────────────────────── 레지스트리 ─────────────────────────
fn read_value(k: &Key, name: &str) -> Option<V> {
    let (kind, b) = k.typed(name)?;
    let w: Vec<u16> = b.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect();
    Some(match kind {
        REG_DWORD => V::Num(i32::from_le_bytes(b.get(..4)?.try_into().ok()?) as f64),
        REG_QWORD => V::Num(i64::from_le_bytes(b.get(..8)?.try_into().ok()?) as f64),
        REG_SZ | REG_EXPAND_SZ => V::Str(from_wide(&w)),
        REG_MULTI_SZ => V::List(w.split(|c| *c == 0).filter(|p| !p.is_empty()).map(|p| V::Str(String::from_utf16_lossy(p))).collect()),
        _ => return None,
    })
}
pub fn load(path: &str) -> Settings {
    let values: Map = Key::open(HKEY_CURRENT_USER, path).map(|k| KEYS.iter().chain(LEGACY_KEYS).filter_map(|n| Some((n.to_string(), read_value(&k, n)?))).collect()).unwrap_or_default();
    let s = sanitize(&values);
    if !values.is_empty() && !values.contains_key("target_apps") { let _ = write(&s, path); }
    s
}
fn set_list(k: &Key, name: &str, l: &[String]) -> windows::core::Result<()> {
    k.set(name, REG_MULTI_SZ, &l.iter().flat_map(|s| wide(s)).chain([0]).flat_map(u16::to_le_bytes).collect::<Vec<_>>())
}
pub fn write(s: &Settings, path: &str) -> windows::core::Result<()> {
    let k = Key::create(path)?;
    let i = |n: &str, v: i32| k.set(n, REG_DWORD, &(v.max(0) as u32).to_le_bytes());
    let b = |n: &str, v: bool| i(n, v as i32);
    k.set_string("trigger_name", &s.trigger_name)?;
    k.set_string("trigger_title", &s.trigger_title)?;
    b("startup_enabled", s.startup_enabled)?;
    b("background_enabled", s.background_enabled)?;
    set_list(&k, "excluded_process_names", &s.excluded_process_names)?;
    set_list(&k, "protected_audio_session_ids", &s.protected_audio_session_ids)?;
    set_list(&k, "prefader_apps", &s.prefader_apps)?;
    set_list(&k, "fader_checked_apps", &s.fader_checked_apps)?;
    set_list(&k, "trigger_apps", &s.trigger_apps.iter().map(|t| V::Map(t.to_json()).write()).collect::<Vec<_>>())?;
    i("duck_fade_ms", s.duck_fade_ms)?;
    i("restore_fade_ms", s.restore_fade_ms)?;
    i("short_sound_ignore_ms", s.short_sound_ignore_ms)?;
    i("restore_hold_ms", s.restore_hold_ms)?;
    k.set_string("restore_mode", &s.restore_mode)?;
    i("restore_volume", s.restore_volume)?;
    k.set_string("duck_attack_curve", &s.duck_attack_curve)?;
    k.set_string("duck_release_curve", &s.duck_release_curve)?;
    i("duck_trigger_boost_db", s.duck_trigger_boost_db)?;
    b("agc_master_boost", s.agc_master_boost)?;
    i("agc_master_boost_max_db", s.agc_master_boost_max_db)?;
    i("duck_knee_db", s.duck_knee_db)?;
    k.set_string("measure_mode", &s.measure_mode)?;
    b("dark_mode", s.dark_mode)?;
    b("smooth_volume", s.smooth_volume)?;
    b("loudness_cap", s.loudness_cap)?;
    i("latency_ms", s.latency_ms)?;
    i("latency_samples", s.latency_samples)?;
    b("agc_enabled", s.agc_enabled)?;
    i("agc_release_ms", s.default_target.agc_release_ms)?;   // (agc_release 는 옛 판을 위해 그대로 둠)
    i("agc_min_volume", s.agc_min_volume)?;
    k.set_string("agc_gate_db", &format!("{:?}", s.agc_gate_db))?;   // 언제나 소수점이 있게
    b("active_enabled", s.active_enabled)?;
    k.set_string("active_style", &s.active_style)?;
    set_list(&k, "target_apps", &s.target_apps.iter().map(|t| V::Map(t.to_json()).write()).collect::<Vec<_>>())?;
    k.set_string("default_target", &V::Map(TargetCfg { name: None, ..s.default_target.clone() }.to_json()).write())?;
    i("active_attack_ms", s.active_attack_ms)?;
    i("active_release_ms", s.active_release_ms)?;
    for (n, v) in HOTKEY_VALUES.iter().zip(s.hotkeys) { i(n, v)?; }
    Ok(())
}

/// 갑자기 꺼졌을 때 되돌릴 볼륨들
pub fn load_journal(path: &str) -> Vec<Map> {
    let Some(V::Str(t)) = Key::open(HKEY_CURRENT_USER, path).and_then(|k| read_value(&k, "recovery_journal")) else { return vec![] };
    json::parse(&t).map(|v| v.list().into_iter().filter_map(|v| v.map().cloned()).collect()).unwrap_or_default()
}
pub fn write_journal(j: Vec<Map>, path: &str) { if let Ok(k) = Key::create(path) { let _ = k.set_string("recovery_journal", &V::List(j.into_iter().map(V::Map).collect()).write()); } }
