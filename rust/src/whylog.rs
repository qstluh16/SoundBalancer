//! "왜 줄었나요?": 말소리 때문에 앱을 줄인 기록, 새것부터. 부품 하나가 모두 그림 (기록 100개면 부품이 1000개가 됨)
use crate::app::{f0, time_text};
use crate::config::{MIC_NAME, show};
use crate::dsp::MAX_GR_DB;
use crate::engine::{DuckRecord, Engine};
use crate::gfx::{Box4, Color};
use crate::sys::Rect;
use crate::ui::*;
use std::cell::{Cell, RefCell};
use std::rc::Rc;
use windows::Win32::Foundation::HWND;
use windows::Win32::UI::Accessibility::ROLE_SYSTEM_LIST;

struct App { name: String, by: f64, cut: String, left: String }
struct Rec { at: String, length: String, who: String, apps: Vec<App> }
pub struct LogView { b: Base, recs: RefCell<Vec<Rec>>, top: RefCell<String>, shown: RefCell<String>, describing: RefCell<String>, h: Cell<HWND> }

fn line_h() -> i32 { px(26.0) }
fn gap() -> i32 { px(8.0) }
fn height(r: &Rec) -> i32 { r.apps.len().max(2) as i32 * line_h() + 2 * gap() }
fn length(seconds: f64) -> String {
    let s = (seconds.round_ties_even() as i64).max(1);
    if s < 60 { format!("{s}초") } else if s % 60 > 0 { format!("{}분 {}초", s / 60, s % 60) } else { format!("{}분", s / 60) }
}
fn is_mute(by: f64) -> bool { by >= MAX_GR_DB - 0.1 }
fn now(e: &Engine, r: &DuckRecord) -> bool { e.running && e.gate_on && e.ducked > 0 && e.duck_log.last().is_some_and(|l| std::ptr::eq(l, r)) }
fn record(e: &Engine, r: &DuckRecord) -> Rec {
    let mut most = r.most.clone();
    most.sort_by(|a, b| b.1.total_cmp(&a.1));
    Rec {
        at: format!("{}:{:02}", time_text(r.at.wHour as u32, r.at.wMinute as u32), r.at.wSecond), length: length(r.end - r.start),
        who: r.by.iter().map(|b| if b == MIC_NAME { "내 마이크".into() } else { show(b) }).collect::<Vec<_>>().join(", "),
        apps: most.iter().map(|(n, by)| App { name: show(n), by: *by, cut: if is_mute(*by) { "무음".into() } else { format!("{} {}", f0(*by), e.change_unit()) }, left: format!("{}%", if is_mute(*by) { "0".into() } else { f0(100.0 * 10f64.powf(-by / 20.0)) }) }).collect(),
    }
}
fn sentence(r: &Rec, now: bool) -> String {
    format!("{}부터 {}{}{}에서 소리가 나서, 줄인 앱은 {}입니다.", r.at, r.length, if now { "째 " } else { " 동안 " }, r.who, r.apps.iter().map(|a| format!("{} (최대 {})", a.name, a.cut)).collect::<Vec<_>>().join(", "))
}

impl LogView {
    pub fn new() -> Rc<LogView> { Rc::new(LogView { b: Base::new("줄인 기록", font(10.0, false), theme::ink(), theme::bg()), recs: RefCell::default(), top: RefCell::default(), shown: RefCell::default(), describing: RefCell::default(), h: Cell::default() }) }
    /// 표의 맨 윗줄을 글로
    pub fn top_line(&self) -> String { let t = self.top.borrow(); if t.is_empty() { "아직 말소리 때문에 줄인 기록이 없습니다.".into() } else { format!("맨 윗줄 읽는 법: {t}") } }
    /// 바뀐 것이 있으면 새로 그림. true: 높이도 바뀌었을 수 있음
    pub fn look(&self, e: &Engine) -> bool {
        let log = &e.duck_log;
        let top = log.last().map_or(String::new(), |r| sentence(&record(e, r), now(e, r)));
        let key = log.first().map_or(String::new(), |f| format!("{}|{}|{top}", f.start, log.len()));
        if *self.shown.borrow() == key { return false; }
        *self.shown.borrow_mut() = key;
        *self.top.borrow_mut() = top;
        *self.describing.borrow_mut() = log.iter().rev().take(10).map(|r| sentence(&record(e, r), now(e, r))).collect::<Vec<_>>().join("\n");
        *self.recs.borrow_mut() = log.iter().rev().map(|r| { let mut x = record(e, r); if now(e, r) { x.length = format!("지금 {}째", x.length); } x }).collect();
        self.tell();
        self.b.redraw();
        true
    }
    fn tell(&self) { if !self.h.get().is_invalid() { describe(self.h.get(), None, "", Some(&self.describing.borrow())); } }
}
impl Node for LogView {
    fn b(&self) -> &Base { &self.b }
    fn stretches(&self) -> bool { true }
    fn measure(&self, w: i32) -> Size { (if w > 0 { w } else { px(600.0) }, line_h() + self.recs.borrow().iter().map(height).sum::<i32>().max(line_h() + 2 * gap())) }
    fn made(&self, h: HWND) { self.h.set(h); describe(h, Some(ROLE_SYSTEM_LIST), &self.b.text(), None); self.tell(); }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.bg.get());
        let (space, lh, pad) = (px(12.0), line_h(), gap());
        let mut w = [px(100.0), px(140.0), px(120.0), 0, px(84.0), px(70.0)];
        w[3] = (c.r.w - w.iter().sum::<i32>() - 5 * space).max(px(20.0));
        let x: Vec<i32> = (0..6).map(|i| w[..i].iter().sum::<i32>() + i as i32 * space).collect();
        let text = |col: usize, y: i32, s: &str, pt: f64, bold: bool, ink: Color| c.text(s, &font(pt, bold), Rect::new(x[col], y, w[col], lh), ink, if col > 3 { RIGHT } else { ONE });
        for (i, s) in ["언제, 얼마 동안", "이 소리가 나서", "이 앱을 줄임", "가장 많이 줄인 순간", "줄인 양", "남은 볼륨"].iter().enumerate() { text(i, 0, s, 9.0, false, theme::muted()); }
        let (g, mut top) = (c.g(), lh);
        for r in &*self.recs.borrow() {
            let h = height(r);
            if top + h >= c.dirty.y && top <= c.dirty.bottom() {
                c.fill(Rect::new(0, top, c.r.w, 1), theme::line());
                text(0, top + pad, &r.at, 10.0, true, theme::ink());
                text(0, top + pad + lh, &r.length, 9.0, false, theme::muted());
                text(1, top + pad, &r.who, 10.0, true, theme::ink());
                for (i, a) in r.apps.iter().enumerate() {
                    let y = top + pad + i as i32 * lh;
                    text(2, y, &a.name, 10.0, false, theme::ink());
                    let bh = px(10.0);
                    let (by, bw) = (y + (lh - bh) / 2, ((w[3] as f64 * (a.by / 30.0).min(1.0)) as i32).max(bh));
                    g.round(Box4::int(x[3], by, w[3], bh), (bh / 2) as f32, theme::track());
                    g.round(Box4::int(x[3], by, bw, bh), (bh / 2) as f32, theme::level());
                    text(4, y, &if is_mute(a.by) { a.cut.clone() } else { format!("{} 줄임", a.cut) }, 10.0, true, theme::ink());
                    text(5, y, &a.left, 9.5, false, theme::muted());
                }
            }
            top += h;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn lengths() { assert_eq!(["1초", "59초", "1분", "1분 5초"].map(String::from), [0.2, 59.0, 60.0, 65.0].map(length)); }
}
