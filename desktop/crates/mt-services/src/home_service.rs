use crate::boss_key_service::BossKeyService;
use crate::ingest_service::IngestService;
use crate::settings_service::SettingsService;
use crate::timeline_service::TimelineService;
use crate::tools_service::{ToolsService, UpdateCheckState};
use crate::watermark_service::WatermarkService;
use mt_backend::{Backend, BackendExt as _, CallControl};
use mt_contract::updates::{UpdatesScheduleHint, UpdatesScheduleHintRequest};
use mt_platform::RemovableDriveInfo;
use std::sync::Arc;
use std::time::{SystemTime, UNIX_EPOCH};

#[derive(Debug, Clone, Default)]
pub struct HomeLiveSummary {
    pub drives: Vec<RemovableDriveInfo>,
    pub draft_count: usize,
    pub latest_draft_title: Option<String>,
    pub latest_draft_path: Option<String>,
    pub latest_draft_detail: Option<String>,
    pub watermark_preset_name: Option<String>,
    pub watermark_landscape_ready: bool,
    pub watermark_portrait_ready: bool,
    pub boss_lifecycle: String,
    pub boss_hotkey_caps: Vec<(String, bool)>,
    pub boss_target_summary: String,
    pub missing_tools: Vec<String>,
    pub update_banner_text: Option<String>,
}

pub struct HomeService {
    backend: Arc<dyn Backend>,
}

impl HomeService {
    pub fn new(backend: Arc<dyn Backend>) -> Self {
        Self { backend }
    }

