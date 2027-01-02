//! 업데이트: 깃허브 릴리스에서 새 버전을 찾아 받고(SHA-256 확인) exe 를 바꿔 끼움. 숨은 보조 프로그램은 쓰지 않음 (백신 오탐 방지)
use crate::app::App;
use crate::startup::{exe, home, same_path};
use crate::config::{NAME, VERSION};
use crate::sys::{self, wide};
use crate::ui::{Btn, Node, WAIT, enabled, message};
use std::cell::Cell;
use std::path::{Path, PathBuf};
use std::rc::Rc;
use windows::Data::Json::JsonObject;
use windows::Win32::Foundation::HWND;
use windows::Win32::Networking::WinHttp::*;
use windows::Win32::Security::Cryptography::{BCRYPT_SHA256_ALG_HANDLE, BCryptHash};
use windows::Win32::UI::Shell::{FO_DELETE, FOF_ALLOWUNDO, FOF_NOCONFIRMATION, FOF_NOERRORUI, FOF_SILENT, SHFILEOPSTRUCTW, SHFileOperationW};
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONINFORMATION, MB_ICONWARNING, MB_OK, MB_YESNO};
use windows::core::{PCWSTR, w};

const REPO: &str = "qstluh16/SoundBalancer";
const FILES: &str = "https://github.com/qstluh16/SoundBalancer/releases/download/";

#[derive(Debug, Clone, PartialEq)]
pub struct Release { pub version: String, pub url: String, pub sha: String, pub size: usize }
type R<T> = Result<T, String>;
fn text(e: impl std::fmt::Display) -> String { e.to_string() }

// ── GitHub ──
struct Net(*mut core::ffi::c_void);
impl Drop for Net { fn drop(&mut self) { if !self.0.is_null() { let _ = unsafe { WinHttpCloseHandle(self.0) }; } } }
impl Net { fn ok(h: *mut core::ffi::c_void) -> R<Net> { if h.is_null() { Err(text(windows::core::Error::from_thread())) } else { Ok(Net(h)) } } }

/// https 주소의 내용. max 보다 크면 오류
fn get(url: &str, max: usize) -> R<Vec<u8>> {
    let (host, path) = url.strip_prefix("https://").and_then(|u| u.split_once('/')).ok_or("주소가 잘못됨")?;
    unsafe {
        let s = Net::ok(WinHttpOpen(w!("SoundBalancer"), WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, None, None, 0))?;
        WinHttpSetTimeouts(s.0, 15000, 15000, 15000, 15000).map_err(text)?;
        let c = Net::ok(WinHttpConnect(s.0, PCWSTR(wide(host).as_ptr()), 443, 0))?;
        let r = Net::ok(WinHttpOpenRequest(c.0, w!("GET"), PCWSTR(wide(&format!("/{path}")).as_ptr()), None, None, std::ptr::null(), WINHTTP_FLAG_SECURE))?;
        WinHttpSendRequest(r.0, None, None, 0, 0, 0).map_err(text)?;
        WinHttpReceiveResponse(r.0, std::ptr::null_mut()).map_err(text)?;
        let (mut code, mut n) = (0u32, 4u32);
        WinHttpQueryHeaders(r.0, WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER, None, Some((&raw mut code).cast()), &mut n, std::ptr::null_mut()).map_err(text)?;
        if code != 200 { return Err(format!("서버 응답 {code}")); }
        let (mut all, mut buf) = (vec![], vec![0u8; 65536]);
        loop {
            let mut n = 0;
            WinHttpReadData(r.0, buf.as_mut_ptr().cast(), buf.len() as u32, &mut n).map_err(text)?;
            if n == 0 { return Ok(all); }
            all.extend_from_slice(&buf[..n as usize]);
            if all.len() > max { return Err("받은 파일의 크기가 다릅니다.".into()); }
        }
    }
}
fn latest() -> R<Option<Release>> { newer(&String::from_utf8_lossy(&get(&format!("https://api.github.com/repos/{REPO}/releases/latest"), 2_000_000)?), VERSION) }

