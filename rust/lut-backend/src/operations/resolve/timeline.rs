use super::jsonutil as ju;
use crate::{Cancellation, ProcessingError};
use serde_json::{json, Value};
use std::collections::{HashMap, HashSet};
use std::fs;
use std::path::Path;

const MAX_MS: i64 = 922_337_203_685_477_580 / 10;

pub(crate) fn parse_timeline(
    root: &Value,
    path: Option<&str>,
    cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    cancel.check()?;
    if !root.is_object() {
        return Ok(json!({ "error": "草稿结构不是对象，预览不可读。" }));
    }
    let resolution = resolve_resolution(root, path);
    let mut result = json!({
        "durationMicroseconds": ju::time(ju::get(root, "duration")).max(0),
        "fps": ju::project_fps(root),
        "resolution": resolution.map(|(w,h)| format!("{}×{}", w, h)).unwrap_or_else(|| "未知".into()),
        "error": "",
        "note": "",
        "decryptComponent": "",
        "isSummaryOnly": false,
        "cachedClipCount": 0, "cachedFlagCount": 0, "cachedSpeedCount": 0,
        "cachedTransitionCount": 0, "cachedEffectCount": 0, "cachedKeyframeCount": 0,
        "clips": [], "hasExportableSegment": false, "flags": [], "speeds": [],
        "transitions": [], "effects": [], "keyframes": []
    });
    let mut materials: HashMap<String, (Value, String)> = HashMap::new();
    if let Some(Value::Object(all)) = ju::get(root, "materials") {
        for (category, value) in all {
            if let Value::Array(arr) = value {
                for material in arr {
                    let id = ju::first_value(material, &["id", "material_id"]).trim().to_string();
                    if !id.is_empty() {
                        materials.insert(id, (material.clone(), category.clone()));
                    }
                }
            }
        }
    }
    let top_keyframes = index_top_keyframes(root);
    let mut clips: Vec<Value> = Vec::new();
    let mut flags: Vec<Value> = Vec::new();
    let mut speeds: Vec<Value> = Vec::new();
    let mut transitions: Vec<Value> = Vec::new();
    let mut effects: Vec<Value> = Vec::new();
    let mut keyframes: Vec<Value> = Vec::new();
    let mut videos = 0i32;
    let mut audios = 0i32;
    let mut others = 0i32;
    let mut has_exportable = false;
    let mut error = String::new();
    let mut duration_us = result["durationMicroseconds"].as_i64().unwrap_or(0);
    if let Some(Value::Array(tracks)) = ju::get(root, "tracks") {
        for track in tracks {
            cancel.check()?;
            let segments = ju::get(track, "segments");
            if !matches!(segments, Some(Value::Array(_))) {
                if is_empty_track(track) {
                    continue;
                }
                error = "草稿含无效轨道，请检查轨道列表。".into();
                continue;
            }
            let segments = segments.unwrap().as_array().unwrap();
            let raw_type = ju::first_value(track, &["type", "track_type"]).trim().to_lowercase();
            let kind = ju::classify(&raw_type, &Value::Null);
            let lane = if kind == "video" {
                videos += 1;
                format!("V{}", videos)
            } else if kind == "audio" {
                audios += 1;
                format!("A{}", audios)
            } else {
                others += 1;
                format!("T{}", others)
            };
            if !ju::enabled(track) {
                continue;
            }
            for (seg_idx, segment) in segments.iter().enumerate() {
                if seg_idx % 64 == 0 {
                    cancel.check()?;
                }
                if !segment.is_object() || !matches!(ju::get(segment, "target_timerange"), Some(Value::Object(_))) {
                    error = format!("草稿的 {} 轨含无效片段。", lane);
                    continue;
                }
                if !ju::enabled(segment) {
                    continue;
                }
                let range = ju::range(segment, "target_timerange");
                let source_us = ju::range(segment, "source_timerange");
                let start = range.0 as f64 / 1_000_000.0;
                let duration = range.1 as f64 / 1_000_000.0;
                if duration <= 0.0 {
                    continue;
                }
                let mut reference_id = ju::material_reference(segment);
                if reference_id.is_none() {
                    if let Some(Value::Array(refs)) = ju::get(segment, "extra_material_refs") {
                        for r in refs {
                            if let Value::String(s) = r {
                                let rid = s.trim();
                                if let Some((mv, cat)) = materials.get(rid) {
                                    let k = ju::classify(cat, mv);
                                    if k == "video" || k == "audio" {
                                        reference_id = Some(rid.to_string());
                                        break;
                                    }
                                }
                            }
                        }
                    }
                }
                let material = reference_id.as_ref().and_then(|id| materials.get(id)).cloned();
                if kind == "audio" {
                    let mat_audible = material.as_ref().map(|(v, _)| ju::audible(v)).unwrap_or(true);
                    if !ju::audible(track) || !ju::audible(segment) || !mat_audible {
                        continue;
                    }
                }
                let mat_value = material.as_ref().map(|(v, _)| v.clone()).unwrap_or(Value::Null);
                let media = if mat_value.is_object() { &mat_value } else { segment };
                let resolved_kind = if kind == "other" {
                    material.as_ref().map(|(v, c)| ju::classify(c, v)).unwrap_or("other")
                } else {
                    kind
                };
                has_exportable = has_exportable
                    || !matches!(resolved_kind, "video" | "audio")
                    || ju::is_compound(segment)
                    || ju::is_compound(media)
                    || !find_media_path(media).is_empty();
                let mut name = text_key(&mat_value, "name");
                if name.is_empty() {
                    name = Path::new(&text_key(&mat_value, "path"))
                        .file_name()
                        .and_then(|s| s.to_str())
                        .unwrap_or("")
                        .to_string();
                }
                if name.is_empty() {
                    name = if raw_type == "adjust" {
                        "调节层".into()
                    } else if kind == "text" {
                        "字幕".into()
                    } else if kind == "audio" {
                        "音频".into()
                    } else {
                        "片段".into()
                    };
                }
                let mut waveform: Vec<f64> = Vec::new();
                if let Some(Value::Array(samples)) = ju::get(&mat_value, "waveform") {
                    for sample in samples {
                        if let Value::Number(_) = sample {
                            if let Some(a) = ju::number(Some(sample)) {
                                waveform.push(a.abs().clamp(0.0, 1.0));
                            }
                        }
                    }
                }
                let source_start = source_us.0 as f64 / 1_000_000.0;
                clips.push(json!({
                    "lane": lane, "start": start, "duration": duration, "name": name,
                    "waveform": waveform, "sourcePath": text_key(&mat_value, "path"),
                    "sourceStart": source_start
                }));
                let checked = range.0.checked_add(range.1).unwrap_or(i64::MAX);
                duration_us = duration_us.max(checked);

                let mut labels: Vec<String> = Vec::new();
                let mut add_label = |l: String| {
                    if !labels.contains(&l) {
                        labels.push(l);
                    }
                };
                let is_reverse = matches!(ju::get(segment, "reverse"), Some(Value::Bool(true)))
                    || matches!(ju::get(segment, "is_reverse"), Some(Value::Bool(true)));
                if is_reverse {
                    add_label("倒放".into());
                }
                let seg_speed = ju::number_of(segment, "speed").unwrap_or(0.0);
                let has_seg_speed = seg_speed > 0.0 && (seg_speed - 1.0).abs() > 0.0001;
                if has_seg_speed {
                    add_label(format!("变速 {}x", ju::fmt_trim(seg_speed, 2)));
                }
                if kind == "text" {
                    add_label("文字样式".into());
                }
                if kind == "sticker" {
                    add_label("贴纸".into());
                } else if kind == "effect" {
                    add_label("效果".into());
                }

                let mut has_curve_speed = false;
                let mut curve_name = String::new();
                let mut curve_points = 0usize;
                let mut curve_min: Option<f64> = None;
                let mut curve_max: Option<f64> = None;
                let mut effective_speed = if has_seg_speed { seg_speed } else { 1.0 };
                let mut has_speed_material = false;
                let mut seen_refs: HashSet<String> = HashSet::new();

                if let Some(rid) = reference_id.as_ref() {
                    if !rid.is_empty() && seen_refs.insert(rid.clone()) && mat_value.is_object() {
                        let (_, cat) = material.as_ref().unwrap();
                        if try_add_effect_detail(
                            &mut effects, &lane, start, duration, &name, cat, &mat_value,
                        ) {
                            // Main reference effect details do not add labels, matching C#.
                        }
                    }
                }
                if let Some(Value::Array(refs)) = ju::get(segment, "extra_material_refs") {
                    for r in refs {
                        let Value::String(s) = r else { continue };
                        let ref_id = s.trim().to_string();
                        if ref_id.is_empty() || !seen_refs.insert(ref_id.clone()) {
                            continue;
                        }
                        let Some((extra_value, extra_cat)) = materials.get(&ref_id) else {
                            continue;
                        };
                        let label = ju::effect_label(extra_cat);
                        if extra_cat == "speeds" {
                            let mat_speed = ju::number_of(extra_value, "speed").unwrap_or(0.0);
                            let (mat_curve, c_name, c_count, c_min, c_max) =
                                try_read_curve_speed(extra_value);
                            let mat_non_unit = mat_speed > 0.0 && (mat_speed - 1.0).abs() > 0.0001;
                            if !mat_curve && !mat_non_unit {
                                continue;
                            }
                            has_speed_material = true;
                            if mat_non_unit {
                                effective_speed = mat_speed;
                            }
                            if mat_curve {
                                has_curve_speed = true;
                                curve_name = c_name;
                                curve_points = c_count;
                                curve_min = c_min;
                                curve_max = c_max;
                            }
                            add_label(if mat_curve {
                                "曲线变速".into()
                            } else {
                                format!(
                                    "变速 {}x",
                                    ju::fmt_trim(if mat_non_unit { mat_speed } else { effective_speed }, 2)
                                )
                            });
                        } else if extra_cat == "transitions" {
                            try_add_transition(
                                &mut transitions, &lane, start, duration, &name, extra_value,
                            );
                            add_label("转场".into());
                        } else {
                            let added = try_add_effect_detail(
                                &mut effects, &lane, start, duration, &name, extra_cat, extra_value,
                            );
                            if added && !label.is_empty() {
                                add_label(label.to_string());
                            } else if !label.is_empty() && extra_cat != "material_animations" {
                                add_label(label.to_string());
                            }
                        }
                    }
                }
                if is_reverse || has_seg_speed || has_speed_material || has_curve_speed {
                    let mut parts: Vec<String> = Vec::new();
                    if has_curve_speed {
                        let mut curve_label = if !curve_name.is_empty() {
                            format!("曲线 {}", curve_name)
                        } else {
                            "曲线变速".into()
                        };
                        if curve_points > 0 {
                            curve_label.push_str(&format!("（{} 点）", curve_points));
                        }
                        parts.push(curve_label);
                        if let (Some(mn), Some(mx)) = (curve_min, curve_max) {
                            parts.push(format!(
                                "范围 {}x–{}x",
                                ju::fmt_trim(mn, 2),
                                ju::fmt_trim(mx, 2)
                            ));
                        }
                        if (effective_speed - 1.0).abs() > 0.0001 {
                            parts.push(format!("均速 {}x", ju::fmt_trim(effective_speed, 2)));
                        }
                    } else if (effective_speed - 1.0).abs() > 0.0001 {
                        parts.push(format!("恒定 {}x", ju::fmt_trim(effective_speed, 2)));
                    }
                    if is_reverse {
                        parts.push("倒放".into());
                    }
                    speeds.push(json!({
                        "lane": lane, "start": start, "duration": duration, "clipName": name,
                        "speed": effective_speed, "isCurve": has_curve_speed, "curveName": curve_name,
                        "curvePointCount": curve_points, "minCurveSpeed": curve_min,
                        "maxCurveSpeed": curve_max, "isReverse": is_reverse,
                        "summary": parts.join(" · ")
                    }));
                }

                let kf_before = keyframes.len();
                extract_segment_keyframes(
                    &mut keyframes, segment, &top_keyframes, &lane, start, duration, &name,
                    range, source_us,
                );
                if keyframes.len() > kf_before {
                    add_label("关键帧".into());
                }
                for label in labels {
                    flags.push(json!({ "start": start, "label": label }));
                }
            }
        }
    } else {
        error = "草稿缺少顶层 tracks 列表。".into();
    }
    if duration_us > MAX_MS {
        return Ok(json!({ "error": "草稿时长超出预览范围。" }));
    }
    result["durationMicroseconds"] = json!(duration_us);
    result["error"] = json!(error);
    result["clips"] = json!(clips);
    result["flags"] = json!(flags);
    result["speeds"] = json!(speeds);
    result["transitions"] = json!(transitions);
    result["effects"] = json!(effects);
    result["keyframes"] = json!(keyframes);
    result["hasExportableSegment"] = json!(has_exportable);
    Ok(result)
}

