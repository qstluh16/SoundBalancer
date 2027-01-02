//! 사운드 밸런서: 시작하는 곳 (배율, 하나만 실행, --startup / --background / --resume)
#![windows_subsystem = "windows"]
use soundbal::{app::App, audio::processes, config, gfx, sys, ui, updater};
use std::cell::Cell;
use windows::Win32::Foundation::HWND;
use windows::Win32::Graphics::Gdi::{GetDC, GetDeviceCaps, LOGPIXELSX, ReleaseDC};
use windows::Win32::System::Com::{COINIT_APARTMENTTHREADED, CoInitializeEx};
use windows::Win32::UI::HiDpi::{DPI_AWARENESS_CONTEXT_SYSTEM_AWARE, SetProcessDpiAwarenessContext};
use windows::Win32::UI::WindowsAndMessaging::{MB_ICONQUESTION, MB_YESNO};

fn main() {
    std::panic::set_hook(Box::new(|i| sys::log(i.to_string())));
    let args: Vec<String> = std::env::args().skip(1).collect();
    let has = |n: &str| args.iter().any(|a| a == n);
    updater::after_update(&args);
    unsafe {
        let _ = SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_SYSTEM_AWARE);
        let dc = GetDC(None);
        ui::theme::set_scale((GetDeviceCaps(Some(dc), LOGPIXELSX) as f64 / 96.0).max(1.0));
        ReleaseDC(None, dc);
    }
    if !*sys::TEST_MODE && !alone(has("--startup")) { return; }
    let _ = unsafe { CoInitializeEx(None, COINIT_APARTMENTTHREADED) };
    gfx::start();
    sys::start_invoker();
    let app = App::start_up(config::load(&config::reg_path()));
    let tray = { let s = &app.e().s; has("--background") && (s.startup_enabled || s.background_enabled) };
    if tray { app.ensure_tray(); } else { app.show_window(); }
    if has("--startup") || has("--resume") { sys::after(1500, app.act(|a| a.auto_start(0))); }
    ui::run(&Cell::new(false));
    std::process::exit(0);
}

/// 이미 켜져 있는 것이 있으면 물어보고 끔. false: 이 실행을 그만둠
fn alone(startup: bool) -> bool {
    let others = processes::other_instances();
    if others.is_empty() { return true; }
    if startup { return false; }   // 자동 실행인데 이미 켜져 있음: 그것을 그대로 둠
    let mut names: Vec<_> = others.iter().map(|o| config::show(&o.1)).collect();
    names.sort();
    names.dedup();
    let text = format!("사운드 밸런서가 이미 실행 중입니다.\n({})\n\n두 개가 동시에 실행되면 서로 볼륨을 움직여 이상하게 동작합니다.\n\n실행 중인 것을 종료하고 이 버전으로 실행할까요?\n(아니요를 누르면 지금 연 창이 닫힙니다.)", names.join(", "));
    if !ui::message(HWND::default(), &text, config::NAME, MB_YESNO | MB_ICONQUESTION) { return false; }
    processes::kill(&others.iter().map(|o| o.0).collect::<Vec<_>>());   // 줄여 둔 볼륨은 되돌림 기록으로 되돌림
    true
}
