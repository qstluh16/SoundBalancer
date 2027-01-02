//! 순수한 계산: 줄이는 곡선, 부드럽게 바꾸기, 늦게 나타나는 시간 추정
use std::collections::VecDeque;

pub const MAX_GR_DB: f64 = 60.0;
/// 이보다 큰 비율은 리미터 (∞ 로 보임)
pub const LIMITER_ABOVE: f64 = 10.0;
/// ∞ 를 저장하는 값 (허용 범위의 끝)
pub const LIMITER_RATIO: f64 = 20.0;

/// (시각, 값)
pub type Timed = (f64, f64);
/// 정해진 개수만 기억하는 줄
pub struct Ring { cap: usize, pub v: Vec<Timed> }
impl Ring {
    pub fn new(cap: usize) -> Ring { Ring { cap, v: Vec::with_capacity(cap + 1) } }
    pub fn push(&mut self, t: f64, v: f64) { self.v.push((t, v)); if self.v.len() > self.cap { self.v.remove(0); } }
}

/// 부드러운 무릎이 있는 압축기가 줄이는 양 (양수 dB). LIMITER_ABOVE 보다 큰 비율은 기준 위로 아무것도 안 보냄
pub fn knee_gain_reduction(level: f64, threshold: f64, ratio: f64, knee: f64) -> f64 {
    let slope = if ratio > LIMITER_ABOVE { 1.0 } else { 1.0 - 1.0 / ratio.max(1.0) };
    let (over, half) = (level - threshold, knee / 2.0);
    let r = if knee <= 0.0 || over >= half { if over > 0.0 { over * slope } else { 0.0 } }
            else if over <= -half { 0.0 }
            else { slope * (over + half) * (over + half) / (2.0 * knee) };
    r.clamp(0.0, MAX_GR_DB)
}
pub fn gr_from_factor(factor: f64) -> f64 { if factor <= 0.001 { MAX_GR_DB } else { (-20.0 * factor.log10()).min(MAX_GR_DB) } }

/// 바뀌는 모양: 진행 0…1 → 0…1
pub fn ease(progress: f64, curve: &str) -> f64 {
    let p = progress.clamp(0.0, 1.0);
    match curve { "fast" => 1.0 - (1.0 - p) * (1.0 - p), "slow" => p * p, "smooth" => p * p * (3.0 - 2.0 * p), _ => p }
}
/// 목표로 부드럽게: 커질 때는 attack, 작아질 때는 release 시간
pub fn smooth(current: f64, target: f64, dt: f64, attack_s: f64, release_s: f64) -> f64 {
    let tau = if target > current { attack_s } else { release_s };
    let v = current + (target - current) * (1.0 - (-dt / tau.max(0.001)).exp());
    if target == 0.0 && v < 0.02 { 0.0 } else { v }
}

/// 시각 t 에 걸려 있던 볼륨(dB). 첫 기록 전에는 건드린 적이 없으니 0 dB:
/// 첫 기록을 쓰면 맨 처음 줄일 때 앱이 줄인 만큼 시끄럽다고 잘못 읽어 단번에 50 dB 를 줄여 버림
pub fn gain_at(history: &[Timed], t: f64) -> f64 { history.iter().take_while(|p| p.0 <= t).last().map_or(0.0, |p| p.1) }

/// 지금 미터에 보이는 소리 동안 볼륨이 움직인 폭. 많이 움직이는 중에 잰 값은 몇 ms 의 시간 차이로도 크게 틀리므로 믿지 않음
pub fn gain_spread(history: &[Timed], t: f64, lag: f64, window: f64, margin: f64) -> f64 {
    if history.is_empty() { return 0.0; }
    let (start, end) = (t - lag - window - margin, t - lag + margin);
    let first = gain_at(history, start);
    let (mut lo, mut hi) = (first, first);
    for p in history.iter().filter(|p| p.0 > start).take_while(|p| p.0 <= end) { lo = lo.min(p.1); hi = hi.max(p.1); }
    hi - lo
}
/// 미터가 window 동안의 힘을 평균하고 lag 만큼 늦을 때, 시각 t 의 미터에 보이는 볼륨
pub fn windowed_gain(history: &[Timed], t: f64, lag: f64, window: f64) -> f64 {
    if history.is_empty() { return 0.0; }
    let end = t - lag;
    if window <= 0.0 { return gain_at(history, end); }
    let start = end - window;
    let (mut total, mut at, mut gain) = (0.0, start, gain_at(history, start));
    for p in history.iter().filter(|p| p.0 > start).take_while(|p| p.0 < end) {
        total += (p.0 - at) * 10f64.powf(gain / 10.0);
        (at, gain) = *p;
    }
    total += (end - at) * 10f64.powf(gain / 10.0);
    10.0 * (total / window).max(1e-12).log10()
}

fn variance(x: &[f64]) -> f64 { let m = x.iter().sum::<f64>() / x.len() as f64; x.iter().map(|v| (v - m) * (v - m)).sum::<f64>() / x.len() as f64 }

/// 볼륨을 바꾼 것이 미터에 나타나기까지 걸리는 시간을 자연스러운 변화에서 배움
pub struct LatencyEstimator { pub window_s: f64, values: VecDeque<f64>, pub latency_s: f64, pub learned: i32 }
impl LatencyEstimator {
    const KEEP: usize = 15;
    /// samples: 저장된 값이 몇 번 배운 것인지 (저장된 값도 뒤집힐 수 있게 셋까지만 침)
    pub fn new(window_s: f64, initial_s: f64, samples: i32) -> Self { Self { window_s, values: vec![initial_s; samples.clamp(0, 3) as usize].into(), latency_s: initial_s, learned: samples } }
    pub fn analyze(&self, trace: &[Timed], history: &[Timed]) -> Option<f64> {
        if trace.len() < 10 { return None; }
        let gains = trace.iter().map(|p| gain_at(history, p.0));
        let (lo, hi) = gains.fold((f64::MAX, f64::MIN), |(a, b), g| (a.min(g), b.max(g)));
        if hi - lo < 3.0 { return None; }
        let (mut best, mut best_lag, mut worst) = (f64::MAX, 0.0, f64::MIN);
        for i in 0..26 {   // 0 … 250 ms
            let lag = i as f64 / 100.0;
            let cost = variance(&trace.iter().map(|p| p.1 - windowed_gain(history, p.0, lag, self.window_s)).collect::<Vec<_>>());
            if cost < best { (best, best_lag) = (cost, lag); }
            worst = worst.max(cost);
        }
        (best <= 2.25 && worst >= 4.0 * best.max(0.05)).then_some(best_lag)
    }
    pub fn add(&mut self, lag: f64) -> f64 {
        self.values.push_back(lag);
        while self.values.len() > Self::KEEP { self.values.pop_front(); }
        self.learned += 1;
        let mut s: Vec<f64> = self.values.iter().copied().collect();
        s.sort_by(f64::total_cmp);
        let n = s.len();
        self.latency_s = if n % 2 == 1 { s[n / 2] } else { (s[n / 2 - 1] + s[n / 2]) / 2.0 };
        self.latency_s
    }
}
