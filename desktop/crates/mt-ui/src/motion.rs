use gpui_kit::base::motion::Spring;
use gpui_kit::{Background, Fill, Pixels, StatefulInteractiveElement, StyleRefinement, Styled, px};
use std::time::Duration;

/// B1 唯一落点：按钮按下垂直位移（1px，不缩放，不挤动相邻元素）。
pub const PRESS_OFFSET: Pixels = px(1.0);

pub const PRESS_DURATION: Duration = Duration::from_millis(26);
pub const PAGE_SLIDE_DURATION: Duration = Duration::from_millis(92);
pub const PAGE_FADE_DURATION: Duration = Duration::from_millis(78);
pub const STATE_DURATION: Duration = Duration::from_millis(140);
pub const TOAST_ENTER_DURATION: Duration = Duration::from_millis(260);
pub const TOAST_HOLD_DURATION: Duration = Duration::from_millis(2600);

/// 坞、侧栏、分段药丸共用弹簧（周期 68ms，阻尼 0.80，像素精度 0.1）。
pub const fn selection_spring() -> Spring {
    Spring::new(Duration::from_millis(68))
        .with_damping(0.80)
        .with_epsilon(0.1)
}

/// 松手回弹弹簧（周期 58ms，阻尼 0.72）。
pub const fn release_spring() -> Spring {
    Spring::new(Duration::from_millis(58))
        .with_damping(0.72)
        .with_epsilon(0.05)
}

/// 悬停弹簧（周期 18ms，阻尼 0.78）。
pub const fn hover_spring() -> Spring {
    Spring::new(Duration::from_millis(18))
        .with_damping(0.78)
        .with_epsilon(0.05)
}

/// 开关弹簧（周期 17ms，阻尼 0.66）。
pub const fn toggle_spring() -> Spring {
    Spring::new(Duration::from_millis(17))
        .with_damping(0.66)
        .with_epsilon(0.05)
}

/// Toast 入场位移弹簧（周期 42ms，阻尼 0.78）。
pub const fn toast_in_spring() -> Spring {
    Spring::new(Duration::from_millis(42))
        .with_damping(0.78)
        .with_epsilon(0.1)
}

/// B1 唯一共用的按钮按下样式函数：
/// - 交互态按下时变底色，且在未关闭系统动画时整体下移 `PRESS_OFFSET`（1px）；
/// - 使用 `relative()` + `top(PRESS_OFFSET)`，绝不改变盒模型占位、不挤动相邻元素；
/// - 禁用或忙碌时完全静止、不变色；
/// - 键盘触发（`keyboard_pressed == true`）与指针按下走同一视觉规则。
pub fn apply_button_press<E: StatefulInteractiveElement + Styled>(
    mut el: E,
    pressed_bg: Background,
    interactive: bool,
    keyboard_pressed: bool,
    reduce_motion: bool,
) -> E {
    el = el.relative();
    if !interactive {
        return el;
    }
    if keyboard_pressed {
        el = el.bg(pressed_bg);
        if !reduce_motion {
            el = el.top(PRESS_OFFSET);
        }
    }
    el.active(move |mut style: StyleRefinement| {
        style.background = Some(Fill::Color(pressed_bg));
        if !reduce_motion {
            style.inset.top = Some(PRESS_OFFSET.into());
        }
        style
    })
}

/// 关键帧插值曲线（D7 首页九卡循环动画基石，对应 DESIGN.md 关键帧表）。
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Curve {
    /// `-` 线性
    Linear,
    /// `~` 平滑 cubic-bezier(0.42, 0.0, 0.58, 1.0)
    Smooth,
    /// `^` 干脆 cubic-bezier(0.22, 1.0, 0.36, 1.0)
    Crisp,
}

impl Curve {
    pub fn evaluate(self, t: f32) -> f32 {
        let t = t.clamp(0.0, 1.0);
        match self {
            Self::Linear => t,
            Self::Smooth => cubic_bezier_y(0.42, 0.0, 0.58, 1.0, t),
            Self::Crisp => cubic_bezier_y(0.22, 1.0, 0.36, 1.0, t),
        }
    }
}

