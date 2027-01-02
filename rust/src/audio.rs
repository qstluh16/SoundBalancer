//! 소리 세션(앱마다의 볼륨 칸), 전체 볼륨, 실행 중인 프로그램 찾기.
//!
//! 메모리: GetSessionEnumerator 는 부를 때마다 Windows 안에서 3 KB 쯤이 샘. 그래서 목록은 처음 한 번, 그 뒤에는
//! Windows 가 새 세션을 알려 줄 때나 10분마다만 만들고, 그 사이에는 기억해 둔 세션의 상태만 물음 (공짜)
use crate::config::{self, METER_FLOOR_DB, SYSTEM_SOUNDS, fold};
use std::cell::{Cell, RefCell};
use std::rc::Rc;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, LazyLock, Mutex, mpsc};
use std::time::{Duration, Instant};
use windows::Win32::Media::Audio::Endpoints::*;
use windows::Win32::Media::Audio::*;
use windows::Win32::System::Com::*;
use windows::core::{Interface, PCWSTR, PWSTR, Result, implement};

/// 프로그램이 켜진 뒤 지난 초
pub fn clock() -> f64 { static T: LazyLock<Instant> = LazyLock::new(Instant::now); T.elapsed().as_secs_f64() }
pub fn unix_now() -> f64 { std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0.0, |d| d.as_secs_f64()) }

// ───────────────────────── 엔진이 쓰는 모양 (시험에서는 가짜로 바꿈) ─────────────────────────
pub trait Volume { fn get(&self) -> Result<f32>; fn set(&self, v: f32) -> Result<()>; fn muted(&self) -> bool { false } }
pub trait LevelSource {
    fn level_db(&self) -> f64;
    /// −60 아래까지 (못 재면 None)
    fn deep_db(&self) -> Option<f64> { None }
    fn alive(&self) -> bool { true }
    /// 앱의 소리를 듣는 것: 우리 세션 안에서 돌아서 우리 볼륨만큼 고쳐 읽어야 함
    fn is_process(&self) -> bool;
    fn stop(&self) {}
    /// 정말로 듣기 시작했나 (해당 없으면 None)
    fn started(&self) -> Option<bool> { None }
    fn error(&self) -> String { String::new() }
}
pub trait Master { fn device(&self) -> String; fn max_db(&self) -> f64; fn get(&self) -> Result<f64>; fn set(&self, db: f64) -> Result<()>; }
pub trait Scanner {
    fn scan(&mut self) -> Result<Vec<Rc<Session>>>;
    fn own_volume(&self) -> Option<f64>;
    fn own_muted(&self) -> bool { false }
    fn default_device(&self) -> Option<String>;
    fn close(&mut self) {}
}

#[derive(Default)]
pub struct Session {
    pub ctl: Option<IAudioSessionControl2>, pub sid: String, pub device: String, pub name: String, pub ncf: String, pub persistent: String,
    /// processes::folder_key
    pub folder: String,
    pub pid: u32, pub skip: bool, pub own: bool,
    /// 아직 못 읽어서 건너뜀: 몇 번 다시 물었나
    pub tries: Cell<u32>,
    /// Windows 가 소리 줄이 돌고 있다고 함
    pub active: Cell<bool>, pub active_at: Cell<f64>,
    pub vol: Option<Rc<dyn Volume>>, pub meter: Option<IAudioMeterInformation>,
}
impl Session {
    pub fn state(&self) -> Option<AudioSessionState> { unsafe { self.ctl.as_ref()?.GetState() }.ok() }
    /// 상태를 새로 봄. None: 물을 수 없음, Some(true): 끝난 세션
    fn look(&self, now: f64) -> Option<bool> {
        let s = self.state()?;
        self.active.set(s == AudioSessionStateActive);
        if self.active.get() { self.active_at.set(now); }
        Some(s == AudioSessionStateExpired)
    }
}

struct SimpleVolume(ISimpleAudioVolume);
impl Volume for SimpleVolume {
    fn get(&self) -> Result<f32> { unsafe { self.0.GetMasterVolume() } }
    fn set(&self, v: f32) -> Result<()> { unsafe { self.0.SetMasterVolume(v, std::ptr::null()) } }
    fn muted(&self) -> bool { unsafe { self.0.GetMute() }.is_ok_and(|m| m.as_bool()) }
}

