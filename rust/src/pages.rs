//! 여섯 화면. 홈은 보여 주기만 하고(두 기능의 스위치만 있음), 값마다 있는 곳은 하나뿐. 바꾸면 바로 적용됨
use crate::app::*;
use crate::config::{self, CURVES, MAX_RELEASE_MS, METER_FLOOR_DB, MIC_NAME, MIN_RELEASE_MS, Settings, TargetCfg, TriggerCfg, fold, show as show_name};
use crate::gfx::Color;
use crate::ui::{self, *};
use crate::whylog::LogView;
use crate::{dialogs, startup, updater};
use std::cell::{Cell, OnceCell};
use std::rc::{Rc, Weak};
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONERROR, MB_OK};

/// CURVES 의 순서
const CURVE_NAMES: [&str; 4] = ["일정하게", "빠르게 시작해서 천천히 끝", "천천히 시작해서 빠르게 끝", "시작과 끝 모두 부드럽게"];

/// 나중에 만들 부품을 미리 가리킴
struct Later<T>(Rc<OnceCell<Weak<T>>>);
impl<T> Clone for Later<T> { fn clone(&self) -> Self { Later(self.0.clone()) } }
impl<T> Later<T> {
    fn new() -> Self { Later(Rc::new(OnceCell::new())) }
    fn is(&self, n: &Rc<T>) { let _ = self.0.set(Rc::downgrade(n)); }
    fn get(&self) -> Option<Rc<T>> { self.0.get()?.upgrade() }
}

