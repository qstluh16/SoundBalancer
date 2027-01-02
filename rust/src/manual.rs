//! 사용 설명서 창. 글은 manual.txt: 줄마다 "모양 글" (title, lead, h1, h2, p, li). {단위}와 {차이}는 재는 방식에 맞춰 바뀜
use crate::config::{NAME, title};
use crate::gfx::Color;
use crate::sys::{self, Rect, wide};
use crate::ui::*;
use std::cell::Cell;
use std::rc::Rc;
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::HDC;
use windows::Win32::UI::Controls::RichEdit::*;
use windows::Win32::UI::Controls::{EM_REPLACESEL, EM_SCROLLCARET, EM_SETREADONLY, EM_SETSEL};
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::w;

const TEXT: &str = include_str!("manual.txt");

/// 닫힐 때까지 기다림. open: 열려 있는 동안 이 창
pub fn show(owner: HWND, unit: &str, open: &Cell<HWND>) {
    unsafe { let _ = windows::Win32::System::LibraryLoader::LoadLibraryW(w!("Msftedit.dll")); }
    let (sf, done) = (theme::surface(), Rc::new(Cell::new(false)));
    let foot = hbox(sf, p(16.0, 10.0, 16.0, 10.0));
    foot.edge(Edge::Top(theme::border()));
    let text = Rc::new(Cell::new(HWND::default()));
    let close = { let d = done.clone(); move || { d.set(true); sys::defer(|| {}); } };
    let (f, t, c) = (foot.clone(), text.clone(), close.clone());
    let h = sys::window(&format!("{NAME} 사용 설명서"), WINDOW_STYLE(FORM.0 & !WS_MINIMIZEBOX.0), WS_EX_CONTROLPARENT, center_on(owner, px(640.0), px(720.0)), Some(owner), Rc::new(move |h, m, w, l| {
        match m {
            WM_ERASEBKGND => { let r = sys::client_rect(h); Canvas { dc: HDC(w.0 as *mut _), r, dirty: r }.fill(r, sf); return Some(LRESULT(1)); }
            WM_SIZE => arrange(h, &f, t.get()),
            WM_SETFOCUS => focus(t.get()),
            WM_GETMINMAXINFO => unsafe { (*(l.0 as *mut MINMAXINFO)).ptMinTrackSize = POINT { x: px(420.0), y: px(360.0) } },
            WM_CLOSE => c(),
            _ => return None,
        }
        Some(LRESULT(0))
    }));
    open.set(h);
    theme::frame(h);
    let t = sys::control("RICHEDIT50W", "", WS_VISIBLE | WS_VSCROLL | WS_TABSTOP | WINDOW_STYLE((ES_MULTILINE | ES_READONLY | ES_NOHIDESEL) as u32), h, Rc::new(|_, _, _, _| None));
    text.set(t);
    theme::bars(t);
    send(t, EM_SETBKGNDCOLOR, 0, colorref(sf).0 as isize);
    foot.right(btn("닫기", Look::Primary, 10.0, 22.0, 6.0, close), NO);
    foot.left(txt(&title(), 8.0, false, theme::muted(), sf), NO);
    let n: Rc<dyn Node> = foot.clone();
    realize(&n, h);
    arrange(h, &foot, t);
    write(t, unit);
    add_form(h, None);
    modal(h, owner, &done);
    remove_form(h);
}
fn arrange(h: HWND, foot: &Bx, text: HWND) {
    let r = sys::client_rect(h);
    let fh = foot.measure(r.w).1;
    foot.b().place(Rect::new(0, r.h - fh, r.w, fh));
    foot.arrange();
    redraw_all(foot.b().h());
    let _ = unsafe { MoveWindow(text, px(22.0), px(16.0), (r.w - px(30.0)).max(0), (r.h - fh - px(24.0)).max(0), true) };
}

fn write(t: HWND, unit: &str) {
    send(t, WM_SETREDRAW, 0, 0);
    send(t, EM_SETREADONLY, 0, 0);
    let (ink, text) = (theme::ink(), TEXT.replace("{단위}", unit).replace("{차이}", if unit == "LUFS" { "LU" } else { "dB" }));
    for l in text.lines() {
        let Some((kind, s)) = l.split_once(' ') else { continue };
        let line = |pt, bold, ink, li| put(t, &format!("{s}\r"), pt, bold, ink, li);
        let gap = |pt| put(t, "\r", pt, false, ink, false);
        match kind {
            "title" => { line(16.0, true, ink, false); gap(4.0); }
            "lead" => { line(10.0, false, theme::muted(), false); gap(6.0); }
            "h1" => { gap(9.0); line(13.0, true, theme::accent(), false); gap(3.0); }
            "h2" => { gap(5.0); line(10.0, true, ink, false); }
            "li" => {
                put(t, "•  ", 10.0, false, ink, true);
                let (name, rest) = s.split_at(s.find(" — ").unwrap_or(0));
                if !name.is_empty() { put(t, name, 10.0, true, ink, true); }
                put(t, &format!("{rest}\r"), 10.0, false, ink, true);
                gap(2.0);
            }
            _ => { line(10.0, false, ink, false); gap(2.0); }
        }
    }
    send(t, EM_SETREADONLY, 1, 0);
    send(t, EM_SETSEL, 0, 0);
    send(t, EM_SCROLLCARET, 0, 0);
    send(t, WM_SETREDRAW, 1, 0);
    redraw(t);
}
fn put(t: HWND, s: &str, pt: f64, bold: bool, ink: Color, bullet: bool) {
    let mut c = CHARFORMAT2W::default();
    c.Base.cbSize = size_of::<CHARFORMAT2W>() as u32;
    c.Base.dwMask = CFM_FACE | CFM_SIZE | CFM_COLOR | CFM_BOLD;
    c.Base.dwEffects = if bold { CFE_BOLD } else { CFE_EFFECTS(0) };
    c.Base.yHeight = (pt * 20.0) as i32;
    c.Base.crTextColor = colorref(ink);
    let face = wide("Malgun Gothic");
    c.Base.szFaceName[..face.len()].copy_from_slice(&face);
    let mut f = PARAFORMAT2::default();
    f.Base.cbSize = size_of::<PARAFORMAT2>() as u32;
    f.Base.dwMask = PFM_STARTINDENT | PFM_OFFSET;
    if bullet { (f.Base.dxStartIndent, f.Base.dxOffset) = (9 * 15, 18 * 15); }
    send(t, EM_SETSEL, usize::MAX >> 33, -1);
    send(t, EM_SETCHARFORMAT, SCF_SELECTION as usize, &raw const c as isize);
    send(t, EM_SETPARAFORMAT, 0, &raw const f as isize);
    send(t, EM_REPLACESEL, 0, wide(s).as_ptr() as isize);
}

#[cfg(test)]
mod tests {
    #[test]
    fn every_line_has_a_style() {
        let kinds = ["title", "lead", "h1", "h2", "p", "li"];
        assert!(super::TEXT.lines().count() > 80);
        for l in super::TEXT.lines() { assert!(l.split_once(' ').is_some_and(|(k, s)| kinds.contains(&k) && !s.is_empty() && !s.contains('"')), "{l}"); }
    }
}
