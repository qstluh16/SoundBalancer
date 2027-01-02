//! "말해 보고 정하기", 앱 고르기, 제외 목록, 알아낸 볼륨 반응
use crate::app::{App, f0};
use crate::audio::{CaptureMeter, LevelSource, clock, processes};
use crate::config::{METER_FLOOR_DB, MIC_NAME, SYSTEM_PROCESSES, TriggerCfg, fold, is_self_app};
use crate::sys::Timer;
use crate::ui::*;
use std::cell::{Cell, RefCell};
use std::collections::{BTreeMap, BTreeSet};
use std::rc::{Rc, Weak};
use std::time::Duration;
use windows::Win32::Foundation::HWND;
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONINFORMATION, MB_ICONWARNING, MB_OK, MESSAGEBOX_STYLE};

fn button(d: &Rc<Dialog>, text: &str, look: Look, padx: f64, f: impl Fn(&Rc<Dialog>) + 'static) -> Rc<Btn> { let d = Rc::downgrade(d); btn(text, look, 10.0, padx, 6.0, move || if let Some(d) = d.upgrade() { f(&d); }) }
fn gap(l: f64, r: f64) -> Pad { p(l, 0.0, r, 0.0) }

// ───────────────────────── 말해 보고 정하기 ─────────────────────────
const SECONDS: f64 = 6.0;
type Read = Box<dyn Fn() -> f64>;
type Problem = (&'static str, String, MESSAGEBOX_STYLE);

/// 크기를 읽는 것과, 다 쓰고 멈출 임시 듣기
fn source(a: &Rc<App>, t: &TriggerCfg) -> Result<(Read, Option<Rc<dyn LevelSource>>), Problem> {
    let cannot = |s: String| ("측정할 수 없음", s, MB_OK | MB_ICONINFORMATION);
    let running = a.running();
    if t.name == MIC_NAME {
        let shared = if running { a.e().mic.clone() } else { None };
        let (cap, temp) = match shared { Some(c) => (c, false), None => (Rc::new(CaptureMeter::default()), true) };
        cap.level_db();   // 녹음하는 앱을 찾음
        if !cap.active() {
            if temp { cap.stop(); }
            return Err(cannot("지금 마이크를 쓰는 앱이 없습니다.\n사운드 밸런서는 마이크를 직접 열지 않고, 디스코드처럼 마이크를 쓰고 있는 앱의 소리 크기를 읽습니다. 통화를 시작한 뒤 다시 눌러 주세요.".into()));
        }
        let c = cap.clone();
        return Ok((Box::new(move || c.level_db()), temp.then_some(cap as Rc<dyn LevelSource>)));
    }
    a.em().refresh_app_lists();
    let pid = {
        let e = a.e();
        let same: Vec<_> = e.apps.iter().filter(|x| fold(&x.name) == fold(&t.name)).collect();
        same.iter().find(|x| fold(&x.title) == fold(&t.title)).or(same.first()).map(|x| x.pid)
    };
    let Some(pid) = pid.or_else(|| processes::main_pid(&t.name)) else {
        return Err(cannot(format!("{} 이(가) 지금 소리를 내고 있지 않습니다.\n앱을 켜고 소리가 한 번 나게 한 뒤 다시 눌러 주세요.", t.name)));
    };
    let me = Rc::downgrade(a);
    if running && let Some(c) = a.e().captures.get(&pid).cloned() {
        let name = t.name.clone();
        return Ok((Box::new(move || me.upgrade().map_or(METER_FLOOR_DB, |a| a.e().read_trigger_level(&*c, &name, clock()))), None));
    }
    if !running { let _ = a.em().scan_sessions(); }   // 믹서의 우리 볼륨을 알아야 값을 고칠 수 있음
    let failed = |s: &str| ("측정 실패", format!("소리를 측정하지 못했습니다.\n{s}"), MB_OK | MB_ICONWARNING);
    let (h, mode) = { let e = a.e(); (e.h.clone(), e.s.measure_mode.clone()) };
    let c = h.make_capture(pid, &mode).map_err(|e| failed(&e))?;
    let until = clock() + 3.0;
    while c.alive() && c.started() == Some(false) && clock() < until { std::thread::sleep(Duration::from_millis(10)); }
    if c.started() == Some(false) { let e = failed(&c.error()); c.stop(); return Err(e); }
    let k = c.clone();
    Ok((Box::new(move || me.upgrade().map_or(METER_FLOOR_DB, |a| a.e().read_level(&*k))), Some(c)))
}

/// (잡음, 말소리, 추천 기준). 소리가 거의 안 났으면 추천은 None
fn suggest(samples: &[f64]) -> (f64, f64, Option<f64>) {
    let mut v = samples.to_vec();
    v.sort_by(f64::total_cmp);
    let at = |q: f64| v.get((q * (v.len().max(1) - 1) as f64).round_ties_even() as usize).copied().unwrap_or(METER_FLOOR_DB);
    let (noise, loud) = (at(0.2), at(0.9));
    let enough = loud > METER_FLOOR_DB + 5.0 && loud - noise >= 6.0;
    (noise, loud, enough.then(|| (noise + 4.0).max(noise + 0.35 * (loud - noise)).round_ties_even().clamp(METER_FLOOR_DB, 0.0)))
}

struct Measure { a: Weak<App>, d: Rc<Dialog>, name: String, unit: &'static str, was: f64, meter: Rc<Level>, status: Rc<Txt>, samples: RefCell<Vec<f64>>, t0: Cell<f64>, timer: Timer, read: Read, apply: Box<dyn Fn(f64)> }
impl Measure {
    fn restart(self: &Rc<Self>) {
        self.buttons(|b| { b.right(button(&self.d, "취소", Look::Secondary, 16.0, |d| d.close()), NO); });
        self.samples.borrow_mut().clear();
        self.t0.set(clock());
        let me = Rc::downgrade(self);
        self.timer.every(50, move || if let Some(m) = me.upgrade() { m.tick(); });
    }
    fn buttons(&self, f: impl FnOnce(&Bx)) {
        self.d.buttons.clear();
        f(&self.d.buttons);
        self.d.relayout();
        focus(self.d.h());
    }
    fn tick(self: &Rc<Self>) {
        let level = (self.read)();
        self.samples.borrow_mut().push(level);
        self.meter.show(level, level);
        let left = SECONDS - (clock() - self.t0.get());
        if left <= 0.0 { self.finish(); return; }
        self.status.set(&format!("측정 중… {}초 남음   지금 {} {}", f0(left), f0(level), self.unit), theme::muted());
    }
    fn finish(self: &Rc<Self>) {
        self.timer.stop();
        let (noise, loud, value) = suggest(&self.samples.borrow());
        let u = self.unit;
        match value {
            None => self.status.set(&format!("소리가 거의 감지되지 않았습니다. (가장 큰 소리 약 {} {u})\n소리가 나는 동안 다시 측정해 주세요.", f0(loud)), theme::warn()),
            Some(v) => self.status.set(&format!("잡음 약 {} {u} · 말소리 약 {} {u}\n추천 기준: {} {u}  (지금 {})", f0(noise), f0(loud), f0(v), f0(self.was)), theme::ink()),
        }
        self.buttons(|b| {
            b.right(button(&self.d, "닫기", Look::Secondary, 16.0, |d| d.close()), NO);
            if let Some(v) = value {
                let me = Rc::downgrade(self);
                b.right(button(&self.d, "적용", Look::Primary, 20.0, move |d| if let Some(m) = me.upgrade() {
                    (m.apply)(v);
                    if let Some(a) = m.a.upgrade() { a.set_status(&format!("{}: 기준을 {} {}(으)로 정했습니다.", m.name, f0(v), m.unit)); }
                    d.close();
                }), gap(0.0, 8.0));
            }
            let me = Rc::downgrade(self);
            b.left(button(&self.d, "다시 측정", Look::Ghost, 12.0, move |_| if let Some(m) = me.upgrade() { m.restart(); }), NO);
        });
    }
}

pub fn measure(a: &Rc<App>, t: &TriggerCfg, apply: impl Fn(f64) + 'static) {
    let (mic, owner) = (t.name == MIC_NAME, a.h.get());
    let (read, temp) = match source(a, t) { Ok(x) => x, Err((title, text, how)) => { message(owner, &text, title, how); return; } };
    let name = if mic { "내 마이크".to_string() } else { t.name.clone() };
    let guide = if mic { "측정하는 동안 평소처럼 말해 보세요. 중간중간 잠깐씩 쉬어 주면 잡음 크기도 함께 잽니다." }
        else { "이 앱에서 평소 소리가 나는 동안 측정합니다. 예) 디스코드에서 친구가 말하는 중. 말이 없는 순간이 섞여 있어야 잡음 크기도 함께 잴 수 있습니다." };
    let (d, sf) = (Dialog::new("말해 보고 정하기", owner, 440.0, 300.0, false), theme::surface());
    d.body.add_natural(txt(&format!("{name} — 작동 기준 측정"), 11.0, true, theme::ink(), sf), NO);
    d.body.add(wrapped(guide, 9.0, false, theme::muted(), sf), p(0.0, 4.0, 0.0, 10.0));
    let meter = d.body.add(Level::meter("지금 소리 크기", sf, 26.0, Some(t.threshold), theme::ink()), NO);
    let status = d.body.add(wrapped("", 10.0, false, theme::ink(), sf), p(0.0, 10.0, 0.0, 0.0));
    let unit = if mic { "dB" } else { a.e().level_unit() };
    let m = Rc::new(Measure { a: Rc::downgrade(a), d: d.clone(), name, unit, was: t.threshold, meter, status, samples: RefCell::default(), t0: Cell::default(), timer: Timer::default(), read, apply: Box::new(apply) });
    m.restart();
    d.show();
    m.timer.stop();
    if let Some(t) = temp { t.stop(); }
}

// ───────────────────────── 앱 고르기 ─────────────────────────
type Pair = (String, String);

/// "+ 앱 추가": 켜져 있는 앱(소리 나는 것 먼저)과, 목록에 없는 이름을 쓰는 칸.
/// by_window: 창 제목마다 한 줄 (앱의 창 하나만 들을 수 있음)
pub fn add_apps(a: &Rc<App>, title: &str, hint: &str, by_window: bool, taken: impl Fn(&str, &str) -> bool) -> Vec<Pair> {
    a.em().refresh_app_lists();
    let (items, sounds) = {
        let e = a.e();
        let (mut items, mut seen) = (Vec::<Pair>::new(), BTreeSet::new());
        for x in &e.apps { if seen.insert(fold(&x.name) + &if by_window { format!("\n{}", x.title) } else { String::new() }) { items.push((x.name.clone(), x.title.clone())); } }
        // 소리는 나는데 창이 없음 (트레이로 닫힘)
        for (k, n) in &e.audio_names { if !SYSTEM_PROCESSES.contains(&k.as_str()) && !e.apps.iter().any(|x| fold(&x.name) == *k) { items.push((n.clone(), String::new())); } }
        (items, e.audio_names.keys().cloned().collect::<BTreeSet<_>>())
    };
    let mut items: Vec<Pair> = items.into_iter().filter(|i| !is_self_app(&fold(&i.0)) && !taken(&i.0, if by_window { &i.1 } else { "" })).collect();
    items.sort_by_key(|i| (!sounds.contains(&fold(&i.0)), fold(&i.0)));
    let labels = items.iter().map(|i| format!("{}{}{}", if sounds.contains(&fold(&i.0)) { "🔊 " } else { "      " }, i.0, if i.1.is_empty() { String::new() } else { format!(" — {}", i.1) })).collect::<Vec<_>>();
    let (typed, picked) = pick(a.h.get(), title, hint, (560.0, 520.0), &labels, true);
    let typed = typed.map(|n| (if n.contains('.') { n } else { n + ".exe" }, String::new()));
    typed.into_iter().chain(picked.into_iter().map(|i| items[i].clone())).collect()
}

/// (쓴 이름, 고른 줄들)
fn pick(owner: HWND, title: &str, hint: &str, (w, h): (f64, f64), labels: &[String], typed: bool) -> (Option<String>, Vec<usize>) {
    let (d, list) = Dialog::with_list(title, hint, owner, w, h);
    list.fill(labels);
    let field = typed.then(|| {
        let sf = theme::surface();
        d.buttons.left(txt("목록에 없으면", 9.0, false, theme::muted(), sf), gap(0.0, 6.0));
        let f = d.buttons.left(Field::new("실행 파일 이름", 170.0), NO);
        d.buttons.left(txt("예: Spotify.exe", 9.0, false, theme::faint(), sf), gap(6.0, 0.0));
        f
    });
    let out = Rc::new(RefCell::new((None, vec![])));
    let (o, l) = (out.clone(), Rc::downgrade(&list));
    d.buttons.right(button(&d, "추가", Look::Primary, 20.0, move |d| {
        let name = field.as_ref().map(|f| f.text().trim().to_string()).filter(|t| !t.is_empty());
        *o.borrow_mut() = (name, l.upgrade().map(|l| l.selected()).unwrap_or_default());
        d.close();
    }), NO);
    d.buttons.right(button(&d, "취소", Look::Secondary, 14.0, |d| d.close()), gap(0.0, 6.0));
    d.show();
    out.take()
}

// ───────────────────────── 제외 목록 ─────────────────────────
/// 지금 있는 소리 세션: "이름|번호" → 보이는 글
fn sessions(a: &App) -> BTreeMap<String, String> {
    let mut out = BTreeMap::new();
    if !a.running() && a.em().scan_sessions().is_err() { return out; }
    for s in &a.e().sessions {
        if s.pid == 0 || s.pid == std::process::id() || s.persistent.is_empty() { continue; }
        let display = s.ctl.as_ref().and_then(crate::audio::display_name).filter(|n| !n.is_empty()).unwrap_or("이름 없는 세션".into());
        let volume = s.vol.as_ref().and_then(|v| v.get().ok()).map_or("?".into(), |v| format!("{}%", f0(v as f64 * 100.0)));
        out.entry(format!("{}|{}", s.ncf, s.persistent)).or_insert_with(|| format!("세션만 제외 · {} (PID {}) | {display} | {volume} | {}", s.name, s.pid, s.sid));
    }
    out
}

#[derive(Clone)]
struct Entry { app: bool, key: String, label: String }

pub fn exclusions(a: &Rc<App>) {
    a.em().refresh_app_lists();
    let labels = sessions(a);
    let (d, list) = Dialog::with_list("음량 조절 제외 관리", "앱 전체 제외는 그 앱의 모든 오디오 세션에, 세션 제외는 선택한 세션에만 적용됩니다.", a.h.get(), 860.0, 560.0);
    let entries = Rc::new(RefCell::new(Vec::<Entry>::new()));
    let add = { let es = entries.clone(); move |app: bool, key: &str, label: String| {
        let id = |k: &str| if app { fold(k) } else { k.to_string() };
        if !es.borrow().iter().any(|e| e.app == app && id(&e.key) == id(key)) { es.borrow_mut().push(Entry { app, key: key.into(), label }); }
    } };
    {
        let e = a.e();
        for n in &e.s.excluded_process_names {
            let label = match e.apps.iter().find(|x| fold(&x.name) == fold(n)) { Some(x) => format!("{} — {}", x.name, x.title), None => format!("{n} — 현재 실행 중이 아님") };
            add(true, n, format!("앱 전체 제외 · {label}"));
        }
        for k in &e.s.protected_audio_session_ids { add(false, k, labels.get(k).cloned().unwrap_or_else(|| format!("세션만 제외 · [현재 세션 없음] {k}"))); }
    }
    let refresh = { let (es, l) = (entries.clone(), Rc::downgrade(&list)); move || if let Some(l) = l.upgrade() { l.fill(&es.borrow().iter().map(|e| e.label.clone()).collect::<Vec<_>>()); } };
    refresh();
    let (me, ad, re) = (Rc::downgrade(a), add.clone(), refresh.clone());
    d.buttons.left(button(&d, "앱 전체 제외 추가…", Look::Soft, 14.0, move |d| if let Some(a) = me.upgrade() {
        for (n, t) in pick_apps(&a, d.h()) { ad(true, &n, format!("앱 전체 제외 · {n} — {t}")); }
        re();
    }), NO);
    let (me, ad, re) = (Rc::downgrade(a), add, refresh.clone());
    d.buttons.left(button(&d, "세션 제외 추가…", Look::Soft, 14.0, move |d| if let Some(a) = me.upgrade() {
        for (k, l) in pick_sessions(&a, d.h()) { ad(false, &k, l); }
        re();
    }), gap(6.0, 6.0));
    let (es, l) = (entries.clone(), Rc::downgrade(&list));
    d.buttons.left(button(&d, "선택 제거", Look::Secondary, 14.0, move |_| if let Some(l) = l.upgrade() {
        for i in l.selected().into_iter().rev() { es.borrow_mut().remove(i); }
        refresh();
    }), NO);
    let me = Rc::downgrade(a);
    d.buttons.right(button(&d, "저장", Look::Primary, 20.0, move |d| if let Some(a) = me.upgrade() {
        let of = |app: bool| { let mut v: Vec<String> = entries.borrow().iter().filter(|e| e.app == app).map(|e| e.key.clone()).collect(); v.sort_by_key(|k| if app { fold(k) } else { k.clone() }); v };
        { let s = &mut a.em().s; s.excluded_process_names = of(true); s.protected_audio_session_ids = of(false); }
        a.save_settings();
        d.close();
    }), NO);
    d.buttons.right(button(&d, "취소", Look::Secondary, 14.0, |d| d.close()), gap(0.0, 6.0));
    d.show();
}

fn pick_apps(a: &App, owner: HWND) -> Vec<Pair> {
    a.em().refresh_app_lists();
    let mut all = BTreeMap::<String, Pair>::new();
    {
        let e = a.e();
        for x in &e.apps { all.entry(fold(&x.name)).or_insert((x.name.clone(), x.title.clone())); }
        for (k, n) in &e.audio_names { all.entry(k.clone()).or_insert((n.clone(), "오디오 세션".into())); }
    }
    if all.is_empty() { message(owner, "앱 목록을 찾지 못했습니다.", "실행 중인 앱 없음", MB_OK | MB_ICONINFORMATION); return vec![]; }
    let all: Vec<Pair> = all.into_values().collect();
    let labels: Vec<String> = all.iter().map(|x| format!("{} — {}", x.0, x.1)).collect();
    pick(owner, "앱 전체 제외 추가", "선택한 앱이 만드는 모든 오디오 세션의 음량을 낮추지 않습니다.", (620.0, 500.0), &labels, false).1.into_iter().map(|i| all[i].clone()).collect()
}
fn pick_sessions(a: &App, owner: HWND) -> Vec<Pair> {
    let mut all: Vec<Pair> = sessions(a).into_iter().collect();
    if all.is_empty() { message(owner, "선택할 수 있는 오디오 세션을 찾지 못했습니다.", "활성 오디오 세션 없음", MB_OK | MB_ICONINFORMATION); return vec![]; }
    all.sort_by_key(|x| fold(&x.1));
    let labels: Vec<String> = all.iter().map(|x| x.1.clone()).collect();
    pick(owner, "특정 오디오 세션 제외 추가", "선택한 오디오 세션의 음량은 낮추지 않습니다.", (900.0, 560.0), &labels, false).1.into_iter().map(|i| all[i].clone()).collect()
}

// ───────────────────────── 알아낸 볼륨 반응 ─────────────────────────
/// 앱마다 알아낸 것 (잰 값이 볼륨을 따라가나): 틀린 것을 지움
pub fn verdicts(a: &Rc<App>) {
    let (d, list) = Dialog::with_list("앱마다 알아낸 볼륨 반응", "볼륨을 줄이면 잰 소리도 따라 작아지는지 앱마다 처음 한 번 확인해 둔 결과입니다. 어떤 앱이 이상하게 작거나 크면 골라서 지우세요. 다음에 소리가 날 때 다시 확인합니다 (1~몇 분, 볼륨이 ±1 dB쯤 흔들립니다).", a.h.get(), 760.0, 520.0);
    let keys = Rc::new(RefCell::new(Vec::<String>::new()));
    let refresh = { let (me, keys, l) = (Rc::downgrade(a), keys.clone(), Rc::downgrade(&list)); move || if let (Some(a), Some(l)) = (me.upgrade(), l.upgrade()) {
        let (mut same, mut follows) = { let s = &a.e().s; (s.prefader_apps.clone(), s.fader_checked_apps.clone()) };
        same.sort();
        follows.sort();
        let label = |head: &str, k: &String| format!("{head} · {}", k.replacen('|', " — ", 1));
        l.fill(&same.iter().map(|k| label("그대로인 앱", k)).chain(follows.iter().map(|k| label("따라 작아짐", k))).collect::<Vec<_>>());
        same.append(&mut follows);
        *keys.borrow_mut() = same;
    } };
    refresh();
    let forget = { let me = Rc::downgrade(a); move |list: Vec<String>| if let Some(a) = me.upgrade() {
        for k in &list { a.em().forget_verdict(k); }
        a.save_settings();
        refresh();
    } };
    let (f, k, l) = (forget.clone(), keys.clone(), Rc::downgrade(&list));
    d.buttons.left(button(&d, "선택한 것 지우기", Look::Soft, 14.0, move |_| if let Some(l) = l.upgrade() { let v = l.selected().into_iter().map(|i| k.borrow()[i].clone()).collect(); f(v); }), NO);
    d.buttons.left(button(&d, "모두 지우기", Look::Secondary, 14.0, move |_| { let v = keys.borrow().clone(); forget(v); }), gap(6.0, 0.0));
    d.buttons.right(button(&d, "닫기", Look::Primary, 20.0, |d| d.close()), NO);
    d.show();
}

#[cfg(test)]
mod tests {
    use super::suggest;
    #[test]
    fn suggested_threshold() {
        let talk: Vec<f64> = (0..100).map(|i| if i % 2 == 0 { -55.0 } else { -25.0 }).collect();
        assert_eq!(suggest(&talk), (-55.0, -25.0, Some(-44.0)));   // -55 + 0.35 × 30 = -44.5
        assert_eq!(suggest(&[-60.0; 50]).2, None);
        assert_eq!(suggest(&[-30.0; 50]).2, None);   // 크기가 그대로: 잡음과 말소리를 못 나눔
        assert_eq!(suggest(&[]).2, None);
    }
}