// ───────────────────────── 새 세션 알림 ─────────────────────────
type Job = Box<dyn FnOnce() + Send>;
/// Windows 는 여러 스레드 방식(MTA)에만 세션 알림을 보내는데 창은 그렇지 않음: 등록은 이 스레드에서
static MTA: LazyLock<Mutex<mpsc::Sender<Job>>> = LazyLock::new(|| {
    let (tx, rx) = mpsc::channel::<Job>();
    std::thread::spawn(move || {
        let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
        for job in rx { crate::sys::guard("세션 알림", job); }
    });
    Mutex::new(tx)
});
/// wait: 끝낼 때만. 느린 장치가 창을 멈추게 하면 안 됨
fn on_mta(f: impl FnOnce() + Send + 'static, wait: bool) {
    let (tx, rx) = mpsc::channel();
    let _ = MTA.lock().unwrap_or_else(|e| e.into_inner()).send(Box::new(move || { f(); let _ = tx.send(()); }));
    if wait { let _ = rx.recv_timeout(Duration::from_secs(3)); }
}

#[implement(IAudioSessionNotification)]
struct Notifier(Arc<AtomicBool>);
impl IAudioSessionNotification_Impl for Notifier_Impl {
    fn OnSessionCreated(&self, _new: windows::core::Ref<IAudioSessionControl>) -> Result<()> { self.0.store(true, Ordering::SeqCst); Ok(()) }
}
struct Registered(IAudioSessionManager2, IAudioSessionNotification);
// SAFETY: MTA 스레드에서만 만들고 쓰고 놓음
unsafe impl Send for Registered {}

pub fn enumerator() -> Result<IMMDeviceEnumerator> { unsafe { CoCreateInstance(&MMDeviceEnumerator, None, CLSCTX_ALL) } }
/// Windows 가 준 글자를 옮기고 놓아 줌
pub fn display_name(c: &IAudioSessionControl2) -> Option<String> { take(unsafe { c.GetDisplayName() }).ok() }
fn take(s: Result<PWSTR>) -> Result<String> { let p = s?; let t = unsafe { p.to_string() }.unwrap_or_default(); unsafe { CoTaskMemFree(Some(p.0.cast())) }; Ok(t) }
fn device_id(d: &IMMDevice) -> Result<String> { take(unsafe { d.GetId() }) }
fn default_render(en: &IMMDeviceEnumerator) -> Option<String> { unsafe { en.GetDefaultAudioEndpoint(eRender, eMultimedia) }.and_then(|d| device_id(&d)).ok() }

// ───────────────────────── 세션 지켜보기 ─────────────────────────
struct Device { id: String, manager: IAudioSessionManager2, mta: Arc<Mutex<Option<Registered>>> }
pub type Make = fn(&IAudioSessionControl2) -> Option<Session>;

/// 켜져 있는 모든 장치의 소리 세션 (내보내는 쪽 또는 녹음하는 쪽)
pub struct Watcher { flow: EDataFlow, make: Make, pub(crate) en: Option<IMMDeviceEnumerator>, devices: Vec<Device>, entries: Vec<Rc<Session>>, dirty: Arc<AtomicBool>, pub(crate) devices_at: f64, full_at: f64 }
impl Watcher {
    const DEVICES_S: f64 = 3.0;
    const FULL_S: f64 = 600.0;
    pub(crate) fn new(flow: EDataFlow, make: Make) -> Watcher { Watcher { flow, make, en: None, devices: vec![], entries: vec![], dirty: Arc::new(AtomicBool::new(true)), devices_at: -1e9, full_at: -1e9 } }
    pub(crate) fn dirty(&self) { self.dirty.store(true, Ordering::SeqCst); }