fn text_key(element: &Value, key: &str) -> String {
    match ju::get(element, key) {
        Some(Value::String(s)) => s.clone(),
        _ => String::new(),
    }
}

pub(crate) fn is_empty_track(track: &Value) -> bool {
    match ju::get(track, "type") {
        Some(Value::String(s)) if !s.trim().is_empty() => ju::get(track, "segments").is_none(),
        _ => false,
    }
}

fn number_field(element: &Value, key: &str) -> f64 {
    match ju::get(element, key) {
        Some(Value::Number(n)) => n.as_f64().filter(|v| v.is_finite()).unwrap_or(0.0),
        Some(Value::String(s)) => s.trim().parse::<f64>().ok().filter(|v| v.is_finite()).unwrap_or(0.0),
        _ => 0.0,
    }
}

fn try_canvas(root: &Value, key: &str) -> Option<(i32, i32)> {
    let canvas = ju::get(root, key)?;
    if !canvas.is_object() {
        return None;
    }
    let mut width = number_field(canvas, "width");
    let mut height = number_field(canvas, "height");
    if width <= 0.0 || height <= 0.0 {
        if let Some(nested) = ju::get(canvas, "draft_canvas_config") {
            width = number_field(nested, "width");
            height = number_field(nested, "height");
        }
    }
    if width >= 1.0 && width <= i32::MAX as f64 && height >= 1.0 && height <= i32::MAX as f64 {
        Some((width.round_ties_even() as i32, height.round_ties_even() as i32))
    } else {
        None
    }
}

