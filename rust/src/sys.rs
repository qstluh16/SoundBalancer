//! Windows 함수 감싸기: 창·레지스트리·타이머·뒷일 처리
use std::cell::{Cell, RefCell};
use std::collections::{HashMap, VecDeque};
use std::sync::atomic::{AtomicIsize, Ordering};
use std::sync::{Condvar, LazyLock, Mutex};
use windows::Win32::Foundation::*;
use windows::Win32::Graphics::Gdi::*;
use windows::Win32::System::Registry::*;
use windows::Win32::UI::WindowsAndMessaging::*;
use windows::core::{PCWSTR, w};

// ───────────────────────── 글자와 시각 ─────────────────────────
pub fn wide(s: &str) -> Vec<u16> { s.encode_utf16().chain([0]).collect() }
pub fn from_wide(b: &[u16]) -> String { String::from_utf16_lossy(&b[..b.iter().position(|c| *c == 0).unwrap_or(b.len())]) }
/// SOUNDBALANCER_ALLOW_MULTI=1: 다른 실행과 나란히 켜지고 Windows 자동 실행 설정을 건드리지 않음 (시험용)
pub static TEST_MODE: LazyLock<bool> = LazyLock::new(|| std::env::var("SOUNDBALANCER_ALLOW_MULTI").is_ok_and(|v| v == "1"));

/// 내부 오류: 진단 기록으로 옮겨질 때까지 잠깐 보관
static LOG: Mutex<Vec<String>> = Mutex::new(Vec::new());
pub fn log(s: String) { let mut l = LOG.lock().unwrap_or_else(|e| e.into_inner()); if l.len() < 50 { l.push(s); } }
pub fn take_log() -> Vec<String> { std::mem::take(&mut *LOG.lock().unwrap_or_else(|e| e.into_inner())) }

#[derive(Clone, Copy, PartialEq, Eq, Debug, Default)]
pub struct Rect { pub x: i32, pub y: i32, pub w: i32, pub h: i32 }
impl Rect {
    pub const fn new(x: i32, y: i32, w: i32, h: i32) -> Rect { Rect { x, y, w, h } }
    pub const fn ltrb(l: i32, t: i32, r: i32, b: i32) -> Rect { Rect { x: l, y: t, w: r - l, h: b - t } }
    pub fn right(&self) -> i32 { self.x + self.w }
    pub fn bottom(&self) -> i32 { self.y + self.h }
    pub fn contains(&self, x: i32, y: i32) -> bool { x >= self.x && x < self.right() && y >= self.y && y < self.bottom() }
}

// ───────────────────────── 창 ─────────────────────────
pub fn rect(r: RECT) -> Rect { Rect::ltrb(r.left, r.top, r.right, r.bottom) }
pub fn to_rect(r: Rect) -> RECT { RECT { left: r.x, top: r.y, right: r.right(), bottom: r.bottom() } }

