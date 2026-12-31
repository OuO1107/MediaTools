//! 顶栏居中判定与图标坞几何计算（1:1 移植自 `TitleBarLayoutCalculator.cs` 与 `TopNavDockMotion.cs`）。

pub const DEFAULT_CENTER_NAV_WIDTH: f64 = 440.0;
pub const DEFAULT_LEFT_GROUP_WIDTH: f64 = 144.0;
pub const DEFAULT_RIGHT_ACTIONS_WIDTH: f64 = 264.0;
pub const SIDE_CLEARANCE: f64 = 12.0;

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct CenterNavLayout {
    pub show_top_nav: bool,
    pub center_full_window: bool,
}

/// 对应 `TitleBarLayoutCalculator.ComputeCenterNavLayout`：
/// 侧栏打开时不显示坞；只有左右组与坞之间留足双侧 12px（共 24px）安全间距才显示。
pub fn compute_center_nav_layout(
    bar_width: f64,
    left_width: f64,
    nav_width: f64,
    right_width: f64,
    sidebar_open: bool,
) -> CenterNavLayout {
    if sidebar_open || !bar_width.is_finite() || bar_width <= 0.0 {
        return CenterNavLayout {
            show_top_nav: false,
            center_full_window: false,
        };
    }

    let effective_left = if left_width.is_finite() && left_width > 0.0 {
        left_width
    } else {
        DEFAULT_LEFT_GROUP_WIDTH
    };
    let effective_nav = if nav_width.is_finite() && nav_width > 0.0 {
        nav_width
    } else {
        DEFAULT_CENTER_NAV_WIDTH
    };
    let effective_right = if right_width.is_finite() && right_width > 0.0 {
        right_width
    } else {
        DEFAULT_RIGHT_ACTIONS_WIDTH
    };

    let fits_between_sides =
        bar_width >= effective_left + effective_nav + effective_right + SIDE_CLEARANCE * 2.0;
    if !fits_between_sides {
        return CenterNavLayout {
            show_top_nav: false,
            center_full_window: false,
        };
    }

    let centered_left = (bar_width - effective_nav) / 2.0;
    let centered_right = (bar_width + effective_nav) / 2.0;
    let can_center_full = centered_left >= effective_left + SIDE_CLEARANCE
        && centered_right <= bar_width - effective_right - SIDE_CLEARANCE;

    CenterNavLayout {
        show_top_nav: true,
        center_full_window: can_center_full,
    }
}

#[derive(Debug, Clone, Copy, PartialEq)]
pub struct TopNavDockItemSpec {
    pub collapsed_width: f64,
    pub label_width: f64,
    pub label_gap: f64,
    pub expanded_extra_padding: f64,
}

impl TopNavDockItemSpec {
    pub const fn new(collapsed_width: f64, label_width: f64) -> Self {
        Self {
            collapsed_width,
            label_width,
            label_gap: 6.0,
            expanded_extra_padding: 0.0,
        }
    }

    pub fn label_slot_width(&self) -> f64 {
        if self.label_width > 0.0 {
            self.label_gap + self.label_width + 8.0
        } else {
            0.0
        }
    }

    pub fn expanded_delta(&self) -> f64 {
        if self.label_width > 0.0 {
            self.label_gap + self.label_width + self.expanded_extra_padding
        } else {
            0.0
        }
    }

    pub fn expanded_width(&self) -> f64 {
        self.collapsed_width + self.expanded_delta()
    }
}

#[derive(Debug, Clone, PartialEq)]
pub struct TopNavDockTargetState {
    pub active_index: Option<usize>,
    pub hovered_index: Option<usize>,
    pub expanded_index: Option<usize>,
    pub collapsed_total_width: f64,
    pub max_inner_width: f64,
    pub max_capsule_width: f64,
    pub active_inner_width: f64,
    pub capsule_left: f64,
    pub capsule_width: f64,
    pub item_offsets: Vec<f64>,
    pub item_widths: Vec<f64>,
    pub active_pill_x: f64,
    pub active_pill_width: f64,
    pub hover_pill_x: f64,
    pub hover_pill_width: f64,
    pub show_hover_pill: bool,
}

