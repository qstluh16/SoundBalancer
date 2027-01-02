//! 본 창(왼쪽 메뉴와 고른 화면), 켜고 끄기, 트레이 아이콘, 30분 쉬기.
//! 화면마다의 내용은 pages.rs, 소리는 engine.rs
use crate::audio::{clock, processes};
use crate::config::{self, METER_FLOOR_DB, MIC_NAME, NAME, Settings, TriggerCfg, fold, show as show_name, title};
use crate::dsp::MAX_GR_DB;
use crate::engine::{AppState, Engine, Hooks, TICK_MS};
use crate::gfx::{Color, Image, rgb};
use crate::mini::Mini;
use crate::sys::{self, Rect, Timer, defer, guard};
use crate::ui::{self, *};
use crate::whylog::LogView;
use crate::{dialogs, startup, updater};
use std::cell::{Cell, OnceCell, Ref, RefCell, RefMut};
use std::collections::HashSet;
use std::rc::{Rc, Weak};
use std::time::{Duration, SystemTime};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::HDC;
use windows::Win32::UI::Shell::*;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{PCWSTR, w};

pub const HOME: usize = 0;
pub const DUCK: usize = 1;
pub const NORM: usize = 2;
pub const PAGE_NAMES: [&str; 6] = ["홈", "말할 때 줄이기", "소리 크기 맞추기", "왜 줄었나요?", "단축키", "설정"];
pub const PAUSE_MINUTES: u32 = 30;
/// 이보다 크면 소리가 나는 중
pub const QUIET: f64 = METER_FLOOR_DB + 0.5;
const CANNOT_HEAR: &str = "소리를 잴 수 없음";
const WM_TRAY: u32 = WM_APP + 2;

pub fn f0(v: f64) -> String { format!("{:.0}", v.round_ties_even() + 0.0) }
/// "오후 3:05"
pub fn time_text(hour: u32, minute: u32) -> String { format!("{} {}:{minute:02}", if hour < 12 { "오전" } else { "오후" }, if hour.is_multiple_of(12) { 12 } else { hour % 12 }) }
pub fn trigger_id(t: &TriggerCfg) -> (String, String) { (fold(&t.name), fold(&t.title)) }

/// 막대 하나가 있는 줄
pub struct Row {
    pub duck: bool, pub icon: Rc<AppIcon>, pub bar: Rc<Level>, pub readout: Option<Rc<Txt>>, pub read_at: Cell<f64>,
    /// 듣는 앱의 줄이면 그것, 아니면 None
    pub trigger: Option<(String, String)>,
    /// 줄이거나 맞추는 앱. None: 그 밖의 앱
    pub target: Option<String>,
}

pub struct Shell { menu: Rc<Bx>, power_box: Rc<Bx>, pub body: Rc<Scroll>, toast_box: Rc<Bx>, toast: Rc<Txt>, nav: Vec<Rc<Nav>>, power: Rc<Check>, power_text: Rc<Txt>, rest: Rc<Btn> }

/// 엔진이 부르는 것들. 엔진을 빌려 쓰는 중에 불리므로 여기서는 적어 두기만 함
struct UiHooks { app: Weak<App>, fine: Cell<bool> }
impl Hooks for UiHooks {
    fn set_status(&self, s: &str) { if let Some(a) = self.app.upgrade() { *a.said.borrow_mut() = Some(s.into()); } }
    fn request_save(&self) { if let Some(a) = self.app.upgrade() { a.schedule_save(); } }
    /// 볼륨이 미끄러지는 10 ms 마다의 일 하나뿐: 타이머 하나를 계속 씀
    fn schedule(&self, ms: u32) {
        let Some(a) = self.app.upgrade() else { return };
        a.glide_next.set(true);
        if a.glide.is_on() { return; }
        let me = self.app.clone();
        a.glide.every(ms, move || if let Some(a) = me.upgrade() {
            if a.glide_next.replace(false) { a.em().ramp_step(); }
            if !a.glide_next.get() { a.glide.stop(); }
        });
    }
    fn fine_timer(&self, on: bool) {
        use windows::Win32::Media::{timeBeginPeriod, timeEndPeriod};
        if self.fine.replace(on) != on { unsafe { if on { timeBeginPeriod(1) } else { timeEndPeriod(1) } }; }
    }
}

pub struct App {
    me: Weak<App>, pub h: Cell<HWND>, e: RefCell<Engine>, shell: RefCell<Option<Rc<Shell>>>, min_size: Cell<(i32, i32)>,
    pub page: Cell<usize>, pub speeds: Cell<bool>, pub settings_part: Cell<usize>, pub rows: RefCell<Vec<Row>>,
    pub headline: RefCell<Option<Rc<Txt>>>, pub sign: RefCell<Option<Rc<Sign>>>, pub why: RefCell<Option<(Rc<LogView>, Rc<Txt>)>>,
    said: RefCell<Option<String>>, status_text: RefCell<String>, notice_until: Cell<f64>,
    /// 두 기능을 모두 꺼서 멈춤: 하나를 켜면 다시 시작
    stopped_by_tabs: Cell<bool>,
    quitting: Cell<bool>, resume_if_staying: Cell<bool>, shown: Cell<bool>, by_user: Cell<bool>, last_focus: Cell<HWND>, manual: Cell<HWND>,
    save_timer: Timer, trim_timer: Timer, toast_timer: Timer, tick_timer: Timer, watch_timer: Timer, glide: Timer, glide_next: Cell<bool>,
    last_tick: Cell<f64>, ui_tick: Cell<u32>,
    retry_timer: Timer, tray_timer: Timer, pause_timer: Timer, paused: Cell<bool>, paused_until: Cell<SystemTime>,
    tray: Cell<HWND>, tray_shown: Cell<Option<(usize, bool)>>, tray_icons: [OnceCell<HICON>; 3], mini: RefCell<Option<Rc<Mini>>>, mini_closed_at: Cell<f64>,
    pub keys: crate::keys::HotKeys,
}