fn try_canvas_from_file(file: &str, key: &str) -> Option<(i32, i32)> {
    let p = Path::new(file);
    if !p.is_file() {
        return None;
    }
    let text = fs::read_to_string(p).ok()?;
    let root: Value = serde_json::from_str(&text).ok()?;
    try_canvas(&root, key)
}

fn try_video_material_size(root: &Value) -> Option<(i32, i32)> {
    let materials = ju::get(root, "materials")?;
    let videos = ju::get(materials, "videos")?;
    let arr = videos.as_array()?;
    for video in arr {
        if !video.is_object() {
            continue;
        }
        let w = number_field(video, "width");
        let h = number_field(video, "height");
        if w >= 1.0 && w <= i32::MAX as f64 && h >= 1.0 && h <= i32::MAX as f64 {
            return Some((w.round_ties_even() as i32, h.round_ties_even() as i32));
        }
    }
    None
}

fn project_root_of(path: Option<&str>) -> Option<String> {
    let path = path?;
    let full = ju::full_path(path);
    let markers = super::timeline_markers(&full);
    if markers.0 != usize::MAX && markers.0 > 0 {
        Some(full[..markers.0].to_string())
    } else {
        ju::parent_dir(&full)
    }
}

pub(crate) fn resolve_resolution(root: &Value, path: Option<&str>) -> Option<(i32, i32)> {
    if let Some(c) = try_canvas(root, "canvas_config") {
        return Some(c);
    }
    if let Some(c) = try_canvas(root, "draft_canvas_config") {
        return Some(c);
    }
    if let Some(c) = legacy_resolution(root) {
        return Some(c);
    }
    if let Some(project) = project_root_of(path) {
        let meta = ju::path_combine(&project, "draft_meta_info.json");
        if let Some(c) = try_canvas_from_file(&meta, "draft_canvas_config") {
            return Some(c);
        }
        if let Some(c) = try_canvas_from_file(&meta, "canvas_config") {
            return Some(c);
        }
        let full_path_opt = path.map(ju::full_path);
        for candidate in ["draft_content.json", "draft_info.json"] {
            let parent_draft = ju::path_combine(&project, candidate);
            if let Some(fp) = full_path_opt.as_ref() {
                if ju::full_path(&parent_draft).eq_ignore_ascii_case(fp) {
                    continue;
                }
            }
            if let Some(c) = try_canvas_from_file(&parent_draft, "canvas_config") {
                return Some(c);
            }
            if let Some(c) = try_canvas_from_file(&parent_draft, "draft_canvas_config") {
                return Some(c);
            }
        }
    }
    try_video_material_size(root)
}

