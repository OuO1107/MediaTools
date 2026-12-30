use super::*;
use serde_json::{Value, json};

const MAXIMUM_LONG_EDGE: i64 = 3840;
const MAXIMUM_FPS: f64 = 240.0;

fn even(value: f64) -> i64 {
    if !value.is_finite() || value <= 2.0 {
        return 2;
    }
    let rounded = ((value / 2.0) + 0.5).floor() * 2.0;
    let rounded = rounded as i64;
    rounded.max(2)
}

pub(crate) fn resolve_dimensions(source_width: i64, source_height: i64, viewport_w: Option<f64>, viewport_h: Option<f64>) -> (i64, i64) {
    let (mut sw, mut sh) = (source_width, source_height);
    if sw <= 0 || sh <= 0 {
        sw = 1920;
        sh = 1080;
    }
    let mut fit = 1.0f64;
    if let (Some(vw), Some(vh)) = (viewport_w, viewport_h) {
        if vw.is_finite() && vw > 0.0 && vh.is_finite() && vh > 0.0 {
            fit = (vw / sw as f64).min(vh / sh as f64);
        }
    }
    let cap = 1.0f64.min(MAXIMUM_LONG_EDGE as f64 / sw.max(sh) as f64);
    let scale = 1.0f64.min(fit).min(cap);
    (even(sw as f64 * scale), even(sh as f64 * scale))
}

pub(crate) fn op_sizing_resolve(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let sw = req_i64(p, "sourceWidth")?;
        let sh = req_i64(p, "sourceHeight")?;
        let vw = opt_f64(p, "viewportWidthPx");
        let vh = opt_f64(p, "viewportHeightPx");
        let (width, height) = resolve_dimensions(sw, sh, vw, vh);
        Ok(json!({"width": width, "height": height}))
    })())
}

pub(crate) fn build_filter(width: i64, height: i64) -> String {
    let width = width.max(2);
    let height = height.max(2);
    format!("scale={width}:{height}:force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos")
}

pub(crate) fn build_contain_filter(max_width: i64, max_height: i64) -> String {
    let max_width = max_width.max(2);
    let max_height = max_height.max(2);
    format!("scale='min({max_width},iw)':'min({max_height},ih)':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos")
}

pub(crate) fn normalize_fps(fps: Option<f64>) -> f64 {
    match fps {
        Some(v) if v.is_finite() && v > 0.0 => v.clamp(1.0, MAXIMUM_FPS),
        _ => 24.0,
    }
}

pub(crate) fn op_sizing_build_filter(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        Ok(json!({"filter": build_filter(req_i64(p, "width")?, req_i64(p, "height")?)}))
    })())
}

pub(crate) fn op_sizing_build_contain_filter(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        Ok(json!({"filter": build_contain_filter(req_i64(p, "maxWidth")?, req_i64(p, "maxHeight")?)}))
    })())
}

pub(crate) fn op_sizing_normalize_fps(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let fps = opt_f64(p, "fps");
        Ok(json!({"fps": normalize_fps(fps)}))
    })())
}

#[derive(Clone, Copy, PartialEq, Eq, Debug)]
pub(crate) enum DropKind {
    Unsupported,
    Lut,
    Image,
    Video,
}

impl DropKind {
    pub fn as_str(self) -> &'static str {
        match self {
            DropKind::Unsupported => "Unsupported",
            DropKind::Lut => "Lut",
            DropKind::Image => "Image",
            DropKind::Video => "Video",
        }
    }
}

const CUBE_EXTENSIONS: &[&str] = &[".cube"];
const IMAGE_EXTENSIONS: &[&str] = &[
    ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".tif", ".tiff", ".heic", ".gif", ".avif",
];
const VIDEO_EXTENSIONS: &[&str] = &[
    ".mp4", ".mov", ".mkv", ".avi", ".mxf", ".mts", ".m2ts", ".webm", ".mpg", ".mpeg", ".ts", ".wmv", ".flv", ".m4v",
];