impl App {
    pub fn start_up(saved: Settings) -> Rc<App> {
        theme::set_dark(saved.dark_mode);
        let a = Rc::new_cyclic(|me: &Weak<App>| App {
            me: me.clone(), h: Cell::default(), e: RefCell::new(Engine::new(Rc::new(UiHooks { app: me.clone(), fine: Cell::default() }), saved, &config::reg_path())), shell: RefCell::default(), min_size: Cell::default(),
            page: Cell::new(HOME), speeds: Cell::default(), settings_part: Cell::default(), rows: RefCell::default(), headline: RefCell::default(), sign: RefCell::default(), why: RefCell::default(),
            said: RefCell::default(), status_text: RefCell::new("꺼져 있습니다".into()), notice_until: Cell::new(0.0), stopped_by_tabs: Cell::default(),
            quitting: Cell::default(), resume_if_staying: Cell::default(), shown: Cell::default(), by_user: Cell::default(), last_focus: Cell::default(), manual: Cell::default(),
            save_timer: Timer::default(), trim_timer: Timer::default(), toast_timer: Timer::default(), tick_timer: Timer::default(), watch_timer: Timer::default(), glide: Timer::default(), glide_next: Cell::default(),
            last_tick: Cell::default(), ui_tick: Cell::default(), retry_timer: Timer::default(), tray_timer: Timer::default(), pause_timer: Timer::default(), paused: Cell::default(), paused_until: Cell::new(SystemTime::UNIX_EPOCH),
            tray: Cell::default(), tray_shown: Cell::default(), tray_icons: Default::default(), mini: RefCell::default(), mini_closed_at: Cell::new(-1.0), keys: Default::default(),
        });
        let area = sys::work_area(0, 0);
        let (w, h) = (px(1040.0).min(area.w - 40), px(800.0).min(area.h - 60));
        a.min_size.set((px(980.0).min(w), px(480.0).min(h)));   // 배율이 큰 작은 화면: 화면보다 크지 않게
        let me = Rc::downgrade(&a);
        let at = Rect::new(area.x + (area.w - w) / 2, area.y + ((area.h - h) / 2 - 20).max(0), w, h);
        a.h.set(sys::window(&title(), FORM, WS_EX_CONTROLPARENT, at, None, Rc::new(move |h, m, w, l| me.upgrade()?.message(h, m, w, l))));
        theme::frame(a.h.get());
        ui::add_form(a.h.get(), None);
        if a.e().s.startup_enabled { let _ = startup::configure(true); }
        a.build_shell();
        a.build_body();
        a.set_hotkeys();
        let n = a.em().recover();
        if n > 0 { a.set_status(&format!("이전 실행에서 조절된 음량을 {n}개 오디오 세션에서 복귀시켰습니다.")); }
        // 꺼 두었거나 쉬는 동안: 줄어든 채 닫힌 앱이 다시 켜지면 그때도 볼륨을 되돌림
        a.watch_timer.every(1000, a.act(|a| if !a.running() && a.e().waiting_to_put_back() { let _ = a.em().scan_sessions(); }));
        sys::after(8000, a.act(|a| a.trim_memory()));   // 켤 때만 쓴 것은 그 뒤로 필요 없음
        a
    }

