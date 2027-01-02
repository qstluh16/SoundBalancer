//! 로그인할 때 자동으로 실행
use crate::config::{LEGACY_RUN_VALUE_NAMES, NAME, RUN_VALUE_NAME};
use crate::sys::{Key, TEST_MODE, log};
use std::path::{Path, PathBuf};

const RUN: &str = r"Software\Microsoft\Windows\CurrentVersion\Run";

pub fn exe() -> PathBuf { std::env::current_exe().unwrap_or_default() }
pub fn same_path(a: &Path, b: &Path) -> bool { let n = |p: &Path| std::path::absolute(p).unwrap_or(p.into()).to_string_lossy().to_lowercase(); n(a) == n(b) }
/// 로그인 때 켜지는 사본과 업데이트 쪽지가 있는 곳
pub fn home() -> PathBuf { std::env::var_os("LOCALAPPDATA").map_or_else(|| exe().parent().unwrap_or(Path::new(".")).into(), PathBuf::from).join("SoundBalancer") }

/// 로그인 때 켜질 exe: %LOCALAPPDATA% 의 고정 사본. 마지막으로 연 버전으로 새로 고침.
/// 그래서 내려받은 파일의 이름을 바꾸거나 옮기거나 지워도 자동 실행이 그대로 됨
fn startup_exe() -> PathBuf {
    let (exe, stable) = (exe(), home().join(format!("{NAME}.exe")));
    if same_path(&exe, &stable) { return exe; }
    let copy = || -> std::io::Result<()> {
        crate::updater::save_source(&exe);
        std::fs::create_dir_all(home())?;
        let src = std::fs::metadata(&exe)?;
        if std::fs::metadata(&stable).is_ok_and(|c| c.len() == src.len() && c.modified().ok() == src.modified().ok()) { return Ok(()); }
        let tmp = stable.with_extension("tmp");
        // 고친 날짜도 그대로 복사됨. 이름 바꾸기라 사본이 없는 순간이 없음
        std::fs::copy(&exe, &tmp).and_then(|_| std::fs::rename(&tmp, &stable)).inspect_err(|_| { let _ = std::fs::remove_file(&tmp); })
    };
    match copy() { Ok(()) => stable, Err(e) => { log(format!("startup copy: {e}")); exe } }   // 사본이 실행 중이거나 못 쓰면 이 exe 를 그대로 등록
}

pub fn configure(on: bool) -> windows::core::Result<()> {
    if *TEST_MODE { return Ok(()); }   // 시험은 진짜 자동 실행 설정을 건드리지 않음
    let run = Key::create(RUN)?;
    for n in LEGACY_RUN_VALUE_NAMES { run.delete(n); }   // 옛 버전은 다른 이름으로 등록함: 둘이 같이 켜지지 않게
    if on { run.set_string(RUN_VALUE_NAME, &format!("\"{}\" --startup --background", startup_exe().display())) } else { run.delete(RUN_VALUE_NAME); Ok(()) }
}

#[cfg(test)]
pub mod tests {
    use super::*;
    /// 사본을 바꿀 수 없음 (여기서는 그 이름의 폴더가 있음). app.rs 의 live_ 시험이 시험용 LOCALAPPDATA 로 부름
    pub fn failed_copy_leaves_nothing() {
        let stable = home().join(format!("{NAME}.exe"));
        std::fs::create_dir_all(&stable).unwrap();
        assert_eq!(startup_exe(), exe());
        assert!(!stable.with_extension("tmp").exists());
        std::fs::remove_dir(&stable).unwrap();
        assert_eq!(startup_exe(), stable);
        assert!(stable.is_file() && !stable.with_extension("tmp").exists());
    }
}