    /// 按现行 `HomePage.xaml.cs` 时段规则返回问候语。
    pub fn greeting_word(local_hour: u32) -> &'static str {
        match local_hour {
            0..=5 => "夜深了",
            6..=11 => "早上好",
            12..=17 => "下午好",
            _ => "晚上好",
        }
    }

    /// 计算 Asia/Shanghai (UTC+8) 下的日期行与 25 FPS 实时时间码 `HH:mm:ss:ff`。
    pub fn shanghai_clock_parts() -> (String, String, u32) {
        let now = SystemTime::now()
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default();
        let total_secs = now.as_secs() + 8 * 3600;
        let millis = now.subsec_millis();
        let frame_25 = (millis / 40).min(24);

        let days = (total_secs / 86_400) as i64;
        let sec_of_day = total_secs % 86_400;
        let hour = (sec_of_day / 3600) as u32;
        let min = ((sec_of_day % 3600) / 60) as u32;
        let sec = (sec_of_day % 60) as u32;

        let (y, m, d, wd) = civil_from_days(days);
        let wd_str = match wd {
            0 => "SUN",
            1 => "MON",
            2 => "TUE",
            3 => "WED",
            4 => "THU",
            5 => "FRI",
            _ => "SAT",
        };
        let date_line = format!("{y:04}.{m:02}.{d:02} · {wd_str}");
        let tc = format!("{hour:02}:{min:02}:{sec:02}:{frame_25:02}");
        (date_line, tc, hour)
    }

    pub fn update_banner_hint(
        &self,
        state: UpdateCheckState,
        version: Option<&str>,
    ) -> Option<String> {
        let state_str = match state {
            UpdateCheckState::Available => "Available",
            UpdateCheckState::UpToDate => "UpToDate",
            UpdateCheckState::Error => "Error",
        };
        let resp = self
            .backend
            .call::<UpdatesScheduleHint>(
                &UpdatesScheduleHintRequest {
                    state: state_str.to_string(),
                    has_release: version.is_some(),
                    version: version.map(ToString::to_string),
                },
                &CallControl::new(),
            )
            .ok()?;
        if resp.show && !resp.text.is_empty() {
            Some(resp.text)
        } else {
            None
        }
    }

    #[allow(clippy::too_many_arguments)]
    pub fn collect_live_summary(
        &self,
        settings: &SettingsService,
        tools: &ToolsService,
        ingest: &IngestService,
        timeline: &TimelineService,
        watermark: &WatermarkService,
        boss_key: &BossKeyService,
        skip_host_tools: bool,
    ) -> HomeLiveSummary {
        let doc = settings.snapshot();
        let drives = ingest.list_drives();

        // 1. 水印预设状态
        let wm_opts = watermark.load_options(&doc);
        let active_preset = wm_opts
            .presets
            .iter()
            .find(|p| p.id == wm_opts.active_preset_id)
            .or_else(|| wm_opts.presets.first());
        let (wm_name, wm_land, wm_port) = if let Some(p) = active_preset {
            (
                Some(p.name.clone()),
                watermark.is_slot_ready(p, false),
                watermark.is_slot_ready(p, true),
            )
        } else {
            (None, false, false)
        };

        // 2. 老板键状态
        let bk_prefs = boss_key.load_preferences();
        let bk_status = boss_key.status_snapshot();
        let boss_target_summary = match bk_prefs.bindings.len() {
            0 => "→ 未绑定窗口".to_string(),
            1 => format!("→ {}", bk_prefs.bindings[0].title),
            n => format!("→ {} 等 {n} 个窗口", bk_prefs.bindings[0].title),
        };

        // 3. 时间线草稿摘要
        let draft_root = doc
            .raw()
            .get("Workspace")
            .and_then(|w| w.get("DraftRoot"))
            .and_then(|v| v.as_str())
            .unwrap_or_default();
        let roots = timeline.default_roots(draft_root);
        let projects = timeline.discover_projects(&roots, false);
        let mut drafts: Vec<_> = projects.into_iter().flat_map(|p| p.drafts).collect();
        drafts.sort_by_key(|a| std::cmp::Reverse(a.modified_ticks));
        let draft_count = drafts.len();
        let (latest_draft_title, latest_draft_path, latest_draft_detail) =
            if let Some(first) = drafts.first() {
                (
                    Some(first.title.clone()),
                    Some(first.json_path.clone()),
                    Some(if first.subtitle.is_empty() {
                        "剪映草稿转达芬奇 XML".to_string()
                    } else {
                        first.subtitle.clone()
                    }),
                )
            } else {
                (None, None, None)
            };

        // 4. 缺失外部工具横幅（测试隔离跳过宿主扫描）
        let missing_tools = if skip_host_tools {
            Vec::new()
        } else {
            tools
                .definitions()
                .iter()
                .filter_map(|def| {
                    let configured = doc.tool_path(&def.id);
                    let status = tools.probe_one(&def.id, &configured);
                    if status.ready {
                        None
                    } else {
                        Some(def.display_name.clone())
                    }
                })
                .collect()
        };

        HomeLiveSummary {
            drives,
            draft_count,
            latest_draft_title,
            latest_draft_path,
            latest_draft_detail,
            watermark_preset_name: wm_name,
            watermark_landscape_ready: wm_land,
            watermark_portrait_ready: wm_port,
            boss_lifecycle: bk_status.lifecycle,
            boss_hotkey_caps: bk_prefs.chord().display_caps(),
            boss_target_summary,
            missing_tools,
            update_banner_text: None,
        }
    }
}

/// Howard Hinnant 算法：自 1970-01-01 天数转 `(年, 月, 日, 星期[0=周日..6=周六])`。
fn civil_from_days(z: i64) -> (i64, u32, u32, u32) {
    let wd = ((z + 4).rem_euclid(7)) as u32;
    let z = z + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 } / 146_097;
    let doe = (z - era * 146_097) as u64;
    let yoe = (doe - doe / 1460 + doe / 36524 - doe / 146_096) / 365;
    let y = (yoe as i64) + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let m = if mp < 10 { mp + 3 } else { mp - 9 };
    let y = if m <= 2 { y + 1 } else { y };
    (y, m as u32, d as u32, wd)
}
