//! 창을 이루는 색, 글꼴, 부품
//!
//! 부품마다 진짜 Windows 창이라 Tab 키와 화면 읽기 프로그램이 그대로 동작함. 모양은 직접 그림.
//! 자리는 세 가지 상자가 정함: 위에서 아래로(vbox), 왼쪽·오른쪽·나머지(hbox), 정해진 칸(cols)
use crate::config::parse_typed;
use crate::gfx::{self, Box4, Color, G, Image, Shape, alpha, rgb};
use crate::sys::{self, Rect, from_wide, guard, hi, lo, rect, to_rect, wide};
use std::cell::{Cell, RefCell};
use std::collections::HashMap;
use std::rc::{Rc, Weak};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::UI::Accessibility::*;
use windows::Win32::UI::Controls::*;
use windows::Win32::UI::Input::KeyboardAndMouse::*;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{PCWSTR, PWSTR, w};

pub type Act = Rc<dyn Fn()>;
pub type Size = (i32, i32);
/// 부모에게 온 색 물음을 그 부품에게 돌려줄 때 더하는 번호
const REFLECT: u32 = WM_APP + 0x1000;

// ───────────────────────── 색 ─────────────────────────
pub mod theme {
    use super::*;
    thread_local! { static DARK: Cell<bool> = const { Cell::new(false) }; static SCALE: Cell<f64> = const { Cell::new(1.0) }; }
    pub fn dark() -> bool { DARK.get() }
    /// 부품은 만들 때 색을 정함: 바꾼 뒤에는 창을 새로 만듦
    pub fn set_dark(on: bool) { DARK.set(on); }
    pub fn scale() -> f64 { SCALE.get() }
    pub fn set_scale(k: f64) { SCALE.set(k); }
    macro_rules! colors { ($($n:ident $l:literal $d:literal)*) => { $(pub fn $n() -> Color { rgb(if dark() { $d } else { $l }) })* } }
    colors! {
        bg 0xF3F5F4 0x1B201D   surface 0xFFFFFF 0x101311   side 0xE9EDEB 0x161A18   border 0xDBE2DE 0x363E39   line 0xE3E9E5 0x2D3430
        ink 0x14201A 0xE6ECE8   muted 0x46534C 0xA9B5AE   faint 0x87938C 0x7C8881   disabled 0xA9B3AD 0x616C65
        accent 0x0E7A41 0x3CCB7F   accent_hover 0x0B6335 0x6AD7A0   accent_soft 0xEAF6EF 0x1C3327   accent_soft_hover 0xD5ECDF 0x264635   on_accent 0xFFFFFF 0x0B1F14
        level 0x3CCB7F 0x3CCB7F   on_level 0x07130C 0x07130C   box_line 0xBCC8C1 0x4A544E   warn 0x9A5B00 0xF0B35A   track 0xDDE3E0 0x2A302C
        fill 0xE8ECEA 0x2D3430   fill_hover 0xD9DFDC 0x3B443F   remove_hover 0xFBE3E0 0x4C2723   field 0xFFFFFF 0x272D2A   field_off 0xF2F4F7 0x222725
    }
    /// 제목 표시줄도 같은 색으로
    pub fn frame(h: HWND) {
        let on = dark() as i32;
        let _ = unsafe { windows::Win32::Graphics::Dwm::DwmSetWindowAttribute(h, windows::Win32::Graphics::Dwm::DWMWA_USE_IMMERSIVE_DARK_MODE, (&raw const on).cast(), 4) };
    }
    /// Windows 의 스크롤 막대를 어두운 색으로
    pub fn bars(h: HWND) { if dark() { let _ = unsafe { SetWindowTheme(h, w!("DarkMode_Explorer"), None) }; } }
}
pub fn colorref(c: Color) -> COLORREF { COLORREF((c & 0xFF) << 16 | c & 0xFF00 | c >> 16 & 0xFF) }
pub fn px(v: f64) -> i32 { (v * theme::scale()).round_ties_even() as i32 }

#[derive(Clone, Copy, Default, Debug, PartialEq)]
pub struct Pad { pub l: i32, pub t: i32, pub r: i32, pub b: i32 }
impl Pad { fn w(&self) -> i32 { self.l + self.r } fn h(&self) -> i32 { self.t + self.b } }
pub fn p(l: f64, t: f64, r: f64, b: f64) -> Pad { Pad { l: px(l), t: px(t), r: px(r), b: px(b) } }
pub const NO: Pad = Pad { l: 0, t: 0, r: 0, b: 0 };

// ───────────────────────── 글꼴과 글자 ─────────────────────────
pub struct Face { pub h: HFONT, pub height: i32, id: i32 }

/// 쓰는 크기가 몇 개뿐이라 한 번 만든 글꼴은 계속 둠
pub fn font(pt: f64, bold: bool) -> Rc<Face> {
    thread_local! { static ALL: RefCell<HashMap<i32, Rc<Face>>> = RefCell::default(); }
    let id = (pt * 10.0) as i32 * 2 + bold as i32;
    ALL.with_borrow_mut(|a| a.entry(id).or_insert_with(|| unsafe {
        let h = CreateFontW(-((pt * 96.0 * theme::scale() / 72.0).ceil() as i32), 0, 0, 0, if bold { 700 } else { 400 }, 0, 0, 0, DEFAULT_CHARSET, OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, DEFAULT_QUALITY, 0, w!("Malgun Gothic"));
        let mut t = TEXTMETRICW::default();
        with_dc(h, |dc| { let _ = GetTextMetricsW(dc, &mut t); });
        Rc::new(Face { h, height: t.tmHeight.max(1), id })
    }).clone())
}
fn with_dc<T>(f: HFONT, work: impl FnOnce(HDC) -> T) -> T {
    unsafe {
        let dc = GetDC(None);
        let old = SelectObject(dc, f.into());
        let r = work(dc);
        SelectObject(dc, old);
        ReleaseDC(None, dc);
        r
    }
}
const WRAP: DRAW_TEXT_FORMAT = DRAW_TEXT_FORMAT(DT_WORDBREAK.0 | DT_NOPREFIX.0 | DT_EDITCONTROL.0);
pub const ONE: DRAW_TEXT_FORMAT = DRAW_TEXT_FORMAT(DT_SINGLELINE.0 | DT_NOPREFIX.0 | DT_VCENTER.0 | DT_END_ELLIPSIS.0);
pub const MID: DRAW_TEXT_FORMAT = DRAW_TEXT_FORMAT(ONE.0 | DT_CENTER.0);
pub const RIGHT: DRAW_TEXT_FORMAT = DRAW_TEXT_FORMAT(ONE.0 | DT_RIGHT.0);

/// 글자 앞뒤의 틈 (재는 것과 그리는 것이 같아야 함)
fn sides(f: &Face) -> DRAWTEXTPARAMS {
    let o = f.height as f32 / 6.0;
    DRAWTEXTPARAMS { cbSize: size_of::<DRAWTEXTPARAMS>() as u32, iLeftMargin: o.ceil() as i32, iRightMargin: (o * 1.5).ceil() as i32, ..Default::default() }
}
/// wrap: 이 폭에서 줄을 바꿈 (0: 한 줄). 같은 글을 거듭 물으므로 답을 기억함
pub fn measure(f: &Face, s: &str, wrap: i32) -> Size {
    thread_local! { static KNOWN: RefCell<HashMap<(i32, i32, String), Size>> = RefCell::default(); }
    let key = (f.id, wrap, s.to_string());
    if let Some(z) = KNOWN.with_borrow(|k| k.get(&key).copied()) { return z; }
    let (mut t, mut r) = (wide(s), RECT { right: if wrap > 0 { wrap } else { i32::MAX / 4 }, ..Default::default() });
    let n = t.len() - 1;
    with_dc(f.h, |dc| unsafe { DrawTextExW(dc, &mut t[..n], &mut r, DT_CALCRECT | if wrap > 0 { WRAP } else { DT_SINGLELINE | DT_NOPREFIX }, Some(&sides(f))) });
    let z = (r.right, r.bottom.max(f.height));
    KNOWN.with_borrow_mut(|k| { if k.len() > 4000 { k.clear(); } k.insert(key, z); });
    z
}

// ───────────────────────── 그리기 ─────────────────────────
pub struct Canvas { pub dc: HDC, pub r: Rect, pub dirty: Rect }
impl Canvas {
    pub fn fill(&self, r: Rect, c: Color) { unsafe { SetDCBrushColor(self.dc, colorref(c)); FillRect(self.dc, &to_rect(r), HBRUSH(GetStockObject(DC_BRUSH).0)) }; }
    pub fn text(&self, s: &str, f: &Face, r: Rect, ink: Color, how: DRAW_TEXT_FORMAT) {
        let (mut t, mut r) = (wide(s), to_rect(r));
        let n = t.len() - 1;
        unsafe {
            let old = SelectObject(self.dc, f.h.into());
            SetBkMode(self.dc, TRANSPARENT);
            SetTextColor(self.dc, colorref(ink));
            DrawTextExW(self.dc, &mut t[..n], &mut r, how, Some(&sides(f)));
            SelectObject(self.dc, old);
        }
    }
    pub fn g(&self) -> G { G::on_dc(self.dc) }
    /// 둥근 네모 (오른쪽·아래 한 픽셀 안쪽)
    fn rounded(&self, radius: i32) -> Shape { Shape::rounded(Box4::int(0, 0, self.r.w - 1, self.r.h - 1), radius as f32) }
    /// 키보드가 있는 곳의 테두리
    fn ring(&self, h: HWND) {
        if focused() == h && CUES.get() { self.g().stroke(&self.rounded(px(6.0)), &gfx::pen(theme::ink(), px(1.5).max(1) as f32).inset()); }
    }
    /// 쓰거나 고르는 칸의 둥근 틀. 쓰는 중이면 초록
    fn field(&self, around: Color, fill: Color, active: bool, on: bool) {
        self.fill(self.r, around);
        let (g, s) = (self.g(), self.rounded(px(8.0)));
        g.fill(&s, fill);
        if active { g.stroke(&Shape::rounded(Box4::int(1, 1, self.r.w - 2, self.r.h - 2), px(8.0) as f32 - 1.0), &gfx::pen(theme::accent(), 2.0)); }
        else { g.stroke(&s, &gfx::pen(if on { theme::box_line() } else { theme::border() }, 1.0)); }
    }
    fn arrow(&self, r: Rect, up: bool, on: bool) {
        let (w, h) = (px(3.5) as f32, if up { -px(2.0) } else { px(2.0) } as f32);
        let (x, y) = ((r.x + r.w / 2) as f32, (r.y + r.h / 2) as f32);
        self.g().lines(&gfx::pen(if on { theme::muted() } else { theme::disabled() }, (px(1.5) as f32).max(1.5)), &[(x - w, y - h), (x, y + h), (x + w, y - h)]);
    }
}

/// WM_PAINT: 바뀐 부분만 안 보이는 곳에 그린 뒤 한 번에 옮김 (깜빡임 없음)
pub fn paint(h: HWND, f: impl FnOnce(&Canvas)) -> Option<LRESULT> {
    unsafe {
        let mut ps = PAINTSTRUCT::default();
        let dc = BeginPaint(h, &mut ps);
        let d = rect(ps.rcPaint);
        if d.w > 0 && d.h > 0 {
            let mem = CreateCompatibleDC(Some(dc));
            let bmp = CreateCompatibleBitmap(dc, d.w, d.h);
            let old = SelectObject(mem, bmp.into());
            let _ = SetViewportOrgEx(mem, -d.x, -d.y, None);
            guard("그리기", || f(&Canvas { dc: mem, r: sys::client_rect(h), dirty: d }));
            let _ = BitBlt(dc, d.x, d.y, d.w, d.h, Some(mem), d.x, d.y, SRCCOPY);
            SelectObject(mem, old);
            let _ = DeleteObject(bmp.into());
            let _ = DeleteDC(mem);
        }
        let _ = EndPaint(h, &ps);
    }
    Some(LRESULT(0))
}

// ───────────────────────── 창 다루기 ─────────────────────────
pub fn redraw(h: HWND) { if !h.is_invalid() { let _ = unsafe { InvalidateRect(Some(h), None, false) }; } }
pub fn redraw_all(h: HWND) { if !h.is_invalid() { let _ = unsafe { RedrawWindow(Some(h), None, None, RDW_INVALIDATE | RDW_ALLCHILDREN) }; } }
pub fn show(h: HWND, on: bool) { let _ = unsafe { ShowWindow(h, if on { SW_SHOWNA } else { SW_HIDE }) }; }
pub fn is_visible(h: HWND) -> bool { unsafe { IsWindowVisible(h) }.as_bool() }
pub fn enabled(h: HWND) -> bool { unsafe { IsWindowEnabled(h) }.as_bool() }
pub fn enable(h: HWND, on: bool) { let _ = unsafe { EnableWindow(h, on) }; }
pub fn focus(h: HWND) { let _ = unsafe { SetFocus(Some(h)) }; }
pub fn focused() -> HWND { unsafe { GetFocus() } }
pub fn parent_of(h: HWND) -> HWND { unsafe { GetAncestor(h, GA_PARENT) } }
pub fn root(h: HWND) -> HWND { unsafe { GetAncestor(h, GA_ROOT) } }
pub fn is_inside(h: HWND, top: HWND) -> bool { h == top || unsafe { IsChild(top, h) }.as_bool() }
pub fn send(h: HWND, m: u32, w: usize, l: isize) -> isize { unsafe { SendMessageW(h, m, Some(WPARAM(w)), Some(LPARAM(l))) }.0 }
pub fn set_text(h: HWND, s: &str) { let _ = unsafe { SetWindowTextW(h, PCWSTR(wide(s).as_ptr())) }; }
pub fn text_of(h: HWND) -> String {
    let mut b = vec![0u16; unsafe { GetWindowTextLengthW(h) }.max(0) as usize + 1];
    unsafe { GetWindowTextW(h, &mut b) };
    from_wide(&b)
}
pub fn destroy(h: HWND) { if !h.is_invalid() { let _ = unsafe { DestroyWindow(h) }; } }
fn put(h: HWND, r: Rect) { let _ = unsafe { SetWindowPos(h, None, r.x, r.y, r.w, r.h, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOCOPYBITS) }; }