    fn refresh_devices(&mut self, now: f64) -> Result<()> {
        self.devices_at = now;
        if self.en.is_none() { self.en = Some(enumerator()?); }
        let mut seen = vec![];
        unsafe {
            let all = self.en.as_ref().unwrap().EnumAudioEndpoints(self.flow, DEVICE_STATE_ACTIVE)?;
            for i in 0..all.GetCount()? {
                let d = all.Item(i)?;
                let id = device_id(&d)?;
                seen.push(id.clone());
                if self.devices.iter().any(|x| x.id == id) { continue; }
                let Ok(manager) = d.Activate::<IAudioSessionManager2>(CLSCTX_ALL, None) else { continue };
                let mta = self.register(&id);
                self.devices.push(Device { id, manager, mta });
                self.dirty();
            }
        }
        for id in self.devices.iter().map(|d| d.id.clone()).filter(|d| !seen.contains(d)).collect::<Vec<_>>() { self.forget(&id, false); self.dirty(); }
        Ok(())
    }
    fn register(&self, id: &str) -> Arc<Mutex<Option<Registered>>> {
        let slot = Arc::new(Mutex::new(None));
        let (out, id, dirty) = (slot.clone(), crate::sys::wide(id), self.dirty.clone());
        on_mta(move || {
            let made = || -> Result<Registered> { unsafe {
                let m: IAudioSessionManager2 = enumerator()?.GetDevice(PCWSTR(id.as_ptr()))?.Activate(CLSCTX_ALL, None)?;
                let _ = m.GetSessionEnumerator()?;   // 이것을 한 번 부른 뒤에야 알림이 옴
                let n: IAudioSessionNotification = Notifier(dirty.clone()).into();
                m.RegisterSessionNotification(&n)?;
                Ok(Registered(m, n))
            } };
            if let Ok(r) = made() { *out.lock().unwrap() = Some(r); dirty.store(true, Ordering::SeqCst); }   // 등록하기 전에 열린 세션
        }, false);
        slot
    }
    fn forget(&mut self, id: &str, wait: bool) {
        let Some(i) = self.devices.iter().position(|d| d.id == id) else { return };
        let d = self.devices.remove(i);
        // (같은 줄에서 기다리고 있을 등록이 끝난 뒤에)
        on_mta(move || if let Some(r) = d.mta.lock().unwrap().take() { let _ = unsafe { r.0.UnregisterSessionNotification(&r.1) }; }, wait);
        self.entries.retain(|e| e.device != id);
    }

    fn make(&self, ctl: IAudioSessionControl2, sid: &str, device: &str) -> Option<Session> {
        let e = (self.make)(&ctl)?;
        Some(Session { ctl: Some(ctl), sid: sid.into(), device: device.into(), active: Cell::new(true), ..e })
    }
    /// 지금의 세션들
    pub fn refresh(&mut self) -> Vec<Rc<Session>> {
        let now = clock();
        if (self.en.is_none() || now - self.devices_at >= Self::DEVICES_S) && self.refresh_devices(now).is_err() { self.en = None; }
        if self.dirty.swap(false, Ordering::SeqCst) || now - self.full_at >= Self::FULL_S {
            self.full_at = now;
            let mut seen = vec![];
            for (id, m) in self.devices.iter().map(|d| (d.id.clone(), d.manager.clone())).collect::<Vec<_>>() {
                let Ok((list, n)) = (unsafe { m.GetSessionEnumerator().and_then(|l| { let n = l.GetCount()?; Ok((l, n)) }) }) else {
                    // 소리 서비스가 다시 시작됨: 이것은 다시는 동작하지 않음. 버리면 다음 장치 확인 때 새로 엶
                    self.forget(&id, false);
                    continue;
                };
                for i in 0..n {
                    let Ok(ctl) = unsafe { list.GetSession(i) }.and_then(|c| c.cast::<IAudioSessionControl2>()) else { continue };
                    let Ok(sid) = take(unsafe { ctl.GetSessionInstanceIdentifier() }) else { continue };
                    if !self.entries.iter().any(|e| e.sid == sid) {
                        let e = self.make(ctl.clone(), &sid, &id).unwrap_or_else(|| Session { ctl: Some(ctl), sid: sid.clone(), device: id.clone(), skip: true, ..Default::default() });
                        self.entries.push(Rc::new(e));
                    }
                    seen.push(sid);
                }
            }
            self.entries.retain(|e| seen.contains(&e.sid));
            for e in &self.entries { e.look(now); }
        } else {
            for e in std::mem::take(&mut self.entries) {
                match e.look(now) {
                    None => { self.dirty(); continue; }   // 보통의 닫힘이 아님: 목록을 다시
                    Some(true) => continue,
                    _ => {}
                }
                // 막 켜진 앱은 아직 이름을 읽을 수 없기도 함
                let again = if e.skip && e.tries.replace(e.tries.get() + 1) < 10 { e.ctl.clone().and_then(|c| self.make(c, &e.sid, &e.device)) } else { None };
                self.entries.push(again.map_or(e, Rc::new));
            }
        }
        self.entries.iter().filter(|e| !e.skip).cloned().collect()
    }
    pub fn close(&mut self) { for id in self.devices.iter().map(|d| d.id.clone()).collect::<Vec<_>>() { self.forget(&id, true); } }
}