pub fn class_name(h: HWND) -> String {
    let mut b = [0u16; 128];
    let n = unsafe { GetClassNameW(h, &mut b) };
    String::from_utf16_lossy(&b[..n.max(0) as usize])
}
pub fn class_has(h: HWND, part: &str) -> bool { class_name(h).to_ascii_lowercase().contains(part) }
pub fn window_rect(h: HWND) -> Option<Rect> { let mut r = RECT::default(); unsafe { GetWindowRect(h, &mut r) }.ok().map(|_| rect(r)) }
pub fn client_rect(h: HWND) -> Rect { let mut r = RECT::default(); let _ = unsafe { GetClientRect(h, &mut r) }; rect(r) }
pub fn pid_of(h: HWND) -> u32 { let mut p = 0; unsafe { GetWindowThreadProcessId(h, Some(&mut p)) }; p }
pub fn own_pid() -> u32 { std::process::id() }
pub fn cursor_pos() -> (i32, i32) { let mut p = POINT::default(); let _ = unsafe { GetCursorPos(&mut p) }; (p.x, p.y) }
pub fn module() -> HINSTANCE { unsafe { windows::Win32::System::LibraryLoader::GetModuleHandleW(None) }.unwrap_or_default().into() }
/// (모니터 전체, 작업 표시줄을 뺀 영역)
pub fn monitor_areas(m: HMONITOR) -> (Rect, Rect) {
    let mut i = MONITORINFO { cbSize: size_of::<MONITORINFO>() as u32, ..Default::default() };
    let _ = unsafe { GetMonitorInfoW(m, &mut i) };
    (rect(i.rcMonitor), rect(i.rcWork))
}
pub fn work_area(x: i32, y: i32) -> Rect { monitor_areas(unsafe { MonitorFromPoint(POINT { x, y }, MONITOR_DEFAULTTONEAREST) }).1 }
// ───────────────────────── 레지스트리 ─────────────────────────
pub struct Key(HKEY);
impl Drop for Key { fn drop(&mut self) { let _ = unsafe { RegCloseKey(self.0) }; } }
impl Key {
    pub fn open(root: HKEY, path: &str) -> Option<Key> {
        let mut k = HKEY::default();
        unsafe { RegOpenKeyExW(root, PCWSTR(wide(path).as_ptr()), None, KEY_READ, &mut k) }.ok().ok().map(|_| Key(k))
    }
    pub fn create(path: &str) -> windows::core::Result<Key> {
        let mut k = HKEY::default();
        unsafe { RegCreateKeyExW(HKEY_CURRENT_USER, PCWSTR(wide(path).as_ptr()), None, None, REG_OPTION_NON_VOLATILE, KEY_READ | KEY_WRITE, None, &mut k, None) }.ok()?;
        Ok(Key(k))
    }
    pub fn bytes(&self, name: &str) -> Option<Vec<u8>> { Some(self.typed(name)?.1) }
    pub fn typed(&self, name: &str) -> Option<(REG_VALUE_TYPE, Vec<u8>)> {
        let n = wide(name);
        let (mut size, mut kind) = (0u32, REG_NONE);
        unsafe { RegQueryValueExW(self.0, PCWSTR(n.as_ptr()), None, None, None, Some(&mut size)) }.ok().ok()?;
        let mut b = vec![0u8; size as usize];
        unsafe { RegQueryValueExW(self.0, PCWSTR(n.as_ptr()), None, Some(&mut kind), Some(b.as_mut_ptr()), Some(&mut size)) }.ok().ok()?;
        b.truncate(size as usize);
        Some((kind, b))
    }
    pub fn string(&self, name: &str) -> Option<String> {
        self.bytes(name).map(|b| from_wide(&b.chunks_exact(2).map(|c| u16::from_le_bytes([c[0], c[1]])).collect::<Vec<_>>()))
    }
    pub fn dword(&self, name: &str) -> Option<u32> { self.bytes(name)?.get(..4).map(|b| u32::from_le_bytes(b.try_into().unwrap())) }
    pub fn set(&self, name: &str, kind: REG_VALUE_TYPE, data: &[u8]) -> windows::core::Result<()> { unsafe { RegSetValueExW(self.0, PCWSTR(wide(name).as_ptr()), None, kind, Some(data)) }.ok() }
    pub fn set_string(&self, name: &str, v: &str) -> windows::core::Result<()> { self.set(name, REG_SZ, &wide(v).iter().flat_map(|c| c.to_le_bytes()).collect::<Vec<_>>()) }
    pub fn delete(&self, name: &str) { let _ = unsafe { RegDeleteValueW(self.0, PCWSTR(wide(name).as_ptr())) }; }
    pub fn subkeys(&self) -> Vec<String> {
        let mut l = vec![];
        loop {
            let mut b = [0u16; 256];
            let mut n = 256;
            if unsafe { RegEnumKeyExW(self.0, l.len() as u32, Some(windows::core::PWSTR(b.as_mut_ptr())), &mut n, None, None, None, None) }.is_err() { return l; }
            l.push(String::from_utf16_lossy(&b[..n as usize]));
        }
    }
}
// ───────────────────────── 나중에 할 일 / 뒷일 ─────────────────────────
type Job = Box<dyn FnOnce() + Send>;
const WM_RUN: u32 = WM_APP + 1;
static INVOKER: AtomicIsize = AtomicIsize::new(0);
static JOBS: Mutex<VecDeque<Job>> = Mutex::new(VecDeque::new());

/// 화면 스레드에서만 부르는 일들 (Send 가 아니어도 됨)
type Callback = Box<dyn FnOnce(Box<dyn std::any::Any + Send>)>;
thread_local! {
    static WAITING: RefCell<(usize, HashMap<usize, Callback>)> = RefCell::default();
    static TIMERS: RefCell<HashMap<usize, (std::rc::Rc<dyn Fn()>, bool)>> = RefCell::default();
}