pub fn message(owner: HWND, text: &str, caption: &str, how: MESSAGEBOX_STYLE) -> bool {
    let owner = (!owner.is_invalid()).then_some(owner);
    matches!(unsafe { MessageBoxW(owner, PCWSTR(wide(text).as_ptr()), PCWSTR(wide(caption).as_ptr()), how) }, IDYES | IDOK)
}

/// 화면 읽기 프로그램에 알려 줄 역할, 이름, 값
pub fn describe(h: HWND, role: Option<u32>, name: &str, value: Option<&str>) {
    use windows::Win32::System::Variant::*;
    props(|s| unsafe {
        let id = OBJID_CLIENT.0 as u32;
        if !name.is_empty() { let _ = s.SetHwndPropStr(h, id, 0, PROPID_ACC_NAME, PCWSTR(wide(name).as_ptr())); }
        if let Some(v) = value { let _ = s.SetHwndPropStr(h, id, 0, PROPID_ACC_VALUE, PCWSTR(wide(v).as_ptr())); }
        if let Some(r) = role {
            let mut v = VARIANT::default();
            let a = &mut *v.Anonymous.Anonymous;
            a.vt = VT_I4;
            a.Anonymous.lVal = r as i32;
            let _ = s.SetHwndProp(h, id, 0, PROPID_ACC_ROLE, &v);
        }
    });
}
fn forget(h: HWND) { props(|s| { let _ = unsafe { s.ClearHwndProps(h, OBJID_CLIENT.0 as u32, 0, &[PROPID_ACC_NAME, PROPID_ACC_VALUE, PROPID_ACC_ROLE]) }; }); }
fn props(f: impl FnOnce(&IAccPropServices)) {
    use windows::Win32::System::Com::*;
    thread_local! { static S: Option<IAccPropServices> = unsafe { CoCreateInstance(&CAccPropServices, None, CLSCTX_INPROC_SERVER) }.ok(); }
    S.with(|s| if let Some(s) = s { f(s) });
}
fn value_changed(h: HWND) { unsafe { NotifyWinEvent(EVENT_OBJECT_VALUECHANGE, h, OBJID_CLIENT.0, 0) }; }

fn paper(dc: usize, ink: Color, back: Color) -> Option<LRESULT> {
    let dc = HDC(dc as *mut _);
    unsafe { SetTextColor(dc, colorref(ink)); SetBkColor(dc, colorref(back)); SetDCBrushColor(dc, colorref(back)); Some(LRESULT(GetStockObject(DC_BRUSH).0 as isize)) }
}
fn cursor(id: PCWSTR) -> Option<LRESULT> { unsafe { SetCursor(LoadCursorW(None, id).ok()) }; Some(LRESULT(1)) }

// ───────────────────────── 메시지 처리 (Tab, 휠, 칸 밖 누르기) ─────────────────────────
type FormKeys = (isize, Option<Act>);
thread_local! {
    /// 창마다 Esc 로 할 일
    static FORMS: RefCell<Vec<FormKeys>> = RefCell::default();
    /// 키보드로 옮겨 다니기 시작하면 지금 부품을 테두리로 보여 줌
    static CUES: Cell<bool> = const { Cell::new(false) };
    /// 이 부품에 오는 키는 모두 여기서 멈춤 (단축키를 고르는 중)
    static SWALLOW: Cell<isize> = const { Cell::new(0) };
    /// 모래시계 커서
    pub static WAIT: Cell<bool> = const { Cell::new(false) };
}
pub fn add_form(h: HWND, esc: Option<Act>) { FORMS.with_borrow_mut(|f| f.push((h.0 as isize, esc))); }
pub fn remove_form(h: HWND) { let _gone = FORMS.with_borrow_mut(|f| f.extract_if(.., |x| x.0 == h.0 as isize).collect::<Vec<_>>()); }
fn is_ours(top: HWND) -> bool { FORMS.with_borrow(|f| f.iter().any(|x| x.0 == top.0 as isize)) }
fn types(h: HWND) -> bool { matches!(sys::class_name(h).as_str(), "Edit" | "ListBox" | "RICHEDIT50W") }

/// true 면 이 메시지는 여기서 처리함
fn before_dispatch(m: &MSG) -> bool {
    match m.message {
        WM_KEYFIRST..=WM_KEYLAST if SWALLOW.get() == m.hwnd.0 as isize && !m.hwnd.is_invalid() => return true,
        WM_LBUTTONDOWN | WM_RBUTTONDOWN => {
            // 글자 칸이 아닌 곳을 누르면 쓰기를 끝냄 (쓴 숫자도 그때 확정됨)
            let (now, top) = (focused(), root(m.hwnd));
            let pair = |h| h == now || h == parent_of(now);
            if !now.is_invalid() && is_ours(top) && (types(now) || sys::class_name(now) != "Button") && !types(m.hwnd) && !pair(m.hwnd) && now != top && root(now) == top { focus(top); }
            return false;
        }
        WM_MOUSEWHEEL => {
            let (x, y) = (lo(m.lParam), hi(m.lParam));
            let over = unsafe { WindowFromPoint(POINT { x, y }) };
            let now = focused();
            if over.is_invalid() || !is_ours(root(over)) { return false; }
            if types(now) && (over == now || over == parent_of(now)) && sys::class_name(now) == "Edit" { send(parent_of(now), WM_MOUSEWHEEL, m.wParam.0, m.lParam.0); return true; }
            if types(over) && sys::class_name(over) != "Edit" { return false; }
            let mut h = over;
            while !h.is_invalid() {
                if send(h, WM_SCROLL_BY, m.wParam.0, 0) == 1 { return true; }
                if h == root(h) { break; }
                h = parent_of(h);
            }
            return true;
        }
        WM_KEYDOWN => {}
        _ => return false,
    }
    let top = root(m.hwnd);
    let Some((_, esc)) = FORMS.with_borrow(|f| f.iter().find(|x| x.0 == top.0 as isize).cloned()) else { return false };
    let now = m.hwnd;   // 키 메시지는 포커스가 있는 칸으로 옴
    let on_button = sys::class_name(now) == "Button";
    let key = VIRTUAL_KEY(m.wParam.0 as u16);
    let (inside, back) = match key {
        VK_TAB if unsafe { GetKeyState(0x11) } >= 0 => (top, unsafe { GetKeyState(0x10) } < 0),
        VK_LEFT | VK_UP if on_button => (parent_of(now), true),
        VK_RIGHT | VK_DOWN if on_button => (parent_of(now), false),
        VK_ESCAPE => { if let Some(f) = &esc { f(); } return esc.is_some(); }
        _ => return false,
    };
    CUES.set(true);
    if let Ok(next) = unsafe { GetNextDlgTabItem(inside, (now != top).then_some(now), back) } { focus(next); redraw(next); }
    true
}
const WM_SCROLL_BY: u32 = WM_APP + 8;

fn dispatch(m: &MSG) {
    if guard("메시지", || before_dispatch(m)) == Some(true) { return; }
    unsafe { let _ = TranslateMessage(m); DispatchMessageW(m); }
}
/// done 이 true 가 될 때까지 메시지 처리
pub fn run(done: &Cell<bool>) {
    let mut m = MSG::default();
    while !done.get() {
        match unsafe { GetMessageW(&mut m, None, 0, 0) }.0 { 0 => { unsafe { PostQuitMessage(m.wParam.0 as i32) }; return; } -1 => return, _ => dispatch(&m) }
    }
}