fn extension(path: &str) -> String {
    let name_start = path.rfind(['/', '\\']).map(|i| i + 1).unwrap_or(0);
    let name = &path[name_start..];
    let dot = match name.rfind('.') {
        Some(i) if i + 1 < name.len() => i,
        _ => return String::new(),
    };
    name[dot..].to_lowercase()
}

pub(crate) fn classify(path: Option<&str>) -> DropKind {
    let Some(path) = path else {
        return DropKind::Unsupported;
    };
    if path.trim().is_empty() {
        return DropKind::Unsupported;
    }
    let ext = extension(path);
    if CUBE_EXTENSIONS.contains(&ext.as_str()) {
        DropKind::Lut
    } else if IMAGE_EXTENSIONS.contains(&ext.as_str()) {
        DropKind::Image
    } else if VIDEO_EXTENSIONS.contains(&ext.as_str()) {
        DropKind::Video
    } else {
        DropKind::Unsupported
    }
}

pub(crate) fn op_drop_classify(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let path = opt_str(p, "path");
        Ok(json!({"kind": classify(path).as_str()}))
    })())
}

pub(crate) struct DropPlan {
    pub lut: Option<String>,
    pub media: Option<String>,
    pub media_is_video: bool,
    pub ignored: i64,
    pub rejected: i64,
}

pub(crate) fn plan_paths(paths: &[Option<String>]) -> DropPlan {
    let mut lut: Option<String> = None;
    let mut media: Option<String> = None;
    let mut media_is_video = false;
    let mut ignored = 0i64;
    let mut rejected = 0i64;
    for path in paths {
        let kind = classify(path.as_deref());
        match kind {
            DropKind::Lut if lut.is_none() => lut = path.clone(),
            DropKind::Image if media.is_none() => {
                media = path.clone();
                media_is_video = false;
            }
            DropKind::Video if media.is_none() => {
                media = path.clone();
                media_is_video = true;
            }
            DropKind::Unsupported => rejected += 1,
            _ => ignored += 1,
        }
    }
    DropPlan { lut, media, media_is_video, ignored, rejected }
}

pub(crate) fn op_drop_plan(payload: Value, _binary: &[u8], _cancel: &Cancellation) -> Result<Value, ProcessingError> {
    let payload = &payload;
    wrap((|| {
        let p = payload_obj(payload)?;
        let mut paths: Vec<Option<String>> = Vec::new();
        if let Some(arr) = p.get("paths").and_then(Value::as_array) {
            for item in arr {
                paths.push(item.as_str().map(str::to_string));
            }
        }
        let plan = plan_paths(&paths);
        Ok(json!({
            "lutPath": plan.lut,
            "mediaPath": plan.media,
            "mediaIsVideo": plan.media_is_video,
            "ignored": plan.ignored,
            "rejected": plan.rejected,
        }))
    })())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn sizing_keeps_aspect_and_even() {
        assert_eq!(resolve_dimensions(3840, 2160, Some(1600.0), Some(900.0)), (1600, 900));
        assert_eq!(resolve_dimensions(2160, 3840, Some(1600.0), Some(900.0)), (506, 900));
        assert_eq!(resolve_dimensions(0, 0, None, None), (1920, 1080));
    }

    #[test]
    fn drop_plan_takes_first_each() {
        let plan = plan_paths(&[
            Some("a.cube".into()),
            Some("b.png".into()),
            Some("c.mp4".into()),
            Some("d.cube".into()),
            Some("e.txt".into()),
        ]);
        assert_eq!(plan.lut.as_deref(), Some("a.cube"));
        assert_eq!(plan.media.as_deref(), Some("b.png"));
        assert!(!plan.media_is_video);
        assert_eq!(plan.ignored, 2);
        assert_eq!(plan.rejected, 1);
    }
}
