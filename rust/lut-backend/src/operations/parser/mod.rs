//! 素材解析（AssetParser）业务：链接提取、双来源响应解析、封面回填、缩略图识别与下载命名规则。

mod api;
mod cli;
mod download;
mod cover;
mod links;
mod models;
mod ordered_json;
mod response;
mod source;
mod thumb;
mod url;
mod video;

use crate::{Cancellation, Handler, ProcessingError};
use serde::{Deserialize, Serialize};
use serde_json::{json, Value};

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("parser.models.targetssummary", op_models_targets_summary),
    ("parser.models.layout", op_models_layout),
    ("parser.models.historydisplay", op_models_history_display),
    ("parser.models.mediadisplay", op_models_media_display),
    ("parser.models.orderpaths", op_models_order_paths),
    ("parser.models.authsaveerror", op_models_auth_save_error),
    ("parser.models.credentialserror", op_models_credentials_error),
    ("parser.models.fallbacknotice", op_models_fallback_notice),
    ("parser.api.envelope", op_api_envelope),
    ("parser.api.transientenvelope", op_api_transient_envelope),
    ("parser.api.formaterror", op_api_format_error),
    ("parser.links.extract", op_links_extract),
    ("parser.links.isweb", op_links_is_web),
    ("parser.source.normalize", op_source_normalize),
    ("parser.source.iswechaturl", op_source_is_wechat),
    ("parser.response.parse", op_response_parse),
    ("parser.response.fallbackmap", op_response_fallback_map),
    ("parser.response.isvalidcover", op_response_is_valid_cover),
    ("parser.response.collectvideourls", op_response_collect_video_urls),
    ("parser.videojson.parse", op_videojson_parse),
    ("parser.thumb.inspect", op_thumb_inspect),
    ("parser.thumb.formatbytes", op_thumb_format_bytes),
    ("parser.thumb.primarycover", op_thumb_primary_cover),
    ("parser.thumb.cachekey", op_thumb_cache_key),
    ("parser.cli.extractjson", op_cli_extract_json),
    ("parser.cli.formaterror", op_cli_format_error),
    ("parser.download.referer", op_download_referer),
    ("parser.download.proxyuri", op_download_proxy_uri),
    ("parser.download.finalextension", op_download_final_extension),
    ("parser.download.sanitizefilename", op_download_sanitize),
    ("parser.download.safekey", op_download_safe_key),
    ("parser.download.basename", op_download_base_name),
    ("parser.download.formaterror", op_download_format_error),
    ("parser.download.safehost", op_download_safe_host),
];