fn numbers(v: &str) -> Option<Vec<u32>> { v.trim_start_matches('v').trim_end_matches('b').split('.').map(|n| n.parse().ok()).collect() }

/// 깃허브 응답의 릴리스가 current 보다 새 버전이면 그것. 1.5.2b 는 1.5.2 에서 고쳤지만 안 올린 판이라 1.5.2 와 같게 봄
pub fn newer(json: &str, current: &str) -> R<Option<Release>> {
    let bad = |_| "깃허브 응답을 읽을 수 없습니다.".to_string();
    let d = JsonObject::Parse(&windows::core::HSTRING::from(json)).map_err(bad)?;
    let tag = d.GetNamedString(&"tag_name".into()).map_err(bad)?.to_string();
    let v = numbers(&tag).ok_or("버전을 읽을 수 없습니다.")?;
    if Some(&v) <= numbers(current).as_ref() { return Ok(None); }
    let version = v.iter().map(u32::to_string).collect::<Vec<_>>().join(".");
    let mut exes = vec![];
    for a in d.GetNamedArray(&"assets".into()).map_err(bad)? {
        let a = a.GetObject().map_err(bad)?;
        let s = |k: &str| a.GetNamedString(&k.into()).map(|s| s.to_string()).unwrap_or_default();
        let (url, digest) = (s("browser_download_url"), s("digest"));
        // C# 판도 같은 곳에 올라감: 그 파일을 받으면 C# 판으로 바뀌어 버림
        if url.contains("/SoundBalancerRust") && url.to_ascii_lowercase().ends_with(".exe") { exes.push((url, digest, a)); }
    }
    if let Some((url, digest, a)) = exes.into_iter().next() && let Some(sha) = digest.strip_prefix("sha256:") && url.starts_with(FILES) {
        return Ok(Some(Release { version, url, sha: sha.to_lowercase(), size: a.GetNamedNumber(&"size".into()).map_err(bad)? as usize }));
    }
    Err(format!("새 버전 v{version} 이 있지만 이 프로그램(러스트판)의 파일을 확인할 수 없습니다."))
}

pub fn sha256(data: &[u8]) -> String {
    let mut h = [0u8; 32];
    let _ = unsafe { BCryptHash(BCRYPT_SHA256_ALG_HANDLE, None, data, &mut h) };
    h.iter().map(|b| format!("{b:02x}")).collect()
}

// ── 파일 바꾸기 ──
/// "앱 v1.2.3.exe" → "앱 v1.3.0.exe" (버전이 없는 이름은 그대로)
pub fn new_name(path: &Path, version: &str) -> PathBuf {
    let name: Vec<char> = path.file_name().unwrap_or_default().to_string_lossy().chars().collect();
    let digits = |mut i: usize| { let s = i; while name.get(i).is_some_and(char::is_ascii_digit) { i += 1; } (i > s).then_some(i) };
    let dot = |i: usize| (name.get(i) == Some(&'.')).then_some(i + 1);
    for s in 0..name.len() {
        let end = digits(s).and_then(dot).and_then(digits).and_then(dot).and_then(digits);
        if let Some(mut e) = end {
            if name.get(e) == Some(&'b') { e += 1; }
            return path.with_file_name(format!("{}{version}{}", name[..s].iter().collect::<String>(), name[e..].iter().collect::<String>()));
        }
    }
    path.into()
}
fn with(p: &Path, ext: &str) -> PathBuf { let mut s = p.as_os_str().to_owned(); s.push(ext); s.into() }