pub(crate) fn legacy_resolution(draft: &Value) -> Option<(i32, i32)> {
    let width = ju::integer(ju::get(draft, "width"), 0);
    let height = ju::integer(ju::get(draft, "height"), 0);
    if width >= 100 && height >= 100 {
        return Some((width as i32, height as i32));
    }
    let mut candidates: Vec<(i32, i32)> = Vec::new();
    for key in [
        "canvas_config", "canvas", "config", "project_settings", "sequence", "timeline",
        "video_settings", "draft_canvas", "resolution",
    ] {
        if let Some(v) = ju::get(draft, key) {
            collect_resolutions(v, &mut candidates);
        }
    }
    candidates
        .into_iter()
        .max_by_key(|(w, h)| (*w as i64 * *h as i64, *w))
}

fn collect_resolutions(element: &Value, out: &mut Vec<(i32, i32)>) {
    match element {
        Value::Object(obj) => {
            let mut width = 0i64;
            let mut height = 0i64;
            for (k, v) in obj {
                if k.eq_ignore_ascii_case("width") {
                    width = ju::integer(Some(v), 0);
                }
                if k.eq_ignore_ascii_case("height") {
                    height = ju::integer(Some(v), 0);
                }
            }
            if width >= 100 && height >= 100 {
                out.push((width as i32, height as i32));
            }
            for (_, v) in obj {
                collect_resolutions(v, out);
            }
        }
        Value::Array(arr) => {
            for v in arr {
                collect_resolutions(v, out);
            }
        }
        _ => {}
    }
}

