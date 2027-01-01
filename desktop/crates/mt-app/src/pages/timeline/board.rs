use crate::pages::timeline::page::TimelinePage;
use gpui_kit::{
    AnyElement, Context, CursorStyle, FontWeight, InteractiveElement, IntoElement, MouseButton,
    MouseDownEvent, MouseMoveEvent, ParentElement as _, StatefulInteractiveElement, Styled as _,
    TestSupportExt as _, canvas, div, prelude::FluentBuilder as _, px, relative,
};
use mt_contract::timeline::{ParsedTimeline, TimelineClip, TimelineFlag};
use mt_ui::{ActiveTokens as _, font_size, fonts, radius};

pub const TRACK_LEFT: f32 = 56.0;
pub const TRACK_RIGHT: f32 = 16.0;
pub const DEFAULT_LANES: [&str; 5] = ["T1", "V2", "V1", "A1", "A2"];
/// 单轨逐个渲染片段的上限，超出后改用密度概览。
const MAX_SEGMENTS_PER_LANE: usize = 400;
/// 密度概览的等宽分箱数量。
const DENSITY_BINS: usize = 240;

fn lane_category_rank(lane: &str) -> u8 {
    match lane.chars().next() {
        Some('T') => 0,
        Some('V') => 1,
        Some('A') => 2,
        _ => 3,
    }
}

fn lane_number(lane: &str) -> i32 {
    lane[1..].parse::<i32>().unwrap_or(i32::MAX)
}

fn lane_order(a: &str, b: &str) -> std::cmp::Ordering {
    let ra = lane_category_rank(a);
    let rb = lane_category_rank(b);
    if ra != rb {
        return ra.cmp(&rb);
    }
    match ra {
        0 | 2 => lane_number(a).cmp(&lane_number(b)),
        1 => lane_number(b).cmp(&lane_number(a)),
        _ => a.cmp(b),
    }
}

pub fn collect_lanes(tl: Option<&ParsedTimeline>) -> Vec<String> {
    let mut set = std::collections::BTreeSet::new();
    if let Some(tl) = tl {
        for c in &tl.clips {
            if !c.lane.trim().is_empty() {
                set.insert(c.lane.clone());
            }
        }
        for s in &tl.speeds {
            if !s.lane.trim().is_empty() {
                set.insert(s.lane.clone());
            }
        }
        for t in &tl.transitions {
            if !t.lane.trim().is_empty() {
                set.insert(t.lane.clone());
            }
        }
        for e in &tl.effects {
            if !e.lane.trim().is_empty() {
                set.insert(e.lane.clone());
            }
        }
        for k in &tl.keyframes {
            if !k.lane.trim().is_empty() {
                set.insert(k.lane.clone());
            }
        }
    }
    let mut lanes: Vec<String> = set.into_iter().collect();
    lanes.sort_by(|a, b| lane_order(a, b));
    lanes
}

pub fn visible_lanes(page: &TimelinePage) -> (Vec<String>, usize) {
    let all = collect_lanes(page.timeline.as_ref());
    if all.is_empty() {
        return (DEFAULT_LANES.iter().map(|s| (*s).to_string()).collect(), 0);
    }
    if page.expanded_tracks {
        return (all, 0);
    }
    let mut ordered: Vec<String> = Vec::new();
    for d in DEFAULT_LANES {
        if all.iter().any(|l| l == d) {
            ordered.push(d.to_string());
        }
    }
    for lane in &all {
        if !DEFAULT_LANES.contains(&lane.as_str()) && !ordered.contains(lane) {
            ordered.push(lane.clone());
        }
    }
    if ordered.len() > 8 {
        ordered.truncate(8);
    }
    let hidden = all.len().saturating_sub(ordered.len());
    (ordered, hidden)
}

fn lane_color(lane: &str, tokens: &mt_ui::Tokens) -> gpui_kit::Hsla {
    match lane.chars().next() {
        Some('T') => tokens.status.warning,
        Some('V') => {
            if lane == "V1" {
                tokens.accent.base
            } else {
                tokens.accent.base.opacity(0.82)
            }
        }
        Some('A') => {
            if lane == "A1" {
                tokens.status.success
            } else {
                tokens.text.secondary
            }
        }
        _ => tokens.text.tertiary,
    }
}