/// 새 exe 를 target 옆에 둠. 실행 중인 exe 는 덮어쓸 수 없지만 이름은 바꿀 수 있음. olds: 나중에 치울 파일
pub fn place(data: &[u8], target: &Path, version: &str, olds: &mut Vec<PathBuf>) -> std::io::Result<PathBuf> {
    let dest = new_name(target, version);
    let (part, aside) = (with(&dest, ".part"), with(&dest, ".old"));
    let mut moved = false;
    let mut work = || {
        std::fs::write(&part, data)?;
        if dest.exists() { std::fs::rename(&dest, &aside)?; moved = true; }
        std::fs::rename(&part, &dest)
    };
    if let Err(e) = work() {
        let _ = std::fs::remove_file(&part);
        if moved { std::fs::rename(&aside, &dest)?; }
        return Err(e);
    }
    if moved { olds.push(aside); }
    if !same_path(&dest, target) { olds.push(target.into()); }
    Ok(dest)
}

/// 사용자가 여는 exe 를 기억: 로그인 사본에서 업데이트해도 그 파일이 바뀌게
pub fn save_source(exe: &Path) { let _ = std::fs::create_dir_all(home()); let _ = std::fs::write(home().join("source.txt"), &*exe.to_string_lossy()); }

fn target() -> PathBuf {
    let exe = exe();
    if exe.parent().is_some_and(|p| same_path(p, &home())) && let Ok(s) = std::fs::read_to_string(home().join("source.txt")) {
        let source = PathBuf::from(s.trim());
        if source.is_file() { return source; }
    }
    exe
}
fn old_note() -> PathBuf { home().join("update_old.txt") }

fn install(r: &Release, resume: bool) -> R<()> {
    let data = get(&r.url, r.size)?;
    if data.len() != r.size || sha256(&data) != r.sha { return Err("받은 파일이 깃허브의 파일과 다릅니다.".into()); }
    let mut olds = vec![];
    let dest = place(&data, &target(), &r.version, &mut olds).map_err(text)?;
    let start = || -> std::io::Result<()> {
        std::fs::create_dir_all(home())?;
        std::fs::write(old_note(), olds.iter().map(|p| format!("{}\r\n", p.display())).collect::<String>())?;
        std::process::Command::new(&dest).arg(format!("--updated={}", sys::own_pid())).args(resume.then_some("--resume")).spawn().map(|_| ())
    };
    start().map_err(|e| {
        let _ = std::fs::remove_file(old_note());
        let _ = std::fs::remove_file(&dest);
        let aside = with(&dest, ".old");
        if olds.contains(&aside) { let _ = std::fs::rename(aside, &dest); }
        text(e)
    })
}

pub fn recycle(p: &Path) -> bool {
    let from: Vec<u16> = p.to_string_lossy().encode_utf16().chain([0, 0]).collect();
    let mut o = SHFILEOPSTRUCTW { wFunc: FO_DELETE, pFrom: PCWSTR(from.as_ptr()), fFlags: (FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI).0 as u16, ..Default::default() };
    unsafe { SHFileOperationW(&mut o) == 0 }
}

/// 시작할 때 가장 먼저: 앞 버전이 끝나기를 기다렸다가 그 파일을 휴지통으로 보냄
pub fn after_update(args: &[String]) {
    use windows::Win32::System::Threading::{OpenProcess, PROCESS_SYNCHRONIZE, WaitForSingleObject};
    for pid in args.iter().filter_map(|a| a.strip_prefix("--updated=")?.parse().ok()) {
        if let Ok(h) = unsafe { OpenProcess(PROCESS_SYNCHRONIZE, false, pid) } { unsafe { WaitForSingleObject(h, 15000); let _ = windows::Win32::Foundation::CloseHandle(h); } }
    }
    let Ok(list) = std::fs::read_to_string(old_note()) else { return };
    for old in list.lines().map(PathBuf::from).filter(|p| p.is_file() && !same_path(p, &exe())) {
        use std::os::windows::fs::OpenOptionsExt;
        let free = std::fs::OpenOptions::new().read(true).write(true).share_mode(0).open(&old).is_ok();
        if !free || !recycle(&old) { return; }   // 아직 쓰는 중이면 다음 실행 때
    }
    let _ = std::fs::remove_file(old_note());
}