// ───────────────────────── 부품의 바탕 ─────────────────────────
pub enum Class { Plain, Win(&'static str, WINDOW_STYLE) }

pub trait Node {
    fn b(&self) -> &Base;
    /// 폭이 width 일 때의 크기 (0: 알맞은 크기)
    fn measure(&self, width: i32) -> Size;
    fn arrange(&self) {}
    fn paint(&self, _c: &Canvas) {}
    fn msg(&self, _h: HWND, _m: u32, _w: WPARAM, _l: LPARAM) -> Option<LRESULT> { None }
    fn class(&self) -> Class { Class::Plain }
    /// 창이 생긴 뒤
    fn made(&self, _h: HWND) {}
    /// 누르는 부품: 눌렀을 때
    fn pressed(&self) {}
    fn on(&self) -> bool { false }
    fn stretches(&self) -> bool { false }
}

pub struct Base {
    h: Cell<HWND>, at: Cell<Rect>, pub margin: Cell<Pad>, pub pad: Cell<Pad>, pub bg: Cell<Color>, pub fg: Cell<Color>,
    text: RefCell<String>, pub face: RefCell<Rc<Face>>, pub name: RefCell<String>, on: Cell<bool>, shown: Cell<bool>, hover: Cell<bool>, down: Cell<bool>, press: bool,
    parent: RefCell<Option<Weak<dyn Node>>>, host: RefCell<Option<Act>>,
}
impl Base {
    pub fn new(text: &str, face: Rc<Face>, fg: Color, bg: Color) -> Base {
        Base { h: Cell::default(), at: Cell::default(), margin: Cell::default(), pad: Cell::default(), bg: Cell::new(bg), fg: Cell::new(fg), text: RefCell::new(text.into()), face: RefCell::new(face), name: RefCell::default(),
               on: Cell::new(true), shown: Cell::new(true), hover: Cell::default(), down: Cell::default(), press: false, parent: RefCell::default(), host: RefCell::default() }
    }
    fn press(text: &str, face: Rc<Face>) -> Base { Base { press: true, ..Base::new(text, face, theme::ink(), theme::surface()) } }
    pub fn h(&self) -> HWND { self.h.get() }
    pub fn rect(&self) -> Rect { self.at.get() }
    pub fn text(&self) -> String { self.text.borrow().clone() }
    pub fn redraw(&self) { redraw(self.h()); }
    pub fn is_on(&self) -> bool { self.on.get() }
    /// 바탕: 들어 있는 상자의 색
    fn behind(&self) -> Color { self.parent.borrow().as_ref().and_then(Weak::upgrade).map_or(self.bg.get(), |p| p.b().bg.get()) }
    fn set_text(&self, s: &str) { *self.text.borrow_mut() = s.into(); if !self.h().is_invalid() && self.name.borrow().is_empty() { set_text(self.h(), s); } self.redraw(); }
    pub fn enable(&self, on: bool) { if self.on.replace(on) != on && !self.h().is_invalid() { enable(self.h(), on); self.redraw(); } }
    pub fn show(&self, on: bool) { if self.shown.replace(on) != on && !self.h().is_invalid() { show(self.h(), on); } }
    pub fn shown(&self) -> bool { self.shown.get() }
    pub fn place(&self, r: Rect) {
        let r = Rect::new(r.x, r.y, r.w.max(0), r.h.max(0));
        if self.at.replace(r) != r && !self.h().is_invalid() { put(self.h(), r); }
    }
    fn title(&self) -> String { let n = self.name.borrow(); if n.is_empty() { self.text() } else { n.clone() } }
    /// 크기가 바뀐 부품이 있을 때 다시 놓을 일
    pub fn host(&self, f: impl Fn() + 'static) { *self.host.borrow_mut() = Some(Rc::new(f)); }
}

/// 진짜 창으로 만듦 (상자면 안의 것까지)
pub fn realize(n: &Rc<dyn Node>, parent: HWND) {
    let b = n.b();
    let weak = Rc::downgrade(n);
    let f: sys::Handler = Rc::new(move |h, m, w, l| weak.upgrade().and_then(|n| common(&n, h, m, w, l)));
    let style = WS_CHILD | WS_CLIPCHILDREN | WS_CLIPSIBLINGS | if b.shown.get() { WS_VISIBLE } else { WINDOW_STYLE(0) };
    let h = match n.class() {
        Class::Plain => sys::window(&b.title(), style, WS_EX_CONTROLPARENT, b.at.get(), Some(parent), f),
        Class::Win(c, s) => sys::control(c, &b.title(), style | s, parent, f),
    };
    b.h.set(h);
    if b.at.get() != Rect::default() { put(h, b.at.get()); }
    if !b.on.get() { enable(h, false); }
    n.made(h);
}

fn common(n: &Rc<dyn Node>, h: HWND, m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
    let b = n.b();
    if m == WM_DESTROY { forget(h); }
    if m == WM_NCDESTROY { b.h.set(HWND::default()); return None; }
    if m == WM_SETCURSOR && WAIT.get() { return cursor(IDC_WAIT); }
    if let Some(r) = n.msg(h, m, w, l) { return Some(r); }
    if let Some(r) = menu_msg(m, l).or_else(|| reflect(m, w, l)) { return Some(r); }
    if matches!(n.class(), Class::Win("LISTBOX", _)) { return None; }
    match m {
        WM_PAINT => return paint(h, |c| n.paint(c)),
        WM_ERASEBKGND => return Some(LRESULT(1)),
        _ => {}
    }
    if !b.press { return None; }
    match m {
        WM_SETCURSOR => return cursor(IDC_HAND),
        WM_MOUSEMOVE => if !b.hover.replace(true) {
            let _ = unsafe { TrackMouseEvent(&mut TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: h, dwHoverTime: 0 }) };
            redraw(h);
        },
        WM_MOUSELEAVE => { b.hover.set(false); redraw(h); }
        WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => { unsafe { SetCapture(h) }; b.down.set(true); }
        WM_LBUTTONUP => if b.down.replace(false) { let _ = unsafe { ReleaseCapture() }; if sys::client_rect(h).contains(lo(l), hi(l)) && enabled(h) { n.pressed(); } },
        WM_CAPTURECHANGED => b.down.set(false),
        WM_KEYDOWN if l.0 >> 30 & 1 == 0 && matches!(w.0, 0x20 | 0x0D) => n.pressed(),
        BM_CLICK => if enabled(h) { n.pressed() },
        WM_KEYDOWN | WM_KEYUP | WM_CHAR | WM_ENABLE | BM_SETCHECK | BM_SETSTATE | BM_SETSTYLE | WM_UPDATEUISTATE | WM_SETFOCUS | WM_KILLFOCUS => redraw(h),
        BM_GETCHECK => return Some(LRESULT(n.on() as isize)),
        BM_GETSTATE => return Some(LRESULT(n.on() as isize | (b.down.get() as isize) << 2 | ((focused() == h) as isize) << 3)),
        _ => return None,
    }
    Some(LRESULT(0))
}
pub fn reflect(m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
    if !matches!(m, WM_CTLCOLORLISTBOX) { return None; }
    let r = send(HWND(l.0 as *mut _), m + REFLECT, w.0, l.0);
    (r != 0).then_some(LRESULT(r))
}

// ───────────────────────── 자리 정하기 ─────────────────────────
thread_local! { static DEPTH: Cell<i32> = const { Cell::new(0) }; static GEN: Cell<u64> = const { Cell::new(1) }; }
/// 상자는 안의 것을 두세 번씩 재고 겹칠수록 곱해짐: 한 번 놓는 동안은 잰 크기를 기억함
pub fn pass(f: impl FnOnce()) {
    if DEPTH.get() == 0 { GEN.set(GEN.get() + 1); }
    DEPTH.set(DEPTH.get() + 1);
    f();
    DEPTH.set(DEPTH.get() - 1);
}
/// 크기가 바뀜: 그것을 받아 줄 수 있는 가장 작은 부분만 다시 놓음
pub fn request(b: &Base) {
    pass(|| {
        let parent = |b: &Base| b.parent.borrow().as_ref().and_then(Weak::upgrade);
        let Some(mut p) = parent(b) else { let f = b.host.borrow().clone(); if let Some(f) = f { f(); } return };
        let at = p.b().rect();
        if at.w > 0 && p.measure(at.w).1 == at.h { p.arrange(); p.b().redraw(); return; }
        loop {
            let f = p.b().host.borrow().clone();
            if let Some(f) = f { f(); return; }
            match parent(p.b()) { Some(up) => p = up, None => return }
        }
    });
}

#[derive(Clone, Copy, PartialEq)]
pub enum Edge { None, Card(Color), Top(Color) }
#[derive(Clone, Copy, PartialEq)]
enum Side { Top(bool), Left, Right, Fill }
#[derive(Clone)]
struct Item { n: Rc<dyn Node>, side: Side }
enum Kind { V, H, Cols(Vec<i32>) }

pub struct Bx { b: Base, me: Weak<Bx>, kind: Kind, items: RefCell<Vec<Item>>, edge: Cell<Edge>, known: RefCell<(u64, HashMap<i32, Size>)> }
fn bx(kind: Kind, bg: Color, pad: Pad, edge: Edge) -> Rc<Bx> {
    let b = Base::new("", font(10.0, false), theme::ink(), bg);
    b.pad.set(pad);
    Rc::new_cyclic(|me| Bx { b, me: me.clone(), kind, items: RefCell::default(), edge: Cell::new(edge), known: RefCell::default() })
}
pub fn vbox(bg: Color, pad: Pad) -> Rc<Bx> { bx(Kind::V, bg, pad, Edge::None) }
pub fn card(bg: Color, pad: Pad, line: Color) -> Rc<Bx> { bx(Kind::V, bg, pad, Edge::Card(line)) }
pub fn hbox(bg: Color, pad: Pad) -> Rc<Bx> { bx(Kind::H, bg, pad, Edge::None) }
/// 표의 한 줄: 정해진 폭의 칸들. 0 은 남는 폭, 음수는 오른쪽에 붙임
pub fn cols(bg: Color, pad: Pad, widths: &[i32], edge: Edge) -> Rc<Bx> { bx(Kind::Cols(widths.into()), bg, pad, edge) }

impl Bx {
    fn insert<T: Node + 'static>(&self, n: Rc<T>, side: Side, margin: Pad) -> Rc<T> {
        n.b().margin.set(margin);
        let me: Weak<dyn Node> = self.me.clone();
        *n.b().parent.borrow_mut() = Some(me);
        let d: Rc<dyn Node> = n.clone();
        self.items.borrow_mut().push(Item { n: d.clone(), side });
        if !self.b.h().is_invalid() { realize(&d, self.b.h()); }
        n
    }
    pub fn add<T: Node + 'static>(&self, n: Rc<T>, margin: Pad) -> Rc<T> { self.insert(n, Side::Top(true), margin) }
    /// 폭을 늘리지 않고 넣음
    pub fn add_natural<T: Node + 'static>(&self, n: Rc<T>, margin: Pad) -> Rc<T> { self.insert(n, Side::Top(false), margin) }
    pub fn left<T: Node + 'static>(&self, n: Rc<T>, margin: Pad) -> Rc<T> { self.insert(n, Side::Left, margin) }
    pub fn right<T: Node + 'static>(&self, n: Rc<T>, margin: Pad) -> Rc<T> { self.insert(n, Side::Right, margin) }
    pub fn fill<T: Node + 'static>(&self, n: Rc<T>, margin: Pad) -> Rc<T> { self.insert(n, Side::Fill, margin) }
    /// 표의 다음 칸에
    pub fn put<T: Node + 'static>(&self, n: Rc<T>) -> Rc<T> { self.insert(n, Side::Left, NO) }
    pub fn edge(&self, e: Edge) { self.edge.set(e); }
    pub fn clear(&self) { for i in self.items.take() { destroy(i.n.b().h()); } }

    fn list(&self) -> Vec<Item> { self.items.borrow().clone() }
    fn child_w(i: &Item, inner: i32) -> i32 {
        let m = i.n.b().margin.get().w();
        if i.side == Side::Top(false) { i.n.measure(0).0.min(inner - m) } else { inner - m }
    }
    fn cells(widths: &[i32], width: i32, pad: i32) -> Vec<i32> {
        let rest = width - pad - px(10.0) * (widths.len() as i32 - 1) - widths.iter().map(|w| px(w.abs() as f64)).sum::<i32>();
        widths.iter().map(|w| if *w == 0 { rest.max(1) } else { px(w.abs() as f64) }).collect()
    }
    fn width_in(n: &Rc<dyn Node>, cell: i32) -> i32 { if n.stretches() { cell } else { cell.min(n.measure(0).0) } }

    fn size(&self, width: i32) -> Size {
        let pad = self.b.pad.get();
        let inner = if width > 0 { width - pad.w() } else { 0 };
        let list = self.list();
        match &self.kind {
            Kind::V => {
                let (mut h, mut w) = (pad.h(), 0);
                for i in &list {
                    let (m, nat) = (i.n.b().margin.get(), i.n.measure(0).0);
                    let cw = if inner > 0 { Self::child_w(i, inner) } else { nat };
                    h += m.h() + i.n.measure(cw.max(1)).1;
                    w = w.max(nat + m.w());
                }
                (if width > 0 { width } else { w + pad.w() }, h)
            }
            Kind::H => {
                let fixed: i32 = list.iter().filter(|i| i.side != Side::Fill).map(|i| i.n.measure(0).0 + i.n.b().margin.get().w()).sum();
                let (mut h, mut w) = (0, fixed);
                for i in &list {
                    let (m, nat) = (i.n.b().margin.get(), i.n.measure(0).0);
                    let cw = if i.side == Side::Fill { w += nat + m.w(); if inner > 0 { (inner - fixed - m.w()).max(1) } else { nat } } else { nat };
                    h = h.max(i.n.measure(cw).1 + m.h());
                }
                (if width > 0 { width } else { w + pad.w() }, h + pad.h())
            }
            Kind::Cols(widths) => {
                let width = if width > 0 { width } else { widths.iter().map(|w| px(if *w == 0 { 120 } else { w.abs() } as f64)).sum::<i32>() + px(10.0) * (widths.len() as i32 - 1) + pad.w() };
                let cells = Self::cells(widths, width, pad.w());
                (width, pad.h() + list.iter().zip(&cells).map(|(i, c)| i.n.measure(Self::width_in(&i.n, *c)).1).max().unwrap_or(0))
            }
        }
    }
}
impl Node for Bx {
    fn b(&self) -> &Base { &self.b }
    fn stretches(&self) -> bool { true }
    fn made(&self, h: HWND) { for i in self.list() { realize(&i.n, h); } }
    fn measure(&self, width: i32) -> Size {
        if DEPTH.get() == 0 { return self.size(width); }
        let now = GEN.get();
        { let mut k = self.known.borrow_mut(); if k.0 != now { *k = (now, HashMap::new()); } if let Some(s) = k.1.get(&width) { return *s; } }
        let s = self.size(width);
        self.known.borrow_mut().1.insert(width, s);
        s
    }
    fn arrange(&self) {
        let (pad, at) = (self.b.pad.get(), self.b.rect());
        let list = self.list();
        let set = |i: &Item, x: i32, y: i32, w: i32, h: i32| { i.n.b().place(Rect::new(x, y, w, h)); i.n.arrange(); };
        match &self.kind {
            Kind::V => {
                let mut y = pad.t;
                for i in &list {
                    let (m, cw) = (i.n.b().margin.get(), Self::child_w(i, at.w - pad.w()).max(0));
                    let ch = i.n.measure(cw.max(1)).1;
                    set(i, pad.l + m.l, y + m.t, cw, ch);
                    y += m.h() + ch;
                }
            }
            Kind::H => {
                let (inner_h, mut x, mut xr) = (at.h - pad.h(), pad.l, at.w - pad.r);
                let put = |i: &Item, left: i32, w: i32| {
                    let (m, h) = (i.n.b().margin.get(), i.n.measure(w.max(1)).1);
                    set(i, left, pad.t + m.t + ((inner_h - m.h() - h) / 2).max(0), w.max(0), h);
                };
                for i in list.iter().filter(|i| i.side == Side::Left) {
                    let (w, m) = (i.n.measure(0).0, i.n.b().margin.get());
                    put(i, x + m.l, w);
                    x += w + m.w();
                }
                for i in list.iter().filter(|i| i.side == Side::Right) {
                    let (w, m) = (i.n.measure(0).0, i.n.b().margin.get());
                    xr -= m.r + w;
                    put(i, xr, w);
                    xr -= m.l;
                }
                for i in list.iter().filter(|i| i.side == Side::Fill) { let m = i.n.b().margin.get(); put(i, x + m.l, xr - x - m.w()); }
            }
            Kind::Cols(widths) => {
                let (cells, mut x, inner) = (Self::cells(widths, at.w, pad.w()), pad.l, at.h - pad.h());
                for (i, (cell, given)) in list.iter().zip(cells.iter().zip(widths)) {
                    let w = Self::width_in(&i.n, *cell);
                    let h = i.n.measure(w).1;
                    set(i, if *given < 0 { x + cell - w } else { x }, pad.t + ((inner - h) / 2).max(0), w, h);
                    x += cell + px(10.0);
                }
            }
        }
    }
    fn paint(&self, c: &Canvas) {
        match self.edge.get() {
            Edge::None => c.fill(c.r, self.b.bg.get()),
            Edge::Top(line) => { c.fill(c.r, self.b.bg.get()); c.fill(Rect::new(0, 0, c.r.w, 1), line); }
            Edge::Card(line) => {
                c.fill(c.r, self.b.behind());
                let (g, s) = (c.g(), c.rounded(px(14.0)));
                g.fill(&s, self.b.bg.get());
                if line != self.b.bg.get() { g.stroke(&s, &gfx::pen(line, 1.0)); }
            }
        }
    }
}

// ───────────────────────── 스크롤 ─────────────────────────
struct Bar { b: Base, max: Cell<i32>, page: Cell<i32>, value: Cell<i32>, grab: Cell<Option<i32>>, moved: RefCell<Option<Rc<dyn Fn(i32)>>> }
impl Bar {
    fn thumb(&self) -> Rect {
        let at = self.b.rect();
        let h = (at.h as i64 * self.page.get() as i64 / self.max.get().max(1) as i64).max(px(30.0) as i64) as i32;
        let y = (at.h - h) as i64 * self.value.get() as i64 / (self.max.get() - self.page.get()).max(1) as i64;
        Rect::new(px(1.0), y as i32, at.w - px(2.0), h)
    }
    fn to(&self, v: i32) {
        let v = v.min(self.max.get() - self.page.get()).max(0);
        if self.value.replace(v) == v { return; }
        self.b.redraw();
        let f = self.moved.borrow().clone();
        if let Some(f) = f { f(v); }
    }
}
impl Node for Bar {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (px(8.0), 0) }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.behind());
        let t = self.thumb();
        c.g().round(Box4::int(t.x, t.y, t.w, t.h), (c.r.w / 2) as f32, if self.b.hover.get() || self.grab.get().is_some() { theme::faint() } else { theme::disabled() });
    }
    fn msg(&self, h: HWND, m: u32, _w: WPARAM, l: LPARAM) -> Option<LRESULT> {
        let y = hi(l);
        match m {
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                let t = self.thumb();
                if y >= t.y && y < t.bottom() { self.grab.set(Some(y - t.y)); unsafe { SetCapture(h) }; } else { self.to(self.value.get() + if y < t.y { -self.page.get() } else { self.page.get() }); }
            }
            WM_MOUSEMOVE => {
                if !self.b.hover.replace(true) {
                    let _ = unsafe { TrackMouseEvent(&mut TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: h, dwHoverTime: 0 }) };
                    redraw(h);
                }
                if let Some(g) = self.grab.get() { self.to(((y - g) as i64 * (self.max.get() - self.page.get()).max(1) as i64 / (self.b.rect().h - self.thumb().h).max(1) as i64) as i32); }
            }
            WM_MOUSELEAVE => { self.b.hover.set(false); redraw(h); }
            WM_LBUTTONUP => { let _ = unsafe { ReleaseCapture() }; }
            WM_CAPTURECHANGED => { self.grab.set(None); redraw(h); }
            _ => return None,
        }
        Some(LRESULT(0))
    }
}