fn deserialize<T: for<'de> Deserialize<'de>>(payload: Value, op: &str) -> Result<T, ProcessingError> {
    serde_json::from_value(payload).map_err(|e| ProcessingError::Failure(format!("{op} 请求无效：{e}")))
}
fn serialize<T: Serialize>(value: T) -> Result<Value, ProcessingError> {
    serde_json::to_value(value).map_err(|e| ProcessingError::Failure(e.to_string()))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TextRequest { text: Option<String> }

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct EnvelopeRequest { status: i32, http_success: bool, body: Option<String> }

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TargetsRequest { audio: bool, video: bool, image: bool, text: bool }
fn op_models_targets_summary(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: TargetsRequest = deserialize(payload, "parser.models.targetssummary")?;
    serialize(json!({ "value": models::auto_targets_summary(r.audio, r.video, r.image, r.text) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LayoutRequest { width: i32, height: i32, has_thumbnail: bool }
fn op_models_layout(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: LayoutRequest = deserialize(payload, "parser.models.layout")?;
    let l = models::compute_layout(r.width, r.height, r.has_thumbnail);
    serialize(json!({ "orientation": l.orientation, "label": l.label, "cardWidth": l.card_width, "thumbWidth": l.thumb_w, "thumbHeight": l.thumb_h, "titleLines": l.title_lines, "drawerTop": l.drawer_top, "drawerWidth": l.drawer_w, "drawerHeight": l.drawer_h }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct HistoryDisplayRequest { created: String, compact_time: String, source: String, status: String, summary: String, download_status: String, text: String, video: i32, image: i32, audio: i32, other: i32 }
fn op_models_history_display(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: HistoryDisplayRequest = deserialize(payload, "parser.models.historydisplay")?;
    let d = models::history_display(&r.created, &r.compact_time, &r.source, &r.status, &r.summary, &r.download_status, &r.text, r.video, r.image, r.audio, r.other);
    serialize(json!({ "mediaCount": d.media_count, "summary": d.summary, "status": d.status, "downloadSummary": d.download_summary, "compactMeta": d.compact_meta, "primaryGlyph": d.primary_glyph }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MediaDisplayRequest { status: i32, progress: f64, quality: String, bitrate: String, format: String, size: String }
fn op_models_media_display(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: MediaDisplayRequest = deserialize(payload, "parser.models.mediadisplay")?;
    let d = models::media_display(r.status, r.progress, &r.quality, &r.bitrate, &r.format, &r.size);
    serialize(json!({ "statusDisplay": d.status_display, "metadata": d.metadata, "qualityOption": d.quality_option, "actionLabel": d.action_label }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OrderPathsRequest { active: Option<String>, candidates: Vec<String> }
fn op_models_order_paths(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: OrderPathsRequest = deserialize(payload, "parser.models.orderpaths")?;
    serialize(json!({ "paths": models::order_paths(r.active.as_deref().unwrap_or(""), &r.candidates) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct AuthErrorRequest { email: Option<String>, password: Option<String>, session_id: Option<String> }
fn op_models_auth_save_error(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: AuthErrorRequest = deserialize(payload, "parser.models.authsaveerror")?;
    serialize(json!({ "error": models::auth_save_error(r.email.as_deref().unwrap_or(""), r.password.as_deref().unwrap_or(""), r.session_id.as_deref().unwrap_or("")) }))
}
fn op_models_credentials_error(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: AuthErrorRequest = deserialize(payload, "parser.models.credentialserror")?;
    serialize(json!({ "error": models::credentials_error(r.email.as_deref().unwrap_or(""), r.password.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FallbackNoticeRequest { prefix: Option<String>, target: Option<String>, kind: Option<String>, fell_back: bool, had_failure: bool }
fn op_models_fallback_notice(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: FallbackNoticeRequest = deserialize(payload, "parser.models.fallbacknotice")?;
    serialize(json!({ "value": models::fallback_notice(r.prefix.as_deref().unwrap_or(""), r.target.as_deref().unwrap_or(""), r.kind.as_deref().unwrap_or("local"), r.fell_back, r.had_failure) }))
}

fn op_api_envelope(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: EnvelopeRequest = deserialize(payload, "parser.api.envelope")?;
    let e = api::read_envelope(r.status, r.http_success, r.body.as_deref().unwrap_or(""));
    serialize(json!({ "success": e.success, "invalidSession": e.invalid_session, "message": e.message, "dataJson": e.data_json }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TransientRequest { status: i32, message: Option<String> }
fn op_api_transient_envelope(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: TransientRequest = deserialize(payload, "parser.api.transientenvelope")?;
    serialize(json!({ "value": api::is_transient_envelope(r.status, r.message.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FormatErrorRequest { raw: Option<String>, status: i32 }
fn op_api_format_error(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: FormatErrorRequest = deserialize(payload, "parser.api.formaterror")?;
    serialize(json!({ "value": api::format_human_error(r.raw.as_deref().unwrap_or(""), r.status) }))
}

fn op_links_extract(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: TextRequest = deserialize(payload, "parser.links.extract")?;
    serialize(json!({ "links": links::extract_web_links(r.text.as_deref().unwrap_or("")) }))
}

fn op_links_is_web(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: TextRequest = deserialize(payload, "parser.links.isweb")?;
    serialize(json!({ "value": links::is_web_link(r.text.as_deref().unwrap_or("")) }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SourceRequest { source: Option<String>, url: Option<String> }
fn op_source_normalize(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: SourceRequest = deserialize(payload, "parser.source.normalize")?;
    serialize(json!({ "value": source::normalize(r.source.as_deref().unwrap_or("")) }))
}
fn op_source_is_wechat(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: SourceRequest = deserialize(payload, "parser.source.iswechaturl")?;
    serialize(json!({ "value": source::is_wechat_channels_url(r.url.as_deref().unwrap_or("")) }))
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct JsonRequest { json: Option<String> }
fn op_response_parse(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: JsonRequest = deserialize(payload, "parser.response.parse")?;
    let parsed = response::parse_text(r.json.as_deref().unwrap_or("")).map_err(ProcessingError::Failure)?;
    serialize(parsed)
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FallbackRequest {
    #[serde(default)] items: Vec<response::MediaItem>,
    #[serde(default)] allow_isolated_local_file: bool,
}
fn op_response_fallback_map(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: FallbackRequest = deserialize(payload, "parser.response.fallbackmap")?;
    let pairs = cover::resolve_fallback_thumbnail_map(&r.items, r.allow_isolated_local_file);
    let mut map = serde_json::Map::new();
    for (k, v) in pairs { map.insert(k, Value::String(v)); }
    serialize(json!({ "map": map }))
}


#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ValidCoverRequest { candidate: Option<String>, #[serde(default)] excluded: Vec<String>, #[serde(default)] allow_isolated_local_file: bool }
fn op_response_is_valid_cover(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: ValidCoverRequest = deserialize(payload, "parser.response.isvalidcover")?;
    let excluded: std::collections::HashSet<String> = r.excluded.into_iter().map(|v| v.to_ascii_lowercase()).collect();
    serialize(json!({ "value": response::is_valid_cover_url(r.candidate.as_deref(), Some(&excluded), r.allow_isolated_local_file) }))
}
fn op_response_collect_video_urls(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: FallbackRequest = deserialize(payload, "parser.response.collectvideourls")?;
    serialize(json!({ "values": response::collect_video_url_set(&r.items).into_iter().collect::<Vec<_>>() }))
}

fn op_videojson_parse(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: JsonRequest = deserialize(payload, "parser.videojson.parse")?;
    match video::parse_text(r.json.as_deref().unwrap_or("")) {
        Ok(res) => serialize(json!({ "ok": true, "errorKind": "", "errorMessage": "", "result": res })),
        Err((kind, msg)) => serialize(json!({ "ok": false, "errorKind": kind, "errorMessage": msg, "result": Value::Null })),
    }
}

fn op_thumb_inspect(_payload: Value, binary: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    match thumb::read_image_dimensions(binary) {
        Some((w, h, ext)) => serialize(json!({ "valid": true, "width": w, "height": h, "extension": ext })),
        None => serialize(json!({ "valid": false, "width": 0, "height": 0, "extension": "" })),
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BytesRequest { bytes: i64 }
fn op_thumb_format_bytes(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: BytesRequest = deserialize(payload, "parser.thumb.formatbytes")?;
    serialize(json!({ "value": thumb::format_bytes(r.bytes) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct PrimaryCoverRequest {
    thumbnail_url: Option<String>,
    #[serde(default)] items: Vec<response::MediaItem>,
    #[serde(default)] allow_isolated_local_file: bool,
}
fn op_thumb_primary_cover(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: PrimaryCoverRequest = deserialize(payload, "parser.thumb.primarycover")?;
    serialize(json!({ "value": thumb::resolve_primary_cover(r.thumbnail_url.as_deref(), &r.items, r.allow_isolated_local_file) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CacheKeyRequest { url: Option<String>, content_type: Option<String> }
fn op_thumb_cache_key(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: CacheKeyRequest = deserialize(payload, "parser.thumb.cachekey")?;
    let raw = r.url.as_deref().unwrap_or("").trim();
    serialize(json!({ "hash": thumb::url_hash12(raw), "extension": thumb::cache_extension(r.content_type.as_deref(), raw) }))
}


#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CliJsonRequest { stdout: Option<String> }
fn op_cli_extract_json(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: CliJsonRequest = deserialize(payload, "parser.cli.extractjson")?;
    serialize(json!({ "value": cli::extract_json_object(r.stdout.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CliErrorRequest { stderr: Option<String>, stdout: Option<String>, exit_code: i32 }
fn op_cli_format_error(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: CliErrorRequest = deserialize(payload, "parser.cli.formaterror")?;
    serialize(json!({ "value": cli::format_cli_error(r.stderr.as_deref().unwrap_or(""), r.stdout.as_deref().unwrap_or(""), r.exit_code) }))
}


#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RefererRequest { url: Option<String>, original_link: Option<String> }
fn op_download_referer(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: RefererRequest = deserialize(payload, "parser.download.referer")?;
    serialize(json!({ "value": download::resolve_referer(r.url.as_deref().unwrap_or(""), r.original_link.as_deref()) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ProxyRequest { url: Option<String>, original_link: Option<String>, title: Option<String>, item_name: Option<String>, item_type: Option<String> }
fn op_download_proxy_uri(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: ProxyRequest = deserialize(payload, "parser.download.proxyuri")?;
    serialize(json!({ "value": download::build_proxy_uri(r.url.as_deref().unwrap_or(""), r.original_link.as_deref(), r.title.as_deref().unwrap_or(""), r.item_name.as_deref().unwrap_or(""), r.item_type.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExtensionRequest { format: Option<String>, url: Option<String>, disposition_name: Option<String>, content_type: Option<String> }
fn op_download_final_extension(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: ExtensionRequest = deserialize(payload, "parser.download.finalextension")?;
    serialize(json!({ "value": download::final_extension(r.format.as_deref().unwrap_or(""), r.url.as_deref().unwrap_or(""), r.disposition_name.as_deref().unwrap_or(""), r.content_type.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StrRequest { value: Option<String>, fallback: Option<String> }
fn op_download_sanitize(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: StrRequest = deserialize(payload, "parser.download.sanitizefilename")?;
    serialize(json!({ "value": download::sanitize_file_name(r.value.as_deref().unwrap_or("")) }))
}
fn op_download_safe_key(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: StrRequest = deserialize(payload, "parser.download.safekey")?;
    serialize(json!({ "value": download::safe_key(r.value.as_deref().unwrap_or(""), r.fallback.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BaseNameRequest { title: Option<String>, item_name: Option<String> }
fn op_download_base_name(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: BaseNameRequest = deserialize(payload, "parser.download.basename")?;
    serialize(json!({ "value": download::base_name(r.title.as_deref().unwrap_or(""), r.item_name.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct DownloadErrorRequest { kind: Option<String>, status: i32, allow_proxy: bool, fallback: Option<String> }
fn op_download_format_error(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: DownloadErrorRequest = deserialize(payload, "parser.download.formaterror")?;
    serialize(json!({ "value": download::format_download_error(r.kind.as_deref().unwrap_or(""), r.status, r.allow_proxy, r.fallback.as_deref().unwrap_or("")) }))
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UrlRequest { url: Option<String> }
fn op_download_safe_host(payload: Value, _b: &[u8], _c: &Cancellation) -> Result<Value, ProcessingError> {
    let r: UrlRequest = deserialize(payload, "parser.download.safehost")?;
    serialize(json!({ "value": download::safe_host(r.url.as_deref().unwrap_or("")) }))
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn links_extract_trim_and_dedupe() {
        let got = links::extract_web_links("看 https://a.invalid/x?q=1). 还有 https://a.invalid/x?q=1");
        assert_eq!(got, vec!["https://a.invalid/x?q=1"]);
    }
    #[test]
    fn response_parse_and_fallback() {
        let text = r#"{"title":"t|||x","videos":[{"id":"a","url":"https://e.invalid/a.mp4","name":"主视频","size":1048576}],"images":["https://e.invalid/c.webp"],"later":{"x":1}}"#;
        let r = response::parse_text(text).unwrap();
        assert_eq!(r.title, "t");
        assert_eq!(r.media_items.len(), 2);
        assert_eq!(r.media_items[0].size, "1 MB");
        assert!(r.additional_info.contains("later:"));
    }
    #[test]
    fn thumb_png_and_format() {
        let png = [0x89,0x50,0x4E,0x47,0x0D,0x0A,0x1A,0x0A, 0,0,0,0, 0,0,0,0, 0,0,1,0, 0,0,0,80];
        assert_eq!(thumb::read_image_dimensions(&png).unwrap(), (256, 80, ".png".into()));
        assert_eq!(thumb::format_bytes(1536), "1.5 KB");
        assert_eq!(thumb::format_bytes(0), "0 B");
    }
}