// ── 화면 ──
thread_local! { static AUTO_DONE: Cell<bool> = const { Cell::new(false) }; static BUSY: Cell<bool> = const { Cell::new(false) }; }
fn title() -> String { format!("{NAME} 업데이트") }
fn asked() -> String { std::fs::read_to_string(home().join("update_asked.txt")).unwrap_or_default().trim().into() }
fn mark_asked(v: &str) -> bool { let _ = std::fs::create_dir_all(home()); std::fs::write(home().join("update_asked.txt"), v).is_ok() }

/// 창이 처음 떴을 때: 새 버전이 있으면 알려 줌. 버전마다 한 번만. 인터넷이 안 되면 조용히 넘어감
pub fn auto_check(app: &Rc<App>) {
    if AUTO_DONE.replace(true) || *sys::TEST_MODE { return; }
    let app = app.clone();
    sys::background(latest, move |r| if let Ok(Some(r)) = r { offer(app, r); });
}

fn offer(app: Rc<App>, r: Release) {
    if BUSY.get() || asked() == r.version { return; }
    let h = Some(app.h.get()).filter(|h| app.window_visible() && enabled(*h));
    // 트레이로 닫았거나 다른 창이 떠 있으면 창이 돌아올 때까지 기다림
    let Some(h) = h else { if !app.quitting() { sys::after(1000, move || offer(app, r)); } return };
    if !mark_asked(&r.version) { return; }   // 기억할 수 없으면 매번 묻게 되므로 묻지 않음
    if ask(h, &r, "[아니요]를 누르면 이 버전은 다시 알리지 않습니다.\n나중에 [설정]의 [업데이트 확인]에서 할 수 있습니다.") { start(app, r, || {}); }
}
fn ask(h: HWND, r: &Release, note: &str) -> bool {
    message(h, &format!("새 버전 v{} 이 있습니다. (지금 v{VERSION})\n업데이트할까요? 받은 뒤 프로그램이 다시 켜집니다.\n\n{note}", r.version), &title(), MB_YESNO | MB_ICONINFORMATION)
}
fn start(app: Rc<App>, r: Release, failed: impl FnOnce() + 'static) {
    BUSY.set(true);
    WAIT.set(true);
    let resume = app.running() || app.paused();
    sys::background(move || install(&r, resume), move |x| {
        BUSY.set(false);
        WAIT.set(false);
        let Err(e) = x else { app.quit(); return };
        failed();
        message(app.h.get(), &format!("업데이트하지 못했습니다. 지금 버전을 그대로 씁니다.\n({e})\n\n직접 받기: https://github.com/{REPO}/releases/latest"), &title(), MB_OK | MB_ICONWARNING);
    });
}

/// [업데이트 확인] 버튼
pub fn check(app: &Rc<App>, button: &Rc<Btn>) {
    if BUSY.replace(true) { return; }
    let (app, b, old) = (app.clone(), Rc::downgrade(button), button.b().text());
    let label = move |t: &str| if let Some(b) = b.upgrade() { b.set(t); };
    label("확인하는 중…");
    sys::background(latest, move |r| {
        BUSY.set(false);
        label(&old);
        if app.quitting() { return; }
        let h = app.h.get();
        match r {
            Err(e) => { message(h, &format!("깃허브에서 새 버전을 확인하지 못했습니다.\n인터넷 연결을 확인하고 다시 눌러 주세요.\n({e})"), &title(), MB_OK | MB_ICONWARNING); }
            Ok(None) => { message(h, &format!("최신 버전입니다. (v{VERSION})"), &title(), MB_OK | MB_ICONINFORMATION); }
            Ok(Some(r)) => {
                mark_asked(&r.version);
                if ask(h, &r, "설정은 그대로 이어집니다.") { label("받는 중…"); start(app, r, move || label(&old)); }
            }
        }
    });
}