/// 마이크를 열지 않고 듣는 "내 마이크": 지금 녹음하는 앱의 미터를 읽음.
/// 우리가 마이크를 열면 블루투스 헤드셋이 통화 음질로 바뀜
pub struct CaptureMeter { watcher: RefCell<Watcher>, recording: RefCell<Vec<Rc<Session>>>, at: Cell<f64> }
impl Default for CaptureMeter {
    fn default() -> Self {
        fn make(c: &IAudioSessionControl2) -> Option<Session> {
            let pid = unsafe { c.GetProcessId() }.ok()?;
            (pid != std::process::id()).then_some(Session { meter: Some(c.cast().ok()?), pid, ..Default::default() })
        }
        CaptureMeter { watcher: RefCell::new(Watcher::new(eCapture, make)), recording: RefCell::default(), at: Cell::new(-1e9) }
    }
}
impl CaptureMeter { pub fn active(&self) -> bool { !self.recording.borrow().is_empty() } }
impl LevelSource for CaptureMeter {
    fn level_db(&self) -> f64 {
        let now = clock();
        if now - self.at.get() >= 0.5 {
            self.at.set(now);
            *self.recording.borrow_mut() = self.watcher.borrow_mut().refresh().into_iter().filter(|e| e.active.get()).collect();
        }
        let mut peak = 0f32;
        for m in self.recording.borrow().iter().filter_map(|e| e.meter.as_ref()) { peak = peak.max(unsafe { m.GetPeakValue() }.unwrap_or(0.0)); }
        if peak > 0.001 { (20.0 * (peak as f64).log10()).max(METER_FLOOR_DB) } else { METER_FLOOR_DB }
    }
    fn is_process(&self) -> bool { false }
    fn stop(&self) { self.watcher.borrow_mut().close(); self.recording.borrow_mut().clear(); }
}

/// 출력 장치의 전체 볼륨(dB): 한 앱을 100 % 보다 키울 때
pub struct MasterVolume { v: IAudioEndpointVolume, id: String, min: f64, max: f64 }
impl MasterVolume {
    /// 기본 출력, 또는 이 번호의 장치
    pub fn open(id: Option<&str>) -> Result<MasterVolume> {
        unsafe {
            let en = enumerator()?;
            let d = match id { None => en.GetDefaultAudioEndpoint(eRender, eMultimedia)?, Some(i) => en.GetDevice(PCWSTR(crate::sys::wide(i).as_ptr()))? };
            let v: IAudioEndpointVolume = d.Activate(CLSCTX_ALL, None)?;
            let (mut lo, mut hi, mut step) = (0.0, 0.0, 0.0);
            v.GetVolumeRange(&mut lo, &mut hi, &mut step)?;
            Ok(MasterVolume { v, id: device_id(&d)?, min: lo as f64, max: hi as f64 })
        }
    }
}
impl Master for MasterVolume {
    fn device(&self) -> String { self.id.clone() }
    fn max_db(&self) -> f64 { self.max }
    fn get(&self) -> Result<f64> { unsafe { self.v.GetMasterVolumeLevel() }.map(|v| v as f64) }
    fn set(&self, db: f64) -> Result<()> { unsafe { self.v.SetMasterVolumeLevel(db.min(self.max).max(self.min) as f32, std::ptr::null()) } }
}