/// 오류가 나도 프로그램이 멈추지 않게 (C# 판의 try/catch). 어디서 났는지는 log.txt 에
pub fn guard<T>(what: &str, f: impl FnOnce() -> T) -> Option<T> {
    std::panic::catch_unwind(std::panic::AssertUnwindSafe(f)).map_err(|_| log(format!("{what}: 오류 (바로 위 줄)"))).ok()
}

unsafe extern "system" fn invoker_proc(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    if m == WM_RUN {
        loop {
            let job = JOBS.lock().unwrap().pop_front();
            let Some(job) = job else { break };
            guard("invoke", job);
        }
        return LRESULT(0);
    }
    unsafe { DefWindowProcW(h, m, w, l) }
}

/// 화면 스레드에서 한 번 부름
pub fn start_invoker() {
    unsafe {
        let c = WNDCLASSW { lpfnWndProc: Some(invoker_proc), hInstance: module(), lpszClassName: w!("SoundBalancer_Invoker"), ..Default::default() };
        RegisterClassW(&c);
        let h = CreateWindowExW(WINDOW_EX_STYLE(0), c.lpszClassName, None, WINDOW_STYLE(0), 0, 0, 0, 0, Some(HWND_MESSAGE), None, Some(module()), None).unwrap_or_default();
        INVOKER.store(h.0 as isize, Ordering::SeqCst);
    }
}

/// 화면 스레드의 다음 차례에 실행 (어느 스레드에서나 부를 수 있음)
pub fn post(job: impl FnOnce() + Send + 'static) {
    JOBS.lock().unwrap().push_back(Box::new(job));
    let _ = unsafe { PostMessageW(Some(HWND(INVOKER.load(Ordering::SeqCst) as *mut _)), WM_RUN, WPARAM(0), LPARAM(0)) };
}

fn wait_for(done: Callback) -> usize {
    WAITING.with_borrow_mut(|(n, map)| { *n += 1; map.insert(*n, done); *n })
}
fn finish(id: usize, v: Box<dyn std::any::Any + Send>) {
    let done = WAITING.with_borrow_mut(|(_, map)| map.remove(&id));
    if let Some(done) = done { done(v); }
}

/// 화면 스레드에서 부름: 다음 차례에 실행
pub fn defer(f: impl FnOnce() + 'static) {
    let id = wait_for(Box::new(move |_| f()));
    post(move || finish(id, Box::new(())));
}

/// work 를 다른 스레드에서 하고 결과를 화면 스레드의 done 에 넘김
pub fn background<T: Send + 'static>(work: impl FnOnce() -> T + Send + 'static, done: impl FnOnce(T) + 'static) {
    let id = wait_for(Box::new(move |v| if let Ok(v) = v.downcast::<T>() { done(*v) }));
    spawn(move || { let v = work(); post(move || finish(id, Box::new(v))); });
}

static POOL: (Mutex<(VecDeque<Job>, usize)>, Condvar) = (Mutex::new((VecDeque::new(), 0)), Condvar::new());

/// 쉬는 스레드가 있으면 거기서, 없으면 새로 만들어서 실행 (응답 없는 앱에 물은 스레드가 멈춰 있어도 다음 일이 밀리지 않음)
pub fn spawn(job: impl FnOnce() + Send + 'static) {
    let mut q = POOL.0.lock().unwrap();
    q.0.push_back(Box::new(job));
    if q.1 >= q.0.len() { POOL.1.notify_one(); return; }
    drop(q);
    std::thread::spawn(|| {
        let _ = unsafe { windows::Win32::System::Com::CoInitializeEx(None, windows::Win32::System::Com::COINIT_MULTITHREADED) };
        loop {
            let mut q = POOL.0.lock().unwrap();
            while q.0.is_empty() {
                q.1 += 1;
                q = POOL.1.wait(q).unwrap();
                q.1 -= 1;
            }
            let job = q.0.pop_front().unwrap();
            drop(q);
            guard("뒷일", job);
        }
    });
}