pub(crate) fn find_media_path(element: &Value) -> String {
    const KEYS: [&str; 14] = [
        "path", "file_path", "filepath", "source_path", "src_path", "local_path",
        "resource_path", "material_path", "origin_path", "import_path", "video_path",
        "audio_path", "music_path", "url",
    ];
    for key in KEYS {
        if let Some(Value::String(s)) = ju::get(element, key) {
            let path = s.trim();
            if path.starts_with("file://")
                || path.starts_with("http://")
                || path.starts_with("https://")
                || path.contains('\\')
                || path.contains('/')
                || looks_drive_path(path)
            {
                return s.clone();
            }
            if ju::has_media_extension(&path.replace('\\', "/")) {
                return s.clone();
            }
        }
    }
    if let Some(Value::Object(obj)) = Some(element) {
        for (name, value) in obj {
            if matches!(name.as_str(), "cover_path" | "thumbnail" | "preview_path" | "icon_path") {
                continue;
            }
            if !value.is_object() {
                continue;
            }
            let nested = find_media_path(value);
            if !nested.is_empty() {
                return nested;
            }
        }
    }
    String::new()
}

fn looks_drive_path(s: &str) -> bool {
    let b = s.as_bytes();
    b.len() >= 3 && b[0].is_ascii_alphabetic() && b[1] == b':' && (b[2] == b'\\' || b[2] == b'/')
}

type TopKeyframes = HashMap<String, (Value, String)>;

fn index_top_keyframes(root: &Value) -> TopKeyframes {
    let mut map = HashMap::new();
    if let Some(Value::Object(keyframes)) = ju::get(root, "keyframes") {
        for (group, value) in keyframes {
            if let Value::Array(items) = value {
                for item in items {
                    let id = ju::first_value(item, &["id"]).trim().to_string();
                    if !id.is_empty() {
                        map.insert(id, (item.clone(), group.clone()));
                    }
                }
            }
        }
    }
    map
}

fn try_read_curve_speed(speed_material: &Value) -> (bool, String, usize, Option<f64>, Option<f64>) {
    let Some(curve) = ju::get(speed_material, "curve_speed") else {
        return (false, String::new(), 0, None, None);
    };
    if !curve.is_object() {
        return (false, String::new(), 0, None, None);
    }
    let name = text_key(curve, "name");
    let mut point_count = 0usize;
    let mut min = f64::INFINITY;
    let mut max = f64::NEG_INFINITY;
    if let Some(Value::Array(points)) = ju::get(curve, "speed_points") {
        for pt in points {
            if !pt.is_object() {
                continue;
            }
            point_count += 1;
            let y = number_field(pt, "y");
            if y > 0.0 {
                if y < min { min = y; }
                if y > max { max = y; }
            }
        }
    }
    let (mn, mx) = if point_count > 0 && min.is_finite() && max.is_finite() {
        (Some(min), Some(max))
    } else {
        (None, None)
    };
    (point_count > 0 || !name.is_empty(), name, point_count, mn, mx)
}