    pub fn e(&self) -> Ref<'_, Engine> { self.e.borrow() }
    pub fn em(&self) -> RefMut<'_, Engine> { self.e.borrow_mut() }
    pub fn running(&self) -> bool { self.e().running }
    pub fn rc(&self) -> Rc<App> { self.me.upgrade().expect("살아 있는 동안만 불림") }
    /// 부품에 맡길 동작 (부품이 앱을 붙들고 있지 않게)
    pub fn act(&self, f: impl Fn(&Rc<App>) + 'static) -> impl Fn() + 'static { let me = self.me.clone(); move || if let Some(a) = me.upgrade() { f(&a); } }
    pub fn act1<T>(&self, f: impl Fn(&Rc<App>, T) + 'static) -> impl Fn(T) + 'static { let me = self.me.clone(); move |v| if let Some(a) = me.upgrade() { f(&a, v); } }
    /// 누른 부품이 없어질 수 있는 일은 그 메시지가 끝난 뒤에
    pub fn later(&self, f: impl FnOnce(&Rc<App>) + 'static) { let me = self.me.clone(); defer(move || if let Some(a) = me.upgrade() { f(&a); }); }
    pub fn sh(&self) -> Rc<Shell> { self.shell.borrow().clone().expect("창을 만들 때 생김") }

    // ───────────────────────── 창 ─────────────────────────
    fn message(self: Rc<Self>, h: HWND, m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
        match m {
            WM_ERASEBKGND => { let r = sys::client_rect(h); Canvas { dc: HDC(w.0 as *mut _), r, dirty: r }.fill(r, theme::surface()); return Some(LRESULT(1)); }
            WM_SIZE => if w.0 != SIZE_MINIMIZED as usize { self.relayout(); },
            WM_GETMINMAXINFO => { let (x, y) = self.min_size.get(); unsafe { (*(l.0 as *mut MINMAXINFO)).ptMinTrackSize = POINT { x, y } }; }
            WM_ACTIVATE => { keep_focus(h, m, w, &self.last_focus); return None; }
            WM_SETFOCUS => keep_focus(h, m, w, &self.last_focus),
            WM_SYSCOMMAND => { self.by_user.set(w.0 & 0xFFF0 == SC_CLOSE as usize && enabled(h)); return None; }
            WM_CLOSE => self.close(),
            // Windows 를 끄기 전에 물음. 취소될 수도 있으므로 볼륨만 되돌리고 그대로 있다가, 안 꺼지면 이어서 함
            WM_QUERYENDSESSION => {
                self.resume_if_staying.set(self.resume_if_staying.get() || self.running() || self.paused());
                self.stop(false);
                self.save_settings();
                return Some(LRESULT(1));
            }
            WM_ENDSESSION => if self.resume_if_staying.replace(false) && w.0 == 0 { self.later(|a| a.auto_start(0)); },
            WM_HOTKEY => self.hotkey_pressed(w.0.wrapping_sub(1)),
            WM_INPUT => { self.raw_input(l); return None; }
            _ => return ui::reflect(m, w, l),
        }
        Some(LRESULT(0))
    }
    fn close(&self) {
        // 밖에서 닫음 (작업 관리자): 지금 모두 되돌리고 끝냄
        if !self.by_user.replace(false) { self.quit(); return; }
        if !self.e().s.background_enabled { self.later(|a| a.quit()); return; }
        self.ensure_tray();
        focus(self.h.get());   // 단축키를 고르는 중이었으면 끝냄: 숨은 채로 남으면 단축키가 모두 안 됨
        ui::show(self.h.get(), false);
        sys::after(1000, self.act(|a| a.trim_memory()));
    }
    pub fn show_window(&self) {
        let h = self.h.get();
        unsafe { let _ = ShowWindow(h, if IsIconic(h).as_bool() { SW_RESTORE } else { SW_SHOW }); let _ = SetForegroundWindow(h); }
        self.relayout();
        self.update_meters();
        self.show_status();
        if !self.shown.replace(true) { updater::auto_check(&self.rc()); }
    }
    pub fn window_visible(&self) -> bool { let h = self.h.get(); is_visible(h) && !unsafe { IsIconic(h) }.as_bool() }
    /// 안 쓰는 메모리를 돌려줌. 창이 숨어 있는 동안 10분마다
    fn trim_memory(&self) {
        if self.quitting.get() { return; }
        processes::trim();
        self.trim_timer.stop();
        if !is_visible(self.h.get()) { self.trim_timer.after(600_000, self.act(|a| a.trim_memory())); }
    }
    pub fn quitting(&self) -> bool { self.quitting.get() }
    pub fn quit(&self) {
        if self.quitting.replace(true) { return; }
        self.stop(false);
        self.save_settings();
        self.stop_tray();
        { let mut e = self.em(); e.release_scanner(); e.sessions.clear(); }
        self.watch_timer.stop();
        ui::remove_form(self.h.get());
        destroy(self.h.get());
        unsafe { PostQuitMessage(0) };
    }

    fn build_shell(&self) {
        let (side, bg, h) = (theme::side(), theme::bg(), self.h.get());
        let menu = vbox(side, p(12.0, 14.0, 12.0, 0.0));
        let nav: Vec<_> = PAGE_NAMES.iter().enumerate().map(|(i, n)| menu.add(Nav::new(n, i, self.act(move |a| a.go_to(i))), p(0.0, 0.0, 0.0, 4.0))).collect();
        let power_box = vbox(side, p(12.0, 0.0, 12.0, 14.0));
        let card = power_box.add(ui::card(bg, p(14.0, 12.0, 14.0, 14.0), bg), NO);
        let line = card.add(hbox(bg, NO), NO);
        let power_text = line.left(txt("꺼짐", 12.0, true, theme::ink(), bg), NO);
        let power = line.right(check("사운드 밸런서 켜기", self.running(), 20, self.act1(|a, _| a.later(|a| a.toggle()))), NO);
        let rest = card.add(btn("", Look::Secondary, 10.0, 10.0, 8.0, self.act(|a| a.rest())), p(0.0, 10.0, 0.0, 0.0));
        let body = Scroll::new(theme::surface(), p(28.0, 22.0, 28.0, 22.0));
        let toast_box = hbox(theme::surface(), NO);
        let toast = toast_box.fill(wrapped("", 10.0, true, theme::surface(), theme::ink()), NO);
        toast.radius.set(px(12.0));
        toast.b().pad.set(p(18.0, 10.0, 18.0, 10.0));
        toast_box.b().show(false);
        for n in [menu.clone() as Rc<dyn Node>, power_box.clone(), body.clone(), toast_box.clone()] { realize(&n, h); }   // Tab 으로 가는 순서이기도 함
        let _ = unsafe { SetWindowPos(toast_box.b().h(), Some(HWND_TOP), 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE) };
        menu.b().host(self.act(|a| a.relayout()));
        power_box.b().host(self.act(|a| a.relayout()));
        *self.shell.borrow_mut() = Some(Rc::new(Shell { menu, power_box, body, toast_box, toast, nav, power, power_text, rest }));
        self.show_power();
        self.show_status();
    }
    pub fn relayout(&self) {
        let Some(s) = self.shell.borrow().clone() else { return };
        let (r, mw) = (sys::client_rect(self.h.get()), px(224.0));
        if r.w <= mw || r.h <= 0 { return; }
        pass(|| {
            let ph = s.power_box.measure(mw).1;
            for (b, at) in [(&s.menu, Rect::new(0, 0, mw, r.h - ph)), (&s.power_box, Rect::new(0, r.h - ph, mw, ph))] { b.b().place(at); b.arrange(); redraw_all(b.b().h()); }
            s.body.b().place(Rect::new(mw, 0, r.w - mw, r.h));
            s.body.relayout();
            self.place_toast();
        });
    }
    fn place_toast(&self) {
        let (s, r) = (self.sh(), sys::client_rect(self.h.get()));
        let at = s.body.b().rect();
        let w = (s.toast.measure(0).0 + px(4.0)).min(at.w - px(40.0));
        let h = s.toast.measure(w).1;
        s.toast_box.b().place(Rect::new(at.x + (at.w - w) / 2, r.h - h - px(18.0), w, h));
        s.toast_box.arrange();
        redraw_all(s.toast_box.b().h());
    }
    /// 모두 다른 색으로 새로 만듦. 보던 자리 그대로
    pub fn set_dark(&self, dark: bool) {
        self.em().s.dark_mode = dark;
        self.save_settings();
        let s = self.sh();
        let offset = s.body.offset();
        let (top, now) = (self.h.get(), focused());
        let name = is_inside(now, top).then(|| name_of(now));   // 키보드는 있던 곳에 그대로
        theme::set_dark(dark);
        theme::frame(self.h.get());
        for h in [s.menu.b().h(), s.power_box.b().h(), s.body.b().h(), s.toast_box.b().h()] { destroy(h); }
        self.build_shell();
        self.build_body();
        self.sh().body.by(offset);
        if let Some(n) = name { focus(named(top, &n).unwrap_or(top)); }
        redraw_all(self.h.get());
    }

    fn go_to(&self, to: usize) {
        if self.page.replace(to) == to { return; }
        self.build_body();
        self.sh().body.top();
    }
    /// 지금 화면을 새로 만듦. 부품 자신의 동작에서는 rebuild 를 씀: 그 부품이 없어짐
    pub fn build_body(&self) {
        let sh = self.sh();
        self.rows.borrow_mut().clear();
        self.headline.take();
        self.sign.take();
        self.why.take();
        { let s = &self.e().s; for (i, n) in sh.nav.iter().enumerate() { n.set(i == self.page.get(), i == DUCK && !s.active_enabled || i == NORM && !s.agc_enabled); } }
        let content = &sh.body.content;
        let (ch, now) = (content.b().h(), focused());
        let name = is_inside(now, ch).then(|| name_of(now));   // 키보드는 있던 곳에 그대로
        send(ch, WM_SETREDRAW, 0, 0);
        content.clear();
        let _ = guard("화면 만들기", || self.build_page(content));
        send(ch, WM_SETREDRAW, 1, 0);
        self.update_meters();
        self.show_status();
        self.relayout();
        if let Some(n) = name { focus(named(ch, &n).unwrap_or(self.h.get())); }
    }
    pub fn rebuild(&self) { self.later(|a| a.build_body()); }

    // ───────────────────────── 설정 저장 ─────────────────────────
    pub fn schedule_save(&self) { self.save_timer.after(400, self.act(|a| a.save_settings())); }
    pub fn save_settings(&self) {
        self.save_timer.stop();
        let r = {
            let e = &mut *self.em();
            if let Some(t) = e.s.trigger_apps.first() { (e.s.trigger_name, e.s.trigger_title) = (t.name.clone(), t.title.clone()); }
            config::write(&e.s, &e.reg_path)
        };
        if let Err(e) = r { self.set_status(&format!("설정을 저장하지 못했습니다: {}", e.message())); }
    }

    pub fn add_triggers(self: &Rc<Self>) {
        let has = |a: &Rc<App>, n: &str, t: &str| a.e().s.trigger_apps.iter().any(|x| trigger_id(x) == (fold(n), fold(t)));
        let picks = dialogs::add_apps(self, "소리를 들을 앱 추가", "이 앱에서 소리가 나면 다른 앱을 줄입니다. 🔊 는 지금 소리를 내는 앱입니다.", true, |n, t| has(self, n, t));
        let mut added = vec![];
        for (n, t) in &picks {
            if has(self, n, t) { continue; }
            self.em().s.trigger_apps.push(TriggerCfg::new(n, t, config::DEFAULT_TRIGGER_THRESHOLD));
            added.push(show_name(n));
        }
        self.added(added, picks.len());
    }
    pub fn add_targets(self: &Rc<Self>, duck: bool) {
        let listed = self.e().s.target_apps.iter().filter(|t| if duck { t.in_duck } else { t.in_agc }).filter_map(|t| t.name.as_deref().map(fold)).collect::<HashSet<_>>();
        let picks = dialogs::add_apps(self, if duck { "줄일 앱 추가" } else { "크기를 맞출 앱 추가" }, "이 앱만의 값을 따로 정합니다. 🔊 는 지금 소리를 내는 앱입니다.", false, |n, _| listed.contains(&fold(n)));
        let added = picks.iter().filter(|p| config::add_target(&mut self.em().s, &p.0, duck)).map(|p| show_name(&p.0)).collect();
        self.added(added, picks.len());
    }
    fn added(&self, names: Vec<String>, picked: usize) {
        if picked == 0 { return; }
        if names.is_empty() { self.set_status("이미 등록된 앱입니다."); return; }
        self.save_settings();
        self.em().next_scan = 0.0;
        self.build_body();
        self.set_status(&format!("{} 추가했습니다.", names.join(", ")));
    }

    // ───────────────────────── 켜고 끄기 ─────────────────────────
    pub fn toggle(&self) {
        if self.running() { self.stop(true); } else if self.start(false) { self.clear_notice(); }   // "껐습니다"는 이제 아님
        self.show_power();   // 켜지 못했으면 스위치가 돌아감
    }
    pub fn toggle_feature(&self, duck: bool) {
        { let s = &mut self.em().s; let f = if duck { &mut s.active_enabled } else { &mut s.agc_enabled }; *f = !*f; }
        self.save_settings();
        self.build_body();
        let (running, any) = (self.running(), self.e().any_feature_on());
        if running && !any { self.stop(true); self.stopped_by_tabs.set(true); }
        else if self.stopped_by_tabs.get() && !running { if self.start(true) { self.clear_notice(); } }
        else {
            self.restart_if_running();
            self.stopped_by_tabs.set(running && !self.running());   // 남은 기능은 들을 앱이 없음
        }
    }
    fn show_power(&self) {
        let (s, on, paused) = (self.sh(), self.running(), self.paused());
        s.power.set(on);
        s.power_text.set(if paused { "쉬는 중" } else if on { "켜짐" } else { "꺼짐" }, theme::ink());
        s.rest.set(&if paused { "바로 다시 켜기".into() } else { format!("{PAUSE_MINUTES}분 쉬기") });
        s.rest.b().enable(on || paused);
        self.show_tray();
    }
    /// 지금 설정으로 시작할 수 없는 까닭
    pub fn missing(&self) -> Option<&'static str> {
        let e = self.e();
        if !e.any_feature_on() { return Some("두 기능이 모두 꺼져 있습니다. 홈에서 하나를 켜세요."); }
        (!e.s.agc_enabled && !e.s.trigger_apps.iter().any(|t| t.on)).then_some("소리를 들을 앱이 없습니다. '말할 때 줄이기'에 디스코드 같은 앱을 추가하거나 내 마이크를 켜세요.")
    }
    pub fn start(&self, silent: bool) -> bool {
        self.tick_timer.stop();
        let fail = |title: &str, text: &str| { if !silent { message(self.h.get(), text, title, MB_OK | MB_ICONWARNING); } false };
        if !processes::is_supported() { return fail("지원되지 않는 Windows", "Windows 10 2004 이상이 필요합니다."); }
        if let Some(m) = self.missing() { return fail(NAME, m); }
        if let Err(e) = crate::audio::enumerator() { return fail("시작 실패", &e.message()); }   // 로그인 직후에는 아직 준비 안 됐을 수 있음
        self.save_settings();
        self.retry_timer.stop();   // 켠 뒤 곧 끄면 기다리던 것이 저절로 다시 켰음
        self.end_pause();
        self.stopped_by_tabs.set(false);
        self.last_tick.set(clock());
        {
            let e = &mut *self.em();
            e.begin();
            let line = {
                let s = &e.s;
                format!("active={} style={} agc={} release={} attack={} mode={} latency_ms={} triggers=[{}] targets=[{}]", s.active_enabled, s.active_style, s.agc_enabled, s.default_target.agc_release_ms, s.default_target.agc_attack_ms, s.measure_mode, s.latency_ms,
                        s.trigger_apps.iter().map(|t| t.name.as_str()).collect::<Vec<_>>().join(", "), s.target_apps.iter().filter_map(|t| t.name.as_deref()).collect::<Vec<_>>().join(", "))
            };
            e.write("START", &line);
        }
        self.show_power();
        self.tick_timer.every(TICK_MS, self.act(|a| a.check_audio()));
        self.check_audio();
        true
    }
    /// 로그인 뒤에 시작. 소리 장치가 아직 준비 안 됐을 수 있어서 3분쯤 되풀이함
    pub fn auto_start(&self, attempt: u32) {
        if self.running() || self.quitting.get() { return; }
        if self.start(true) {
            self.clear_notice();
            if attempt > 0 { self.em().write("AUTOSTART", &format!("started on attempt {}", attempt + 1)); }
            return;
        }
        if let Some(m) = self.missing() { self.set_status(m); return; }   // 기다려도 달라지지 않음
        if attempt < 36 {
            self.set_status("소리 장치를 기다리는 중…");
            self.retry_timer.after(5000, self.act(move |a| a.auto_start(attempt + 1)));
        } else { self.set_status("켜지 못했습니다. 왼쪽 아래 스위치를 눌러 다시 켜 보세요."); }
    }
    pub fn stop(&self, status: bool) {
        self.tick_timer.stop();
        self.retry_timer.stop();
        self.end_pause();
        self.stopped_by_tabs.set(false);
        self.em().end();
        self.show_power();
        self.update_meters();
        if status { self.set_status("껐습니다. 모든 앱의 음량을 원래대로 되돌렸습니다."); }
    }
    pub fn restart_if_running(&self) {
        if !self.running() { return; }
        self.stop(false);
        if !self.start(true) { self.set_status(self.missing().unwrap_or("다시 켜지 못했습니다. 왼쪽 아래 스위치를 눌러 보세요.")); }
    }
    fn check_audio(&self) {
        if !self.running() { self.tick_timer.stop(); return; }
        let now = clock();
        let dt = (now - self.last_tick.replace(now)).clamp(0.001, 0.25);
        if guard("틱", || self.em().tick(now, dt)).is_none() {
            { let e = &mut *self.em(); e.restore(); e.state.clear(); }
            self.set_status("음량 조절 오류: 설정 → 문제 해결에서 진단 로그를 저장해 주세요.");
        }
        for l in sys::take_log() { self.em().write("ERROR", &l); }
        if let Some(s) = self.said.take() { if clock() >= self.notice_until.get() { *self.status_text.borrow_mut() = s; } self.show_status(); }
        let n = self.ui_tick.get().wrapping_add(1);
        self.ui_tick.set(n);
        if n.is_multiple_of(2) {
            if self.window_visible() { self.update_meters(); }   // 트레이에 숨어 있는 동안은 아무도 안 봄
            if let Some(m) = self.mini() { m.meters(self); }
        }
        if n.is_multiple_of(5) { self.show_tray(); }
    }

    // ───────────────────────── 쉬기 ─────────────────────────
    pub fn paused(&self) -> bool { self.paused.get() }
    pub fn pause(&self) {
        if !self.running() { return; }
        self.stop(false);
        self.paused.set(true);
        self.paused_until.set(SystemTime::now() + Duration::from_secs(PAUSE_MINUTES as u64 * 60));
        // 시계로 잼: 30분짜리 타이머는 컴퓨터가 자는 동안 멈춤
        self.pause_timer.every(10_000, self.act(|a| if SystemTime::now() >= a.paused_until.get() { a.end_pause(); a.show_power(); a.auto_start(0); }));
        self.show_power();
        let t = unsafe { windows::Win32::System::SystemInformation::GetLocalTime() };
        let m = (t.wHour as u32 * 60 + t.wMinute as u32 + PAUSE_MINUTES) % 1440;
        self.set_status(&format!("쉬는 중 · {}에 다시 켭니다", time_text(m / 60, m % 60)));
    }
    pub fn rest(&self) { if self.paused() { self.toggle(); } else { self.pause(); } }
    fn end_pause(&self) { self.pause_timer.stop(); self.paused.set(false); }

    // ───────────────────────── 알림 글 ─────────────────────────
    /// 사용자에게 하는 말. 엔진은 1초에 20번 말하므로 몇 초 동안은 이것이 남음
    pub fn set_status(&self, text: &str) {
        self.notice_until.set(clock() + 5.0);
        *self.status_text.borrow_mut() = text.into();
        self.show_status();
        self.toast_timer.after(5100, self.act(|a| a.show_status()));
    }
    pub fn clear_notice(&self) { self.notice_until.set(0.0); }
    /// 0: 꺼짐, 1: 켜짐, 2: 지금 줄이는 중
    fn doing(&self) -> usize { let e = self.e(); if !e.running { 0 } else if e.ducked > 0 { 2 } else { 1 } }
    /// 홈에서는 제목이 되고, 다른 화면에서는 아래에 잠깐 보임
    fn show_status(&self) {
        if self.shell.borrow().is_none() { return; }
        let text = self.status_text.borrow().clone();
        if self.window_visible() || !self.shown.get() {
            let (s, head) = (self.sh(), self.headline.borrow().clone());
            if let Some(t) = &head { t.set(&self.headline_text(), theme::ink()); }
            let say = head.is_none() && clock() < self.notice_until.get();
            if say && s.toast.b().text() != text { s.toast.set(&text, theme::surface()); self.place_toast(); }
            s.toast_box.b().show(say);
        }
        if let Some(m) = self.mini() { m.status(self, &text, self.doing()); }
    }
    /// 켜져 있을 때는 앞부분만: 숫자는 앱 줄에 있음
    pub fn headline_text(&self) -> String { let s = self.status_text.borrow(); if self.running() { s.split(" · ").next().unwrap_or("").into() } else { s.clone() } }

    // ───────────────────────── 막대 ─────────────────────────
    pub fn update_meters(&self) {
        let (n, e, visible) = (self.ui_tick.get(), self.e(), self.window_visible());
        if let Some(s) = &*self.sign.borrow() { s.set(e.running && e.s.active_enabled && e.gate_on); }
        if let Some((why, top)) = &*self.why.borrow() && (n.is_multiple_of(10) || !e.running) {
            let body = self.sh().body.clone();
            let before = body.content.b().rect().h;
            let changed = why.look(&e);
            top.set(&why.top_line(), theme::ink());
            if changed {
                request(why.b());
                if body.offset() > 0 { body.by(body.content.b().rect().h - before); }   // 새 줄은 위에 들어옴: 읽던 것은 그 자리에
            }
        }
        for row in &*self.rows.borrow() {
            if visible && n.is_multiple_of(40) { row.icon.look(); }
            if row.trigger.is_some() { self.show_trigger(&e, row); continue; }
            let st = match &row.target { Some(t) => e.state.get(&fold(t)), None => loudest(&e, row.duck) };
            if row.duck { self.show_duck(&e, row, st); } else { self.show_norm(&e, row, st); }
        }
    }
    fn put(&self, e: &Engine, row: &Row, heard: f64, left: f64, text: &str, active: bool) {
        row.bar.show(heard, left);
        let Some(r) = &row.readout else { return };
        // 숫자는 읽을 때마다 바뀜: 1초에 두 번이면 충분하고, 글자가 그리는 데 가장 비쌈
        let color: Color = if !active { theme::muted() } else if row.trigger.is_some() { theme::accent() } else { theme::ink() };
        let now = clock();
        if e.running && r.b().fg.get() == color && !r.b().text().is_empty() && now - row.read_at.get() < 0.5 { return; }
        row.read_at.set(now);
        r.set(text, color);
    }
    fn show_trigger(&self, e: &Engine, row: &Row) {
        let id = row.trigger.as_ref().unwrap();
        let (ncf, mic, t) = (&id.0, id.0 == MIC_NAME, e.s.trigger_apps.iter().find(|t| trigger_id(t) == *id));
        let level = e.trigger_readings.get(ncf).copied();
        let over = e.running && e.s.active_enabled && t.is_some_and(|t| t.on && level.is_some_and(|l| l > t.threshold));
        row.bar.fill(if over { theme::level() } else { theme::muted() });
        let text = if !e.running || !e.s.active_enabled { "대기 중" } else if mic && !e.mic.as_ref().is_some_and(|m| m.active()) { "마이크를 쓰는 앱 없음" } else if !mic && e.unheard(ncf) { CANNOT_HEAR }
            else if level.is_none() { "앱이 켜지기를 기다리는 중" } else if over { "말하는 중" } else { "지금 조용함" };
        let l = level.unwrap_or(METER_FLOOR_DB);
        self.put(e, row, l, l, text, over);
    }
    fn show_duck(&self, e: &Engine, row: &Row, st: Option<&AppState>) {
        let (on, used) = (e.running && e.s.active_enabled, target_of(&e.s, &row.target).is_some_and(|t| t.active_on));
        let st = st.filter(|s| on && used && s.input > QUIET);
        let (heard, gr) = st.map_or((METER_FLOOR_DB, 0.0), |s| ((s.input + s.agc_gain).min(0.0), s.gr));
        let text = if st.is_some() { if gr >= MAX_GR_DB - 0.1 { "무음".into() } else if gr >= 0.5 { change(e, -gr) } else { "그대로".into() } } else { idle(e, on, row) };
        self.put(e, row, heard, (heard - gr).max(METER_FLOOR_DB), &text, gr >= 0.5);
    }
    fn show_norm(&self, e: &Engine, row: &Row, st: Option<&AppState>) {
        let (on, used) = (e.running && e.s.agc_enabled, target_of(&e.s, &row.target).is_some_and(|t| t.agc_on));
        let st = st.filter(|s| on && used && s.input > QUIET);
        let (heard, gain) = st.map_or((METER_FLOOR_DB, 0.0), |s| (s.input.min(0.0), s.agc_gain));
        let moved = gain.abs() >= 0.5;
        let text = match st { Some(s) => if moved { change(e, gain) + at_most(s) } else { "그대로".into() }, None => idle(e, on, row) };
        self.put(e, row, heard, (heard + gain).clamp(METER_FLOOR_DB, 0.0), &text, moved);
    }

    // ───────────────────────── 진단 기록, 설명서 ─────────────────────────
    pub fn export_log(&self) {
        let h = self.h.get();
        if self.e().lines.is_empty() { message(h, "출력할 진단 기록이 아직 없습니다.", "로그 출력", MB_OK | MB_ICONINFORMATION); return; }
        let Some(path) = save_dialog(h, "진단 로그 저장", "진단 로그 (*.log)|*.log|텍스트 파일 (*.txt)|*.txt", "sound_balancer.log", "log") else { return };
        let text: String = self.e().lines.iter().map(|l| format!("{l}\n")).collect();
        if let Err(e) = std::fs::write(&path, text) { message(h, &e.to_string(), "로그 저장 실패", MB_OK | MB_ICONERROR); return; }
        self.em().lines.clear();
        message(h, &format!("진단 로그를 저장했습니다.\n{}", path.display()), "로그 출력", MB_OK | MB_ICONINFORMATION);
    }
    pub fn open_manual(&self) {
        let open = self.manual.get();
        if !open.is_invalid() { let _ = unsafe { SetForegroundWindow(open) }; return; }
        let unit = self.e().level_unit();
        crate::manual::show(self.h.get(), unit, &self.manual);
        self.manual.set(HWND::default());
    }

    // ───────────────────────── 트레이 ─────────────────────────
    pub fn ensure_tray(&self) {
        if !self.tray.get().is_invalid() { return; }
        let (me, bar) = (self.me.clone(), unsafe { RegisterWindowMessageW(w!("TaskbarCreated")) });
        self.tray.set(sys::window("SoundBalancer_Tray", WS_POPUP, WS_EX_TOOLWINDOW, Rect::default(), None, Rc::new(move |_, m, _, l| {
            let a = me.upgrade()?;
            match m {
                _ if m == bar => { a.tray_shown.set(None); a.show_tray(); }   // 탐색기가 다시 켜지면 아이콘도 다시
                WM_TRAY => match l.0 as u32 { WM_LBUTTONUP => a.toggle_mini(), WM_RBUTTONUP => a.tray_menu(), _ => {} },
                WM_CLOSE => {}
                _ => return ui::menu_msg(m, l),
            }
            Some(LRESULT(0))
        })));
        self.tray_shown.set(None);
        self.show_tray();
    }
    fn notify(&self, what: NOTIFY_ICON_MESSAGE, icon: HICON, tip: &str) -> bool {
        let mut d = NOTIFYICONDATAW { cbSize: size_of::<NOTIFYICONDATAW>() as u32, hWnd: self.tray.get(), uID: 1, uFlags: NIF_MESSAGE | NIF_ICON | NIF_TIP, uCallbackMessage: WM_TRAY, hIcon: icon, ..Default::default() };
        for (a, b) in d.szTip.iter_mut().take(127).zip(tip.encode_utf16()) { *a = b; }
        unsafe { Shell_NotifyIconW(what, &d) }.as_bool()
    }
    fn show_tray(&self) {
        if self.tray.get().is_invalid() { return; }
        let (kind, paused) = (self.doing(), self.paused());
        if self.tray_shown.get() == Some((kind, paused)) { return; }
        let icon = *self.tray_icons[kind].get_or_init(|| tray_icon(kind));
        let tip = format!("{NAME} · {}", if paused { "쉬는 중" } else { ["꺼짐", "켜짐", "지금 줄이는 중"][kind] });
        // 로그인 직후처럼 작업 표시줄이 아직 준비 안 됐으면 조금 뒤에 다시
        self.tray_shown.set((self.notify(NIM_MODIFY, icon, &tip) || self.notify(NIM_ADD, icon, &tip)).then_some((kind, paused)));
        if self.tray_shown.get().is_none() { self.tray_retry(); }
    }
    fn tray_retry(&self) { if !self.running() { self.tray_timer.after(1000, self.act(|a| a.show_tray())); } }   // 켜져 있으면 틱이 다시 함
    pub fn stop_tray(&self) {
        self.close_mini();
        let h = self.tray.get();
        if h.is_invalid() { return; }
        self.notify(NIM_DELETE, HICON::default(), "");
        self.tray.set(HWND::default());
        destroy(h);
    }
    fn tray_menu(&self) {
        type Do = fn(&Rc<App>);
        let (on, paused) = (self.running(), self.paused());
        let (duck, norm) = { let s = &self.e().s; (s.active_enabled, s.agc_enabled) };
        let item = |t: &str, checked: bool, on: bool| Choice { text: t.into(), checked, on };
        let all: Vec<(Choice, Do)> = vec![
            (item("켜짐", on, true), |a| a.toggle()),
            (item(PAGE_NAMES[DUCK], duck, true), |a| a.toggle_feature(true)),
            (item(PAGE_NAMES[NORM], norm, true), |a| a.toggle_feature(false)),
            (split(), |_| {}),
            if paused { (item("그만 쉬고 다시 켜기", false, true), |a| a.toggle()) } else { (item(&format!("{PAUSE_MINUTES}분 동안 쉬기"), false, on), |a| a.pause()) },
            (item("창 열기", false, true), |a| a.show_window()),
            (split(), |_| {}),
            (item("완전히 종료", false, true), |a| a.quit()),
        ];
        let (items, acts): (Vec<Choice>, Vec<Do>) = all.into_iter().unzip();
        let h = self.tray.get();
        let _ = unsafe { SetForegroundWindow(h) };   // 이게 없으면 다른 곳을 눌러도 메뉴가 안 닫힘
        let n = ui::menu(h, &items, sys::cursor_pos(), TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, None, false);
        let _ = unsafe { PostMessageW(Some(h), WM_NULL, WPARAM(0), LPARAM(0)) };
        if let Some(n) = n { self.later(acts[n]); }
    }
    fn mini(&self) -> Option<Rc<Mini>> { self.mini.borrow().clone() }
    pub fn close_mini(&self) {
        let Some(m) = self.mini.take() else { return };
        self.mini_closed_at.set(clock());
        ui::remove_form(m.h.get());
        destroy(m.h.get());
    }
    fn toggle_mini(&self) {
        // 열려 있을 때 아이콘을 누르면: 포커스를 잃어서 방금 닫혔음
        if self.mini().is_some() { self.close_mini(); return; }
        if clock() - self.mini_closed_at.get() >= 0.3 { self.open_mini(sys::cursor_pos()); }
    }
    pub fn open_mini(&self, at: (i32, i32)) {
        let m = Mini::new(self, at);
        *self.mini.borrow_mut() = Some(m.clone());
        m.status(self, &self.status_text.borrow().clone(), self.doing());
        m.relayout();
        unsafe { let _ = ShowWindow(m.h.get(), SW_SHOW); let _ = SetForegroundWindow(m.h.get()); }
    }
}

pub fn target_of<'a>(s: &'a Settings, name: &Option<String>) -> Option<&'a config::TargetCfg> { match name { None => Some(&s.default_target), Some(n) => s.target_apps.iter().find(|t| t.is(n)) } }
/// 얼마나, 설정의 단위로
pub fn change(e: &Engine, v: f64) -> String { format!("{} {} {}", f0(v.abs()), e.change_unit(), if v < 0.0 { "줄임" } else { "키움" }) }
/// 더 키울 수 없을 때 (앱 볼륨이 100 %)
pub fn at_most(s: &AppState) -> &'static str { if s.headroom_known && s.agc_gain >= 0.5 && s.agc_gain >= s.agc_ceiling - 0.1 { " · 최대" } else { "" } }
fn idle(e: &Engine, on: bool, row: &Row) -> String { if !on { "대기 중" } else if row.target.as_deref().is_some_and(|t| e.unheard(&fold(t))) { CANNOT_HEAR } else { "지금 조용함" }.into() }
/// 자기 줄이 없는 앱 가운데 가장 큰 것: "그 밖의 앱" 줄이 보여 줌
fn loudest(e: &Engine, duck: bool) -> Option<&AppState> {
    let s = &e.s;
    let listed = s.target_apps.iter().filter(|t| if duck { t.in_duck } else { t.in_agc }).filter_map(|t| t.name.as_deref());
    let own: HashSet<String> = listed.chain(s.excluded_process_names.iter().map(String::as_str)).chain(s.trigger_apps.iter().filter(|_| duck).map(|t| t.name.as_str())).map(fold).collect();
    e.state.iter().filter(|(k, v)| !own.contains(*k) && v.input > QUIET).map(|x| x.1).max_by(|a, b| a.input.total_cmp(&b.input))
}

/// 부품의 이름. 숫자 칸은 글자 칸을 감싼 쪽이 이름을 가짐. 단축키 칸의 이름에는 지금 키가 붙어 있음
fn name_of(h: HWND) -> String {
    let t = text_of(if sys::class_name(h) == "Edit" { parent_of(h) } else { h });
    match t.split_once(" 단축키: ") { Some((n, _)) => n.into(), None => t }
}
fn named(top: HWND, name: &str) -> Option<HWND> {
    unsafe extern "system" fn each(h: HWND, l: LPARAM) -> windows::core::BOOL {
        let all = unsafe { &mut *(l.0 as *mut Vec<HWND>) };
        if unsafe { GetWindowLongPtrW(h, GWL_STYLE) } as u32 & WS_TABSTOP.0 != 0 { all.push(h); }
        true.into()
    }
    let mut all: Vec<HWND> = vec![];
    let _ = unsafe { EnumChildWindows(Some(top), Some(each), LPARAM(&raw mut all as isize)) };
    if name.is_empty() { return None; }
    all.into_iter().find(|h| name_of(*h) == name)
}

/// 이 프로그램의 아이콘. 초록 바탕을 회색(꺼짐)이나 파랑(지금 줄이는 중)으로
fn tray_icon(kind: usize) -> HICON {
    unsafe {
        let Ok(h) = LoadImageW(Some(sys::module()), PCWSTR(1 as *const u16), IMAGE_ICON, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), IMAGE_FLAGS(0)) else { return sys::app_icon() };
        let icon = HICON(h.0);
        if kind == 1 { return icon; }
        let to = if kind == 0 { rgb(0x66716A) } else { rgb(0x2578EB) };
        let Some(i) = Image::from_icon(icon) else { return icon };
        let _ = DestroyIcon(icon);
        i.map(|c| {
            let white = (((c >> 16 & 255) as f64 - 18.0) / 237.0).clamp(0.0, 1.0);   // 바탕은 #12924F, 그림은 흰색
            [16, 8, 0].iter().fold(c & 0xFF00_0000, |n, s| { let t = (to >> s & 255) as f64; n | ((t + (255.0 - t) * white) as u32) << s })
        }).hicon()
    }
}