fn truncate_chars(text: &str, max: usize) -> String {
    let mut out = String::new();
    for (ix, ch) in text.chars().enumerate() {
        if ix >= max {
            out.push('…');
            break;
        }
        out.push(ch);
    }
    out
}

fn format_ruler_time(seconds: f64) -> String {
    let total_ms = (seconds.max(0.0) * 1000.0).round() as i64;
    let ms = total_ms % 1000;
    let total_s = total_ms / 1000;
    let s = total_s % 60;
    let m = (total_s / 60) % 60;
    let h = total_s / 3600;
    if h > 0 {
        format!("{h:02}:{m:02}:{s:02}.{ms:03}")
    } else {
        format!("{m:02}:{s:02}.{ms:03}")
    }
}

pub fn render_timeline_board(page: &TimelinePage, cx: &mut Context<TimelinePage>) -> AnyElement {
    let tokens = *cx.tokens();
    let is_empty = page
        .timeline
        .as_ref()
        .is_none_or(|t| t.duration_microseconds <= 0);
    if is_empty {
        return div()
            .id("TimelineBoard")
            .test_support()
            .accessibility_id("TimelineBoard")
            .relative()
            .w_full()
            .h(px(210.0))
            .rounded(px(radius::INNER))
            .bg(tokens.surface.inset)
            .border_1()
            .border_color(tokens.border.normal)
            .overflow_hidden()
            .child(
                div()
                    .absolute()
                    .left(px(16.0))
                    .top(px(78.0))
                    .text_size(px(12.0))
                    .text_color(tokens.text.secondary)
                    .child("选择草稿后显示真实时间线"),
            )
            .into_any_element();
    }
    let (lanes, _hidden) = visible_lanes(page);
    let duration = page.effective_duration().max(0.001);
    let zoom = page.zoom.clamp(1.0, 4.0);
    let window_len = 1.0 / zoom;
    let playhead = page.playhead_ratio.clamp(0.0, 1.0) as f32;
    let view_start = (playhead - window_len * 0.5).clamp(0.0, 1.0 - window_len);
    let view_end = view_start + window_len;
    let map_ratio = |r: f32| -> f32 { ((r - view_start) / window_len).clamp(0.0, 1.0) };

    let flags: Vec<&TimelineFlag> = page
        .timeline
        .as_ref()
        .map(|t| t.flags.iter().collect())
        .unwrap_or_default();
    let marker_h = if flags.is_empty() { 0.0 } else { 24.0 };
    let has_video = lanes
        .iter()
        .any(|l| l.starts_with('V') || l.starts_with('T'));
    let has_audio = lanes.iter().any(|l| l.starts_with('A'));
    let divider_h = if has_video && has_audio { 14.0 } else { 0.0 };
    let canvas_h = (26.0 + marker_h + lanes.len() as f32 * 32.0 + divider_h + 8.0).max(198.0);

    let clips: &[TimelineClip] = page
        .timeline
        .as_ref()
        .map(|t| t.clips.as_slice())
        .unwrap_or(&[]);

    // 刻度标尺：以实际轨道区域宽度（去除左右留白）计算刻度间隔。
    let lane_est = page.board_width.get().max(200.0);
    let track_est = lane_est + TRACK_LEFT + TRACK_RIGHT;
    let ticks = ((track_est - TRACK_LEFT - TRACK_RIGHT) / 80.0)
        .floor()
        .clamp(1.0, 6.0) as usize;
    let mut tick_lines: Vec<AnyElement> = Vec::new();
    let ruler = div()
        .flex()
        .flex_row()
        .w_full()
        .h(px(24.0))
        .child(div().w(px(TRACK_LEFT)).flex_none())
        .child(
            div()
                .relative()
                .flex_1()
                .min_w_0()
                .h_full()
                .overflow_hidden()
                .children((0..=ticks).map(|i| {
                    let frac = i as f32 / ticks as f32;
                    let t = (view_start + window_len * frac) as f64 * duration;
                    let time = format_ruler_time(t);
                    let label_w = time.chars().count() as f32 * 6.4 + 6.0;
                    let x = lane_est * frac;
                    let max_left = (lane_est - label_w).max(2.0);
                    let delta = (x - label_w / 2.0).clamp(2.0, max_left) - x;
                    tick_lines.push(
                        div()
                            .absolute()
                            .left(relative(frac))
                            .top(px(0.0))
                            .bottom(px(0.0))
                            .w(px(1.0))
                            .bg(tokens.border.strong.opacity(0.6))
                            .into_any_element(),
                    );
                    div()
                        .absolute()
                        .left(relative(frac))
                        .top(px(5.0))
                        .w(px(0.0))
                        .child(
                            div()
                                .absolute()
                                .left(px(delta))
                                .w(px(label_w))
                                .h(px(16.0))
                                .whitespace_nowrap()
                                .font_family(fonts::MONO)
                                .text_size(px(font_size::BADGE_SMALL))
                                .text_color(tokens.text.tertiary)
                                .child(time),
                        )
                })),
        )
        .child(div().w(px(TRACK_RIGHT)).flex_none());
    let tick_lines_layer = div()
        .absolute()
        .left(px(TRACK_LEFT))
        .right(px(TRACK_RIGHT))
        .top(px(0.0))
        .bottom(px(0.0))
        .children(tick_lines);

    // 标记点行
    let marker_band = if flags.is_empty() {
        None
    } else {
        let mut sorted = flags;
        sorted.sort_by(|a, b| a.start.total_cmp(&b.start));
        let mut merged: Vec<(f32, String, usize)> = Vec::new();
        for f in sorted {
            let r = (f.start / duration) as f32;
            if r < view_start - 0.02 || r > view_end + 0.02 {
                continue;
            }
            let pos = map_ratio(r);
            if let Some(last) = merged.last_mut()
                && (pos - last.0).abs() < 0.08
            {
                last.2 += 1;
                continue;
            }
            let label = if f.label.trim().is_empty() {
                "标记".to_string()
            } else {
                f.label.trim().to_string()
            };
            merged.push((pos, truncate_chars(&label, 8), 0));
        }
        Some(
            div()
                .flex()
                .flex_row()
                .w_full()
                .h(px(24.0))
                .child(div().w(px(TRACK_LEFT)).flex_none())
                .child(
                    div()
                        .relative()
                        .flex_1()
                        .min_w_0()
                        .h_full()
                        .overflow_hidden()
                        .children(merged.into_iter().map(|(pos, label, extra)| {
                            let text = if extra > 0 {
                                format!("{label} +{extra}")
                            } else {
                                label
                            };
                            div()
                                .absolute()
                                .left(relative(pos.min(0.9)))
                                .top(px(3.0))
                                .h(px(16.0))
                                .px(px(5.0))
                                .rounded(px(3.5))
                                .bg(tokens.status.warning_subtle)
                                .border_1()
                                .border_color(tokens.status.warning_border)
                                .text_size(px(font_size::CANVAS_FLAG))
                                .text_color(tokens.status.warning)
                                .child(text)
                        })),
                ),
        )
    };

    // 轨道行
    let mut lane_views: Vec<AnyElement> = Vec::new();
    let mut divider_inserted = false;
    for lane in &lanes {
        if !divider_inserted && divider_h > 0.0 && lane.starts_with('A') {
            divider_inserted = true;
            lane_views.push(
                div()
                    .flex()
                    .flex_row()
                    .w_full()
                    .h(px(divider_h))
                    .child(div().w(px(TRACK_LEFT)).flex_none())
                    .child(
                        div()
                            .flex_1()
                            .min_w_0()
                            .h_full()
                            .flex()
                            .items_center()
                            .child(div().w_full().h(px(1.0)).bg(tokens.border.subtle)),
                    )
                    .into_any_element(),
            );
        }
        let color = lane_color(lane, &tokens);
        let label_pill = div()
            .w(px(30.0))
            .h(px(18.0))
            .rounded(px(4.0))
            .bg(color.opacity(0.28))
            .flex()
            .items_center()
            .justify_center()
            .text_size(px(font_size::BADGE_SMALL))
            .font_weight(FontWeight::SEMIBOLD)
            .text_color(color)
            .child(lane.clone());

        let mut track = div()
            .relative()
            .flex_1()
            .min_w_0()
            .h_full()
            .overflow_hidden();

        let mut visible_count = 0usize;
        for clip in clips.iter().filter(|c| &c.lane == lane) {
            let start_r = (clip.start / duration) as f32;
            let end_r = ((clip.start + clip.duration.max(0.001)) / duration) as f32;
            if !(end_r < view_start || start_r > view_end) {
                visible_count += 1;
            }
        }
        if visible_count > MAX_SEGMENTS_PER_LANE {
            // 片段过多时按视野等宽分箱绘制密度概览，避免逐片段创建元素。
            // 差分数组：每个片段只做两次有界更新，再一遍前缀和，渲染代价 O(片段数 + 箱数)。
            let mut diff = [0i32; DENSITY_BINS + 1];
            for clip in clips.iter().filter(|c| &c.lane == lane) {
                let start_r = (clip.start / duration) as f32;
                let end_r = ((clip.start + clip.duration.max(0.001)) / duration) as f32;
                if end_r < view_start || start_r > view_end {
                    continue;
                }
                let b0 = ((map_ratio(start_r) * DENSITY_BINS as f32).floor() as usize)
                    .min(DENSITY_BINS - 1);
                let b1 = ((map_ratio(end_r) * DENSITY_BINS as f32).ceil() as usize)
                    .min(DENSITY_BINS - 1);
                diff[b0] += 1;
                diff[b1 + 1] -= 1;
            }
            let bin_w = 1.0 / DENSITY_BINS as f32;
            let mut count = 0i32;
            for (i, delta) in diff.iter().take(DENSITY_BINS).enumerate() {
                count += *delta;
                if count <= 0 {
                    continue;
                }
                let bin_left = i as f32 / DENSITY_BINS as f32;
                track = track.child(
                    div()
                        .absolute()
                        .left(relative(bin_left))
                        .top(px(3.5))
                        .w(relative(bin_w))
                        .h(px(25.0))
                        .rounded(px(2.0))
                        .bg(color.opacity(0.78)),
                );
            }
        } else {
            let visible: Vec<&TimelineClip> = clips
                .iter()
                .filter(|c| &c.lane == lane)
                .filter(|clip| {
                    let start_r = (clip.start / duration) as f32;
                    let end_r = ((clip.start + clip.duration.max(0.001)) / duration) as f32;
                    !(end_r < view_start || start_r > view_end)
                })
                .collect();
            for clip in &visible {
                let start_r = (clip.start / duration) as f32;
                let end_r = ((clip.start + clip.duration.max(0.001)) / duration) as f32;
                let left = map_ratio(start_r);
                let right = map_ratio(end_r);
                let width = (right - left).max(0.0015);
                let is_hit = playhead >= start_r && playhead <= end_r;
                let px_width = width * track_est * zoom;
                let bg = color.opacity(if clip.waveform.is_empty() { 0.86 } else { 0.42 });
                let mut segment = div()
                    .absolute()
                    .left(relative(left))
                    .top(px(3.5))
                    .w(relative(width))
                    .h(px(25.0))
                    .rounded(px(4.0))
                    .bg(bg)
                    .when(is_hit, |d| d.border_1().border_color(tokens.text.primary))
                    .overflow_hidden();

                if lane.starts_with('A') && !clip.waveform.is_empty() {
                    let sample_count = clip.waveform.len().clamp(1, 28);
                    let bars: Vec<AnyElement> = (0..sample_count)
                        .map(|i| {
                            let idx = i * clip.waveform.len() / sample_count;
                            let v = clip
                                .waveform
                                .get(idx)
                                .copied()
                                .unwrap_or(0.0)
                                .clamp(0.0, 1.0) as f32;
                            div()
                                .w(px(1.0))
                                .h(px((v * 14.0).max(1.0)))
                                .bg(tokens.text.primary.opacity(0.68))
                                .into_any_element()
                        })
                        .collect();
                    segment = segment.child(
                        div()
                            .absolute()
                            .left(px(1.0))
                            .right(px(1.0))
                            .bottom(px(2.0))
                            .h(px(14.0))
                            .flex()
                            .flex_row()
                            .items_end()
                            .justify_between()
                            .overflow_hidden()
                            .children(bars),
                    );
                }
                if px_width > 26.0 && !clip.name.trim().is_empty() {
                    segment = segment.child(
                        div()
                            .absolute()
                            .left(px(4.0))
                            .top(px(5.0))
                            .text_size(px(font_size::MICRO))
                            .text_color(tokens.text.primary)
                            .child(truncate_chars(clip.name.trim(), 18)),
                    );
                }
                track = track.child(segment);
            }
        }

        lane_views.push(
            div()
                .flex()
                .flex_row()
                .w_full()
                .h(px(32.0))
                .child(
                    div()
                        .w(px(TRACK_LEFT))
                        .h_full()
                        .flex_none()
                        .flex()
                        .items_center()
                        .pl(px(6.0))
                        .child(label_pill),
                )
                .child(track)
                .into_any_element(),
        );
    }
    if !divider_inserted && divider_h > 0.0 {
        lane_views.push(
            div()
                .flex()
                .flex_row()
                .w_full()
                .h(px(divider_h))
                .child(div().w(px(TRACK_LEFT)).flex_none())
                .child(
                    div()
                        .flex_1()
                        .min_w_0()
                        .h_full()
                        .flex()
                        .items_center()
                        .child(div().w_full().h(px(1.0)).bg(tokens.border.subtle)),
                )
                .into_any_element(),
        );
    }

    // 播放头
    let playhead_pos = map_ratio(playhead);
    let mut playhead_layer = div()
        .absolute()
        .left(px(TRACK_LEFT))
        .right(px(TRACK_RIGHT))
        .top(px(0.0))
        .bottom(px(0.0))
        .child(
            div()
                .absolute()
                .left(relative(playhead_pos))
                .top(px(0.0))
                .bottom(px(0.0))
                .w(px(12.0))
                .ml(px(-6.0))
                .child(
                    div()
                        .absolute()
                        .left(px(5.25))
                        .top(px(0.0))
                        .bottom(px(0.0))
                        .w(px(1.5))
                        .bg(tokens.accent.base),
                )
                .child(
                    div()
                        .absolute()
                        .left(px(1.0))
                        .top(px(0.0))
                        .w(px(10.0))
                        .h(px(7.0))
                        .rounded(px(2.0))
                        .bg(tokens.accent.base),
                ),
        );
    if page.scrubbing {
        playhead_layer = playhead_layer.child(
            div()
                .absolute()
                .left(relative(playhead_pos))
                .top(px(30.0))
                .ml(px(-42.0))
                .w(px(84.0))
                .h(px(18.0))
                .rounded(px(4.0))
                .bg(tokens.surface.toast)
                .border_1()
                .border_color(tokens.border.strong)
                .flex()
                .items_center()
                .justify_center()
                .text_size(px(font_size::BADGE_SMALL))
                .text_color(tokens.text.primary)
                .child(page.current_timecode()),
        );
    }

    let left_cell = page.board_left.clone();
    let width_cell = page.board_width.clone();
    let probe = canvas(
        move |bounds, _, _| {
            left_cell.set(f32::from(bounds.left()));
            width_cell.set(f32::from(bounds.size.width));
        },
        |_, _, _, _| {},
    )
    .absolute()
    .left(px(TRACK_LEFT))
    .right(px(TRACK_RIGHT))
    .top(px(0.0))
    .bottom(px(0.0));

    div()
        .id("TimelineBoard")
        .test_support()
        .accessibility_id("TimelineBoard")
        .relative()
        .w_full()
        .h(px(canvas_h))
        .rounded(px(radius::INNER))
        .bg(tokens.surface.inset)
        .border_1()
        .border_color(tokens.border.normal)
        .overflow_hidden()
        .cursor(CursorStyle::Crosshair)
        .on_mouse_down(
            MouseButton::Left,
            cx.listener(|this, ev: &MouseDownEvent, window, cx| {
                window.focus(&this.focus_handle, cx);
                this.scrubbing = true;
                this.scrub_to_x(f32::from(ev.position.x), cx);
                cx.notify();
            }),
        )
        .on_mouse_move(cx.listener(|this, ev: &MouseMoveEvent, _, cx| {
            if this.scrubbing && ev.pressed_button == Some(MouseButton::Left) {
                this.scrub_to_x(f32::from(ev.position.x), cx);
            }
        }))
        .on_mouse_up(
            MouseButton::Left,
            cx.listener(|this, _, _, cx| {
                if this.scrubbing {
                    this.scrubbing = false;
                    cx.notify();
                }
            }),
        )
        .child(tick_lines_layer)
        .child(
            div()
                .flex()
                .flex_col()
                .w_full()
                .pt(px(2.0))
                .child(ruler)
                .when_some(marker_band, |d, band| d.child(band))
                .children(lane_views)
                .child(div().w_full().h(px(8.0))),
        )
        .child(playhead_layer)
        .child(probe)
        .into_any_element()
}
