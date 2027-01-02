//! 트레이 아이콘을 왼쪽으로 누르면 열리는 작은 창. 다른 곳을 누르면 닫힘
use crate::app::{App, PAUSE_MINUTES, QUIET, at_most, change};
use crate::audio::clock;
use crate::config::{METER_FLOOR_DB, NAME, show as show_name};
use crate::dsp::MAX_GR_DB;
use crate::sys::{self, Rect};
use crate::ui::*;
use std::cell::{Cell, RefCell};
use std::rc::Rc;
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Dwm::{DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND, DwmSetWindowAttribute};
use windows::Win32::Graphics::Gdi::HDC;
use windows::Win32::UI::WindowsAndMessaging::*;

struct Line { app: String, bar: Rc<Level>, text: Rc<Txt>, at: f64, text_at: f64 }

pub struct Mini { pub h: Cell<HWND>, at: (i32, i32), bx: Rc<Bx>, apps: Rc<Bx>, strip: Strip, power: Rc<Check>, power_text: Rc<Txt>, rest: Rc<Btn>, lines: RefCell<Vec<Line>>, running: Cell<Option<bool>> }

impl Mini {
    pub fn new(a: &App, at: (i32, i32)) -> Rc<Mini> {
        let sf = theme::surface();
        let bx = vbox(sf, p(18.0, 14.0, 18.0, 16.0));
        let head = bx.add(hbox(sf, NO), NO);
        head.left(txt(NAME, 11.5, true, theme::ink(), sf), NO);
        let power = head.right(check("사운드 밸런서 켜기", false, 18, a.act1(|a, _| a.later(|a| a.toggle()))), NO);
        let power_text = head.right(txt("꺼짐", 11.0, true, theme::muted(), sf), p(0.0, 0.0, 9.0, 0.0));
        let strip = Strip::new(12.0);
        bx.add(strip.bx.clone(), p(0.0, 12.0, 0.0, 4.0));
        let apps = bx.add(vbox(sf, NO), NO);
        let (ratio, other) = { let s = &a.e().s; (s.active_enabled && s.active_style == "comp", s.default_target.clone()) };
        if ratio {
            let l = bx.add(hbox(sf, NO), p(0.0, 12.0, 0.0, 0.0));
            l.left(txt("줄이는 비율 (따로 정하지 않은 앱)", 9.5, false, theme::muted(), sf), NO);
            l.right(txt(":1", 9.0, false, theme::muted(), sf), p(4.0, 0.0, 0.0, 0.0));
            l.right(a.ratio_box(&other, "그 밖의 앱", true), NO);
        }
        let foot = bx.add(hbox(sf, NO), p(0.0, 14.0, 0.0, 0.0));
        let button = |t: &str, f: Act| Btn::new(t, Look::Line, font(10.0, true), 22.0, 7.0, None, Some(f));
        foot.right(button("창 열기", Rc::new(a.act(|a| a.later(|a| { a.close_mini(); a.show_window(); })))), NO);
        let rest = foot.left(button(&format!("{PAUSE_MINUTES}분 쉬기"), Rc::new(a.act(|a| a.later(|a| a.rest())))), NO);
        let m = Rc::new(Mini { h: Cell::default(), at, bx, apps, strip, power, power_text, rest, lines: RefCell::default(), running: Cell::default() });
        let close = a.act(|a| a.later(|a| a.close_mini()));
        m.h.set(sys::window(NAME, WS_POPUP | WS_CLIPCHILDREN, WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_CONTROLPARENT, Rect::default(), None, Rc::new(move |h, msg, w, _| {
            match msg {
                WM_ERASEBKGND => { let r = sys::client_rect(h); Canvas { dc: HDC(w.0 as *mut _), r, dirty: r }.fill(r, theme::box_line()); return Some(LRESULT(1)); }   // 그중 한 점이 테두리
                WM_ACTIVATE => { if w.0 & 0xFFFF == 0 { close(); } return None; }
                WM_CLOSE => close(),
                _ => return None,
            }
            Some(LRESULT(0))
        })));
        let round = DWMWCP_ROUND;   // Windows 11 의 둥근 모서리
        let _ = unsafe { DwmSetWindowAttribute(m.h.get(), DWMWA_WINDOW_CORNER_PREFERENCE, (&raw const round).cast(), 4) };
        add_form(m.h.get(), Some(Rc::new(a.act(|a| a.later(|a| a.close_mini())))));
        let n: Rc<dyn Node> = m.bx.clone();
        realize(&n, m.h.get());
        let me = Rc::downgrade(&m);
        m.bx.b().host(move || if let Some(m) = me.upgrade() { m.relayout(); });
        m.meters(a);
        m
    }