#[derive(Debug, Clone)]
pub struct TopNavDockLayout {
    specs: Vec<TopNavDockItemSpec>,
    spacing: f64,
    pub collapsed_total_width: f64,
    pub max_expanded_delta: f64,
    pub max_inner_width: f64,
    pub max_capsule_width: f64,
}

impl TopNavDockLayout {
    pub const DEFAULT_SPACING: f64 = 2.0;
    pub const CAPSULE_HORIZONTAL_PADDING: f64 = 8.0;

    pub fn new(specs: Vec<TopNavDockItemSpec>) -> Self {
        let mut layout = Self {
            specs,
            spacing: Self::DEFAULT_SPACING,
            collapsed_total_width: 0.0,
            max_expanded_delta: 0.0,
            max_inner_width: 0.0,
            max_capsule_width: 0.0,
        };
        layout.recalculate_metrics();
        layout
    }

    fn recalculate_metrics(&mut self) {
        let mut collapsed_sum = 0.0;
        let mut max_delta = 0.0f64;
        for (i, spec) in self.specs.iter().enumerate() {
            if i > 0 {
                collapsed_sum += self.spacing;
            }
            collapsed_sum += spec.collapsed_width;
            max_delta = max_delta.max(spec.expanded_delta());
        }
        self.collapsed_total_width = collapsed_sum;
        self.max_expanded_delta = max_delta;
        self.max_inner_width = (collapsed_sum + max_delta).ceil();
        self.max_capsule_width = (self.max_inner_width + Self::CAPSULE_HORIZONTAL_PADDING).ceil();
    }

    pub fn compute_target(
        &self,
        active_index: Option<usize>,
        hovered_index: Option<usize>,
    ) -> TopNavDockTargetState {
        let count = self.specs.len();
        let active = active_index.filter(|&i| i < count);
        let hovered = hovered_index.filter(|&i| i < count);
        let expanded = hovered.or(active);

        let active_delta = expanded.map_or(0.0, |i| self.specs[i].expanded_delta());
        let active_inner_width = self.collapsed_total_width + active_delta;
        let inner_left = ((self.max_inner_width - active_inner_width) / 2.0).max(0.0);

        let mut item_offsets = Vec::with_capacity(count);
        let mut item_widths = Vec::with_capacity(count);
        let mut x = inner_left;
        for (i, spec) in self.specs.iter().enumerate() {
            let is_expanded = expanded == Some(i);
            let width = if is_expanded {
                spec.expanded_width()
            } else {
                spec.collapsed_width
            };
            item_offsets.push(x);
            item_widths.push(width);
            x += width;
            if i + 1 < count {
                x += self.spacing;
            }
        }

        let capsule_width = active_inner_width + Self::CAPSULE_HORIZONTAL_PADDING;
        let (active_pill_x, active_pill_width) = match active {
            Some(i) => (item_offsets[i], item_widths[i]),
            None => (0.0, 0.0),
        };
        let show_hover_pill = hovered.is_some() && hovered != active;
        let (hover_pill_x, hover_pill_width) = if show_hover_pill {
            let i = hovered.unwrap_or(0);
            (item_offsets[i], item_widths[i])
        } else {
            (0.0, 0.0)
        };

        TopNavDockTargetState {
            active_index: active,
            hovered_index: hovered,
            expanded_index: expanded,
            collapsed_total_width: self.collapsed_total_width,
            max_inner_width: self.max_inner_width,
            max_capsule_width: self.max_capsule_width,
            active_inner_width,
            capsule_left: inner_left,
            capsule_width,
            item_offsets,
            item_widths,
            active_pill_x,
            active_pill_width,
            hover_pill_x,
            hover_pill_width,
            show_hover_pill,
        }
    }