/// 위아래로 움직이는 칸. 막대는 필요할 때만 보임
pub struct Scroll { b: Base, pub content: Rc<Bx>, bar: Rc<Bar>, offset: Cell<i32> }
impl Scroll {
    pub fn new(bg: Color, pad: Pad) -> Rc<Scroll> {
        let bar = Rc::new(Bar { b: Base::new("", font(10.0, false), 0, bg), max: Cell::new(1), page: Cell::new(1), value: Cell::default(), grab: Cell::default(), moved: RefCell::default() });
        bar.b.shown.set(false);
        let s = Rc::new(Scroll { b: Base::new("", font(10.0, false), 0, bg), content: vbox(bg, pad), bar, offset: Cell::default() });
        let (a, b, d) = (Rc::downgrade(&s), Rc::downgrade(&s), Rc::downgrade(&s));
        *s.bar.moved.borrow_mut() = Some(Rc::new(move |v| if let Some(s) = a.upgrade() { s.go(v); }));
        s.content.b.host(move || if let Some(s) = b.upgrade() { s.relayout(); });
        let up: Weak<dyn Node> = d;
        *s.bar.b.parent.borrow_mut() = Some(up);
        s
    }
    fn go(&self, v: i32) {
        self.offset.set(v);
        let (b, r) = (&self.content.b, self.content.b.rect());
        b.at.set(Rect { y: -v, ..r });
        if !b.h().is_invalid() { let _ = unsafe { SetWindowPos(b.h(), None, r.x, -v, 0, 0, SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE) }; }
        self.bar.value.set(v);
        self.bar.b.redraw();
    }
    pub fn relayout(&self) {
        let at = self.b.rect();
        if at.w <= 0 || at.h <= 0 { return; }
        pass(|| {
            let (bw, c) = (px(8.0), &self.content);
            let (mut w, mut h) = (at.w, c.measure(at.w).1);
            let mut need = h > at.h;
            if need {
                w = at.w - bw - px(2.0);
                h = c.measure(w).1;
                need = h > at.h;
                if !need { w = at.w; h = c.measure(w).1; }
            }
            self.offset.set(self.offset.get().min(h - at.h).max(0));
            let ch = c.b.h();
            // 부품 100개를 옮기는 동안 하나씩 그리지 않고, 다 옮긴 뒤 한 번만 그림
            if !ch.is_invalid() { send(ch, WM_SETREDRAW, 0, 0); }
            c.b.place(Rect::new(0, -self.offset.get(), w, h));
            guard("배치", || c.arrange());
            if !ch.is_invalid() { send(ch, WM_SETREDRAW, 1, 0); }
            self.bar.b.show(need);
            if need {
                self.bar.b.place(Rect::new(at.w - bw, 0, bw, at.h));
                self.bar.max.set(h);
                self.bar.page.set(at.h);
                self.bar.value.set(self.offset.get());
                self.bar.b.redraw();
            }
            self.b.redraw();
            redraw_all(ch);
        });
    }
    pub fn by(&self, d: i32) {
        if !self.bar.b.shown() { return; }
        let v = (self.offset.get() + d).min(self.content.b.rect().h - self.b.rect().h).max(0);
        if v != self.offset.get() { self.go(v); }
    }
    pub fn offset(&self) -> i32 { self.offset.get() }
    pub fn top(&self) { self.go(0); }
}
impl Node for Scroll {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, w: i32) -> Size { (w, 0) }
    fn made(&self, h: HWND) { let c: Rc<dyn Node> = self.content.clone(); realize(&c, h); let b: Rc<dyn Node> = self.bar.clone(); realize(&b, h); }
    fn paint(&self, c: &Canvas) { c.fill(c.r, self.b.bg.get()); }
    fn msg(&self, _h: HWND, m: u32, w: WPARAM, _l: LPARAM) -> Option<LRESULT> {
        if m != WM_SCROLL_BY { return None; }
        let d = (w.0 >> 16 & 0xFFFF) as i16 as i32;
        self.by(-d / 120 * px(60.0) + if d % 120 != 0 { -d.signum() * px(20.0) } else { 0 });
        Some(LRESULT(1))
    }
}

// ───────────────────────── 글 ─────────────────────────
/// 한 줄 또는 줄을 바꾸는 글. radius 가 있으면 둥근 바탕
pub struct Txt { b: Base, wrap: bool, pub min_w: Cell<i32>, pub radius: Cell<i32>, pub to_right: Cell<bool> }
pub fn txt(text: &str, pt: f64, bold: bool, fg: Color, bg: Color) -> Rc<Txt> { Txt::new(text, pt, bold, fg, bg, false) }
pub fn wrapped(text: &str, pt: f64, bold: bool, fg: Color, bg: Color) -> Rc<Txt> { Txt::new(text, pt, bold, fg, bg, true) }
impl Txt {
    fn new(text: &str, pt: f64, bold: bool, fg: Color, bg: Color, wrap: bool) -> Rc<Txt> { Rc::new(Txt { b: Base::new(text, font(pt, bold), fg, bg), wrap, min_w: Cell::default(), radius: Cell::default(), to_right: Cell::default() }) }
    pub fn set(&self, text: &str, fg: Color) {
        let same = *self.b.text.borrow() == text;
        if same && self.b.fg.get() == fg { return; }
        let at = self.b.rect();
        let size = || self.measure(if self.wrap { at.w } else { 0 });
        let before = size();
        self.b.fg.set(fg);
        if same { self.b.redraw(); return; }
        self.b.set_text(text);
        if at.w > 0 { let after = size(); if after != before || !self.wrap && after.0 != at.w { request(&self.b); } }
    }
    fn how(&self) -> DRAW_TEXT_FORMAT { if self.wrap { WRAP } else if self.to_right.get() { RIGHT } else { ONE } }
}
impl Node for Txt {
    fn b(&self) -> &Base { &self.b }
    fn stretches(&self) -> bool { true }
    fn class(&self) -> Class { Class::Win("STATIC", WINDOW_STYLE(0x8D /*SS_OWNERDRAW | SS_NOPREFIX*/)) }
    fn measure(&self, width: i32) -> Size {
        let (f, pad, t) = (self.b.face.borrow(), self.b.pad.get(), self.b.text.borrow());
        let t = if t.is_empty() { " " } else { t.as_str() };
        if self.wrap && width > 0 { return (width, measure(&f, t, (width - pad.w()).max(1)).1 + pad.h()); }
        let s = measure(&f, t, 0);
        ((if self.wrap { s.0.min(px(560.0)) } else { s.0 } + pad.w()).max(self.min_w.get()), s.1 + pad.h())
    }
    fn paint(&self, c: &Canvas) {
        let (b, pad) = (&self.b, self.b.pad.get());
        if self.radius.get() > 0 { c.fill(c.r, b.behind()); c.g().fill(&c.rounded(self.radius.get()), b.bg.get()); } else { c.fill(c.r, b.bg.get()); }
        c.text(&b.text.borrow(), &b.face.borrow(), Rect::new(pad.l, pad.t, c.r.w - pad.w(), c.r.h - pad.h()), if b.is_on() { b.fg.get() } else { theme::disabled() }, self.how());
    }
}

// ───────────────────────── 누르는 것 ─────────────────────────
#[derive(Clone, Copy, PartialEq)]
pub enum Look { Primary, Remove, Line, Secondary, Soft, Ghost }
pub struct Btn { b: Base, look: Cell<Look>, over: Option<Color>, pub click: RefCell<Option<Act>> }
pub fn btn(text: &str, look: Look, pt: f64, padx: f64, pady: f64, click: impl Fn() + 'static) -> Rc<Btn> { Btn::new(text, look, font(pt, false), padx, pady, None, Some(Rc::new(click))) }
impl Btn {
    /// over: 테두리 없는 버튼이 놓이는 바탕색
    pub fn new(text: &str, look: Look, face: Rc<Face>, padx: f64, pady: f64, over: Option<Color>, click: Option<Act>) -> Rc<Btn> {
        let b = Base::press(text, face);
        b.pad.set(p(padx, pady, padx, pady));
        Rc::new(Btn { b, look: Cell::new(look), over, click: RefCell::new(click) })
    }
    pub fn named(self: Rc<Self>, name: &str) -> Rc<Self> { *self.b.name.borrow_mut() = name.into(); self }
    pub fn set(&self, text: &str) { if *self.b.text.borrow() != text { self.b.set_text(text); request(&self.b); } }
}
impl Node for Btn {
    fn b(&self) -> &Base { &self.b }
    fn class(&self) -> Class { Class::Win("BUTTON", WS_TABSTOP) }
    fn measure(&self, _: i32) -> Size { let (s, pad) = (measure(&self.b.face.borrow(), &self.b.text.borrow(), 0), self.b.pad.get()); (s.0 + pad.w(), s.1 + pad.h()) }
    fn pressed(&self) { let f = self.click.borrow().clone(); if let Some(f) = f { f(); } }
    fn paint(&self, c: &Canvas) {
        let (on, flat) = (self.b.is_on(), self.over.unwrap_or(theme::surface()));
        let (bg, fg, hot) = match self.look.get() {
            Look::Primary => (theme::accent(), theme::on_accent(), theme::accent_hover()),
            Look::Remove => (flat, theme::muted(), theme::remove_hover()),
            Look::Line => (theme::field(), theme::ink(), theme::fill_hover()),
            Look::Secondary => (theme::fill(), theme::ink(), theme::fill_hover()),
            Look::Soft => (theme::accent_soft(), theme::accent(), theme::accent_soft_hover()),
            Look::Ghost => (flat, theme::accent(), theme::fill()),
        };
        c.fill(c.r, self.b.behind());
        let (g, s) = (c.g(), c.rounded(px(8.0)));
        g.fill(&s, if !on { alpha(120, bg) } else if self.b.hover.get() { hot } else { bg });
        if self.look.get() == Look::Line { g.stroke(&s, &gfx::pen(theme::box_line(), 1.0)); }
        c.ring(self.b.h());
        c.text(&self.b.text.borrow(), &self.b.face.borrow(), c.r, if on { fg } else { theme::disabled() }, DT_SINGLELINE | DT_NOPREFIX | DT_CENTER | DT_VCENTER);
    }
}

/// 켜고 끄는 스위치
pub struct Check { b: Base, on: Cell<bool>, size: i32, pub changed: RefCell<Option<Rc<dyn Fn(bool)>>> }
pub fn check(name: &str, on: bool, size: i32, changed: impl Fn(bool) + 'static) -> Rc<Check> {
    let b = Base::press("", font(10.0, false));
    *b.name.borrow_mut() = name.into();
    Rc::new(Check { b, on: Cell::new(on), size: px(size as f64 * 1.3), changed: RefCell::new(Some(Rc::new(changed))) })
}
impl Check {
    fn w(&self) -> i32 { (self.size as f64 * 1.65).round_ties_even() as i32 }
    pub fn checked(&self) -> bool { self.on.get() }
    /// 다른 곳에서 바뀐 상태를 보여 주기만 함
    pub fn set(&self, on: bool) { if self.on.replace(on) != on { self.b.redraw(); if !self.b.h().is_invalid() { unsafe { NotifyWinEvent(EVENT_OBJECT_STATECHANGE, self.b.h(), OBJID_CLIENT.0, 0) }; } } }
}
impl Node for Check {
    fn b(&self) -> &Base { &self.b }
    fn class(&self) -> Class { Class::Win("BUTTON", WS_TABSTOP | WINDOW_STYLE(BS_CHECKBOX as u32)) }
    fn measure(&self, _: i32) -> Size { (self.w(), self.size.max(self.b.face.borrow().height) + px(4.0)) }
    fn on(&self) -> bool { self.on.get() }
    fn pressed(&self) { self.set(!self.on.get()); let f = self.changed.borrow().clone(); if let Some(f) = f { f(self.on.get()); } }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.behind());
        let (g, s, on, live) = (c.g(), self.size, self.on.get(), self.b.is_on());
        let (x, y, w) = (0, (c.r.h - s) / 2, self.w() - 1);
        let track = if on { theme::level() } else { theme::faint() };
        g.round(Box4::int(x, y, w, s - 1), (s / 2) as f32, if live { track } else { alpha(110, track) });
        let pad = (s / 14).max(2);
        let knob = s - 1 - pad * 2;
        let (kx, ky) = (if on { w - pad - knob } else { pad }, y + pad);
        g.ellipse(Box4::int(kx, ky + (s / 20).max(1), knob, knob), 0x28000000);
        g.ellipse(Box4::int(kx, ky, knob, knob), if live { gfx::WHITE } else { rgb(0xF7F7F7) });
        c.ring(self.b.h());
    }
}