fn cubic_bezier_y(x1: f32, y1: f32, x2: f32, y2: f32, x: f32) -> f32 {
    // 用 8 步二分求参数 u 使 Bx(u) == x，再返回 By(u)。
    let mut lo = 0.0f32;
    let mut hi = 1.0f32;
    for _ in 0..12 {
        let mid = 0.5 * (lo + hi);
        let bx = bezier_sample(x1, x2, mid);
        if bx < x {
            lo = mid;
        } else {
            hi = mid;
        }
    }
    bezier_sample(y1, y2, 0.5 * (lo + hi))
}

fn bezier_sample(p1: f32, p2: f32, u: f32) -> f32 {
    let inv = 1.0 - u;
    3.0 * inv * inv * u * p1 + 3.0 * inv * u * u * p2 + u * u * u
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct LoopKeyframe {
    /// 0.0..=1.0
    pub progress: f32,
    pub value: f32,
    pub curve: Curve,
}

impl LoopKeyframe {
    pub const fn new(progress: f32, value: f32, curve: Curve) -> Self {
        Self {
            progress,
            value,
            curve,
        }
    }
}

/// 循环关键帧采样器（支持首轮延迟、无穷循环、系统关闭动画回落静止值）。
#[derive(Debug, Clone)]
pub struct LoopKeyframes {
    pub duration_ms: f32,
    pub delay_ms: f32,
    pub resting_value: f32,
    pub frames: &'static [LoopKeyframe],
}

impl LoopKeyframes {
    pub fn sample(&self, elapsed_ms: f32, reduce_motion: bool) -> f32 {
        if reduce_motion || self.frames.is_empty() || self.duration_ms <= 0.0 {
            return self.resting_value;
        }
        if elapsed_ms < self.delay_ms {
            return self.frames[0].value;
        }
        let active_ms = elapsed_ms - self.delay_ms;
        let phase = (active_ms % self.duration_ms) / self.duration_ms;
        self.sample_phase(phase)
    }

    pub fn sample_phase(&self, phase: f32) -> f32 {
        if self.frames.is_empty() {
            return self.resting_value;
        }
        let p = phase.clamp(0.0, 1.0);
        if p <= self.frames[0].progress {
            return self.frames[0].value;
        }
        for pair in self.frames.windows(2) {
            let a = pair[0];
            let b = pair[1];
            if p <= b.progress {
                let span = (b.progress - a.progress).max(f32::EPSILON);
                let local = (p - a.progress) / span;
                let eased = b.curve.evaluate(local);
                return a.value + (b.value - a.value) * eased;
            }
        }
        self.frames[self.frames.len() - 1].value
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    static SAMPLE_TRACK: &[LoopKeyframe] = &[
        LoopKeyframe::new(0.0, 0.0, Curve::Linear),
        LoopKeyframe::new(0.5, 10.0, Curve::Smooth),
        LoopKeyframe::new(1.0, 0.0, Curve::Smooth),
    ];

    #[test]
    fn loop_keyframes_sample_loops_and_respects_delay_and_reduce_motion() {
        let track = LoopKeyframes {
            duration_ms: 1000.0,
            delay_ms: 200.0,
            resting_value: 0.0,
            frames: SAMPLE_TRACK,
        };
        assert_eq!(track.sample(100.0, false), 0.0);
        assert!((track.sample(700.0, false) - 10.0).abs() < 0.05);
        assert!((track.sample(1700.0, false) - 10.0).abs() < 0.05);
        assert_eq!(track.sample(700.0, true), 0.0);
    }

    #[test]
    fn crisp_curve_reaches_endpoints_and_leads_early() {
        assert!((Curve::Crisp.evaluate(0.0) - 0.0).abs() < 0.001);
        assert!((Curve::Crisp.evaluate(1.0) - 1.0).abs() < 0.001);
        assert!(Curve::Crisp.evaluate(0.3) > 0.5);
    }
}