/// 진짜 창으로: SOUNDBALANCER_ALLOW_MULTI=1, SOUNDDUCKER_REG_PATH, LOCALAPPDATA 를 시험용으로 두고 cargo test live_ -- --ignored
#[cfg(test)]
mod tests {
    use super::*;

    fn pump(seconds: f64, until: impl Fn() -> bool) {
        let end = clock() + seconds;
        let mut m = MSG::default();
        while clock() < end && !until() {
            while unsafe { PeekMessageW(&mut m, None, 0, 0, PM_REMOVE) }.as_bool() { unsafe { DispatchMessageW(&m) }; }
            std::thread::sleep(Duration::from_millis(5));
        }
    }

    #[test]
    #[ignore]
    fn live_pause_retry_and_startup_copy() {
        assert!(*sys::TEST_MODE && config::reg_path().contains("Test") && startup::home().to_string_lossy().contains("scratchpad"));
        let _ = unsafe { windows::Win32::System::Com::CoInitializeEx(None, windows::Win32::System::Com::COINIT_APARTMENTTHREADED) };
        crate::gfx::start();
        sys::start_invoker();
        let mut s = Settings { active_enabled: false, agc_enabled: true, ..Default::default() };
        (s.default_target.active_on, s.default_target.agc_on) = (false, false);   // 어떤 앱의 볼륨도 안 건드림
        let a = App::start_up(s);
        let label = || a.sh().power_text.b().text();

        // 쉬는 동안 기능을 모두 끄면 다시 켤 수 없음: "쉬는 중"으로 남지 않아야 함
        assert!(a.start(true));
        a.pause();
        assert!(a.paused() && label() == "쉬는 중");
        a.toggle_feature(false);
        a.paused_until.set(SystemTime::UNIX_EPOCH);
        pump(12.0, || !a.paused());
        assert_eq!((a.paused(), a.running(), label()), (false, false, "꺼짐".into()));
        assert!(!enabled(a.sh().rest.b().h()));

        // 쉬다가 제때 다시 켜짐
        a.toggle_feature(false);
        assert!(a.start(true));
        a.pause();
        a.paused_until.set(SystemTime::UNIX_EPOCH);
        pump(12.0, || a.running());
        assert_eq!((a.running(), label()), (true, "켜짐".into()));

        // 장치를 기다리는 중에 사용자가 켰다가 끔: 저절로 다시 켜지지 않음
        a.stop(true);
        a.retry_timer.after(300, a.act(|a| a.auto_start(1)));
        assert!(a.start(true));
        a.stop(true);
        pump(0.8, || false);
        assert!(!a.running());

        startup::tests::failed_copy_leaves_nothing();
        assert_eq!(sys::take_log().iter().filter(|l| !l.starts_with("startup copy")).count(), 0);
        a.quit();
    }
}