/// 왼쪽 메뉴의 한 줄
pub struct Nav { b: Base, icon: usize, selected: Cell<bool>, off: Cell<bool>, click: Act }
type Lines = &'static [&'static [(f32, f32)]];
const ICONS: [Lines; 6] = [
    &[&[(3., 9.), (10., 3.), (17., 9.), (17., 17.), (12., 17.), (12., 12.), (8., 12.), (8., 17.), (3., 17.), (3., 9.)]],
    &[&[(4., 4.), (16., 4.), (16., 13.), (9.5, 13.), (6., 16.), (6., 13.), (4., 13.), (4., 4.)]],
    &[&[(5., 3.), (5., 17.)], &[(10., 3.), (10., 17.)], &[(15., 3.), (15., 17.)], &[(3., 12.), (7., 12.)], &[(8., 7.), (12., 7.)], &[(13., 11.), (17., 11.)]],
    &[&[(10., 6.), (10., 10.), (13., 12.)]],
    &[&[(3., 6.), (17., 6.), (17., 15.), (3., 15.), (3., 6.)], &[(7., 12.), (13., 12.)], &[(6., 9.), (6.1, 9.)], &[(10., 9.), (10.1, 9.)], &[(14., 9.), (14.1, 9.)]],
    &[&[(3., 6.), (11., 6.)], &[(15., 6.), (17., 6.)], &[(3., 14.), (5., 14.)], &[(9., 14.), (17., 14.)], &[(13., 4.), (13., 8.)], &[(7., 12.), (7., 16.)]],
];
impl Nav {
    pub fn new(text: &str, icon: usize, click: impl Fn() + 'static) -> Rc<Nav> {
        let b = Base::press(text, font(10.5, false));
        b.bg.set(theme::side());
        Rc::new(Nav { b, icon, selected: Cell::default(), off: Cell::default(), click: Rc::new(click) })
    }
    pub fn set(&self, selected: bool, off: bool) {
        self.selected.set(selected);
        self.off.set(off);
        if !self.b.h().is_invalid() { describe(self.b.h(), None, &(self.b.text() + if off { " (꺼짐)" } else { "" }), None); }
        self.b.redraw();
    }
}
impl Node for Nav {
    fn b(&self) -> &Base { &self.b }
    fn class(&self) -> Class { Class::Win("BUTTON", WS_TABSTOP | WINDOW_STYLE(BS_RADIOBUTTON as u32)) }
    fn made(&self, h: HWND) { describe(h, Some(ROLE_SYSTEM_PAGETAB), "", None); }
    fn measure(&self, w: i32) -> Size { (if w > 0 { w } else { px(188.0) }, px(42.0)) }
    fn on(&self) -> bool { self.selected.get() }
    fn pressed(&self) { (self.click)(); }
    fn paint(&self, c: &Canvas) {
        let (sel, t) = (self.selected.get(), self.b.text.borrow());
        c.fill(c.r, self.b.bg.get());
        let g = c.g();
        if sel || self.b.hover.get() { g.fill(&c.rounded(px(10.0)), if sel { theme::track() } else { theme::bg() }); }
        let (fg, s) = (if sel { theme::ink() } else { theme::muted() }, px(20.0) as f32 / 20.0);
        g.scoped((px(12.0) as f32, (c.r.h as f32 - 20.0 * s) / 2.0), (s, s), || {
            let pen = gfx::pen(fg, 1.7).round_ends();
            for l in ICONS[self.icon] { g.lines(&pen, l); }
            if self.icon == 3 { g.circle(Box4::new(3.0, 3.0, 14.0, 14.0), &pen); }
        });
        c.text(&t, &font(10.5, sel), Rect::new(px(42.0), 0, c.r.w - px(42.0), c.r.h), fg, ONE);
        if self.off.get() { c.text("꺼짐", &font(9.0, false), Rect::new(0, 0, c.r.w - px(8.0), c.r.h), theme::muted(), RIGHT); }
        c.ring(self.b.h());
    }
}

/// 하나만 고르는 줄. 화살표 키로도 옮김
pub struct Segments { b: Base, names: Vec<&'static str>, index: Cell<usize>, picked: Box<dyn Fn(usize)> }
impl Segments {
    pub fn new(label: &str, names: &[&'static str], index: usize, picked: impl Fn(usize) + 'static) -> Rc<Segments> {
        Rc::new(Segments { b: Base::new(label, font(10.0, false), theme::ink(), theme::surface()), names: names.into(), index: Cell::new(index), picked: Box::new(picked) })
    }
    fn widths(&self) -> Vec<i32> { self.names.iter().map(|n| measure(&font(10.0, true), n, 0).0 + px(20.0)).collect() }
    /// 칸마다 오른쪽 끝. 남는 폭은 나눠 가짐
    fn edges(&self) -> Vec<i32> {
        let (w, mut x) = (self.widths(), 0);
        let (n, spare) = (w.len() as i32, (self.b.rect().w - 1 - w.iter().sum::<i32>()).max(0));
        w.iter().enumerate().map(|(i, v)| { x += v + spare / n + ((i as i32) < spare % n) as i32; x }).collect()
    }
    fn pick(&self, i: usize) {
        if i >= self.names.len() || self.index.replace(i) == i { return; }
        self.b.redraw();
        describe(self.b.h(), None, "", Some(self.names[i]));
        value_changed(self.b.h());
        (self.picked)(i);
    }
}
impl Node for Segments {
    fn b(&self) -> &Base { &self.b }
    fn class(&self) -> Class { Class::Plain }
    fn made(&self, h: HWND) {
        unsafe { SetWindowLongPtrW(h, GWL_STYLE, GetWindowLongPtrW(h, GWL_STYLE) | WS_TABSTOP.0 as isize); SetWindowLongPtrW(h, GWL_EXSTYLE, 0) };
        describe(h, Some(ROLE_SYSTEM_LIST), &self.b.text(), Some(self.names[self.index.get()]));
    }
    fn measure(&self, w: i32) -> Size { (if w > 0 { w } else { self.widths().iter().sum::<i32>() + 1 }, self.b.face.borrow().height + px(12.0)) }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.behind());
        let (g, e, now, on, m) = (c.g(), self.edges(), self.index.get(), self.b.is_on(), px(2.0));
        g.fill(&c.rounded(px(6.0)), theme::fill());
        let l = if now == 0 { 0 } else { e[now - 1] };
        g.round(Box4::int(l + m, m, e[now] - l - 1 - 2 * m, c.r.h - 1 - 2 * m), px(6.0) as f32, if on { theme::level() } else { theme::track() });
        for (i, n) in self.names.iter().enumerate() {
            let l = if i == 0 { 0 } else { e[i - 1] };
            c.text(n, &font(10.0, i == now), Rect::new(l, 0, e[i] - l, c.r.h), if !on { theme::disabled() } else if i == now { theme::on_level() } else { theme::ink() }, DT_SINGLELINE | DT_NOPREFIX | DT_CENTER | DT_VCENTER);
        }
        c.ring(self.b.h());
    }
    fn msg(&self, h: HWND, m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
        match m {
            WM_SETCURSOR => return cursor(IDC_HAND),
            WM_SETFOCUS | WM_KILLFOCUS | WM_ENABLE => redraw(h),
            WM_LBUTTONUP if sys::client_rect(h).contains(lo(l), hi(l)) => if let Some(i) = self.edges().iter().position(|x| lo(l) < *x) { self.pick(i); },
            WM_KEYDOWN if w.0 == 0x25 => self.pick(self.index.get().saturating_sub(1)),
            WM_KEYDOWN if w.0 == 0x27 => self.pick(self.index.get() + 1),
            _ => return None,
        }
        Some(LRESULT(0))
    }
}

// ───────────────────────── 그림과 막대 ─────────────────────────
/// "그래서": 들리는 앱에서 줄어드는 앱으로
pub struct Sign { b: Base }
impl Sign {
    pub fn new(bg: Color) -> Rc<Sign> { Rc::new(Sign { b: Base::new("그래서 줄어드는 앱", font(10.0, false), theme::faint(), bg) }) }
    pub fn set(&self, on: bool) { let c = if on { theme::level() } else { theme::faint() }; if self.b.fg.replace(c) != c { self.b.redraw(); } }
}
impl Node for Sign {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (px(64.0), px(32.0)) }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.bg.get());
        let (g, s, y) = (c.g(), px(100.0) as f32 / 100.0, c.r.h as f32 / 2.0);
        let (x, pen) = ((c.r.w as f32 - 44.0 * s) / 2.0, gfx::pen(self.b.fg.get(), 3.0 * s).round_ends());
        g.lines(&pen, &[(x, y), (x + 44.0 * s, y)]);
        g.lines(&pen, &[(x + 33.0 * s, y - 11.0 * s), (x + 44.0 * s, y), (x + 33.0 * s, y + 11.0 * s)]);
    }
}

pub struct Dot { b: Base }
impl Node for Dot {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (px(10.0), px(10.0)) }
    fn paint(&self, c: &Canvas) { c.fill(c.r, self.b.bg.get()); c.g().ellipse(Box4::int(0, 0, c.r.w - 1, c.r.h - 1), self.b.fg.get()); }
}

/// 지금 무엇을 하는지 한 줄로, 색으로도 보여 줌
pub struct Strip { pub bx: Rc<Bx>, dot: Rc<Dot>, text: Rc<Txt>, kind: Cell<i32> }
impl Strip {
    pub fn new(side: f64) -> Strip {
        let bx = hbox(theme::fill(), p(side, 9.0, side, 10.0));
        let dot = bx.left(Rc::new(Dot { b: Base::new("", font(10.0, false), theme::faint(), theme::fill()) }), NO);
        let text = bx.fill(wrapped(" ", 10.5, true, theme::ink(), theme::fill()), p(10.0, 0.0, 0.0, 0.0));
        Strip { bx, dot, text, kind: Cell::new(-1) }
    }
    /// 0: 꺼짐, 1: 켜짐, 2: 지금 줄이는 중
    pub fn set(&self, line: &str, now: i32) {
        self.text.set(line, theme::ink());
        if self.kind.replace(now) == now { return; }
        let bg = if now == 0 { theme::fill() } else { theme::accent_soft() };
        for b in [&self.bx.b, &self.dot.b, &self.text.b] { b.bg.set(bg); b.redraw(); }
        self.dot.b.fg.set(if now == 0 { theme::faint() } else { theme::accent() });
    }
}