#[cfg(test)]
mod tests {
    use super::*;

    fn json(tag: &str, url: &str, digest: &str) -> String { format!(r#"{{"tag_name":"{tag}","assets":[{{"browser_download_url":"https://x/readme.txt"}},{{"browser_download_url":"{url}","digest":{digest},"size":3}}]}}"#) }

    #[test]
    fn finds_newer_release() {
        let url = "https://github.com/qstluh16/SoundBalancer/releases/download/v1.10.0/SoundBalancerRust-v1.10.0.exe";
        let ok = json("v1.10.0", url, r#""sha256:AB""#);
        assert_eq!(newer(&ok, "1.9.9b").unwrap(), Some(Release { version: "1.10.0".into(), url: url.into(), sha: "ab".into(), size: 3 }));
        assert_eq!(newer(&ok, "1.10.0b").unwrap(), None);
        assert_eq!(newer(&ok, "1.11.0").unwrap(), None);
        assert!(newer(&json("v2.0.0", "https://evil.example/SoundBalancerRust.exe", r#""sha256:ab""#), "1.0.0").is_err());
        assert!(newer(&json("v2.0.0", url, "null"), "1.0.0").is_err());
        assert!(newer("<html>", "1.0.0").is_err());
        let cs = ok.replace("SoundBalancerRust-", "SoundBalancer-");
        assert!(newer(&cs, "1.0.0").is_err(), "C# 판만 있음");
        let both = cs.replace("]}", &format!(r#",{{"browser_download_url":"{url}","digest":"sha256:cd","size":4}}]}}"#));
        assert_eq!(newer(&both, "1.0.0").unwrap().unwrap().url, url);
    }

    #[test]
    fn hash_and_names() {
        assert_eq!(sha256(b"abc"), "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        let n = |s: &str| new_name(Path::new(s), "1.7.0").to_string_lossy().into_owned();
        assert_eq!(n("사운드 밸런서 v1.6.2b.exe"), "사운드 밸런서 v1.7.0.exe");
        assert_eq!(n("SoundBalancer.exe"), "SoundBalancer.exe");
    }

    /// 인터넷 필요: cargo test -- --ignored
    #[test]
    #[ignore]
    fn downloads_release() {
        let j = get(&format!("https://api.github.com/repos/{REPO}/releases/latest"), 2_000_000).unwrap();
        let j = String::from_utf8_lossy(&j).replace("/SoundBalancer-", "/SoundBalancerRust-");   // 지금은 C# 판만 올라가 있음
        let mut r = newer(&j, "0.0.1").unwrap().unwrap();
        r.url = r.url.replace("/SoundBalancerRust-", "/SoundBalancer-");
        let data = get(&r.url, r.size).unwrap();
        assert_eq!((data.len(), sha256(&data)), (r.size, r.sha));
        assert!(get(&r.url, 1000).is_err());
    }

    #[test]
    fn swaps_files() {
        let d = std::env::temp_dir().join(format!("soundbal_update_{}", std::process::id()));
        std::fs::create_dir_all(&d).unwrap();
        let (a, same) = (d.join("app v1.0.0.exe"), d.join("app.exe"));
        std::fs::write(&a, "old").unwrap();
        std::fs::write(&same, "old").unwrap();
        let mut olds = vec![];
        let p = place(b"new", &a, "1.1.0", &mut olds).unwrap();
        assert_eq!((p, &olds[..]), (d.join("app v1.1.0.exe"), &[a][..]));
        olds.clear();
        assert_eq!(place(b"new", &same, "1.1.0", &mut olds).unwrap(), same);
        assert_eq!((std::fs::read(&same).unwrap(), &olds[..]), (b"new".to_vec(), &[d.join("app.exe.old")][..]));
        std::fs::remove_dir_all(&d).unwrap();
    }
}