fn try_add_transition(
    out: &mut Vec<Value>, lane: &str, start: f64, duration: f64, clip_name: &str, transition: &Value,
) {
    let mut name = text_key(transition, "name");
    let category = text_key(transition, "category_name");
    let trans_duration = ju::time(ju::get(transition, "duration")).max(0) as f64 / 1_000_000.0;
    let is_overlap = matches!(ju::get(transition, "is_overlap"), Some(Value::Bool(true)));
    let resource_id = ju::first_value(transition, &["resource_id", "effect_id"]);
    if name.is_empty() {
        name = if !resource_id.is_empty() {
            format!("转场 {}", resource_id)
        } else {
            "转场".into()
        };
    }
    let mut parts: Vec<String> = Vec::new();
    if trans_duration > 0.0 {
        parts.push(format!("时长 {}s", ju::fmt_trim(trans_duration, 2)));
    }
    parts.push(if is_overlap { "重叠转场".into() } else { "顺序转场".into() });
    if !category.is_empty() {
        parts.push(category.clone());
    }
    out.push(json!({
        "lane": lane, "start": start, "duration": duration, "clipName": clip_name,
        "name": name, "category": category, "transitionDuration": trans_duration,
        "isOverlap": is_overlap, "resourceId": resource_id, "summary": parts.join(" · ")
    }));
}

fn friendly_effect_type(ty: &str) -> String {
    match ty.to_lowercase().as_str() {
        "brightness" => "亮度".into(),
        "contrast" => "对比度".into(),
        "saturation" => "饱和度".into(),
        "temperature" => "色温".into(),
        "tone" | "tint" => "色调".into(),
        "highlight" => "高光".into(),
        "shadow" => "阴影".into(),
        "white" => "白色色阶".into(),
        "black" => "黑色色阶".into(),
        "sharp" | "sharpen" => "锐化".into(),
        "fade" => "褪色".into(),
        "vignetting" => "暗角".into(),
        "particle" => "颗粒".into(),
        "mix_mode" => "混合模式".into(),
        "lut" => "LUT 调色".into(),
        "color_correct" => "色彩校正".into(),
        "smart_color_adjust" => "智能调色".into(),
        "skin_tone_correction" => "肤色校正".into(),
        "filter" => "滤镜".into(),
        "video_effect" => "画面特效".into(),
        "audio_effect" => "音频特效".into(),
        "text_effect" => "文字特效".into(),
        "chroma" => "色度抠图".into(),
        _ => ty.to_string(),
    }
}

fn try_add_effect_detail(
    out: &mut Vec<Value>, lane: &str, start: f64, duration: f64, clip_name: &str,
    category: &str, item: &Value,
) -> bool {
    if !item.is_object() {
        return false;
    }
    if category == "material_animations" {
        let Some(Value::Array(animations)) = ju::get(item, "animations") else {
            return false;
        };
        if animations.is_empty() {
            return false;
        }
        let mut added = false;
        for anim in animations {
            if !anim.is_object() {
                continue;
            }
            let anim_name = text_key(anim, "name");
            let anim_type = text_key(anim, "type");
            let type_label = match anim_type.as_str() {
                "in" => "入场动画",
                "out" => "出场动画",
                "group" => "组合动画",
                _ => "动画",
            };
            let anim_dur = ju::time(ju::get(anim, "duration")).max(0) as f64 / 1_000_000.0;
            let res_id = ju::first_value(anim, &["resource_id", "id"]);
            let display_name = if !anim_name.is_empty() { anim_name } else { type_label.into() };
            let summary = if anim_dur > 0.0 {
                format!("{} · {}s", type_label, ju::fmt_trim(anim_dur, 2))
            } else {
                type_label.into()
            };
            out.push(json!({
                "lane": lane, "start": start, "duration": duration, "clipName": clip_name,
                "category": "动画", "name": display_name, "type": anim_type,
                "value": Value::Null, "resourceId": res_id, "summary": summary
            }));
            added = true;
        }
        return added;
    }
    let category_label = match category {
        "video_effects" => "画面特效",
        "audio_effects" => "音频特效",
        "filters" => "滤镜",
        "effects" => "特效/调节",
        "masks" | "common_mask" => "蒙版",
        "chromas" => "色度抠图",
        "hsl" => "HSL 调色",
        "color_curves" => "颜色曲线",
        "hsl_curves" => "HSL 曲线",
        "primary_color_wheels" => "一级色轮",
        "log_color_wheels" => "Log 色轮",
        _ => return false,
    };
    let ty = text_key(item, "type");
    let mut name = text_key(item, "name");
    if name.is_empty() {
        name = friendly_effect_type(&ty);
    }
    if name.is_empty() {
        name = category_label.into();
    }
    let value = ju::get(item, "value").and_then(|v| ju::number(Some(v)));
    let resource_id = ju::first_value(item, &["resource_id", "effect_id"]);
    let sub_category = text_key(item, "category_name");
    let mut parts = vec![category_label.to_string()];
    if !sub_category.is_empty() {
        parts.push(sub_category);
    }
    if let Some(v) = value {
        if v.is_finite() {
            parts.push(format!("数值 {}", ju::fmt_trim(v, 2)));
        }
    }
    if !ty.is_empty()
        && !name.eq_ignore_ascii_case(&ty)
        && name != friendly_effect_type(&ty)
    {
        parts.push(ty.clone());
    }
    out.push(json!({
        "lane": lane, "start": start, "duration": duration, "clipName": clip_name,
        "category": category_label, "name": name, "type": ty, "value": value,
        "resourceId": resource_id, "summary": parts.join(" · ")
    }));
    true
}