const FLOOR: f64 = crate::config::METER_FLOOR_DB;
/// −60…0 dB. 남은 소리는 꽉 찬 색, 줄인 만큼은 빗금, 키운 만큼은 초록, 세로선은 기준이나 목표.
/// change 가 있으면 그 값을 끌어서(또는 화살표 키로) 바꾸는 손잡이가 되고 아래에 가는 막대가 붙음
pub struct Level { b: Base, height: i32, heard: Cell<f64>, left: Cell<f64>, value: Cell<f64>, handle: bool, change: Option<Box<dyn Fn(f64)>>, drag: Cell<bool>, fill: Cell<Color>, mark: Color }
impl Level {
    fn new(name: &str, bg: Color, height: f64, value: Option<f64>, mark: Color, change: Option<Box<dyn Fn(f64)>>) -> Rc<Level> {
        Rc::new(Level { b: Base::new(name, font(10.0, false), theme::ink(), bg), height: px(height), heard: Cell::new(FLOOR), left: Cell::new(FLOOR), value: Cell::new(value.unwrap_or(0.0)), handle: value.is_some(), change, drag: Cell::default(), fill: Cell::new(theme::ink()), mark })
    }
    pub fn meter(name: &str, bg: Color, height: f64, mark: Option<f64>, color: Color) -> Rc<Level> { Self::new(name, bg, height, mark, color, None) }
    pub fn slider(name: &str, bg: Color, value: f64, change: impl Fn(f64) + 'static) -> Rc<Level> { Self::new(name, bg, 34.0, Some(value), theme::level(), Some(Box::new(change))) }
    pub fn fill(&self, c: Color) { if self.fill.replace(c) != c { self.b.redraw(); } }
    pub fn set(&self, v: f64) {
        let v = v.round_ties_even().clamp(FLOOR, 0.0);
        if v == self.value.replace(v) { return; }
        self.b.redraw();
        if let Some(f) = &self.change { describe(self.b.h(), None, "", Some(&format!("{v:.0}"))); value_changed(self.b.h()); f(v); }
    }
    /// 바꾸기 전에 들린 크기와 바꾼 뒤 남은 크기
    pub fn show(&self, heard: f64, left: f64) {
        let (h0, l0) = (self.heard.get(), self.left.get());
        if (heard - h0).abs() < 0.4 && (left - l0).abs() < 0.4 { return; }
        let (a, b) = (self.x(h0.min(l0)), self.x(h0.max(l0)));
        self.heard.set(heard);
        self.left.set(left);
        let (c, d) = (self.x(heard.min(left)), self.x(heard.max(left)));
        // 바뀐 곳만 새로 그림
        let (mut from, mut to) = (if a != c { a.min(c) } else { b.min(d) }, if b != d { b.max(d) } else { a.max(c) });
        if (l0 > h0) != (left > heard) { (from, to) = (a.min(c), b.max(d)); }
        let h = self.b.h();
        if !h.is_invalid() { let _ = unsafe { InvalidateRect(Some(h), Some(&to_rect(Rect::new(from - 2, 0, to - from + 4, self.b.rect().h))), false) }; }
    }
    fn pad(&self) -> i32 { if self.change.is_some() { px(8.0) } else { 0 } }
    fn x(&self, db: f64) -> i32 { let p = self.pad(); p + (((db - FLOOR) / -FLOOR).clamp(0.0, 1.0) * (self.b.rect().w - 2 * p) as f64).round_ties_even() as i32 }
    fn dim(&self, c: Color) -> Color {
        if self.b.is_on() { return c; }
        let (b, f) = (self.b.bg.get(), |c: Color, s: u32| c >> s & 255);
        rgb([16, 8, 0].iter().fold(0, |n, s| n << 8 | (f(c, *s) * 2 + f(b, *s) * 3) / 5))
    }
    fn strip(&self, g: &G, from: i32, to: i32, y: i32, h: i32, c: Color) { if to > from { g.round(Box4::int(from, y, to - from, h), (h / 2) as f32, self.dim(c)); } }
    fn mouse(&self, x: i32) { let p = self.pad(); self.set(FLOOR + (x - p) as f64 / (self.b.rect().w - 2 * p).max(1) as f64 * -FLOOR); }
}
impl Node for Level {
    fn b(&self) -> &Base { &self.b }
    fn stretches(&self) -> bool { true }
    fn measure(&self, w: i32) -> Size { (if w > 0 { w } else { px(120.0) }, self.height) }
    fn made(&self, h: HWND) {
        if self.change.is_some() { unsafe { SetWindowLongPtrW(h, GWL_STYLE, GetWindowLongPtrW(h, GWL_STYLE) | WS_TABSTOP.0 as isize); SetWindowLongPtrW(h, GWL_EXSTYLE, 0) }; }
        let v = format!("{:.0}", self.value.get());
        describe(h, Some(if self.change.is_some() { ROLE_SYSTEM_SLIDER } else { ROLE_SYSTEM_PROGRESSBAR }), &self.b.text(), self.change.is_some().then_some(v.as_str()));
    }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.bg.get());
        let (g, heard, left, w, pad) = (c.g(), self.heard.get(), self.left.get(), c.r.w, self.pad());
        let (lo, hi) = (self.x(heard.min(left)), self.x(heard.max(left)));
        if self.change.is_some() {
            let (k, th, at, mh) = (px(16.0), px(6.0), self.x(self.value.get()), px(4.0));
            let ty = c.r.h / 2 - px(3.0) - th / 2;
            let my = ty + th + px(8.0);
            self.strip(&g, pad, w - pad, ty, th, theme::track());
            self.strip(&g, pad, at, ty, th, theme::level());
            self.strip(&g, pad, w - pad, my, mh, theme::track());
            self.strip(&g, pad, hi, my, mh, if left > heard { theme::level() } else { theme::faint() });
            self.strip(&g, pad, lo, my, mh, theme::muted());
            g.ellipse(Box4::int(at - k / 2, ty + th / 2 - k / 2, k, k), self.dim(theme::level()));
        } else if w > 0 {
            let h = c.r.h.min(px(14.0));
            let y = (c.r.h - h) / 2;
            let s = Shape::rounded(Box4::int(0, y, w, h), (h / 2) as f32);
            g.fill(&s, self.dim(theme::track()));
            g.clip(&s, None);
            g.rect(Box4::int(0, y, lo, h), self.dim(self.fill.get()));
            if left > heard { g.rect(Box4::int(lo, y, hi - lo, h), self.dim(theme::level())); }
            else if hi > lo {
                g.clip(&s, Some(Box4::int(lo, y, hi - lo, h)));
                let pen = gfx::pen(self.dim(theme::faint()), px(2.0) as f32);
                let mut x = -h;
                while x < hi + h { g.lines(&pen, &[(x as f32, (y + h) as f32), ((x + h) as f32, y as f32)]); x += px(7.0); }
                g.clip(&s, None);
            }
            if self.handle {
                // 양쪽에 틈: 키운 부분의 초록 위에서도 초록 선이 보이게
                let (at, gap) = ((self.x(self.value.get()) - px(1.0)).min(w - px(3.0)).max(0), px(1.5).max(1));
                g.rect(Box4::int(at - gap, y, px(3.0) + 2 * gap, h), self.b.bg.get());
                g.rect(Box4::int(at, y, px(3.0), h), self.dim(self.mark));
            }
            g.unclip();
        }
        if self.change.is_some() { c.ring(self.b.h()); }
    }
    fn msg(&self, h: HWND, m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
        self.change.as_ref()?;
        match m {
            WM_SETCURSOR => return cursor(IDC_SIZEWE),
            WM_SETFOCUS | WM_KILLFOCUS | WM_ENABLE => redraw(h),
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                focus(h);
                unsafe { SetCapture(h) };
                self.drag.set(true);
                if (lo(l) - self.x(self.value.get())).abs() > px(8.0) { self.mouse(lo(l)); }   // 손잡이를 누르기만 하면 안 움직임
            }
            WM_MOUSEMOVE if self.drag.get() => self.mouse(lo(l)),
            WM_LBUTTONUP => { let _ = unsafe { ReleaseCapture() }; }
            WM_CAPTURECHANGED => self.drag.set(false),
            WM_KEYDOWN => {
                let d = match w.0 { 0x25 | 0x28 => -1.0, 0x27 | 0x26 => 1.0, 0x22 => -5.0, 0x21 => 5.0, 0x24 => -60.0, 0x23 => 60.0, _ => return None };
                self.set(self.value.get() + d);
            }
            _ => return None,
        }
        Some(LRESULT(0))
    }
}

/// 앱의 아이콘, 또는 직접 그린 것 (마이크, 그 밖의 앱, 켜져 있지 않은 앱)
pub struct AppIcon { b: Base, app: Option<String>, size: i32, image: RefCell<Option<Rc<Image>>> }
impl AppIcon {
    pub fn new(app: Option<&str>, bg: Color, size: f64) -> Rc<AppIcon> {
        let i = AppIcon { b: Base::new("", font(10.0, false), theme::ink(), bg), app: app.map(Into::into), size: px(size), image: RefCell::default() };
        i.look();
        Rc::new(i)
    }
    /// 나중에 다시: 그사이 앱이 켜졌을 수 있음
    pub fn look(&self) {
        thread_local! { static FOUND: RefCell<HashMap<String, Rc<Image>>> = RefCell::default(); }
        if self.image.borrow().is_some() { return; }
        let Some(app) = self.app.as_deref().filter(|a| *a != crate::config::MIC_NAME) else { return };
        let key = crate::config::fold(app);
        let known = FOUND.with_borrow(|f| f.get(&key).cloned());
        let found = known.or_else(|| {
            let (mut path, mut n) = ([0u16; 260], 0u16);
            let full = wide(&crate::audio::processes::path_of(app)?);
            if full.len() > path.len() { return None; }
            path[..full.len()].copy_from_slice(&full);
            let icon = unsafe { windows::Win32::UI::Shell::ExtractAssociatedIconW(Some(sys::module()), &mut *path.as_mut_ptr().cast(), &mut n) };
            let image = Rc::new(Image::from_icon(icon)?);
            let _ = unsafe { DestroyIcon(icon) };
            FOUND.with_borrow_mut(|f| f.insert(key, image.clone()));
            Some(image)
        });
        if found.is_some() { *self.image.borrow_mut() = found; self.b.redraw(); }
    }
}
impl Node for AppIcon {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (self.size, self.size) }
    fn paint(&self, c: &Canvas) {
        c.fill(c.r, self.b.bg.get());
        let g = c.g();
        if let Some(i) = &*self.image.borrow() { g.image(i, Box4::int(0, 0, c.r.w, c.r.h)); return; }
        let ink = theme::ink();
        g.scoped((0.0, 0.0), (c.r.w as f32 / 40.0, c.r.h as f32 / 40.0), || match self.app.as_deref() {   // 40 x 40 칸에 그림
            Some(crate::config::MIC_NAME) => {
                let pen = gfx::pen(ink, 3.0).round_ends();
                g.round(Box4::new(14.0, 4.0, 12.0, 20.0), 6.0, ink);
                g.arc(Box4::new(8.0, 6.0, 24.0, 24.0), 0.0, 180.0, &pen);
                g.lines(&pen, &[(20.0, 30.0), (20.0, 36.0)]);
                g.lines(&pen, &[(13.0, 36.0), (27.0, 36.0)]);
            }
            None => for (x, y) in [(5.0, 5.0), (5.0, 22.0), (22.0, 5.0), (22.0, 22.0)] { g.round(Box4::new(x, y, 13.0, 13.0), 3.0, ink); },
            Some(_) => {
                let pen = gfx::pen(theme::faint(), 3.0).round_ends();
                g.stroke(&Shape::rounded(Box4::new(4.0, 6.0, 32.0, 28.0), 4.0), &pen);
                g.lines(&pen, &[(5.0, 14.0), (35.0, 14.0)]);
            }
        });
    }
}

// ───────────────────────── 쓰는 칸 ─────────────────────────
/// 숫자 칸. 쓰는 대로 바로 적용되고, 칸을 떠나거나 Enter 를 누르면 범위에 맞춰 확정됨.
/// endless: 10보다 크면 ∞ 로 보이는 비율 칸
pub struct Spin { b: Base, e: Cell<HWND>, value: Cell<f64>, lo: f64, hi: f64, step: f64, endless: bool, width: i32, typed: Cell<bool>, quiet: Cell<bool>, over: Cell<i32>, repeat: sys::Timer, me: Weak<Spin>, change: Box<dyn Fn(f64)> }
impl Spin {
    pub fn new(name: &str, value: f64, lo: f64, hi: f64, step: f64, chars: i32, change: impl Fn(f64) + 'static) -> Rc<Spin> { Self::make(name, value, lo, hi, step, chars, false, Box::new(change)) }
    pub fn ratio(name: &str, value: f64, change: impl Fn(f64) + 'static) -> Rc<Spin> { Self::make(name, value, 1.0, crate::dsp::LIMITER_RATIO, 0.5, 4, true, Box::new(change)) }
    #[allow(clippy::too_many_arguments)]
    fn make(name: &str, value: f64, lo: f64, hi: f64, step: f64, chars: i32, endless: bool, change: Box<dyn Fn(f64)>) -> Rc<Spin> {
        let b = Base::new("", font(10.0, false), theme::ink(), theme::field());
        *b.name.borrow_mut() = name.into();
        Rc::new_cyclic(|me| Spin { b, e: Cell::default(), value: Cell::new(value.clamp(lo, hi)), lo, hi, step, endless, width: px((chars * 9 + 30) as f64), typed: Cell::default(), quiet: Cell::default(), over: Cell::default(), repeat: sys::Timer::default(), me: me.clone(), change })
    }
    fn is_endless(&self) -> bool { self.endless && self.value.get() > crate::dsp::LIMITER_ABOVE }
    fn shown_text(&self) -> String {
        if self.is_endless() { return "∞".into(); }
        let (d, m) = if self.step < 1.0 { (1, 10.0) } else { (0, 1.0) };
        format!("{:.d$}", (self.value.get() * m).round() / m + 0.0)
    }
    fn write(&self, s: &str) { self.quiet.set(true); set_text(self.e.get(), s); self.quiet.set(false); }
    fn refresh(&self) { self.typed.set(false); if !self.e.get().is_invalid() && text_of(self.e.get()) != self.shown_text() { self.write(&self.shown_text()); } }
    pub fn has_focus(&self) -> bool { focused() == self.e.get() && !self.e.get().is_invalid() }
    pub fn set(&self, v: f64) {
        let v = v.clamp(self.lo, self.hi);
        let changed = self.value.replace(v) != v;
        self.refresh();
        if changed { (self.change)(v); }
    }
    fn negative(&self) -> bool { self.hi <= 0.0 && self.lo < 0.0 }
    fn commit(&self) {
        if !self.typed.get() { return; }
        let v = parse_typed(&text_of(self.e.get()), self.negative()).unwrap_or(self.value.get()).clamp(self.lo, self.hi);
        self.value.set(v);
        self.refresh();
        (self.change)(v);   // 보이는 값이 전과 같아도: 쓰는 도중의 값("1000" 의 1, 10)이 이미 적용돼 있음
    }
    fn on_typed(&self) {
        if self.quiet.get() { return; }
        self.typed.set(true);
        let mut t = text_of(self.e.get());
        if self.negative() && parse_typed(&t, false).is_some_and(|d| d > 0.0) {   // "20" → "-20"
            t = format!("-{}", t.trim().trim_start_matches('+'));
            self.write(&t);
            send(self.e.get(), EM_SETSEL, t.len(), t.len() as isize);
        }
        if let Some(d) = parse_typed(&t, self.negative()).filter(|d| (self.lo..=self.hi).contains(d)) { (self.change)(d); }
    }
    fn nudge(&self, up: bool) {
        self.commit();
        let (v, top) = (self.value.get(), crate::dsp::LIMITER_ABOVE);
        self.set(match up { true if self.endless && v >= top => self.hi, false if self.is_endless() => top, true => v + self.step, false => v - self.step });
    }
    fn arrows(&self) -> [Rect; 2] {
        let (at, inset, w) = (self.b.rect(), px(3.0), px(17.0));
        let (x, h) = (at.w - w - inset, at.h - 2 * inset);
        [Rect::new(x, inset, w, h / 2), Rect::new(x, inset + h / 2, w, h - h / 2)]
    }
    fn over_at(&self, l: LPARAM) -> i32 { self.arrows().iter().position(|r| r.contains(lo(l), hi(l))).map_or(0, |i| i as i32 + 1) }
    fn bg(&self) -> Color { if self.b.is_on() { theme::field() } else { theme::field_off() } }
}
impl Node for Spin {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (self.width, self.b.face.borrow().height + px(8.0)) }
    fn arrange(&self) {
        let (at, f) = (self.b.rect(), self.b.face.borrow().height);
        put(self.e.get(), Rect::new(px(6.0), (at.h - f) / 2, self.arrows()[0].x - px(6.0), f));
    }
    fn made(&self, h: HWND) {
        let me = self.me.clone();
        let e = sys::control("EDIT", &self.shown_text(), WS_VISIBLE | WS_TABSTOP | WINDOW_STYLE((ES_CENTER | ES_AUTOHSCROLL) as u32), h, Rc::new(move |_, m, w, _| {
            let s = me.upgrade()?;
            match (m, w.0) {
                (WM_KEYDOWN, 0x26) => s.nudge(true),
                (WM_KEYDOWN, 0x28) => s.nudge(false),
                (WM_KEYDOWN, 0x0D) => s.commit(),
                (WM_CHAR, c) if c >= 32 && !matches!(c as u8, b'0'..=b'9' | b'.' | b',' | b'-' | b'+') => {}
                (WM_CHAR, 9 | 13 | 27) => {}   // 삑 소리 막기
                _ => return None,
            }
            Some(LRESULT(0))
        }));
        self.e.set(e);
        send(e, WM_SETFONT, self.b.face.borrow().h.0 as usize, 0);
        describe(e, None, &self.b.name.borrow(), None);
        if !self.b.is_on() { enable(e, false); }
    }
    fn paint(&self, c: &Canvas) {
        let on = self.b.is_on();
        c.field(self.b.behind(), self.bg(), self.has_focus(), on);
        for (i, r) in self.arrows().into_iter().enumerate() {
            if on && self.over.get() == i as i32 + 1 { c.g().round(Box4::int(r.x, r.y, r.w - 1, r.h - 1), px(4.0) as f32, theme::fill_hover()); }
            c.arrow(r, i == 0, on);
        }
    }
    fn msg(&self, h: HWND, m: u32, w: WPARAM, l: LPARAM) -> Option<LRESULT> {
        match m {
            WM_CTLCOLOREDIT | WM_CTLCOLORSTATIC => return paper(w.0, theme::ink(), self.bg()),
            WM_ENABLE => { enable(self.e.get(), w.0 != 0); redraw(h); redraw(self.e.get()); }
            WM_COMMAND => match (w.0 >> 16) as u32 {
                EN_CHANGE => self.on_typed(),
                EN_SETFOCUS => redraw(h),
                EN_KILLFOCUS => { self.commit(); self.refresh(); redraw(h); }
                _ => return None,
            },
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => {
                focus(self.e.get());
                let o = self.over_at(l);
                if o == 0 { return Some(LRESULT(0)); }
                unsafe { SetCapture(h) };
                self.nudge(o == 1);
                let me = self.me.clone();
                self.repeat.after(500, move || if let Some(s) = me.upgrade() {
                    let me = s.me.clone();
                    s.repeat.every(60, move || if let Some(s) = me.upgrade() { s.nudge(o == 1); });
                });
            }
            WM_LBUTTONUP => { let _ = unsafe { ReleaseCapture() }; self.repeat.stop(); }
            WM_CAPTURECHANGED => self.repeat.stop(),
            WM_MOUSEMOVE => {
                let o = self.over_at(l);
                if self.over.replace(o) != o {
                    let _ = unsafe { TrackMouseEvent(&mut TRACKMOUSEEVENT { cbSize: size_of::<TRACKMOUSEEVENT>() as u32, dwFlags: TME_LEAVE, hwndTrack: h, dwHoverTime: 0 }) };
                    redraw(h);
                }
            }
            WM_MOUSELEAVE => { self.over.set(0); redraw(h); }
            WM_MOUSEWHEEL => {
                let mut lines = 3u32;
                let _ = unsafe { SystemParametersInfoW(SPI_GETWHEELSCROLLLINES, 0, Some((&raw mut lines).cast()), SYSTEM_PARAMETERS_INFO_UPDATE_FLAGS(0)) };
                for _ in 0..lines.min(10) { self.nudge((w.0 >> 16 & 0xFFFF) as i16 > 0); }
            }
            _ => return None,
        }
        Some(LRESULT(0))
    }
}

/// 한 줄 글자 칸
pub struct Field { b: Base, e: Cell<HWND>, width: i32 }
impl Field {
    pub fn new(name: &str, width: f64) -> Rc<Field> {
        let b = Base::new("", font(10.0, false), theme::ink(), theme::field());
        *b.name.borrow_mut() = name.into();
        Rc::new(Field { b, e: Cell::default(), width: px(width) })
    }
    pub fn text(&self) -> String { text_of(self.e.get()) }
}
impl Node for Field {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (self.width, self.b.face.borrow().height + px(8.0)) }
    fn arrange(&self) { let (at, f) = (self.b.rect(), self.b.face.borrow().height); put(self.e.get(), Rect::new(px(7.0), (at.h - f) / 2, at.w - px(14.0), f)); }
    fn made(&self, h: HWND) {
        let e = sys::control("EDIT", "", WS_VISIBLE | WS_TABSTOP | WINDOW_STYLE(ES_AUTOHSCROLL as u32), h, Rc::new(|_, m, w, _| (m == WM_CHAR && matches!(w.0, 9 | 13 | 27)).then_some(LRESULT(0))));
        self.e.set(e);
        send(e, WM_SETFONT, self.b.face.borrow().h.0 as usize, 0);
        describe(e, None, &self.b.name.borrow(), None);
    }
    fn paint(&self, c: &Canvas) { c.field(self.b.behind(), theme::field(), focused() == self.e.get(), true); }
    fn msg(&self, h: HWND, m: u32, w: WPARAM, _l: LPARAM) -> Option<LRESULT> {
        match m {
            WM_CTLCOLOREDIT => paper(w.0, theme::ink(), theme::field()),
            WM_COMMAND => { redraw(h); Some(LRESULT(0)) }
            WM_LBUTTONDOWN => { focus(self.e.get()); Some(LRESULT(0)) }
            _ => None,
        }
    }
}