    pub fn hit_test_canvas_x(&self, state: &TopNavDockTargetState, canvas_x: f64) -> Option<usize> {
        if !canvas_x.is_finite() || state.item_offsets.is_empty() {
            return None;
        }
        let count = state.item_offsets.len();
        let first_left = state.item_offsets[0] - 4.0;
        let last_right = state.item_offsets[count - 1] + state.item_widths[count - 1] + 4.0;
        if canvas_x < first_left || canvas_x > last_right {
            return None;
        }
        let half_gap = self.spacing * 0.5;
        for i in 0..count {
            let left = if i == 0 {
                first_left
            } else {
                state.item_offsets[i] - half_gap
            };
            let right = if i + 1 == count {
                last_right
            } else {
                state.item_offsets[i] + state.item_widths[i] + half_gap
            };
            if canvas_x >= left && canvas_x <= right {
                return Some(i);
            }
        }
        None
    }

    /// 弹簧未停时，指针仍在当前悬停项旧范围内则保持原项，防止边界来回乒乓。
    pub fn hit_test_stable(
        &self,
        from: Option<&TopNavDockTargetState>,
        dest: &TopNavDockTargetState,
        hovered_index: Option<usize>,
        canvas_x: f64,
    ) -> Option<usize> {
        let dest_hit = self.hit_test_canvas_x(dest, canvas_x);
        if let Some(h) = hovered_index {
            if dest_hit == Some(h) {
                return Some(h);
            }
            if let Some(prev) = from
                && self.hit_test_canvas_x(prev, canvas_x) == Some(h)
            {
                return Some(h);
            }
        }
        dest_hit
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn center_nav_layout_matches_winui_calculator() {
        // 侧栏打开时一律不显示坞
        assert!(!compute_center_nav_layout(1600.0, 144.0, 440.0, 264.0, true).show_top_nav);

        // 临界宽度：144 + 440 + 264 + 24 = 872
        assert!(!compute_center_nav_layout(871.0, 144.0, 440.0, 264.0, false).show_top_nav);
        let tight = compute_center_nav_layout(872.0, 144.0, 440.0, 264.0, false);
        assert!(tight.show_top_nav);
        assert!(!tight.center_full_window);

        // 宽屏可相对整窗居中：(1200-440)/2 = 380 >= 156 且 820 <= 1200-276=924
        let wide = compute_center_nav_layout(1200.0, 144.0, 440.0, 264.0, false);
        assert!(wide.show_top_nav);
        assert!(wide.center_full_window);
    }

    #[test]
    fn dock_geometry_and_stable_hit_test_match_winui_motion() {
        // 10 项：前 9 项收起宽 40，第 10 项（老板键）收起宽 50
        let mut specs: Vec<TopNavDockItemSpec> = (0..9)
            .map(|_| TopNavDockItemSpec::new(40.0, 48.0))
            .collect();
        specs.push(TopNavDockItemSpec::new(50.0, 36.0));
        let layout = TopNavDockLayout::new(specs);

        // 收起总宽 = 9*40 + 50 + 9*2 = 428
        assert_eq!(layout.collapsed_total_width, 428.0);
        // 最大展开增量 = 6 + 48 + 0 = 54（与原版 MainWindow.Visuals 的 ExpandedExtraPadding:0 一致）
        assert_eq!(layout.max_expanded_delta, 54.0);
        assert_eq!(layout.max_inner_width, 482.0);
        assert_eq!(layout.max_capsule_width, 490.0);

        let s0 = layout.compute_target(Some(0), None);
        let s1 = layout.compute_target(Some(0), Some(1));
        assert_eq!(s0.expanded_index, Some(0));
        assert_eq!(s1.expanded_index, Some(1));
        assert!(s1.show_hover_pill);

        // 指针在 s0 第 1 项旧区间内，切换至 s1 弹簧未停时稳定保持 1
        let old_x_of_1 = s0.item_offsets[1] + 5.0;
        assert_eq!(
            layout.hit_test_stable(Some(&s0), &s1, Some(1), old_x_of_1),
            Some(1)
        );
        // 越界返回 None
        assert_eq!(layout.hit_test_canvas_x(&s0, -20.0), None);
        assert_eq!(layout.hit_test_canvas_x(&s0, 999.0), None);
    }
}