fn friendly_keyframe_property(prop: &str) -> String {
    match prop {
        "KFTypePositionX" => "位置 X".into(),
        "KFTypePositionY" => "位置 Y".into(),
        "KFTypeScaleX" => "缩放 X".into(),
        "KFTypeScaleY" => "缩放 Y".into(),
        "UNIFORM_SCALE" => "等比缩放".into(),
        "KFTypeRotation" => "旋转".into(),
        "KFTypeAlpha" => "不透明度".into(),
        "KFTypeVolume" => "音量".into(),
        "KFTypeSaturation" => "饱和度".into(),
        "KFTypeContrast" => "对比度".into(),
        "KFTypeBrightness" => "亮度".into(),
        "KFTypeBlur" => "模糊".into(),
        "KFTypeMaskPositionX" => "蒙版位置 X".into(),
        "KFTypeMaskPositionY" => "蒙版位置 Y".into(),
        "KFTypeMaskSize" => "蒙版尺寸".into(),
        "KFTypeMaskRotation" => "蒙版旋转".into(),
        "KFTypeMaskFeather" => "蒙版羽化".into(),
        _ => {
            if let Some(rest) = prop.strip_prefix("KFType") {
                rest.to_string()
            } else {
                prop.to_string()
            }
        }
    }
}

fn extract_segment_keyframes(
    out: &mut Vec<Value>, segment: &Value, top: &TopKeyframes, lane: &str,
    start: f64, duration: f64, clip_name: &str, target: (i64, i64), source: (i64, i64),
) {
    if let Some(Value::Array(common)) = ju::get(segment, "common_keyframes") {
        for group in common {
            if !group.is_object() {
                continue;
            }
            let mut prop_type = text_key(group, "property_type");
            if prop_type.is_empty() {
                prop_type = "未知属性".into();
            }
            let Some(Value::Array(list)) = ju::get(group, "keyframe_list") else {
                continue;
            };
            let points = parse_keyframe_points(list, target, source);
            if points.is_empty() {
                continue;
            }
            let prop_label = friendly_keyframe_property(&prop_type);
            let summary = format_keyframe_summary(&points);
            out.push(json!({
                "lane": lane, "start": start, "duration": duration, "clipName": clip_name,
                "propertyType": prop_type, "propertyLabel": prop_label, "points": points,
                "summary": summary
            }));
        }
    }
    if let Some(Value::Array(refs)) = ju::get(segment, "keyframe_refs") {
        for ref_el in refs {
            let Value::String(s) = ref_el else { continue };
            let ref_id = s.trim();
            let Some((kf, group)) = top.get(ref_id) else { continue };
            let mut prop_type = ju::first_value(kf, &["property_type", "curveType"]);
            if prop_type.is_empty() {
                prop_type = group.clone();
            }
            let prop_label = friendly_keyframe_property(&prop_type);
            let mut points: Vec<Value> = Vec::new();
            if let Some(Value::Array(nested)) = ju::get(kf, "keyframe_list") {
                points = parse_keyframe_points(nested, target, source);
            } else if let Some(single) = parse_single_keyframe_point(kf, target, source) {
                points.push(single);
            }
            if points.is_empty() {
                continue;
            }
            let summary = format_keyframe_summary(&points);
            out.push(json!({
                "lane": lane, "start": start, "duration": duration, "clipName": clip_name,
                "propertyType": prop_type, "propertyLabel": prop_label, "points": points,
                "summary": summary
            }));
        }
    }
}