/// 여러 줄을 고르는 목록
pub struct List { b: Base }
impl List {
    fn new(name: &str) -> Rc<List> { Rc::new(List { b: Base::new(name, font(10.0, false), theme::ink(), theme::field()) }) }
    pub fn fill(&self, items: &[String]) {
        let (h, f) = (self.b.h(), self.b.face.borrow());
        send(h, WM_SETREDRAW, 0, 0);
        send(h, LB_RESETCONTENT, 0, 0);
        for s in items { send(h, LB_ADDSTRING, 0, wide(s).as_ptr() as isize); }
        send(h, LB_SETHORIZONTALEXTENT, items.iter().map(|s| measure(&f, s, 0).0).max().unwrap_or(0) as usize, 0);
        send(h, WM_SETREDRAW, 1, 0);
        redraw(h);
    }
    pub fn selected(&self) -> Vec<usize> {
        let n = send(self.b.h(), LB_GETSELCOUNT, 0, 0).max(0) as usize;
        let mut v = vec![0i32; n];
        let n = send(self.b.h(), LB_GETSELITEMS, n, v.as_mut_ptr() as isize).max(0) as usize;
        v[..n.min(v.len())].iter().map(|i| *i as usize).collect()
    }
}
impl Node for List {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, w: i32) -> Size { (w, 0) }
    fn class(&self) -> Class { Class::Win("LISTBOX", WS_TABSTOP | WS_VSCROLL | WS_HSCROLL | WS_BORDER | WINDOW_STYLE((LBS_NOTIFY | LBS_EXTENDEDSEL | LBS_NOINTEGRALHEIGHT) as u32)) }
    fn made(&self, h: HWND) { theme::bars(h); send(h, WM_SETFONT, self.b.face.borrow().h.0 as usize, 0); describe(h, None, &self.b.text(), None); }
    fn msg(&self, _h: HWND, m: u32, w: WPARAM, _l: LPARAM) -> Option<LRESULT> { if m == WM_CTLCOLORLISTBOX + REFLECT { paper(w.0, theme::ink(), theme::field()) } else { None } }
}

// ───────────────────────── 메뉴와 고르기 상자 ─────────────────────────
/// 메뉴 한 줄. 앞 세 칸은 화면 읽기 프로그램이 직접 그린 메뉴를 읽는 약속(MSAAMENUINFO)
#[repr(C)]
struct MenuText { mark: u32, len: u32, text: PWSTR, buf: Vec<u16>, line: String, line_off: bool, checked: bool, on: bool, strong: bool }
pub struct Choice { pub text: String, pub checked: bool, pub on: bool }
const SPLIT: &str = "-";
pub fn split() -> Choice { Choice { text: SPLIT.into(), checked: false, on: false } }

/// 메뉴를 펼치고 고른 줄의 번호를 돌려줌. strong: 가리킨 줄을 초록으로
pub fn menu(owner: HWND, items: &[Choice], at: (i32, i32), how: TRACK_POPUP_MENU_FLAGS, avoid: Option<Rect>, strong: bool) -> Option<usize> {
    unsafe {
        let m = CreatePopupMenu().ok()?;
        let mut data: Vec<Box<MenuText>> = items.iter().map(|i| { let buf = wide(&i.text); Box::new(MenuText { mark: 0xAA0DF00D, len: buf.len() as u32 - 1, text: PWSTR::null(), buf, line: i.text.clone(), line_off: i.text == SPLIT, checked: i.checked, on: i.on, strong }) }).collect();
        for (i, d) in data.iter_mut().enumerate() {
            d.text = PWSTR(d.buf.as_mut_ptr());
            let f = MF_OWNERDRAW | if d.line_off { MF_SEPARATOR } else if !d.on { MF_GRAYED } else if d.checked { MF_CHECKED } else { MF_STRING };
            let _ = AppendMenuW(m, f, i + 1, PCWSTR((&raw const **d).cast()));
        }
        let back = CreateSolidBrush(colorref(theme::surface()));
        let _ = SetMenuInfo(m, &MENUINFO { cbSize: size_of::<MENUINFO>() as u32, fMask: MIM_BACKGROUND, hbrBack: back, ..Default::default() });
        let keep = avoid.map(|r| TPMPARAMS { cbSize: size_of::<TPMPARAMS>() as u32, rcExclude: to_rect(r) });
        let n = TrackPopupMenuEx(m, (TPM_RETURNCMD | TPM_NONOTIFY | how).0, at.0, at.1, owner, keep.as_ref().map(|k| k as *const _)).0;
        let _ = DestroyMenu(m);
        let _ = DeleteObject(back.into());
        (n > 0).then(|| n as usize - 1)
    }
}
/// 직접 그리는 메뉴의 크기와 모양
pub fn menu_msg(m: u32, l: LPARAM) -> Option<LRESULT> {
    let f = font(10.0, false);
    unsafe {
        match m {
            WM_MEASUREITEM => {
                let d = &mut *(l.0 as *mut MEASUREITEMSTRUCT);
                if d.CtlType != ODT_MENU || d.itemData == 0 { return None; }
                let t = &*(d.itemData as *const MenuText);
                (d.itemWidth, d.itemHeight) = if t.line_off { (10, px(7.0) as u32) } else { ((measure(&f, &t.line, 0).0 + px(44.0)) as u32, (f.height + px(11.0)) as u32) };
            }
            WM_DRAWITEM => {
                let d = &*(l.0 as *const DRAWITEMSTRUCT);
                if d.CtlType != ODT_MENU || d.itemData == 0 { return None; }
                let t = &*(d.itemData as *const MenuText);
                let (r, sel) = (rect(d.rcItem), d.itemState.0 & ODS_SELECTED.0 != 0 && t.on);
                let c = Canvas { dc: d.hDC, r, dirty: r };
                c.fill(r, if !sel { theme::surface() } else if t.strong { theme::accent() } else { theme::fill_hover() });
                if t.line_off { c.fill(Rect::new(r.x + px(8.0), r.y + r.h / 2, r.w - px(16.0), 1), theme::line()); return Some(LRESULT(1)); }
                let ink = if !t.on { theme::disabled() } else if sel && t.strong { theme::on_accent() } else { theme::ink() };
                if t.checked {
                    let (x, y, s) = ((r.x + px(15.0)) as f32, r.y as f32 + r.h as f32 / 2.0, px(4.0) as f32);
                    c.g().lines(&gfx::pen(if sel && t.strong { ink } else { theme::accent() }, (px(2.0) as f32).max(1.6)).round_ends(), &[(x - s, y), (x - s * 0.2, y + s * 0.8), (x + s * 1.2, y - s * 0.8)]);
                }
                c.text(&t.line, &f, Rect::new(r.x + px(28.0), r.y, r.w - px(28.0), r.h), ink, ONE);
            }
            _ => return None,
        }
    }
    Some(LRESULT(1))
}

