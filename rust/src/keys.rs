//! 모든 프로그램과 게임에서 되는 단축키. 글을 쓰는 데 안 쓰는 키는 Windows 가 이 프로그램에만 줌(RegisterHotKey).
//! 그 밖의 키는 원래 하던 일을 그대로 하고 여기서는 듣기만 함(raw input): 그런 단축키가 있거나 고르는 중에만 켜고,
//! 들은 것은 남기지 않음. 키보드 후킹은 쓰지 않음
use crate::app::App;
use crate::audio::clock;
use crate::config::{KeyTracker, hotkey};
use crate::ui::Keys;
use std::cell::{Cell, RefCell};
use windows::Win32::Foundation::{HWND, LPARAM};
use windows::Win32::UI::Input::KeyboardAndMouse::*;
use windows::Win32::UI::Input::*;

/// Settings.hotkeys 의 순서
pub const NAMES: [&str; 4] = ["사운드 밸런서 켜고 끄기", "말할 때 줄이기 켜고 끄기", "소리 크기 맞추기 켜고 끄기", "30분 쉬기"];

#[derive(Default)]
pub struct HotKeys {
    /// 이 프로그램만 받는 키가 아님: raw input 이 알려 줌
    listening: Cell<[bool; 4]>,
    tracker: RefCell<KeyTracker>,
    /// 단축키를 고르는 중에는 모든 키가 이리로 감
    choosing: RefCell<Option<Keys>>,
}

fn is_down(vk: i32) -> bool { unsafe { GetAsyncKeyState(vk) < 0 } }

/// Num Lock 이 켜져 있으면 오른쪽 숫자판의 키는 Home 이나 화살표가 아니라 숫자
fn number_pad(vk: i32, extended: bool, num_lock: bool) -> i32 {
    const DIGITS: [i32; 10] = [0x2D, 0x23, 0x28, 0x22, 0x25, 0x0C, 0x27, 0x24, 0x26, 0x21];
    if extended || !num_lock { return vk; }
    if vk == 0x2E { return 0x6E; }
    DIGITS.iter().position(|d| *d == vk).map_or(vk, |d| 0x60 + d as i32)
}

impl App {
    pub fn set_hotkeys(&self) {
        let (h, keys, all) = (self.h.get(), self.e().s.hotkeys, self.keys.choosing.borrow().is_some());
        let mut on = [false; 4];
        for (i, k) in keys.iter().enumerate() {
            let (key, id) = (if all { 0 } else { *k }, i as i32 + 1);
            let _ = unsafe { UnregisterHotKey(Some(h), id) };
            let m = [(hotkey::ALT, MOD_ALT), (hotkey::CTRL, MOD_CONTROL), (hotkey::SHIFT, MOD_SHIFT), (hotkey::WIN, MOD_WIN)].iter().filter(|x| key & x.0 != 0).fold(MOD_NOREPEAT, |m, x| m | x.1);
            // (다른 프로그램이나 우리의 다른 단축키가 이미 쓰면 거절됨: 그때는 듣기)
            on[i] = key != 0 && !(hotkey::exclusive(key) && unsafe { RegisterHotKey(Some(h), id, m, key as u32 & 0xFFFF) }.is_ok());
        }
        self.keys.listening.set(on);
        listen(h, 6, all || on.contains(&true));
        listen(h, 2, all || (0..4).any(|i| on[i] && hotkey::needs_mouse(keys[i])));
    }

    pub fn raw_input(&self, l: LPARAM) {
        let mut r = RAWINPUT::default();
        let mut size = size_of::<RAWINPUT>() as u32;
        let n = unsafe { GetRawInputData(HRAWINPUT(l.0 as *mut _), RID_INPUT, Some((&raw mut r).cast()), &mut size, size_of::<RAWINPUTHEADER>() as u32) };
        if n == 0 || n == u32::MAX { return; }
        if r.header.dwType == RIM_TYPEKEYBOARD.0 {
            let k = unsafe { r.data.keyboard };
            if k.VKey > 0 && k.VKey < 255 { self.key_event(number_pad(k.VKey as i32, k.Flags & 2 != 0, unsafe { GetKeyState(0x90) } & 1 != 0), k.Flags & 1 == 0); }
            return;
        }
        if r.header.dwType != RIM_TYPEMOUSE.0 { return; }
        let b = unsafe { r.data.mouse.Anonymous.Anonymous.usButtonFlags } as u32;
        if b & 0xC00 != 0 { self.keys.tracker.borrow_mut().spoil(); }
        for (i, vk) in [1, 2, 4, 5, 6].into_iter().enumerate() {
            if b & 1 << (2 * i) != 0 { self.key_event(vk, true); }
            if b & 2 << (2 * i) != 0 { self.key_event(vk, false); }
        }
    }
    fn key_event(&self, vk: i32, down: bool) {
        let key = self.keys.tracker.borrow_mut().event(vk, down, clock(), is_down);
        let choosing = self.keys.choosing.borrow().clone();
        if let Some(f) = choosing { f(key, down); return; }
        if key == 0 { return; }
        let (on, keys) = (self.keys.listening.get(), self.e().s.hotkeys);
        for i in 0..4 { if on[i] && keys[i] == key { self.hotkey_pressed(i); } }
    }

    /// 알림 상자는 띄우지 않음: 게임 중일 수 있음
    pub fn hotkey_pressed(&self, which: usize) {
        match which {
            1 | 2 => self.toggle_feature(which == 1),
            3 if !self.paused() => self.pause(),
            0 | 3 => if self.running() { self.stop(true); } else if self.start(true) { self.clear_notice(); } else { self.set_status(self.missing().unwrap_or("켜지 못했습니다. 왼쪽 아래 스위치를 눌러 보세요.")); },
            _ => {}
        }
    }

    pub fn choosing(&self, keys: Option<Keys>) {
        let on = keys.is_some();
        *self.keys.choosing.borrow_mut() = keys;
        self.set_hotkeys();
        if on { self.keys.tracker.borrow_mut().sync(is_down, 0); }   // 칸을 누른 키가 아직 눌려 있음
    }
    pub fn choose_hotkey(&self, which: usize, key: i32) {
        let keys = self.e().s.hotkeys;
        let same = (0..4).find(|j| *j != which && key != 0 && keys[*j] == key);
        self.em().s.hotkeys[which] = key;
        self.save_settings();
        self.set_hotkeys();
        if let Some(j) = same { self.set_status(&format!("'{}'와 같은 키입니다. 누르면 둘 다 작동합니다.", NAMES[j])); }
        self.rebuild();
    }
}

/// device: 6 키보드, 2 마우스
fn listen(h: HWND, device: u16, on: bool) {
    let d = RAWINPUTDEVICE { usUsagePage: 1, usUsage: device, dwFlags: if on { RIDEV_INPUTSINK } else { RIDEV_REMOVE }, hwndTarget: if on { h } else { HWND::default() } };
    let _ = unsafe { RegisterRawInputDevices(&[d], size_of::<RAWINPUTDEVICE>() as u32) };
}

#[cfg(test)]
mod tests {
    use super::number_pad;
    #[test]
    fn number_pad_digits() {
        assert_eq!(number_pad(0x23, false, true), 0x61);    // End → 1
        assert_eq!(number_pad(0x2D, false, true), 0x60);    // Insert → 0
        assert_eq!(number_pad(0x2E, false, true), 0x6E);    // Delete → 점
        assert_eq!(number_pad(0x23, true, true), 0x23);     // 진짜 End
        assert_eq!(number_pad(0x23, false, false), 0x23);
        assert_eq!(number_pad(0x41, false, true), 0x41);
    }
}