/// 켜져 있는 모든 출력 장치의 소리 세션
pub struct SessionScanner { w: Watcher, own: Option<f64>, muted: bool, device: Option<String>, device_at: f64 }
impl Default for SessionScanner {
    fn default() -> Self {
        fn make(c: &IAudioSessionControl2) -> Option<Session> {
            let pid = unsafe { c.GetProcessId() }.ok()?;
            let vol: Rc<dyn Volume> = Rc::new(SimpleVolume(c.cast().ok()?));
            let persistent = take(unsafe { c.GetSessionIdentifier() }).ok()?;
            let e = Session { pid, vol: Some(vol), persistent, ..Default::default() };
            if pid == std::process::id() { return Some(Session { own: true, ..e }); }   // 우리가 듣는 줄들이 여기 있음
            if pid == 0 { return Some(Session { name: "Windows 시스템 소리".into(), ncf: SYSTEM_SOUNDS.into(), ..e }); }   // 전체 볼륨을 키울 때만 맞춤
            let name = processes::name(pid, 0.5)?;   // 새로 봄: Windows 는 번호를 다시 쓰고, 이 이름은 계속 남음
            Some(Session { ncf: fold(&name), name, folder: processes::folder_key(processes::folder(pid).as_deref().unwrap_or("")), ..e })
        }
        SessionScanner { w: Watcher::new(eRender, make), own: None, muted: false, device: None, device_at: -1e9 }
    }
}
impl Scanner for SessionScanner {
    fn scan(&mut self) -> Result<Vec<Rc<Session>>> {
        let now = clock();
        let (own, rest): (Vec<_>, Vec<_>) = self.w.refresh().into_iter().partition(|e| e.own);
        let vols: Vec<_> = own.iter().filter_map(|e| e.vol.clone()).collect();
        self.own = vols.iter().filter_map(|v| v.get().ok()).map(|v| v as f64).reduce(f64::min);
        self.muted = vols.iter().any(|v| v.muted());
        if now - self.device_at >= 3.0 && let Some(en) = &self.w.en { self.device_at = now; self.device = default_render(en); }
        Ok(rest)
    }
    fn own_volume(&self) -> Option<f64> { self.own }
    fn own_muted(&self) -> bool { self.muted }
    fn default_device(&self) -> Option<String> { self.device.clone() }
    fn close(&mut self) { self.w.close(); }
}

// ───────────────────────── 실행 중인 프로그램 ─────────────────────────
pub mod processes {
    use super::*;
    use crate::sys::from_wide;
    use std::collections::{BTreeMap, BTreeSet};
    use windows::Win32::Foundation::*;
    use windows::Win32::System::Diagnostics::ToolHelp::*;
    use windows::Win32::System::Threading::*;
    use windows::Win32::UI::WindowsAndMessaging::*;

    #[derive(Clone, Debug)]
    pub struct WindowApp { pub name: String, pub pid: u32, pub title: String }
    /// 번호 → (이름, 부모 번호)
    type Snap = BTreeMap<u32, (String, u32)>;
    thread_local! { static SNAP: RefCell<(f64, Snap)> = const { RefCell::new((-1e9, BTreeMap::new())) }; }