fn bg() -> Color { theme::bg() }
fn small(text: &str) -> Rc<Txt> { txt(text, 9.0, false, theme::muted(), bg()) }
fn gray(text: &str, pt: f64, back: Color) -> Rc<Txt> { wrapped(text, pt, false, theme::muted(), back) }
fn hint(b: &Bx, text: &str) { b.add(gray(text, 9.5, bg()), p(0.0, 2.0, 0.0, 6.0)); }
fn line(b: &Bx, label: &str) -> Rc<Bx> { let l = b.add(hbox(bg(), NO), p(0.0, 5.0, 0.0, 5.0)); l.left(txt(label, 10.5, false, theme::ink(), bg()), NO); l }
fn table_line(b: &Bx, widths: &[i32]) -> Rc<Bx> { b.add(cols(bg(), p(0.0, 6.0, 0.0, 6.0), widths, Edge::Top(theme::line())), NO) }
fn heads(b: &Bx, widths: &[i32], names: &[&str]) { let l = b.add(cols(bg(), p(0.0, 0.0, 0.0, 4.0), widths, Edge::None), NO); for n in names { l.put(small(n)); } }
fn meter(name: &str, mark: Option<f64>, color: Color) -> Rc<Level> { Level::meter(&format!("{name} 소리 크기"), bg(), 18.0, mark, color) }
fn button(text: &str, f: impl Fn() + 'static) -> Rc<Btn> { btn(text, Look::Secondary, 10.0, 12.0, 5.0, f) }
fn name_cell(app: Option<&str>, name: &str) -> (Rc<Bx>, Rc<AppIcon>) {
    let c = hbox(bg(), NO);
    let i = c.left(AppIcon::new(app, bg(), 24.0), NO);
    c.fill(txt(name, 10.5, true, theme::ink(), bg()), p(9.0, 0.0, 0.0, 0.0));
    (c, i)
}
fn app_name(t: &TargetCfg) -> String { t.name.as_deref().map_or("그 밖의 앱".into(), show_name) }
/// 같은 앱이 여럿이면 창 제목도 함께
fn trigger_name(s: &Settings, t: &TriggerCfg) -> String {
    if t.name == MIC_NAME { return "내 마이크".into(); }
    let many = !t.title.is_empty() && s.trigger_apps.iter().filter(|a| fold(&a.name) == fold(&t.name)).count() > 1;
    show_name(&t.name) + &if many { format!(" · {}", t.title) } else { String::new() }
}
/// 그 기능의 목록에 있는 앱들, 그리고 "그 밖의 앱"
fn targets(s: &Settings, duck: bool) -> Vec<TargetCfg> { s.target_apps.iter().filter(|t| if duck { t.in_duck } else { t.in_agc }).chain([&s.default_target]).cloned().collect() }

fn edit_target(a: &App, name: &Option<String>, f: impl FnOnce(&mut TargetCfg)) {
    let s = &mut a.em().s;
    let t = match name { None => Some(&mut s.default_target), Some(n) => s.target_apps.iter_mut().find(|t| t.is(n)) };
    if let Some(t) = t { f(t); }
}
fn edit_trigger(a: &App, t: &TriggerCfg, f: impl FnOnce(&mut TriggerCfg)) {
    let list = &mut a.em().s.trigger_apps;
    // 마이크는 아직 한 번도 안 켰으면 목록에 없음
    if t.name == MIC_NAME && !list.iter().any(|x| x.name == MIC_NAME) { list.push(t.clone()); }
    if let Some(x) = list.iter_mut().find(|x| trigger_id(x) == trigger_id(t)) { f(x); }
}

impl App {
    pub fn build_page(&self, c: &Rc<Bx>) { [App::home, App::duck, App::norm, App::why, App::hotkeys, App::settings][self.page.get()](self, c); }

    // ───────────────────────── 홈 ─────────────────────────
    fn home(&self, c: &Rc<Bx>) {
        let s = self.e().s.clone();
        *self.headline.borrow_mut() = Some(c.add(wrapped(&self.headline_text(), 19.0, true, theme::ink(), theme::surface()), p(0.0, 2.0, 0.0, 16.0)));
        let flow = self.home_card(c, true).add(cols(bg(), NO, &[200, 64, 0], Edge::None), NO);
        let from = flow.put(vbox(bg(), NO));
        for t in s.trigger_apps.iter().filter(|t| t.on || t.name != MIC_NAME) {
            let (name, item) = (trigger_name(&s, t), from.add(vbox(bg(), p(0.0, 5.0, 0.0, 5.0)), NO));
            let (cell, icon) = name_cell(Some(&t.name), &name);
            item.add(cell, NO);
            let bar = item.add(meter(&name, Some(t.threshold), theme::ink()), p(0.0, 5.0, 0.0, 3.0));
            let readout = Some(item.add(txt("", 9.5, false, theme::muted(), bg()), NO));
            self.rows.borrow_mut().push(Row { duck: true, icon, bar, readout, read_at: Cell::default(), trigger: Some(trigger_id(t)), target: None });
        }
        if self.rows.borrow().is_empty() { from.add(gray("소리를 들을 앱이 없습니다. '말할 때 줄이기'에서 넣어 주세요.", 9.0, bg()), NO); }
        *self.sign.borrow_mut() = Some(flow.put(Sign::new(bg())));
        self.home_rows(&s, &flow.put(vbox(bg(), NO)), true);
        self.home_rows(&s, &self.home_card(c, false), false);
    }
    fn home_card(&self, c: &Bx, duck: bool) -> Rc<Bx> {
        let b = self.card(c, None, None, None);
        b.b().pad.set(p(24.0, 16.0, 24.0, 18.0));
        let l = b.add(hbox(bg(), NO), p(0.0, 0.0, 0.0, 8.0));
        l.left(txt(PAGE_NAMES[if duck { DUCK } else { NORM }], 13.0, true, theme::ink(), bg()), NO);
        l.right(self.feature_switch(duck, 16), NO);
        b
    }
    /// 이 기능을 쓰는 앱만
    fn home_rows(&self, s: &Settings, b: &Bx, duck: bool) {
        let mut none = true;
        for t in targets(s, duck).into_iter().filter(|t| if duck { t.active_on } else { t.agc_on }) {
            none = false;
            let (name, l) = (app_name(&t), b.add(cols(bg(), p(0.0, 6.0, 0.0, 6.0), &[128, 0, 122], Edge::None), NO));
            let (cell, icon) = name_cell(t.name.as_deref(), &name);
            l.put(cell);
            let mark = if !duck { Some(t.agc_target) } else { (s.active_style == "comp").then_some(t.active_threshold) };
            let bar = l.put(meter(&name, mark, theme::level()));
            let readout = l.put(txt("", 10.0, false, theme::muted(), bg()));
            readout.to_right.set(true);
            self.rows.borrow_mut().push(Row { duck, icon, bar, readout: Some(readout), read_at: Cell::default(), trigger: None, target: t.name });
        }
        if none { b.add(gray(if duck { "줄일 앱이 모두 꺼져 있습니다." } else { "맞출 앱이 모두 꺼져 있습니다." }, 9.0, bg()), NO); }
    }

    // ───────────────────────── 말할 때 줄이기 ─────────────────────────
    fn duck(&self, c: &Rc<Bx>) {
        let s = self.e().s.clone();
        self.title(c, PAGE_NAMES[DUCK], "통화나 내 목소리가 들리면 다른 소리를 잠깐 낮춥니다.", Some(true));
        self.parts(c, &["앱과 기준", "속도와 돌아올 때"], self.speeds.get() as usize, |a, i| a.speeds.set(i == 1));
        if self.speeds.get() { return self.duck_speeds(c, &s); }

        let from = self.card(c, Some("이 소리가 나면"), Some(Box::new(|a| a.add_triggers())), None);
        for t in s.trigger_apps.iter().filter(|t| t.name != MIC_NAME) { self.trigger_row(&s, &from, t); }
        let mic = s.trigger_apps.iter().find(|t| t.name == MIC_NAME).cloned().unwrap_or_else(|| TriggerCfg { on: false, ..TriggerCfg::new(MIC_NAME, "", config::DEFAULT_MIC_THRESHOLD) });
        self.trigger_row(&s, &from, &mic);
        if s.measure_mode == "lufs" { hint(&from, "내 마이크만 dB인 까닭: 마이크를 직접 듣지 않고 Windows가 알려 주는 최고점을 읽어서, LUFS로 잴 수 없습니다."); }

        let comp = s.active_style == "comp";
        let style = Segments::new("줄이는 방식", &["크기 비례 (큰 소리만)", "볼륨 % (정한 음량으로)"], !comp as usize, self.act1(|a, i| {
            a.em().s.active_style = if i == 0 { "comp" } else { "duck" }.into();
            a.save_settings();
            a.restart_if_running();
            a.rebuild();
        }));
        let to = self.card(c, Some("이 앱들을 줄이기"), Some(Box::new(|a| a.add_targets(true))), Some(style));
        let widths: &[i32] = if comp { &[136, 0, 58, 88, 76, 46, 22] } else { &[136, 0, -80, 58, 80, 46, 22] };
        if comp { heads(&to, widths, &["앱", &format!("이 크기({})를 넘으면", self.e().level_unit()), "", "줄이는 비율", "최소 볼륨 %", "사용", ""]); }
        for t in targets(&s, true) {
            let (name, l, id) = (app_name(&t), table_line(&to, widths), t.name.clone());
            let (cell, icon) = name_cell(t.name.as_deref(), &name);
            l.put(cell);
            let target = |f: fn(&mut TargetCfg, f64)| { let id = id.clone(); move |a: &App, v: f64| edit_target(a, &id, |t| f(t, v)) };
            let bar = if comp {
                let bar = self.level(&l, &format!("{name} 줄이는 기준"), t.active_threshold, target(|t, v| t.active_threshold = v));
                let r = l.put(hbox(bg(), NO));
                r.left(self.ratio_box(&t, &name, false), NO);
                r.left(small(":1"), p(4.0, 0.0, 0.0, 0.0));
                l.put(self.spin(&format!("{name} 최소 볼륨"), t.active_min_percent as f64, (0.0, 100.0, 1.0), 3, target(|t, v| t.active_min_percent = v as i32)));
                bar
            } else {
                let bar = l.put(meter(&name, None, theme::level()));
                l.put(small("원래 음량의"));
                l.put(self.spin(&format!("{name} 줄일 음량"), t.active_percent as f64, (0.0, 100.0, 5.0), 3, target(|t, v| t.active_percent = v as i32)));
                l.put(small("% 로 줄이기"));
                bar
            };
            self.target_ends(&l, &name, &t, true);
            bar.b().enable(t.active_on);
            self.rows.borrow_mut().push(Row { duck: true, icon, bar, readout: None, read_at: Cell::default(), trigger: None, target: t.name });
        }
        if !comp { return hint(&to, "소리 크기와 상관없이 정한 음량으로 줄입니다. 30이면 원래 볼륨의 30%가 됩니다."); }
        hint(&to, "줄이는 비율: 4:1이면 기준을 넘은 만큼을 1/4로 줄입니다. 10보다 크면 ∞(무한), 기준을 넘지 않습니다.");
        hint(&to, "최소 볼륨: 볼륨을 이 아래로 내리지 않기. 원래 음량의 %이고, 0이면 제한이 없습니다.");
    }

    fn trigger_row(&self, s: &Settings, card: &Bx, t: &TriggerCfg) {
        let (mic, name, l) = (t.name == MIC_NAME, trigger_name(s, t), table_line(card, &[136, 0, 58, 118, 122, 46, 22]));
        let (cell, icon) = name_cell(Some(&t.name), &name);
        l.put(cell);
        let id = t.clone();
        let bar = self.level(&l, &format!("{name} 기준"), t.threshold, move |a, v| edit_trigger(a, &id, |t| t.threshold = v));
        l.put(small(&format!("{}보다 크면 작동", if mic { "dB" } else { self.e().level_unit() })));
        let (id, b) = (t.clone(), Rc::downgrade(&bar));
        l.put(btn("말해 보고 정하기", Look::Secondary, 9.5, 8.0, 6.0, self.act(move |a| {
            let now = a.e().s.trigger_apps.iter().find(|x| trigger_id(x) == trigger_id(&id)).cloned().unwrap_or(id.clone());
            let (b, me) = (b.clone(), Rc::downgrade(a));
            dialogs::measure(a, &now.clone(), move |v| match (b.upgrade(), me.upgrade()) {
                (Some(b), _) => b.set(v),
                // 재는 동안 화면이 새로 만들어져서 (단축키, 트레이) 그 막대가 없음
                (_, Some(a)) => { edit_trigger(&a, &now, |t| t.threshold = v); a.schedule_save(); a.rebuild(); }
                _ => {}
            });
        })).named(&format!("{name}: 말해 보고 정하기")));
        if mic { let id = t.clone(); self.switch_cell(&l, &name, t.on, move |a, on| edit_trigger(a, &id, |t| t.on = on)); } else { l.put(small("")); }
        if mic { l.put(small("")); } else { let id = trigger_id(t); self.remove_cell(&l, &name, move |a| a.em().s.trigger_apps.retain(|x| trigger_id(x) != id)); }
        bar.b().enable(t.on);
        self.rows.borrow_mut().push(Row { duck: true, icon, bar, readout: None, read_at: Cell::default(), trigger: Some(trigger_id(t)), target: None });
    }

    fn duck_speeds(&self, c: &Bx, s: &Settings) {
        let (comp, unit) = (s.active_style == "comp", self.e().change_unit());
        let curve = |n: &str| CURVES.iter().position(|c| *c == n).unwrap_or(0);
        let b = self.card(c, Some("줄어들 때"), None, None);
        if comp {
            self.number(&b, "줄어드는 속도", s.active_attack_ms, (0, 2000, 5), "ms", |s, v| s.active_attack_ms = v);
            self.number(&b, "기준 근처에서 부드럽게", s.duck_knee_db, (0, 24, 1), unit, |s, v| s.duck_knee_db = v);
        } else {
            let shape = Later::<Combo>::new();
            let x = shape.clone();
            self.number(&b, "줄어드는 시간", s.duck_fade_ms, (0, 5000, 50), "ms", move |s, v| { s.duck_fade_ms = v; if let Some(x) = x.get() { x.b().enable(v > 0); } });
            let n = self.choice(&b, "줄어드는 모양 (시간이 0이면 쓰이지 않음)", &CURVE_NAMES, curve(&s.duck_attack_curve), |a, i| { a.em().s.duck_attack_curve = CURVES[i].into(); a.schedule_save(); });
            n.b().enable(s.duck_fade_ms > 0);
            shape.is(&n);
        }
        self.number(&b, "이보다 짧은 소리는 무시", s.short_sound_ignore_ms, (0, 5000, 50), "ms", |s, v| s.short_sound_ignore_ms = v);
        self.number(&b, "줄이는 동안 말하는 앱 키우기", s.duck_trigger_boost_db, (0, 12, 1), unit, |s, v| s.duck_trigger_boost_db = v);

        let b = self.card(c, Some("돌아올 때"), None, None);
        self.number(&b, "말이 끝난 뒤 기다리기", s.restore_hold_ms, (0, 5000, 50), "ms", |s, v| s.restore_hold_ms = v);
        if comp { self.number(&b, "돌아오는 속도", s.active_release_ms, (0, 5000, 50), "ms", |s, v| s.active_release_ms = v); }
        else {
            let shape = Later::<Combo>::new();
            let x = shape.clone();
            self.number(&b, "돌아오는 시간", s.restore_fade_ms, (0, 5000, 50), "ms", move |s, v| { s.restore_fade_ms = v; if let Some(x) = x.get() { x.b().enable(v > 0); } });
            let n = self.choice(&b, "돌아오는 모양 (시간이 0이면 쓰이지 않음)", &CURVE_NAMES, curve(&s.duck_release_curve), |a, i| { a.em().s.duck_release_curve = CURVES[i].into(); a.schedule_save(); });
            n.b().enable(s.restore_fade_ms > 0);
            shape.is(&n);
        }
        let volume = Later::<Spin>::new();
        let x = volume.clone();
        self.choice(&b, "끝난 뒤 음량", &["줄이기 전으로", "정한 음량으로"], (s.restore_mode == "fixed") as usize, move |a, i| {
            a.em().s.restore_mode = if i == 1 { "fixed" } else { "original" }.into();
            if let Some(x) = x.get() { x.b().enable(i == 1); }
            a.schedule_save();
        });
        let n = self.number(&b, "정한 음량", s.restore_volume, (0, 100, 1), "%", |s, v| s.restore_volume = v);
        n.b().enable(s.restore_mode == "fixed");
        volume.is(&n);
        if s.agc_enabled { hint(&b, "'소리 크기 맞추기'가 맡은 앱은 정한 음량이 아니라 맞춘 크기로 돌아갑니다. 정한 음량을 쓰려면 그 화면에서 앱을 끄세요."); }
    }

    // ───────────────────────── 소리 크기 맞추기 ─────────────────────────
    fn norm(&self, c: &Rc<Bx>) {
        let (s, level, unit) = (self.e().s.clone(), self.e().level_unit(), self.e().change_unit());
        self.title(c, PAGE_NAMES[NORM], "앱마다 다른 소리 크기를 비슷하게 맞춥니다. 말소리와 상관없이 늘 작동합니다.", Some(false));
        let b = self.card(c, Some("앱마다 목표 크기에 맞추기"), Some(Box::new(|a| a.add_targets(false))), None);
        let widths = [136, 0, 58, 104, 104, 46, 22];
        heads(&b, &widths, &["앱", &format!("목표 크기 ({level})"), "", "줄이는 속도", "다시 키우는 속도", "사용", ""]);
        for t in targets(&s, false) {
            let (name, l, id) = (app_name(&t), table_line(&b, &widths), t.name.clone());
            let (cell, icon) = name_cell(t.name.as_deref(), &name);
            l.put(cell);
            let target = |f: fn(&mut TargetCfg, f64)| { let id = id.clone(); move |a: &App, v: f64| edit_target(a, &id, |t| f(t, v)) };
            let bar = self.level(&l, &format!("{name} 목표 크기"), t.agc_target, target(|t, v| t.agc_target = v));
            let speed = |label: &str, ms: i32, step: f64, f: fn(&mut TargetCfg, f64)| {
                let cell = l.put(hbox(bg(), NO));
                cell.left(self.spin(&format!("{name} {label}"), ms as f64, (MIN_RELEASE_MS as f64, MAX_RELEASE_MS as f64, step), 5, target(f)), NO);
                cell.left(small("ms"), p(4.0, 0.0, 0.0, 0.0));
            };
            speed("줄이는 속도", t.agc_attack_ms, 50.0, |t, v| t.agc_attack_ms = v as i32);
            speed("다시 키우는 속도", t.agc_release_ms, 100.0, |t, v| t.agc_release_ms = v as i32);
            self.target_ends(&l, &name, &t, false);
            bar.b().enable(t.agc_on);
            self.rows.borrow_mut().push(Row { duck: false, icon, bar, readout: None, read_at: Cell::default(), trigger: None, target: t.name });
        }
        hint(&b, "목표 크기: 0에 가까울수록 크게 들립니다. −20 정도에서 시작해 들어 보며 맞추세요.");
        hint(&b, &format!("줄이는 속도, 다시 키우는 속도: 소리를 4 {unit}쯤 바꾸는 데 걸리는 시간입니다. 기본값은 200과 1500입니다."));

        let b = self.card(c, Some("모든 앱에 함께 쓰는 값"), None, None);
        self.number(&b, "이보다 작으면 쉬는 중으로 보기", s.agc_gate_db as i32, (-60, -20, 1), level, |s, v| s.agc_gate_db = v as f64);
        self.number(&b, "볼륨을 이 아래로 내리지 않기", s.agc_min_volume, (0, 100, 1), "%", |s, v| s.agc_min_volume = v);
        let most = Later::<Spin>::new();
        let x = most.clone();
        self.switch(&b, "100% 넘게 키우기 (Windows 전체 볼륨 사용)", s.agc_master_boost, move |a, v| { a.em().s.agc_master_boost = v; if let Some(x) = x.get() { x.b().enable(v); } });
        let n = self.number(&b, "전체 볼륨을 올릴 수 있는 최대량", s.agc_master_boost_max_db, (0, 40, 1), unit, |s, v| s.agc_master_boost_max_db = v);
        n.b().enable(s.agc_master_boost);
        most.is(&n);
        hint(&b, "작은 앱을 위해 전체 볼륨을 올리고 나머지 앱은 그만큼 내립니다. 프로그램을 끄면 되돌립니다.");
    }

    // ───────────────────────── 왜 줄었나요? ─────────────────────────
    fn why(&self, c: &Rc<Bx>) {
        let (sf, unit) = (theme::surface(), self.e().change_unit());
        self.title(c, PAGE_NAMES[3], "말소리 때문에 다른 앱을 줄인 기록입니다. 맨 위가 가장 최근입니다.", None);
        let gap = p(0.0, 14.0, 0.0, 0.0);
        let top = c.add(ui::card(sf, p(20.0, 12.0, 20.0, 12.0), theme::border()), gap);
        let log = LogView::new();
        log.look(&self.e());
        let first = top.add(wrapped(&log.top_line(), 10.0, false, theme::ink(), sf), NO);
        let lu = if unit == "LU" { " (LU는 LUFS의 차이를 세는 단위이고, 1 LU는 1 dB와 같습니다)" } else { "" };
        top.add(gray(&format!("{unit}는 들린 크기가 아니라 줄인 양입니다. 숫자가 크고 막대가 길수록 더 많이 줄였습니다.{lu}"), 9.5, sf), p(0.0, 4.0, 0.0, 0.0));
        let b = c.add(ui::card(bg(), p(20.0, 10.0, 20.0, 8.0), bg()), gap);
        b.add(log.clone(), NO);
        c.add(gray("남은 볼륨은 원래 볼륨을 100%로 본 값입니다. 10초 안에 이어진 말은 한 줄로 묶습니다. 최근 100개까지 보이고, 프로그램을 끄면 사라집니다.", 9.0, sf), p(4.0, 10.0, 4.0, 0.0));
        *self.why.borrow_mut() = Some((log, first));
    }

    // ───────────────────────── 단축키 ─────────────────────────
    fn hotkeys(&self, c: &Rc<Bx>) {
        self.title(c, PAGE_NAMES[4], "칸을 누른 다음 쓰고 싶은 키를 누르세요. 게임을 하는 중에도 작동합니다.", None);
        let (b, keys) = (self.card(c, None, None, None), self.e().s.hotkeys);
        for (i, n) in crate::keys::NAMES.iter().enumerate() {
            let l = line(&b, n);
            if keys[i] != 0 { l.right(Btn::new("×", Look::Remove, font(14.0, false), 6.0, 0.0, Some(bg()), Some(Rc::new(self.act(move |a| a.choose_hotkey(i, 0))))).named(&format!("{n} 단축키 지우기")), p(6.0, 0.0, 0.0, 0.0)); }
            l.right(KeyBox::new(&format!("{n} 단축키"), keys[i], self.act1(|a, k| a.choosing(k)), self.act1(move |a, k| a.choose_hotkey(i, k))), p(8.0, 0.0, 0.0, 0.0));
        }
        hint(&b, "칸을 누르고 쓸 키를 누르세요. 모든 키와 마우스 가운데·옆 버튼을 쓸 수 있고, 게임 중에도 됩니다. F1~F11이나 Ctrl+Alt+글자는 이 프로그램만 받습니다. 그 밖의 키는 원래 하던 일도 그대로 하므로, 글자 하나로 정하면 채팅할 때도 작동합니다.");
    }

    // ───────────────────────── 설정 ─────────────────────────
    fn settings(&self, c: &Rc<Bx>) {
        let s = self.e().s.clone();
        self.title(c, PAGE_NAMES[5], "한 번 정해 두면 거의 바꿀 일이 없는 것들입니다.", None);
        self.parts(c, &["프로그램", "소리 재기", "문제 해결"], self.settings_part.get(), |a, i| a.settings_part.set(i));
        let b = self.card(c, None, None, None);
        match self.settings_part.get() {
            0 => {
                self.switch(&b, "다크 모드 (어두운 화면)", s.dark_mode, |a, v| a.later(move |a| a.set_dark(v)));
                let it = Later::<Check>::new();
                let x = it.clone();
                it.is(&self.switch(&b, "Windows 로그인할 때 자동으로 실행", s.startup_enabled, move |a, v| {
                    if let Err(e) = startup::configure(v) {
                        message(a.h.get(), &e.message(), "자동 실행 설정 실패", MB_OK | MB_ICONERROR);
                        if let Some(x) = x.get() { x.set(!v); }
                    } else { a.em().s.startup_enabled = v; }
                }));
                self.switch(&b, "창을 닫아도 트레이에서 계속 실행", s.background_enabled, |a, v| { a.em().s.background_enabled = v; if v { a.ensure_tray(); } else { a.stop_tray(); } });
                line(&b, "음량을 건드리지 않을 앱").right(button("제외 목록…", self.act(dialogs::exclusions)), NO);
                let it = Later::<Btn>::new();
                let x = it.clone();
                it.is(&line(&b, &format!("지금 버전 v{}", config::VERSION)).right(button("업데이트 확인", self.act(move |a| if let Some(x) = x.get() { updater::check(a, &x); })), NO));
            }
            1 => {
                self.choice(&b, "소리 크기 재는 방식", &["LUFS (귀로 느끼는 크기)", "RMS (단순 dB)"], (s.measure_mode == "rms") as usize, |a, i| {
                    a.em().s.measure_mode = if i == 1 { "rms" } else { "lufs" }.into();
                    a.save_settings();
                    a.restart_if_running();
                    a.rebuild();
                });
                hint(&b, "같은 소리도 LUFS가 RMS보다 2~3 큰 숫자로 나옵니다. 바꾸면 기준과 목표를 다시 맞춰 주세요. LUFS일 때 줄이거나 키운 양은 LU로 나오고, 1 LU는 1 dB와 같습니다.");
                self.switch(&b, "볼륨을 부드럽게 바꾸기 (추천)", s.smooth_volume, |a, v| a.em().s.smooth_volume = v);
                self.switch(&b, "말이 안 되게 큰 측정값은 믿지 않기 (추천)", s.loudness_cap, |a, v| a.em().s.loudness_cap = v);
                hint(&b, "볼륨을 줄여도 잰 소리가 그대로인 게임을 0까지 내려 버리지 않게 합니다.");
            }
            _ => {
                line(&b, &format!("앱마다 알아낸 볼륨 반응 ({}개)", s.prefader_apps.len() + s.fader_checked_apps.len())).right(button("보고 지우기…", self.act(|a| { dialogs::verdicts(a); a.rebuild(); })), NO);
                hint(&b, "어떤 앱이 이상하게 작거나 크면 여기서 그 앱을 지우세요. 다음에 소리가 날 때 다시 알아냅니다.");
                let l = line(&b, "볼륨을 바꾸고 측정에 나타나기까지");
                let lag = |a: &App| { let e = a.e(); if e.latency.learned > 0 { format!("{} ms ({}번 잼)", f0(e.latency_s() * 1000.0), e.latency.learned) } else { "아직 안 잼".into() } };
                let it = Later::<Txt>::new();
                let x = it.clone();
                l.right(button("다시 재기", self.act(move |a| { a.em().reset_latency(); a.save_settings(); if let Some(x) = x.get() { x.set(&lag(a), theme::ink()); } })), NO);
                it.is(&l.right(txt(&lag(self), 10.0, true, theme::ink(), bg()), p(8.0, 0.0, 10.0, 0.0)));
                line(&b, "사용 설명서").right(button("열기", self.act(|a| a.open_manual())), NO);
                line(&b, "문제가 생겼을 때 볼 기록").right(button("진단 로그 저장…", self.act(|a| a.export_log())), NO);
            }
        }
    }

    // ───────────────────────── 조각들 ─────────────────────────
    /// duck None: 스위치가 없는 화면
    fn title(&self, c: &Bx, title: &str, lead: &str, duck: Option<bool>) {
        let (l, sf) = (c.add(hbox(theme::surface(), NO), NO), theme::surface());
        let t = l.fill(vbox(sf, NO), NO);
        t.add(txt(title, 19.0, true, theme::ink(), sf), NO);
        t.add(txt(lead, 10.0, false, theme::muted(), sf), p(1.0, 4.0, 0.0, 0.0));
        if let Some(d) = duck { l.right(self.feature_switch(d, 20), NO); }
    }
    fn feature_switch(&self, duck: bool, size: i32) -> Rc<Check> {
        let on = { let s = &self.e().s; if duck { s.active_enabled } else { s.agc_enabled } };
        check(&format!("{} 사용", PAGE_NAMES[if duck { DUCK } else { NORM }]), on, size, self.act1(move |a, _| a.later(move |a| a.toggle_feature(duck))))
    }
    fn parts(&self, c: &Bx, names: &[&'static str], now: usize, pick: fn(&App, usize)) { c.add_natural(Segments::new("묶음", names, now, self.act1(move |a, i| { pick(a, i); a.rebuild(); })), p(0.0, 14.0, 0.0, 0.0)); }
    /// 판 하나. add: "+ 앱 추가"
    fn card(&self, c: &Bx, title: Option<&str>, add: Option<Box<dyn Fn(&Rc<App>)>>, extra: Option<Rc<Segments>>) -> Rc<Bx> {
        let b = c.add(ui::card(bg(), p(20.0, 10.0, 20.0, 10.0), bg()), p(0.0, 14.0, 0.0, 0.0));
        let Some(title) = title else { return b };
        let h = b.add(hbox(bg(), NO), p(0.0, 2.0, 0.0, 8.0));
        h.left(txt(title, 12.0, true, theme::ink(), bg()), NO);
        if let Some(f) = add { h.right(btn("+ 앱 추가", Look::Secondary, 10.0, 12.0, 6.0, self.act(f)).named(&format!("{title}: 앱 추가")), p(10.0, 0.0, 0.0, 0.0)); }
        if let Some(x) = extra { h.right(x, NO); }
        b
    }
    fn spin(&self, label: &str, v: f64, (lo, hi, step): (f64, f64, f64), chars: i32, set: impl Fn(&App, f64) + 'static) -> Rc<Spin> { Spin::new(label, v, lo, hi, step, chars, self.act1(move |a, v| { set(a, v); a.schedule_save(); })) }
    pub fn ratio_box(&self, t: &TargetCfg, name: &str, rebuild: bool) -> Rc<Spin> {
        let id = t.name.clone();
        Spin::ratio(&format!("{name} 줄이는 비율"), t.active_ratio, self.act1(move |a, v| { edit_target(a, &id, |t| t.active_ratio = v); a.schedule_save(); if rebuild { a.rebuild(); } }))
    }
    /// 같은 값을 끌어서, 또는 숫자로
    fn level(&self, l: &Bx, label: &str, v: f64, set: impl Fn(&App, f64) + 'static) -> Rc<Level> {
        let typed = Later::<Spin>::new();
        let x = typed.clone();
        let bar = l.put(Level::slider(&format!("{label} (끌어서 조절)"), bg(), v, self.act1(move |a, v| {
            set(a, v);
            a.schedule_save();
            if let Some(x) = x.get() && !x.has_focus() { x.set(v); }   // 쓰고 있는 칸은 그대로 둠
        })));
        let b = Rc::downgrade(&bar);
        typed.is(&l.put(self.spin(label, v, (METER_FLOOR_DB, 0.0, 1.0), 3, move |_, v| if let Some(b) = b.upgrade() { b.set(v); })));
        bar
    }
    fn changed_list(&self) { self.save_settings(); self.em().next_scan = 0.0; self.rebuild(); }
    fn switch_cell(&self, l: &Bx, name: &str, on: bool, f: impl Fn(&App, bool) + 'static) { l.put(check(&format!("{name} 사용"), on, 16, self.act1(move |a, on| { f(a, on); a.changed_list(); }))); }
    fn remove_cell(&self, l: &Bx, name: &str, f: impl Fn(&App) + 'static) {
        l.put(Btn::new("×", Look::Remove, font(13.0, false), 4.0, 0.0, Some(bg()), Some(Rc::new(self.act(move |a| { f(a); a.changed_list(); })))).named(&format!("{name} 빼기")));
    }
    fn target_ends(&self, l: &Bx, name: &str, t: &TargetCfg, duck: bool) {
        let id = t.name.clone();
        self.switch_cell(l, name, if duck { t.active_on } else { t.agc_on }, move |a, on| edit_target(a, &id, |t| *if duck { &mut t.active_on } else { &mut t.agc_on } = on));
        match t.name.clone() { None => { l.put(small("")); } Some(n) => self.remove_cell(l, name, move |a| config::remove_target(&mut a.em().s, &n, duck)) }
    }
    fn number(&self, b: &Bx, label: &str, v: i32, (lo, hi, step): (i32, i32, i32), unit: &str, set: impl Fn(&mut Settings, i32) + 'static) -> Rc<Spin> {
        let l = line(b, label);
        l.right(txt(unit, 10.0, false, theme::muted(), bg()), NO).min_w.set(px(38.0));
        l.right(self.spin(label, v as f64, (lo as f64, hi as f64, step as f64), 5, move |a, v| set(&mut a.em().s, v as i32)), p(8.0, 0.0, 6.0, 0.0))
    }
    fn choice(&self, b: &Bx, label: &str, names: &[&'static str], i: usize, set: impl Fn(&Rc<App>, usize) + 'static) -> Rc<Combo> { line(b, label).right(Combo::new(label, names, i, 230.0, self.act1(set)), p(8.0, 0.0, 0.0, 0.0)) }
    fn switch(&self, b: &Bx, label: &str, on: bool, set: impl Fn(&Rc<App>, bool) + 'static) -> Rc<Check> { line(b, label).right(check(label, on, 16, self.act1(move |a, v| { set(a, v); a.schedule_save(); })), p(8.0, 0.0, 0.0, 0.0)) }
}
