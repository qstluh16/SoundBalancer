//! 앱 하나의 소리 크기 재기 (ITU-R BS.1770 K 가중치), Windows 의 프로세스 루프백으로 (Windows 10 2004 부터).
//! 앱 하나의 소리를 그대로 받아 두 필터로 거르고, 마지막 100 ms 의 크기를 LUFS 로 ("rms" 방식이면 그냥 dB)
use crate::audio::{LevelSource, clock};
use crate::config::METER_FLOOR_DB;
use std::cell::Cell;
use std::sync::atomic::{AtomicBool, Ordering::SeqCst};
use std::sync::{Arc, Mutex, mpsc};
use std::time::Duration;
use windows::Win32::Foundation::{CloseHandle, HANDLE};
use windows::Win32::Media::Audio::*;
use windows::Win32::System::Com::{COINIT_MULTITHREADED, CoInitializeEx};
use windows::Win32::System::Threading::{CreateEventW, WaitForSingleObject};
use windows::core::{Interface, Result, implement, w};

pub const SAMPLE_RATE: usize = 48000;
/// 50 ms 묶음
pub const BLOCK_FRAMES: usize = 2400;
/// 마지막 두 묶음
pub const METER_WINDOW_S: f64 = BLOCK_FRAMES as f64 * 2.0 / SAMPLE_RATE as f64;
pub const DEEP_FLOOR_DB: f64 = -100.0;
const CHANNELS: usize = 2;

/// 소리 값(−1…1) → 거른 뒤 묶음마다의 힘 (채널마다 평균 제곱의 합)
pub struct KWeighted { channels: usize, block: usize, weighted: bool, b: [f64; 3], a1: [f64; 2], a2: [f64; 2], z: Vec<[f64; 8]>, sums: Vec<f64>, filled: usize }
impl KWeighted {
    pub fn new(channels: usize, block: usize, fs: usize, weighted: bool) -> Self {
        // 1단: 높은 소리 +4 dB, 2단: 38 Hz 아래를 깎음 (BS.1770-4, 어느 표본율에서나)
        use std::f64::consts::PI;
        let (g, q) = (3.999843853973347, 0.7071752369554196);
        let k = (PI * 1681.974450955533 / fs as f64).tan();
        let vh = 10f64.powf(g / 20.0);
        let vb = vh.powf(0.4996667741545416);
        let a0 = 1.0 + k / q + k * k;
        let b = [(vh + vb * k / q + k * k) / a0, 2.0 * (k * k - vh) / a0, (vh - vb * k / q + k * k) / a0];
        let a1 = [2.0 * (k * k - 1.0) / a0, (1.0 - k / q + k * k) / a0];
        let (q, k) = (0.5003270373238773, (PI * 38.13547087602444 / fs as f64).tan());
        let a0 = 1.0 + k / q + k * k;
        Self { channels, block, weighted, b, a1, a2: [2.0 * (k * k - 1.0) / a0, (1.0 - k / q + k * k) / a0], z: vec![[0.0; 8]; channels], sums: vec![0.0; channels], filled: 0 }
    }
    /// samples: 채널이 번갈아 든 값. 다 찬 묶음의 힘을 out 에 더함
    pub fn feed(&mut self, samples: &[f32], out: &mut Vec<f64>) {
        for frame in samples.chunks_exact(self.channels) {
            for (c, x) in frame.iter().enumerate() {
                let x = *x as f64;
                let mut y = x;
                if self.weighted {
                    let z = &mut self.z[c];   // x1 x2 y1 y2 (1단), x1 x2 y1 y2 (2단)
                    let y1 = self.b[0] * x + self.b[1] * z[0] + self.b[2] * z[1] - self.a1[0] * z[2] - self.a1[1] * z[3];
                    y = y1 - 2.0 * z[4] + z[5] - self.a2[0] * z[6] - self.a2[1] * z[7];
                    *z = [x, z[0], y1, z[2], y1, z[4], y, z[6]];
                }
                self.sums[c] += y * y;
            }
            self.filled += 1;
            if self.filled >= self.block { self.end_block(out); }
        }
    }
    fn end_block(&mut self, out: &mut Vec<f64>) {
        out.push(self.sums.iter().map(|s| s / self.block as f64).sum());
        self.sums.fill(0.0);
        self.filled = 0;
        // 소리가 그친 뒤 필터에 남는 아주 작은 수는 계산이 몹시 느림 (소리마다 몇 초씩 CPU 낭비): 들리지 않는 크기면 0 으로
        for z in &mut self.z { if z.iter().map(|v| v.abs()).sum::<f64>() < 1e-20 { *z = [0.0; 8]; } }
    }
    pub fn at_rest(&self) -> bool { self.z.iter().flatten().all(|v| *v == 0.0) }
    /// 조용한 부분: 필터가 비어 있으면 개수만 셈
    pub fn feed_silence(&mut self, mut frames: usize, out: &mut Vec<f64>) {
        if !self.at_rest() { self.feed(&vec![0.0; frames * self.channels], out); return; }
        while frames > 0 {
            let n = frames.min(self.block - self.filled);
            self.filled += n;
            frames -= n;
            if self.filled >= self.block { self.end_block(out); }
        }
    }
}
pub fn lufs(energy: f64, floor: f64) -> f64 { if energy <= 0.0 { floor } else { (-0.691 + 10.0 * energy.log10()).max(floor) } }
pub fn rms_db(energy: f64, channels: usize, floor: f64) -> f64 { if energy <= 0.0 { floor } else { (10.0 * (energy / channels as f64).log10()).max(floor) } }