fn parse_keyframe_points(list: &[Value], target: (i64, i64), source: (i64, i64)) -> Vec<Value> {
    let mut points = Vec::new();
    for item in list {
        if let Some(p) = parse_single_keyframe_point(item, target, source) {
            points.push(p);
        }
    }
    points
}

fn parse_single_keyframe_point(item: &Value, target: (i64, i64), source: (i64, i64)) -> Option<Value> {
    if !item.is_object() {
        return None;
    }
    let offset_us = ju::time(ju::get(item, "time_offset"));
    let offset_sec = offset_us as f64 / 1_000_000.0;
    let tolerance = 100_000i64;
    let mut timeline_sec: Option<f64> = None;
    if source.1 > 0
        && offset_us >= source.0 - tolerance
        && offset_us <= source.0 + source.1 + tolerance
    {
        let frac = ((offset_us - source.0) as f64 / source.1 as f64).clamp(0.0, 1.0);
        timeline_sec = Some((target.0 as f64 + frac * target.1 as f64) / 1_000_000.0);
    } else if offset_us >= -tolerance && offset_us <= target.1 + tolerance {
        let clamped = offset_us.clamp(0, target.1);
        timeline_sec = Some((target.0 + clamped) as f64 / 1_000_000.0);
    }
    let value_text = format_keyframe_values(item);
    let curve_type = read_keyframe_curve(item);
    Some(json!({
        "timeOffset": offset_sec, "timelineTime": timeline_sec,
        "valueText": value_text, "curveType": curve_type
    }))
}

fn format_keyframe_values(item: &Value) -> String {
    if let Some(Value::Array(values)) = ju::get(item, "values") {
        if !values.is_empty() {
            let mut parts = Vec::new();
            for v in values {
                if let Value::Number(n) = v {
                    if let Some(d) = n.as_f64() {
                        if d.is_finite() {
                            parts.push(ju::fmt_trim(d, 3));
                            continue;
                        }
                    }
                }
                parts.push(ju::text(Some(v)));
            }
            return parts.join(", ");
        }
    }
    match ju::number(ju::get(item, "value")) {
        Some(v) if v.is_finite() => ju::fmt_trim(v, 3),
        _ => "—".into(),
    }
}

fn read_keyframe_curve(item: &Value) -> String {
    if is_nonzero_control(ju::get(item, "left_control")) || is_nonzero_control(ju::get(item, "right_control")) {
        return "贝塞尔".into();
    }
    let raw = text_key(item, "curveType");
    if raw.is_empty() || raw.eq_ignore_ascii_case("line") {
        "线性".into()
    } else {
        raw
    }
}

fn is_nonzero_control(control: Option<&Value>) -> bool {
    match control {
        Some(c @ Value::Object(_)) => {
            number_field(c, "x").abs() > 1e-6 || number_field(c, "y").abs() > 1e-6
        }
        _ => false,
    }
}

fn format_keyframe_point(p: &Value) -> String {
    let timeline = p.get("timelineTime").and_then(|v| v.as_f64());
    let value = p.get("valueText").and_then(|v| v.as_str()).unwrap_or("");
    match timeline {
        Some(t) => format!("{}s={}", ju::fmt_trim(t, 2), value),
        None => {
            let off = p.get("timeOffset").and_then(|v| v.as_f64()).unwrap_or(0.0);
            format!("源+{}s={}", ju::fmt_trim(off, 2), value)
        }
    }
}

fn format_keyframe_summary(points: &[Value]) -> String {
    if points.is_empty() {
        return String::new();
    }
    if points.len() == 1 {
        let curve = points[0].get("curveType").and_then(|v| v.as_str()).unwrap_or("");
        return format!("1 帧 · {} · {}", format_keyframe_point(&points[0]), curve);
    }
    if points.len() <= 3 {
        let parts: Vec<String> = points.iter().map(format_keyframe_point).collect();
        return format!("{} 帧 · {}", points.len(), parts.join(" → "));
    }
    format!(
        "{} 帧 · {} → … → {}",
        points.len(),
        format_keyframe_point(&points[0]),
        format_keyframe_point(points.last().unwrap())
    )
}