    pub fn relayout(&self) {
        pass(|| {
            let (w, area, at) = (px(380.0), sys::work_area(self.at.0, self.at.1), self.at);
            let h = self.bx.measure(w - 2).1 + 2;
            let x = (at.0 - w / 2).min(area.right() - w - px(10.0)).max(area.x + 8);
            let y = if at.1 > area.y + area.h / 2 { at.1.min(area.bottom()) - h - px(10.0) } else { at.1.max(area.y) + px(10.0) };
            let _ = unsafe { SetWindowPos(self.h.get(), None, x, y.max(area.y), w, h, SWP_NOZORDER | SWP_NOACTIVATE) };
            self.bx.b().place(Rect::new(1, 1, w - 2, h - 2));
            self.bx.arrange();
        });
        redraw_all(self.h.get());
    }

    pub fn status(&self, a: &App, text: &str, kind: usize) {
        self.strip.set(if kind == 2 { text.split(" · ").next().unwrap_or("") } else { text }, kind as i32);   // 앱들은 아래에 있음
        if kind == 0 { self.meters(a); }
    }

    /// 지금 소리 나는 앱 (방금 조용해진 것은 잠깐 남음), 넷까지
    pub fn meters(&self, a: &App) {
        let (e, sf) = (a.e(), theme::surface());
        if self.running.replace(Some(e.running)) != Some(e.running) {
            self.power.set(e.running);
            self.power_text.set(if e.running { "켜짐" } else { "꺼짐" }, if e.running { theme::accent() } else { theme::muted() });
        }
        self.rest.set(&if a.paused() { "다시 켜기".into() } else { format!("{PAUSE_MINUTES}분 쉬기") });
        self.rest.b().enable(e.running || a.paused());
        let now = clock();
        let mut lines = self.lines.borrow_mut();
        let before = lines.len();
        for l in lines.iter_mut() { if e.state.get(&l.app).is_some_and(|s| s.input > QUIET) { l.at = now; } }
        lines.retain(|l| now - l.at <= 4.0 && e.state.contains_key(&l.app));
        let mut changed = lines.len() != before;
        let mut playing: Vec<_> = e.state.iter().filter(|(k, s)| s.input > QUIET && !lines.iter().any(|l| l.app == **k)).collect();
        playing.sort_by(|a, b| b.1.input.total_cmp(&a.1.input));
        let line = |k: &String, at| Line { app: k.clone(), bar: Level::meter(&format!("{} 소리 크기", e.state[k].name), sf, 20.0, None, theme::level()), text: txt(" ", 9.5, true, theme::muted(), sf), at, text_at: 0.0 };
        for (k, _) in playing { if lines.len() < 4 { lines.push(line(k, now)); changed = true; } }
        if changed {
            self.apps.clear();
            for l in lines.iter_mut() {
                *l = line(&l.app, l.at);   // 부품을 새로 만듦
                let (name, top) = (&e.state[&l.app].name, self.apps.add(hbox(sf, NO), p(0.0, 9.0, 0.0, 0.0)));
                top.left(AppIcon::new(Some(name), sf, 22.0), NO);
                top.left(txt(&show_name(name), 10.5, true, theme::ink(), sf), p(8.0, 0.0, 0.0, 0.0));
                top.right(l.text.clone(), NO);
                self.apps.add(l.bar.clone(), NO);
            }
            self.relayout();
        }
        for l in lines.iter_mut() {
            let s = &e.state[&l.app];
            let (by, heard) = (s.agc_gain - s.gr, s.input.min(0.0));
            l.bar.show(heard, (heard + by).clamp(METER_FLOOR_DB, 0.0));
            if now - l.text_at < 0.5 { continue; }
            l.text_at = now;
            let moved = by.abs() >= 0.5;
            let text = if s.gr >= MAX_GR_DB - 0.1 { "무음".into() } else if moved { change(&e, by) + if s.gr < 0.1 { at_most(s) } else { "" } } else { "그대로".into() };
            l.text.set(&text, if moved { theme::ink() } else { theme::muted() });
        }
    }
}