/// 누르면 목록이 펼쳐지는 고르기 상자
pub struct Combo { b: Base, items: Vec<&'static str>, index: Cell<usize>, width: i32, open: Cell<bool>, pub changed: RefCell<Option<Rc<dyn Fn(usize)>>> }
impl Combo {
    pub fn new(name: &str, items: &[&'static str], index: usize, width: f64, changed: impl Fn(usize) + 'static) -> Rc<Combo> {
        let b = Base::new("", font(10.0, false), theme::ink(), theme::field());
        *b.name.borrow_mut() = name.into();
        Rc::new(Combo { b, items: items.into(), index: Cell::new(index.min(items.len() - 1)), width: px(width), open: Cell::default(), changed: RefCell::new(Some(Rc::new(changed))) })
    }
    fn choose(&self, i: usize) {
        if i >= self.items.len() || self.index.replace(i) == i { return; }
        describe(self.b.h(), None, "", Some(self.items[i]));
        value_changed(self.b.h());
        self.b.redraw();
        let f = self.changed.borrow().clone();
        if let Some(f) = f { f(i); }
    }
    fn drop(&self, h: HWND) {
        self.open.set(true);
        redraw(h);
        let r = sys::window_rect(h).unwrap_or_default();
        let list: Vec<Choice> = self.items.iter().enumerate().map(|(i, t)| Choice { text: t.to_string(), checked: i == self.index.get(), on: true }).collect();
        for _ in 0..=self.index.get() { let _ = unsafe { PostMessageW(Some(h), WM_KEYDOWN, WPARAM(0x28), LPARAM(0)) }; }   // 지금 값에 놓고 시작
        let n = menu(h, &list, (r.x, r.bottom()), TPM_VERTICAL, Some(r), true);
        self.open.set(false);
        redraw(h);
        if let Some(n) = n { self.choose(n); }
    }
}
impl Node for Combo {
    fn b(&self) -> &Base { &self.b }
    fn measure(&self, _: i32) -> Size { (self.width, self.b.face.borrow().height + px(10.0)) }
    fn made(&self, h: HWND) {
        unsafe { SetWindowLongPtrW(h, GWL_STYLE, GetWindowLongPtrW(h, GWL_STYLE) | WS_TABSTOP.0 as isize); SetWindowLongPtrW(h, GWL_EXSTYLE, 0) };
        describe(h, Some(ROLE_SYSTEM_COMBOBOX), &self.b.name.borrow(), Some(self.items[self.index.get()]));
    }
    fn paint(&self, c: &Canvas) {
        let on = self.b.is_on();
        c.field(self.b.behind(), if on { theme::field() } else { theme::field_off() }, focused() == self.b.h() || self.open.get(), on);
        c.text(self.items[self.index.get()], &self.b.face.borrow(), Rect::new(px(6.0), 0, c.r.w - px(28.0), c.r.h), if on { theme::ink() } else { theme::disabled() }, ONE);
        c.arrow(Rect::new(c.r.w - px(24.0), 0, px(20.0), c.r.h), false, on);
    }
    fn msg(&self, h: HWND, m: u32, w: WPARAM, _l: LPARAM) -> Option<LRESULT> {
        let i = self.index.get();
        match m {
            WM_SETFOCUS | WM_KILLFOCUS | WM_ENABLE => redraw(h),
            WM_LBUTTONDOWN | WM_LBUTTONDBLCLK => { focus(h); self.drop(h); }
            WM_KEYDOWN => match w.0 { 0x26 => self.choose(i.saturating_sub(1)), 0x28 => self.choose(i + 1), 0x20 | 0x0D | 0x73 => self.drop(h), _ => return None },
            WM_SYSKEYDOWN if matches!(w.0, 0x26 | 0x28) => self.drop(h),
            _ => return None,
        }
        Some(LRESULT(0))
    }
}

// ───────────────────────── 단축키 칸 ─────────────────────────
pub type Keys = Rc<dyn Fn(i32, bool)>;
/// 단축키를 보여 줌. 누른 다음 새 키를 누르면 바뀜 (다른 곳을 누르면 그대로)
pub struct KeyBox { btn: Rc<Btn>, shown: String, listen: Box<dyn Fn(Option<Keys>)>, picked: Box<dyn Fn(i32)>, waiting: Cell<bool>, released: Cell<bool>, chosen: Cell<i32>, me: Weak<KeyBox> }
impl KeyBox {
    pub fn new(name: &str, key: i32, listen: impl Fn(Option<Keys>) + 'static, picked: impl Fn(i32) + 'static) -> Rc<KeyBox> {
        let shown = crate::config::hotkey::name(key);
        Rc::new_cyclic(|me: &Weak<KeyBox>| {
            let b = me.clone();
            let click: Act = Rc::new(move || if let Some(k) = b.upgrade() { if k.waiting.get() { k.finish(); } else { k.wait(); } });
            let btn = Btn::new(&shown, Look::Line, font(10.0, false), 12.0, 5.0, None, Some(click)).named(&format!("{name}: {shown}"));
            KeyBox { btn, shown, listen: Box::new(listen), picked: Box::new(picked), waiting: Cell::default(), released: Cell::default(), chosen: Cell::default(), me: me.clone() }
        })
    }
    fn wait(&self) {
        focus(self.btn.b.h());
        self.waiting.set(true);
        self.released.set(false);
        self.chosen.set(0);
        SWALLOW.set(self.btn.b.h().0 as isize);
        let me = self.me.clone();
        (self.listen)(Some(Rc::new(move |k, down| if let Some(b) = me.upgrade() { b.key(k, down); })));
        self.btn.set("아무 키나 누르세요");
    }
    /// 뗄 때 정함: 아직 눌린 키는 등록하자마자 작동해 버림
    fn key(&self, key: i32, down: bool) {
        if self.released.get() { return; }
        if crate::config::hotkey::valid(key) { self.chosen.set(key); self.btn.set(&crate::config::hotkey::name(key)); }
        if down || self.chosen.get() == 0 { return; }
        self.released.set(true);
        let me = self.me.clone();
        sys::after(50, move || if let Some(b) = me.upgrade() { b.finish(); });   // 이 키의 보통 메시지까지 받아 버린 뒤에 (Alt 하나만 누르면 창 메뉴가 열림)
    }
    fn finish(&self) {
        if !self.waiting.replace(false) { return; }
        SWALLOW.set(0);
        (self.listen)(None);
        if self.chosen.get() != 0 { (self.picked)(self.chosen.get()); } else { self.btn.set(&self.shown); }
    }
}
impl Drop for KeyBox { fn drop(&mut self) { if self.waiting.get() { SWALLOW.set(0); (self.listen)(None); } } }
impl Node for KeyBox {
    fn b(&self) -> &Base { &self.btn.b }
    fn class(&self) -> Class { self.btn.class() }
    fn measure(&self, w: i32) -> Size { self.btn.measure(w) }
    fn pressed(&self) { self.btn.pressed(); }
    fn paint(&self, c: &Canvas) { self.btn.paint(c); }
    /// (그 키가 스스로 포커스를 가져갔을 때도: Windows 키, Print Screen)
    fn msg(&self, h: HWND, m: u32, _w: WPARAM, _l: LPARAM) -> Option<LRESULT> { if m == WM_KILLFOCUS { redraw(h); self.finish(); return Some(LRESULT(0)); } None }
}

// ───────────────────────── 대화 상자 ─────────────────────────
pub const FORM: WINDOW_STYLE = WINDOW_STYLE(WS_OVERLAPPEDWINDOW.0 | WS_CLIPCHILDREN.0);
pub fn work_area_of(h: HWND) -> Rect { sys::monitor_areas(unsafe { MonitorFromWindow(h, MONITOR_DEFAULTTOPRIMARY) }).1 }
/// 주인 창 가운데, 그 모니터를 벗어나지 않게
pub fn center_on(owner: HWND, w: i32, h: i32) -> Rect {
    let (a, o) = (work_area_of(owner), sys::window_rect(owner).unwrap_or_default());
    let (w, h) = (w.min(a.w - 40), h.min(a.h - 40));
    Rect::new((o.x + (o.w - w) / 2).min(a.right() - w).max(a.x), (o.y + (o.h - h) / 2).min(a.bottom() - h).max(a.y), w, h)
}
/// 닫힐 때까지 기다리는 창
pub fn modal(h: HWND, owner: HWND, done: &Cell<bool>) {
    enable(owner, false);
    let _ = unsafe { ShowWindow(h, SW_SHOW) };
    run(done);
    enable(owner, true);
    let _ = unsafe { SetActiveWindow(owner) };
    destroy(h);
}

/// 창이 다시 앞에 오면 쓰던 칸으로 돌아감: 창의 WM_ACTIVATE 와 WM_SETFOCUS 에서 부름
pub fn keep_focus(h: HWND, m: u32, w: WPARAM, last: &Cell<HWND>) {
    if m == WM_ACTIVATE { if w.0 & 0xFFFF == 0 { let f = focused(); last.set(if f != h && is_inside(f, h) { f } else { HWND::default() }); } return; }
    let f = last.take();
    if !f.is_invalid() && is_inside(f, h) { focus(f); }
}

/// 위에 내용, 아래에 버튼 줄이 있는 창. 그 사이에 목록을 넣을 수 있음
pub struct Dialog { last_focus: Cell<HWND>, h: Cell<HWND>, owner: HWND, pub body: Rc<Bx>, pub buttons: Rc<Bx>, list: RefCell<Option<Rc<List>>>, done: Cell<bool> }
impl Dialog {
    pub fn new(title: &str, owner: HWND, w: f64, h: f64, resizable: bool) -> Rc<Dialog> {
        let d = Rc::new(Dialog { last_focus: Cell::default(), h: Cell::default(), owner, body: vbox(theme::surface(), p(20.0, 16.0, 20.0, 8.0)), buttons: hbox(theme::surface(), p(20.0, 4.0, 20.0, 14.0)), list: RefCell::default(), done: Cell::default() });
        let me = Rc::downgrade(&d);
        let style = if resizable { WINDOW_STYLE(FORM.0 & !WS_MINIMIZEBOX.0) } else { WS_CAPTION | WS_SYSMENU | WS_POPUP | WS_CLIPCHILDREN };
        let hw = sys::window(title, style, WS_EX_CONTROLPARENT, center_on(owner, px(w), px(h)), Some(owner), Rc::new(move |h, m, wp, lp| {
            let d = me.upgrade()?;
            match m {
                WM_SIZE => d.relayout(),
                WM_ACTIVATE => { keep_focus(h, m, wp, &d.last_focus); return None; }
                WM_SETFOCUS => keep_focus(h, m, wp, &d.last_focus),
                WM_CLOSE => d.close(),
                WM_ERASEBKGND => { let r = sys::client_rect(h); Canvas { dc: HDC(wp.0 as *mut _), r, dirty: r }.fill(r, theme::surface()); return Some(LRESULT(1)); }
                WM_GETMINMAXINFO if resizable => unsafe { (*(lp.0 as *mut MINMAXINFO)).ptMinTrackSize = POINT { x: px(420.0), y: px(300.0) } },
                _ => return reflect(m, wp, lp),
            }
            Some(LRESULT(0))
        }));
        d.h.set(hw);
        theme::frame(hw);
        for (b, me) in [(&d.body, Rc::downgrade(&d)), (&d.buttons, Rc::downgrade(&d))] {
            b.b.host(move || if let Some(d) = me.upgrade() { d.relayout(); });
            let n: Rc<dyn Node> = b.clone();
            realize(&n, hw);
        }
        d
    }
    /// 안내 글과 목록이 있는 창
    pub fn with_list(title: &str, hint: &str, owner: HWND, w: f64, h: f64) -> (Rc<Dialog>, Rc<List>) {
        let d = Dialog::new(title, owner, w, h, true);
        d.body.b.pad.set(p(16.0, 14.0, 16.0, 8.0));
        d.body.add(wrapped(hint, 10.0, false, theme::ink(), theme::surface()), NO);
        d.buttons.b.pad.set(p(16.0, 12.0, 16.0, 12.0));
        let l = List::new(title);
        let n: Rc<dyn Node> = l.clone();
        realize(&n, d.h.get());
        *d.list.borrow_mut() = Some(l.clone());
        (d, l)
    }
    pub fn h(&self) -> HWND { self.h.get() }
    pub fn close(&self) { self.done.set(true); let _ = unsafe { PostMessageW(Some(self.h.get()), WM_NULL, WPARAM(0), LPARAM(0)) }; }
    pub fn relayout(&self) {
        let r = sys::client_rect(self.h.get());
        if r.w <= 0 || r.h <= 0 { return; }
        pass(|| {
            let (bh, fh) = (self.body.measure(r.w).1, self.buttons.measure(r.w).1);
            self.body.b.place(Rect::new(0, 0, r.w, bh));
            self.body.arrange();
            self.buttons.b.place(Rect::new(0, r.h - fh, r.w, fh));
            self.buttons.arrange();
            if let Some(l) = &*self.list.borrow() { l.b.place(Rect::new(px(16.0), bh, r.w - px(32.0), r.h - bh - fh)); }
        });
        redraw_all(self.h.get());
    }
    pub fn show(&self) {
        add_form(self.h.get(), None);
        self.relayout();
        modal(self.h.get(), self.owner, &self.done);
        remove_form(self.h.get());
    }
}

pub fn save_dialog(owner: HWND, title: &str, filter: &str, name: &str, ext: &str) -> Option<std::path::PathBuf> {
    use windows::Win32::UI::Controls::Dialogs::*;
    let (f, ext, title) = (wide(&(filter.replace('|', "\0") + "\0")), wide(ext), wide(title));
    let mut path = vec![0u16; 32768];
    let n = wide(name);
    path[..n.len()].copy_from_slice(&n);
    let mut o = OPENFILENAMEW { lStructSize: size_of::<OPENFILENAMEW>() as u32, hwndOwner: owner, lpstrFilter: PCWSTR(f.as_ptr()), lpstrFile: PWSTR(path.as_mut_ptr()), nMaxFile: path.len() as u32, lpstrDefExt: PCWSTR(ext.as_ptr()), lpstrTitle: PCWSTR(title.as_ptr()),
                                Flags: OFN_EXPLORER | OFN_NOCHANGEDIR | OFN_HIDEREADONLY | OFN_PATHMUSTEXIST | OFN_OVERWRITEPROMPT, ..Default::default() };
    unsafe { GetSaveFileNameW(&mut o) }.as_bool().then(|| from_wide(&path).into())
}

#[cfg(test)]
mod tests {
    use super::*;

    /// 쓰는 도중의 값이 적용된 채 남지 않음: 언제나 보이는 값이 마지막으로 적용된 값
    #[test]
    fn number_box_applies_what_it_shows() {
        let top = sys::window("시험", WS_POPUP, WINDOW_EX_STYLE(0), Rect::new(0, 0, 200, 100), None, Rc::new(|_, _, _, _| None));
        let (last, body) = (Rc::new(Cell::new(f64::NAN)), vbox(theme::surface(), NO));
        let l = last.clone();
        let spin = body.add(Spin::new("값", 500.0, 0.0, 500.0, 50.0, 5, move |v| l.set(v)), NO);
        let n: Rc<dyn Node> = body.clone();
        realize(&n, top);
        for (typed, want) in [("1000", 500.0), ("", 500.0), ("-", 500.0), ("30", 30.0), ("9999", 500.0)] {
            set_text(spin.e.get(), "1");
            assert_eq!(last.get(), 1.0);
            set_text(spin.e.get(), typed);
            spin.commit();
            assert_eq!((last.get(), text_of(spin.e.get())), (want, format!("{want}")), "{typed}");
        }
        destroy(top);
    }
}