#[derive(Default)]
struct Shared { stop: AtomicBool, started: AtomicBool, ended: AtomicBool, error: Mutex<Option<String>>, /** 마지막 묶음들, 받은 때 */ data: Mutex<(Vec<f64>, f64)> }

/// 앱 하나(와 그 자식들)의 소리 크기
pub struct Loudness { pid: u32, rms: bool, s: Arc<Shared>, began: Cell<Option<f64>> }
impl Loudness {
    pub fn new(pid: u32, mode: &str) -> Loudness { Loudness { pid, rms: mode == "rms", s: Arc::default(), began: Cell::new(None) } }
    /// 기다리지 않고 시작: 안 되면 alive 가 false 가 됨 (기다리면 앱마다 3초까지 창과 모든 볼륨이 멈췄음)
    pub fn begin(self) -> Loudness {
        self.began.set(Some(clock()));
        let (s, pid, rms) = (self.s.clone(), self.pid, self.rms);
        std::thread::spawn(move || {
            let _ = unsafe { CoInitializeEx(None, COINIT_MULTITHREADED) };
            if let Err(e) = listen(&s, pid, rms) { *s.error.lock().unwrap() = Some(format!("pid={pid} {e}")); }
            s.ended.store(true, SeqCst);
        });
        self
    }
    fn energy(&self) -> Option<f64> {
        let d = self.s.data.lock().unwrap();
        if d.0.is_empty() || clock() - d.1 > 0.25 { return None; }
        let last = &d.0[d.0.len().saturating_sub(2)..];
        Some(last.iter().sum::<f64>() / last.len() as f64)
    }
    fn db(&self, floor: f64) -> f64 { self.energy().map_or(floor, |e| if self.rms { rms_db(e, CHANNELS, floor) } else { lufs(e, floor) }) }
}
impl LevelSource for Loudness {
    fn level_db(&self) -> f64 { self.db(METER_FLOOR_DB) }
    /// 많이 줄인 앱은 −60 아래로 재져도 아직 소리를 내는 중
    fn deep_db(&self) -> Option<f64> { Some(self.db(DEEP_FLOOR_DB)) }
    fn alive(&self) -> bool { self.began.get().is_some_and(|b| !self.s.ended.load(SeqCst) && (self.s.started.load(SeqCst) || clock() - b < 5.0)) }
    fn is_process(&self) -> bool { true }
    /// 기다리지 않음: 조용한 앱의 스레드는 알아채는 데 0.1초까지 걸려서 차례로 기다리면 창이 멈춤
    fn stop(&self) { self.s.stop.store(true, SeqCst); self.began.set(None); }
    fn started(&self) -> Option<bool> { Some(self.s.started.load(SeqCst)) }
    fn error(&self) -> String { self.s.error.lock().unwrap().clone().unwrap_or_else(|| "no answer from Windows".into()) }
}
impl Drop for Loudness { fn drop(&mut self) { self.s.stop.store(true, SeqCst); } }