    fn refresh() {
        unsafe {
            let Ok(h) = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0) else { return };
            let (mut m, mut e) = (Snap::new(), PROCESSENTRY32W { dwSize: size_of::<PROCESSENTRY32W>() as u32, ..Default::default() });
            let mut more = Process32FirstW(h, &mut e).is_ok();
            while more { m.insert(e.th32ProcessID, (from_wide(&e.szExeFile), e.th32ParentProcessID)); more = Process32NextW(h, &mut e).is_ok(); }
            let _ = CloseHandle(h);
            SNAP.set((clock(), m));
        }
    }
    fn age() -> f64 { clock() - SNAP.with_borrow(|s| s.0) }
    fn known(pid: u32) -> Option<String> { SNAP.with_borrow(|s| s.1.get(&pid).map(|i| i.0.clone())) }
    fn same(a: &str, b: &str) -> bool { fold(a) == fold(b) }

    /// 실행 파일 이름 ("Spotify.exe"). 없어졌으면 None. ttl: 이만큼 묵은 목록까지 믿음
    pub fn name(pid: u32, ttl: f64) -> Option<String> {
        if age() < ttl && let Some(n) = known(pid) { return Some(n); }
        if age() > 0.2 { refresh(); }
        known(pid).or_else(|| exe_path(pid).and_then(|p| p.rsplit('\\').next().map(Into::into)))   // 방금 만든 목록보다도 뒤에 켜짐
    }
    pub fn pid_alive(pid: u32, n: &str) -> bool { name(pid, 5.0).is_some_and(|c| same(&c, n)) }
    /// 창이 없는 앱(트레이로 닫힘)의 본체: 같은 이름의 프로그램이 켠 것이 아닌 것
    pub fn main_pid(n: &str) -> Option<u32> {
        refresh();
        SNAP.with_borrow(|s| s.1.iter().find(|(_, i)| same(&i.0, n) && !s.1.get(&i.1).is_some_and(|p| same(&p.0, n))).map(|x| *x.0))
    }
    /// 켜져 있는 앱의 실행 파일 (아이콘용)
    pub fn path_of(n: &str) -> Option<String> {
        if age() > 5.0 { refresh(); }
        let pids: Vec<u32> = SNAP.with_borrow(|s| s.1.iter().filter(|(_, i)| same(&i.0, n)).map(|x| *x.0).collect());
        pids.into_iter().find_map(exe_path)
    }
    fn exe_path(pid: u32) -> Option<String> {
        unsafe {
            let h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid).ok()?;
            let (mut b, mut n) = (vec![0u16; 1024], 1024);
            let ok = QueryFullProcessImageNameW(h, PROCESS_NAME_WIN32, PWSTR(b.as_mut_ptr()), &mut n).is_ok();
            let _ = CloseHandle(h);
            ok.then(|| from_wide(&b))
        }
    }
    /// 실행 파일이 있는 폴더 (끝에 \)
    pub fn folder(pid: u32) -> Option<String> { let p = exe_path(pid)?; p.rfind('\\').map(|i| p[..i].trim_end_matches('\\').to_string() + "\\") }
    /// 이름이 같은 앱을 가름 (client-win64-shipping.exe 인 게임이 많음): 폴더에서 버전 번호를 뺀 것이라 업데이트해도 같음.
    /// "": 모르거나, 켤 때마다 임시 폴더에 새로 풀리는 앱
    pub fn folder_key(folder: &str) -> String {
        let f = fold(folder);
        if f.contains(r"\temp\") { return String::new(); }
        let (c, mut o, mut i): (Vec<char>, _, _) = (f.chars().collect(), String::new(), 0);
        let digits = |mut j: usize| { while c.get(j).is_some_and(|d| d.is_ascii_digit()) { j += 1; } j };
        while i < c.len() {
            let mut end = digits(i);
            let first = end;
            while end > i && c.get(end) == Some(&'.') && digits(end + 1) > end + 1 { end = digits(end + 1); }
            if end > first { o.push('#'); i = end; } else if first > i { o.extend(&c[i..first]); i = first; } else { o.push(c[i]); i += 1; }
        }
        o
    }
    /// 이 앱이 켰을 뿐인 다른 앱(디스코드 링크로 열린 브라우저)인가, 도우미인가: 상관없는 폴더에 있으면 다른 앱. 모르면 도우미
    pub fn is_other_app(folder: Option<&str>, other: Option<&str>, other_name: &str) -> bool {
        let (Some(a), Some(b)) = (folder, other) else { return false };
        let (a, b) = (fold(a), fold(b));
        fold(other_name) != "msedgewebview2.exe" && !a.starts_with(&b) && !b.starts_with(&a)
    }
    /// 이 프로그램과 그 자식들, (셸 전까지의) 부모들. 그 밑에서 켜진 다른 앱은 빼고 strangers 에 넣음
    pub fn family(root: u32, strangers: &mut BTreeSet<u32>) -> BTreeSet<u32> {
        const STOP: [&str; 10] = ["explorer.exe", "services.exe", "winlogon.exe", "wininit.exe", "userinit.exe", "cmd.exe", "powershell.exe", "pwsh.exe", "python.exe", "pythonw.exe"];
        refresh();
        let snap = SNAP.with_borrow(|s| s.1.clone());
        let mut out = BTreeSet::from([root]);
        if !snap.contains_key(&root) { return out; }
        let kids = |p: u32| snap.iter().filter(move |(k, i)| i.1 == p && **k != p).map(|x| *x.0);
        let (home, mut stack, mut visited) = (folder(root), vec![root], BTreeSet::new());
        while let Some(p) = stack.pop() {
            if !visited.insert(p) { continue; }
            // (다른 앱의 자식도 다른 앱: 이 앱을 듣는 귀에는 그 소리까지 다 들림)
            if p != root && (strangers.contains(&p) || is_other_app(home.as_deref(), folder(p).as_deref(), &snap[&p].0)) { strangers.insert(p); strangers.extend(kids(p)); } else { out.insert(p); }
            stack.extend(kids(p));
        }
        let mut now = root;
        for _ in 0..32 {
            let Some((_, parent)) = snap.get(&now) else { break };
            let Some((n, _)) = snap.get(parent).filter(|_| *parent != 0 && *parent != now) else { break };
            if STOP.contains(&fold(n).as_str()) || is_other_app(home.as_deref(), folder(*parent).as_deref(), n) { break; }
            out.insert(*parent);
            now = *parent;
        }
        out
    }
    /// 보이고 제목이 있는 모든 창
    pub fn windowed_apps() -> Vec<WindowApp> {
        unsafe extern "system" fn each(h: HWND, l: LPARAM) -> windows::core::BOOL {
            unsafe {
                let out = &mut *(l.0 as *mut Vec<(u32, String)>);
                if IsWindowVisible(h).as_bool() && GetWindowTextLengthW(h) > 0 { out.push((crate::sys::pid_of(h), crate::ui::text_of(h))); }
            }
            true.into()
        }
        let mut all: Vec<(u32, String)> = vec![];
        let _ = unsafe { EnumWindows(Some(each), LPARAM(&raw mut all as isize)) };
        let mut out: Vec<WindowApp> = vec![];
        for (pid, title) in all {
            let Some(name) = name(pid, 5.0) else { continue };
            match out.iter_mut().find(|a| a.pid == pid && a.name == name) { Some(a) => a.title = title, None => out.push(WindowApp { name, pid, title }) }
        }
        out
    }
    /// 켜져 있는 이 프로그램의 다른 실행 (어느 판이든)
    pub fn other_instances() -> Vec<(u32, String)> {
        refresh();
        SNAP.with_borrow(|s| s.1.iter().filter(|(p, i)| { let n = fold(&i.0); **p != std::process::id() && n.ends_with(".exe") && config::is_self_app(&n) }).map(|(p, i)| (*p, i.0.clone())).collect())
    }
    pub fn kill(pids: &[u32]) {
        unsafe {
            let all: Vec<HANDLE> = pids.iter().filter_map(|p| OpenProcess(PROCESS_TERMINATE | PROCESS_SYNCHRONIZE, false, *p).ok()).collect();
            for h in &all { let _ = TerminateProcess(*h, 1); }
            for h in all { WaitForSingleObject(h, 3000); let _ = CloseHandle(h); }
        }
    }
    /// 안 쓰는 메모리를 Windows 에 돌려줌 (필요하면 다시 가져옴)
    pub fn trim() { let _ = unsafe { windows::Win32::System::ProcessStatus::EmptyWorkingSet(GetCurrentProcess()) }; }
    /// 앱 하나의 소리를 듣기: Windows 10 2004 (빌드 19041)부터
    pub fn is_supported() -> bool {
        use windows::Win32::System::SystemInformation::OSVERSIONINFOW;
        #[link(name = "ntdll")]
        unsafe extern "system" { fn RtlGetVersion(i: *mut OSVERSIONINFOW) -> i32; }
        let mut i = OSVERSIONINFOW { dwOSVersionInfoSize: size_of::<OSVERSIONINFOW>() as u32, ..Default::default() };
        unsafe { RtlGetVersion(&mut i) == 0 && (i.dwMajorVersion, i.dwBuildNumber) >= (10, 19041) }
    }
}