unsafe extern "system" fn timer_proc(_h: HWND, _m: u32, id: usize, _t: u32) {
    let f = TIMERS.with_borrow_mut(|t| {
        let once = t.get(&id)?.1;
        if once { let _ = unsafe { KillTimer(None, id) }; t.remove(&id).map(|x| x.0) } else { t.get(&id).map(|x| x.0.clone()) }
    });
    if let Some(f) = f { guard("timer", || f()); }
}

/// 화면 스레드 타이머. 없어지면 저절로 멈춤.
/// (번호, 동작): Windows 는 끝난 타이머의 번호를 다른 타이머에 다시 줌 → 동작까지 같아야 내 타이머
pub struct Timer(RefCell<(usize, std::rc::Weak<dyn Fn()>)>);
impl Default for Timer { fn default() -> Self { Timer(RefCell::new((0, std::rc::Weak::<fn()>::new()))) } }
impl Timer {
    pub fn is_on(&self) -> bool {
        let (id, mine) = &*self.0.borrow();
        TIMERS.with_borrow(|t| t.get(id).is_some_and(|x| std::ptr::addr_eq(std::rc::Rc::as_ptr(&x.0), mine.as_ptr())))
    }
    pub fn stop(&self) {
        if !self.is_on() { return; }
        let id = self.0.borrow().0;
        let _ = unsafe { KillTimer(None, id) };
        let _gone = TIMERS.with_borrow_mut(|t| t.remove(&id));
    }
    fn set(&self, ms: u32, once: bool, f: impl Fn() + 'static) {
        self.stop();
        let f: std::rc::Rc<dyn Fn()> = std::rc::Rc::new(f);
        *self.0.borrow_mut() = (begin_timer(ms, once, f.clone()), std::rc::Rc::downgrade(&f));
    }
    pub fn every(&self, ms: u32, f: impl Fn() + 'static) { self.set(ms, false, f) }
    /// 한 번만. 다시 부르면 처음부터 셈
    pub fn after(&self, ms: u32, f: impl Fn() + 'static) { self.set(ms, true, f) }
}
impl Drop for Timer { fn drop(&mut self) { self.stop(); } }

fn begin_timer(ms: u32, once: bool, f: std::rc::Rc<dyn Fn()>) -> usize {
    let id = unsafe { SetTimer(None, 0, ms, Some(timer_proc)) };
    let _old = TIMERS.with_borrow_mut(|t| t.insert(id, (f, once)));
    id
}
/// 묶어 두지 않는 한 번짜리 타이머
pub fn after(ms: u32, f: impl FnOnce() + 'static) {
    let f = Cell::new(Some(f));
    begin_timer(ms, true, std::rc::Rc::new(move || if let Some(f) = f.take() { f() }));
}
// ───────────────────────── 창 만들기 ─────────────────────────
/// 메시지를 받아 처리했으면 Some(결과)
pub type Handler = std::rc::Rc<dyn Fn(HWND, u32, WPARAM, LPARAM) -> Option<LRESULT>>;
thread_local! { static WINDOWS: RefCell<HashMap<isize, Handler>> = RefCell::default(); }

unsafe extern "system" fn window_proc(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let f = WINDOWS.with_borrow(|t| t.get(&(h.0 as isize)).cloned());
    let r = f.and_then(|f| guard("창", || f(h, m, w, l)).flatten());
    if m == WM_NCDESTROY { let _gone = WINDOWS.with_borrow_mut(|t| t.remove(&(h.0 as isize))); }
    r.unwrap_or_else(|| unsafe { DefWindowProcW(h, m, w, l) })
}

/// 창 하나. at 은 (x, y, 폭, 높이), 부모가 있으면 부모 안 좌표. 처리기는 만든 뒤부터 불림
pub fn window(title: &str, style: WINDOW_STYLE, ex: WINDOW_EX_STYLE, at: Rect, parent: Option<HWND>, f: Handler) -> HWND {
    static ONCE: std::sync::Once = std::sync::Once::new();
    unsafe {
        ONCE.call_once(|| {
            let c = WNDCLASSW { lpfnWndProc: Some(window_proc), hInstance: module(), lpszClassName: w!("SoundBalancer_Window"),
                                hCursor: LoadCursorW(None, IDC_ARROW).unwrap_or_default(), hIcon: app_icon(), ..Default::default() };
            RegisterClassW(&c);
        });
        let t = wide(title);
        match CreateWindowExW(ex, w!("SoundBalancer_Window"), PCWSTR(t.as_ptr()), style, at.x, at.y, at.w, at.h, parent, None, Some(module()), None) {
            Ok(h) => { WINDOWS.with_borrow_mut(|m| m.insert(h.0 as isize, f)); h }
            Err(e) => { log(format!("창 만들기: {e}")); HWND::default() }
        }
    }
}

thread_local! { static OLD: RefCell<HashMap<isize, WNDPROC>> = RefCell::default(); }

unsafe extern "system" fn control_proc(h: HWND, m: u32, w: WPARAM, l: LPARAM) -> LRESULT {
    let id = h.0 as isize;
    let old = OLD.with_borrow(|t| t.get(&id).copied().flatten());
    let f = WINDOWS.with_borrow(|t| t.get(&id).cloned());
    let r = f.and_then(|f| guard("부품", || f(h, m, w, l)).flatten());
    if m == WM_NCDESTROY {
        let _gone = WINDOWS.with_borrow_mut(|t| t.remove(&id));
        OLD.with_borrow_mut(|t| t.remove(&id));
    }
    r.unwrap_or_else(|| unsafe { CallWindowProcW(old, h, m, w, l) })
}

/// Windows 기본 부품(EDIT, LISTBOX 등)을 만들고 메시지를 f 가 먼저 받음 (None 이면 원래대로)
pub fn control(class: &str, text: &str, style: WINDOW_STYLE, parent: HWND, f: Handler) -> HWND {
    let (c, t) = (wide(class), wide(text));
    match unsafe { CreateWindowExW(WINDOW_EX_STYLE(0), PCWSTR(c.as_ptr()), PCWSTR(t.as_ptr()), style | WS_CHILD, 0, 0, 0, 0, Some(parent), None, Some(module()), None) } {
        Ok(h) => {
            let id = h.0 as isize;
            WINDOWS.with_borrow_mut(|m| m.insert(id, f));
            OLD.with_borrow_mut(|m| m.insert(id, unsafe { std::mem::transmute::<isize, WNDPROC>(GetWindowLongPtrW(h, GWLP_WNDPROC)) }));
            unsafe { SetWindowLongPtrW(h, GWLP_WNDPROC, control_proc as *const () as isize) };
            h
        }
        Err(e) => { log(format!("{class} 만들기: {e}")); HWND::default() }
    }
}

pub fn app_icon() -> HICON { unsafe { LoadIconW(Some(module()), PCWSTR(1 as *const u16)) }.unwrap_or_default() }
pub fn lo(l: LPARAM) -> i32 { (l.0 & 0xFFFF) as i16 as i32 }
pub fn hi(l: LPARAM) -> i32 { (l.0 >> 16 & 0xFFFF) as i16 as i32 }

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn a_one_shot_leaves_nothing_behind() {
        let held = std::rc::Rc::new(());
        let (ran, h) = (std::rc::Rc::new(Cell::new(0)), held.clone());
        let r = ran.clone();
        after(60_000, move || { let _h = h; r.set(r.get() + 1); });
        let id = TIMERS.with_borrow(|t| *t.keys().next().unwrap());
        for _ in 0..2 { unsafe { timer_proc(HWND::default(), 0, id, 0) }; }
        assert_eq!((ran.get(), std::rc::Rc::strong_count(&held)), (1, 1));
        assert!(TIMERS.with_borrow(|t| t.is_empty()));
    }
    /// 끝난 타이머의 번호가 다른 타이머에 다시 쓰여도 헷갈리지 않음
    #[test]
    fn reused_timer_id() {
        let (old, new) = (Timer::default(), Timer::default());
        old.after(60_000, || {});
        let id = old.0.borrow().0;
        unsafe { timer_proc(HWND::default(), 0, id, 0) };   // old 가 끝남
        new.every(60_000, || {});
        let real = new.0.borrow().0;
        let job = TIMERS.with_borrow_mut(|t| t.remove(&real)).unwrap();
        TIMERS.with_borrow_mut(|t| t.insert(id, job));      // Windows 가 같은 번호를 다시 준 상황
        new.0.borrow_mut().0 = id;
        assert!(!old.is_on() && new.is_on());
        old.stop();
        assert!(new.is_on());
        let _ = unsafe { KillTimer(None, real) };
    }
}