#[implement(IActivateAudioInterfaceCompletionHandler, windows::Win32::System::Com::IAgileObject)]
struct Done(mpsc::Sender<()>);
impl IActivateAudioInterfaceCompletionHandler_Impl for Done_Impl {
    fn ActivateCompleted(&self, _op: windows::core::Ref<IActivateAudioInterfaceAsyncOperation>) -> Result<()> { let _ = self.0.send(()); Ok(()) }
}
impl windows::Win32::System::Com::IAgileObject_Impl for Done_Impl {}

/// PROPVARIANT (VT_BLOB) 의 모양
#[repr(C)]
struct Blob { kind: u16, pad: [u16; 3], size: u32, data: *const AUDIOCLIENT_ACTIVATION_PARAMS }

fn fail(s: &str) -> windows::core::Error { windows::core::Error::new(windows::Win32::Foundation::E_FAIL, s) }
fn activate(pid: u32) -> Result<IAudioClient> {
    let mut params = AUDIOCLIENT_ACTIVATION_PARAMS { ActivationType: AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, ..Default::default() };
    params.Anonymous.ProcessLoopbackParams = AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS { TargetProcessId: pid, ProcessLoopbackMode: PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE };
    let blob = Blob { kind: 65 /*VT_BLOB*/, pad: [0; 3], size: size_of_val(&params) as u32, data: &params };
    let (tx, rx) = mpsc::channel();
    let handler: IActivateAudioInterfaceCompletionHandler = Done(tx).into();
    unsafe {
        let op = ActivateAudioInterfaceAsync(w!("VAD\\Process_Loopback"), &IAudioClient::IID, Some((&raw const blob).cast()), &handler)?;
        rx.recv_timeout(Duration::from_secs(3)).map_err(|_| fail("activation did not complete"))?;
        let (mut hr, mut made) = (Default::default(), None);
        op.GetActivateResult(&mut hr, &mut made)?;
        hr.ok()?;
        made.ok_or_else(|| fail("activation failed"))?.cast()
    }
}

struct Event(HANDLE);
impl Drop for Event { fn drop(&mut self) { let _ = unsafe { CloseHandle(self.0) }; } }

fn listen(s: &Shared, pid: u32, rms: bool) -> Result<()> {
    unsafe {
        let client = activate(pid)?;
        let format = WAVEFORMATEX { wFormatTag: WAVE_FORMAT_PCM as u16, nChannels: CHANNELS as u16, nSamplesPerSec: SAMPLE_RATE as u32, nAvgBytesPerSec: (SAMPLE_RATE * CHANNELS * 2) as u32, nBlockAlign: CHANNELS as u16 * 2, wBitsPerSample: 16, cbSize: 0 };
        let flags = AUDCLNT_STREAMFLAGS_LOOPBACK | AUDCLNT_STREAMFLAGS_EVENTCALLBACK | AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        client.Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 2_000_000, 0, &format, None)?;   // 200 ms
        let evt = Event(CreateEventW(None, false, false, None)?);
        client.SetEventHandle(evt.0)?;
        let capture: IAudioCaptureClient = client.GetService()?;
        client.Start()?;
        s.started.store(true, SeqCst);
        let r = (|| {
            let (mut meter, mut samples, mut blocks) = (KWeighted::new(CHANNELS, BLOCK_FRAMES, SAMPLE_RATE, !rms), vec![], vec![]);
            while !s.stop.load(SeqCst) {
                WaitForSingleObject(evt.0, 100);
                while !s.stop.load(SeqCst) && capture.GetNextPacketSize()? != 0 {
                    let (mut data, mut frames, mut flags) = (std::ptr::null_mut(), 0, 0);
                    capture.GetBuffer(&mut data, &mut frames, &mut flags, None, None)?;
                    let silent = flags & AUDCLNT_BUFFERFLAGS_SILENT.0 as u32 != 0 || data.is_null();
                    samples.clear();
                    if !silent { samples.extend(std::slice::from_raw_parts(data.cast::<i16>(), frames as usize * CHANNELS).iter().map(|v| *v as f32 / 32768.0)); }
                    capture.ReleaseBuffer(frames)?;
                    blocks.clear();
                    if silent { meter.feed_silence(frames as usize, &mut blocks); } else { meter.feed(&samples, &mut blocks); }
                    if !blocks.is_empty() {
                        let mut d = s.data.lock().unwrap();
                        d.0.extend(&blocks);
                        let extra = d.0.len().saturating_sub(8);
                        d.0.drain(..extra);
                        d.1 = clock();
                    }
                }
            }
            Ok(())
        })();
        let _ = client.Stop();
        r
    }
}
