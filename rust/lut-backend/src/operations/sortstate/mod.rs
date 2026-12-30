#![allow(dead_code, unused_imports, unused_variables, unused_assignments, unused_mut)]
mod error;
mod extension;
mod json;
mod manifest;
mod migration;
mod naming;
mod paths;
mod undo;
mod win;
#[cfg(test)]
mod tests;

use crate::{Cancellation, ProcessingError};
use error::{Err, R};
use json::J;
use serde::Deserialize;
use serde_json::Value;
use std::sync::Arc;

pub(crate) const OPERATIONS: &[(&str, crate::Handler)] = &[
    ("sortstate.naming.base_name", op_naming_base_name),
    ("sortstate.naming.category_folder_name", op_naming_category_folder_name),
    ("sortstate.naming.category_folder_suffix", op_naming_category_folder_suffix),
    ("sortstate.naming.extension_folder_name", op_naming_extension_folder_name),
    ("sortstate.naming.is_video_bucket_suffix", op_naming_is_video_bucket_suffix),
    ("sortstate.naming.normalize_folder_name", op_naming_normalize_folder_name),
    ("sortstate.naming.normalize_orientation_folder_names", op_naming_normalize_orientation),
    ("sortstate.naming.coerce_folder_name", op_naming_coerce_folder_name),
    ("sortstate.naming.try_normalize_folder_name", op_naming_try_normalize),
    ("sortstate.paths.is_valid_override", op_paths_is_valid_override),
    ("sortstate.paths.state_root", op_paths_state_root),
    ("sortstate.paths.normalize_root", op_paths_normalize_root),
    ("sortstate.paths.root_key", op_paths_root_key),
    ("sortstate.paths.for_root", op_paths_for_root),
    ("sortstate.paths.state_directory", op_paths_state_directory),
    ("sortstate.paths.report_root", op_paths_report_root),
    ("sortstate.paths.report_for_date", op_paths_report_for_date),
    ("sortstate.paths.report_today", op_paths_report_today),
    ("sortstate.paths.report_ensure_today", op_paths_report_ensure_today),
    ("sortstate.paths.report_ensure_directory", op_paths_report_ensure_directory),
    ("sortstate.paths.report_new_path", op_paths_report_new_path),
    ("sortstate.paths.report_check", op_paths_report_check),
    ("sortstate.paths.absolute_path", op_paths_absolute_path),
    ("sortstate.paths.same_path", op_paths_same_path),
    ("sortstate.paths.canonical_root", op_paths_canonical_root),
    ("sortstate.paths.check_path", op_paths_check_path),
    ("sortstate.paths.check_state_path", op_paths_check_state_path),
    ("sortstate.paths.require_absent", op_paths_require_absent),
    ("sortstate.paths.read_identity", op_paths_read_identity),
    ("sortstate.paths.read_identity_or_absent", op_paths_read_identity_or_absent),
    ("sortstate.paths.require_identity", op_paths_require_identity),
    ("sortstate.paths.require_source_identity", op_paths_require_source_identity),
    ("sortstate.paths.resolve_location", op_paths_resolve_location),
    ("sortstate.paths.lock_target", op_paths_lock_target),
    ("sortstate.migration.try_migrate", op_migration_try_migrate),
    ("sortstate.manifest.create", op_manifest_create),
    ("sortstate.manifest.root", op_manifest_root),
    ("sortstate.manifest.has_pending", op_manifest_has_pending),
    ("sortstate.manifest.ensure_writable", op_manifest_ensure_writable),
    ("sortstate.manifest.check_paths", op_manifest_check_paths),
    ("sortstate.manifest.begin", op_manifest_begin),
    ("sortstate.manifest.begin_rotation", op_manifest_begin_rotation),
    ("sortstate.manifest.mark", op_manifest_mark),
    ("sortstate.manifest.commit_removal_begin", op_manifest_commit_removal_begin),
    ("sortstate.manifest.apply", op_manifest_apply),
    ("sortstate.manifest.transformed_prepare", op_manifest_transformed_prepare),
    ("sortstate.manifest.transformed_commit", op_manifest_transformed_commit),
    ("sortstate.manifest.transformed_fail", op_manifest_transformed_fail),
    ("sortstate.manifest.transformed_cleanup", op_manifest_transformed_cleanup),
    ("sortstate.manifest.reload", op_manifest_reload),
    ("sortstate.manifest.finish", op_manifest_finish),
    ("sortstate.manifest.dispose", op_manifest_dispose),
    ("sortstate.store.load", op_store_load),
    ("sortstate.store.save", op_store_save),
    ("sortstate.store.resolve_location", op_store_resolve_location),
    ("sortstate.undo.can", op_undo_can),
    ("sortstate.undo.begin", op_undo_begin),
    ("sortstate.undo.advance", op_undo_advance),
    ("sortstate.undo.fail", op_undo_fail),
    ("sortstate.undo.find_latest_manifest", op_undo_find_latest_manifest),
    ("sortstate.extension.begin_prepare", op_extension_begin_prepare),
    ("sortstate.extension.save_build", op_extension_save_build),
    ("sortstate.extension.can", op_extension_can),
    ("sortstate.extension.undo", op_extension_undo),
];

#[derive(Deserialize, Clone)]
#[serde(rename_all = "camelCase")]
pub(crate) struct CtxReq {
    #[serde(default)]
    pub(crate) isolated: bool,
    #[serde(default)]
    pub(crate) test_root: Option<String>,
    #[serde(default)]
    pub(crate) app_data: Option<String>,
    #[serde(default)]
    pub(crate) local_app_data: Option<String>,
}

impl CtxReq {
    pub(crate) fn to_context(&self) -> paths::Context {
        paths::Context {
            isolated: self.isolated,
            test_root: self.test_root.clone().unwrap_or_default(),
            app_data: self.app_data.clone().unwrap_or_default(),
            local_app_data: self.local_app_data.clone().unwrap_or_default(),
        }
    }
}

fn parse_req<T: for<'de> Deserialize<'de>>(payload: &Value) -> R<T> {
    serde_json::from_value(payload.clone()).map_err(|e| error::invalid(format!("请求参数无效：{e}")))
}

fn value_json_to_serde(value: J) -> Value {
    serde_json::from_str(&json::to_json(&value, false)).unwrap_or(Value::Null)
}

fn run_op(payload: Value, f: impl FnOnce(&Value) -> R<J>) -> Result<Value, ProcessingError> {
    match f(&payload) {
        Ok(j) => Ok(value_json_to_serde(j)),
        Err(err) => Err(ProcessingError::Failure(err.encode())),
    }
}

fn obj(items: Vec<(&str, J)>) -> J { J::obj(items) }

// ---------- naming ----------
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BaseNameReq { #[serde(default)] batch_name_or_path: Option<String> }

fn op_naming_base_name(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: BaseNameReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::base_name(r.batch_name_or_path.as_deref())))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CategoryFolderReq {
    #[serde(default)] batch_name_or_path: Option<String>,
    category: i32,
    #[serde(default)] horizontal_folder_name: Option<String>,
    #[serde(default)] vertical_folder_name: Option<String>,
}

fn op_naming_category_folder_name(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CategoryFolderReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::category_folder(
            r.batch_name_or_path.as_deref(), r.category, r.horizontal_folder_name.as_deref(), r.vertical_folder_name.as_deref())))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CategorySuffixReq {
    category: i32,
    #[serde(default)] horizontal_folder_name: Option<String>,
    #[serde(default)] vertical_folder_name: Option<String>,
}
fn op_naming_category_folder_suffix(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CategorySuffixReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::category_suffix(r.category, r.horizontal_folder_name.as_deref(), r.vertical_folder_name.as_deref())))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExtensionFolderReq {
    #[serde(default)] batch_name_or_path: Option<String>,
    file_path: String,
}
fn op_naming_extension_folder_name(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: ExtensionFolderReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::extension_folder(r.batch_name_or_path.as_deref(), &r.file_path)))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BucketSuffixReq {
    folder_name: String,
    #[serde(default)] horizontal_folder_name: Option<String>,
    #[serde(default)] vertical_folder_name: Option<String>,
}
fn op_naming_is_video_bucket_suffix(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: BucketSuffixReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Bool(naming::is_video_bucket_suffix(&r.folder_name, r.horizontal_folder_name.as_deref(), r.vertical_folder_name.as_deref())))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NormalizeFolderReq {
    #[serde(default)] value: Option<String>,
    fallback: String,
}
fn op_naming_normalize_folder_name(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: NormalizeFolderReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::normalize_folder(r.value.as_deref(), &r.fallback)))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct NormalizeOrientationReq {
    #[serde(default)] horizontal_folder_name: Option<String>,
    #[serde(default)] vertical_folder_name: Option<String>,
}
fn op_naming_normalize_orientation(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: NormalizeOrientationReq = parse_req(p)?;
        let h = naming::normalize_folder(r.horizontal_folder_name.as_deref(), "横版素材");
        let v = naming::normalize_folder(r.vertical_folder_name.as_deref(), "竖版素材");
        Ok(obj(vec![("horizontal", J::Str(h)), ("vertical", J::Str(v))]))
    })
}

fn op_naming_coerce_folder_name(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: NormalizeFolderReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(naming::coerce_folder(r.value.as_deref(), &r.fallback)))]))
    })
}

fn op_naming_try_normalize(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: BaseNameReq = parse_req(p)?;
        let (ok, normalized, error) = naming::try_normalize(r.batch_name_or_path.as_deref());
        Ok(obj(vec![("ok", J::Bool(ok)), ("normalized", J::Str(normalized)), ("error", J::Str(error))]))
    })
}

// ---------- paths ----------
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FullPathReq { full_path: String }
fn op_paths_is_valid_override(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: FullPathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Bool(paths::is_valid_override(&r.full_path)))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxOnlyReq { #[serde(flatten)] ctx: CtxReq }

fn op_paths_state_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOnlyReq = parse_req(p)?;
        let (value, warning) = paths::state_root_with_warning(&r.ctx.to_context())?;
        let mut items = vec![("value".to_owned(), J::Str(value))];
        if let Some(w) = warning { items.push(("warning".to_owned(), J::Str(w))); }
        Ok(J::Obj(items))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RootReq { root: String }
fn op_paths_normalize_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: RootReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::normalize_root(&r.root)?))]))
    })
}
fn op_paths_root_key(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: RootReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::root_key(&r.root)?))]))
    })
}

#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxRootReq { #[serde(flatten)] ctx: CtxReq, root: String }
fn op_paths_for_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxRootReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::for_root(&r.ctx.to_context(), &r.root)?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxRootNameReq { #[serde(flatten)] ctx: CtxReq, root: String, name: String }
fn op_paths_state_directory(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxRootNameReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::state_directory(&r.ctx.to_context(), &r.root, &r.name)?))]))
    })
}
fn op_paths_report_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOnlyReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_root(&r.ctx.to_context())?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReportDateReq { #[serde(flatten)] ctx: CtxReq, year: i32, month: u32, day: u32 }
fn op_paths_report_for_date(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: ReportDateReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_for_date(&r.ctx.to_context(), r.year, r.month, r.day)?))]))
    })
}
fn op_paths_report_today(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOnlyReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_today(&r.ctx.to_context())?))]))
    })
}
fn op_paths_report_ensure_today(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOnlyReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_ensure_today(&r.ctx.to_context())?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxTextReq { #[serde(flatten)] ctx: CtxReq, value: String }
fn op_paths_report_ensure_directory(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxTextReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_ensure_directory(&r.ctx.to_context(), &r.value)?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ReportNewPathReq {
    #[serde(flatten)] ctx: CtxReq, directory: String, prefix: String, extension: String,
}
fn op_paths_report_new_path(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: ReportNewPathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_new_path(&r.ctx.to_context(), &r.directory, &r.prefix, &r.extension)?))]))
    })
}
fn op_paths_report_check(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxTextReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::report_check(&r.ctx.to_context(), &r.value)?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct OptionalPathReq { #[serde(default)] path: Option<String> }
fn op_paths_absolute_path(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: OptionalPathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::absolute_path(r.path.as_deref())?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SamePathReq { left: String, right: String }
fn op_paths_same_path(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: SamePathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Bool(paths::same_path(&r.left, &r.right)?))]))
    })
}
fn op_paths_canonical_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: OptionalPathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::canonical_root(r.path.as_deref())?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CheckPathReq { root: String, path: String, #[serde(default)] allow_batch: bool }
fn op_paths_check_path(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CheckPathReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::check_path(&r.root, &r.path, r.allow_batch)?))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxPathReq { #[serde(flatten)] ctx: CtxReq, path: Option<String> }
fn op_paths_check_state_path(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxPathReq = parse_req(p)?;
        let path = r.path.ok_or_else(|| error::io("路径为空"))?;
        Ok(obj(vec![("value", J::Str(paths::check_state_path(&r.ctx.to_context(), &path)?))]))
    })
}
fn op_paths_require_absent(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: OptionalPathReq = parse_req(p)?;
        let path = r.path.unwrap_or_default();
        paths::require_absent(&path)?;
        Ok(obj(vec![]))
    })
}
fn op_paths_read_identity(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: OptionalPathReq = parse_req(p)?;
        let (length, sha256) = paths::read_identity(&r.path.unwrap_or_default())?;
        Ok(obj(vec![("length", J::num_i(length)), ("sha256", J::Str(sha256))]))
    })
}
fn op_paths_read_identity_or_absent(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: OptionalPathReq = parse_req(p)?;
        match paths::read_identity_or_absent(&r.path.unwrap_or_default())? {
            None => Ok(obj(vec![("exists", J::Bool(false))])),
            Some((length, sha256)) => Ok(obj(vec![("exists", J::Bool(true)), ("length", J::num_i(length)), ("sha256", J::Str(sha256))])),
        }
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RequireIdentityReq {
    path: String,
    #[serde(default)] rename_id: Option<String>,
    length: i64,
    #[serde(default)] sha256: Option<String>,
}
fn op_paths_require_identity(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: RequireIdentityReq = parse_req(p)?;
        paths::require_identity(&r.path, r.rename_id.as_deref(), r.length, r.sha256.as_deref().unwrap_or(""))?;
        Ok(obj(vec![]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct RequireSourceReq {
    path: String,
    #[serde(default)] source_length: Option<i64>,
    #[serde(default)] source_sha256: Option<String>,
    length: i64,
    #[serde(default)] sha256: Option<String>,
}
fn op_paths_require_source_identity(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: RequireSourceReq = parse_req(p)?;
        paths::require_source_identity(&r.path, r.source_length, r.source_sha256.as_deref(), r.length, r.sha256.as_deref().unwrap_or(""))?;
        Ok(obj(vec![]))
    })
}
fn op_paths_resolve_location(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxPathReq = parse_req(p)?;
        let loc = paths::resolve_location(&r.ctx.to_context(), r.path.as_deref())?;
        Ok(obj(vec![("path", J::Str(loc.path)), ("kind", J::Str(loc.kind.to_owned())),
            ("root", J::Str(loc.root)), ("rootKey", J::Str(loc.root_key))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct LockTargetReq { #[serde(flatten)] ctx: CtxReq, path: String, suffix: String }
fn op_paths_lock_target(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: LockTargetReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(paths::lock_target(&r.ctx.to_context(), &r.path, &r.suffix)?))]))
    })
}

// ---------- migration ----------
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxPlainRootReq { #[serde(flatten)] ctx: CtxReq, root: String }
fn op_migration_try_migrate(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxPlainRootReq = parse_req(p)?;
        let (result, logs) = migration::try_migrate(&r.ctx.to_context(), &r.root);
        Ok(obj(vec![("result", J::Str(result)), ("logs", J::Arr(logs.into_iter().map(J::Str).collect()))]))
    })
}

// ---------- manifest ----------
fn op_manifest_create(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxPlainRootReq = parse_req(p)?;
        let (id, path, root) = manifest::create(&r.ctx.to_context(), &r.root)?;
        Ok(obj(vec![("sessionId", J::num_u(id)), ("path", J::Str(path)), ("root", J::Str(root))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionReq { session_id: u64 }
fn op_manifest_root(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(manifest::root(r.session_id)?))])) })
}
fn op_manifest_has_pending(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Bool(manifest::has_pending(r.session_id)?))])) })
}
fn op_manifest_ensure_writable(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?; manifest::ensure_writable_op(r.session_id)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct SessionPathsReq { session_id: u64, source: String, target: String }
fn op_manifest_check_paths(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionPathsReq = parse_req(p)?;
        manifest::check_paths_op(r.session_id, &r.source, &r.target)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BeginReq { session_id: u64, kind: String, source: String, target: String,
    #[serde(default)] sha256: String, length: i64, #[serde(default)] rename_id: Option<String> }
fn op_manifest_begin(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: BeginReq = parse_req(p)?;
        let id = manifest::begin(r.session_id, &r.kind, &r.source, &r.target, &r.sha256, r.length, r.rename_id)?;
        Ok(obj(vec![("value", J::num_i(id))])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct BeginRotationReq {
    session_id: u64, source: String, original_rotation: i32, target_rotation: i32,
    original_matrix_hex: String, before_length: i64, before_sha256: String,
    after_length: i64, after_sha256: String,
}
fn op_manifest_begin_rotation(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: BeginRotationReq = parse_req(p)?;
        let id = manifest::begin_rotation(r.session_id, &r.source,
            r.original_rotation, r.target_rotation, &r.original_matrix_hex,
            r.before_length, &r.before_sha256, r.after_length, &r.after_sha256)?;
        Ok(obj(vec![("value", J::num_i(id))])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct MarkReq { session_id: u64, entry_id: i64, state: String }
fn op_manifest_mark(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: MarkReq = parse_req(p)?;
        manifest::mark(r.session_id, r.entry_id, &r.state)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CommitRemovalBeginReq { session_id: u64, entry_id: i64 }
fn op_manifest_commit_removal_begin(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: CommitRemovalBeginReq = parse_req(p)?;
        let entry = manifest::commit_removal_begin(r.session_id, r.entry_id)?;
        Ok(obj(vec![("entry", entry_to_camel(&entry))])) })
}
fn entry_to_camel(entry: &manifest::Entry) -> J {
    let mut e: Vec<(String, J)> = Vec::new();
    e.push(("id".into(), J::num_i(entry.id)));
    e.push(("kind".into(), J::Str(entry.kind.clone())));
    e.push(("source".into(), J::Str(entry.source.clone())));
    e.push(("target".into(), J::Str(entry.target.clone())));
    e.push(("sha256".into(), J::Str(entry.sha256.clone())));
    if let Some(v) = &entry.rename_id { e.push(("renameId".into(), J::Str(v.clone()))); }
    e.push(("length".into(), J::num_i(entry.length)));
    e.push(("state".into(), J::Str(entry.state.clone())));
    e.push(("undoState".into(), J::Str(entry.undo_state.clone())));
    if let Some(v) = &entry.source_sha256 { e.push(("sourceSha256".into(), J::Str(v.clone()))); }
    if let Some(v) = entry.source_length { e.push(("sourceLength".into(), J::num_i(v))); }
    if let Some(v) = entry.original_rotation { e.push(("originalRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = entry.target_rotation { e.push(("targetRotation".into(), J::num_i(v as i64))); }
    if let Some(v) = &entry.original_matrix_hex { e.push(("originalMatrixHex".into(), J::Str(v.clone()))); }
    J::Obj(e)
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ApplyReq { session_id: u64, kind: String, source: String, target: String }
fn op_manifest_apply(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: ApplyReq = parse_req(p)?;
        manifest::apply_op(r.session_id, &r.kind, &r.source, &r.target)?; Ok(obj(vec![])) })
}
fn op_manifest_transformed_prepare(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionPathsReq = parse_req(p)?;
        let (staged_source, staged_target, original_length, original_sha256) =
            manifest::transformed_prepare(r.session_id, &r.source, &r.target)?;
        Ok(obj(vec![("stagedSource", J::Str(staged_source)), ("stagedTarget", J::Str(staged_target)),
            ("originalLength", J::num_i(original_length)), ("originalSha256", J::Str(original_sha256))])) })
}
fn op_manifest_transformed_commit(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?;
        manifest::transformed_commit(r.session_id)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct TransformedFailReq { session_id: u64, message: String }
fn op_manifest_transformed_fail(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: TransformedFailReq = parse_req(p)?;
        let message = manifest::transformed_fail(r.session_id, &r.message)?;
        Ok(obj(vec![("message", J::Str(message))])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CleanupReq { staged_source: String, staged_target: String }
fn op_manifest_transformed_cleanup(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: CleanupReq = parse_req(p)?;
        manifest::transformed_cleanup(&r.staged_source, &r.staged_target)?; Ok(obj(vec![])) })
}
fn op_manifest_reload(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?;
        manifest::reload(r.session_id)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct FinishReq { session_id: u64, success: bool }
fn op_manifest_finish(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: FinishReq = parse_req(p)?;
        manifest::finish(r.session_id, r.success)?; Ok(obj(vec![])) })
}
fn op_manifest_dispose(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: SessionReq = parse_req(p)?;
        manifest::dispose(r.session_id)?; Ok(obj(vec![])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxPathOnlyReq { #[serde(flatten)] ctx: CtxReq, path: String }
fn op_store_load(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: CtxPathOnlyReq = parse_req(p)?;
        let loaded = manifest::load_manifest(&r.ctx.to_context(), &r.path)?;
        Ok(obj(vec![("manifest", manifest::manifest_to_camel_json(&loaded))])) })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StoreSaveReq { #[serde(flatten)] ctx: CtxReq, path: String, manifest: StoreManifestReq }
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StoreEntryReq {
    id: i64, kind: String, source: String, target: String, #[serde(default)] sha256: String,
    #[serde(default)] rename_id: Option<String>, length: i64, state: String, undo_state: String,
    #[serde(default)] source_sha256: Option<String>, #[serde(default)] source_length: Option<i64>,
    #[serde(default)] original_rotation: Option<i32>, #[serde(default)] target_rotation: Option<i32>,
    #[serde(default)] original_matrix_hex: Option<String>,
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct StoreManifestReq {
    schema_version: i32, run_id: String, #[serde(default)] journal_id: Option<String>,
    root: String, #[serde(default)] root_key: String, created_at: String, state: String,
    #[serde(default)] entries: Vec<StoreEntryReq>,
}
fn op_store_save(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: StoreSaveReq = parse_req(p)?;
        let manifest = manifest::Manifest {
            schema_version: r.manifest.schema_version, run_id: r.manifest.run_id, journal_id: r.manifest.journal_id,
            root: r.manifest.root, root_key: r.manifest.root_key, created_at: r.manifest.created_at,
            state: r.manifest.state,
            entries: r.manifest.entries.into_iter().map(|e| manifest::Entry {
                id: e.id, kind: e.kind, source: e.source, target: e.target, sha256: e.sha256,
                rename_id: e.rename_id, length: e.length, state: e.state, undo_state: e.undo_state,
                source_sha256: e.source_sha256, source_length: e.source_length,
                original_rotation: e.original_rotation, target_rotation: e.target_rotation,
                original_matrix_hex: e.original_matrix_hex,
            }).collect(),
        };
        manifest::save_manifest(&r.ctx.to_context(), &r.path, &manifest)?;
        Ok(obj(vec![])) })
}
fn op_store_resolve_location(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| { let r: CtxPathReq = parse_req(p)?;
        let loc = paths::resolve_location(&r.ctx.to_context(), r.path.as_deref())?;
        Ok(obj(vec![("path", J::Str(loc.path)), ("kind", J::Str(loc.kind.to_owned())),
            ("root", J::Str(loc.root)), ("rootKey", J::Str(loc.root_key))])) })
}
// ---------- undo ----------
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct CtxOptionalPathReq { #[serde(flatten)] ctx: CtxReq, #[serde(default)] path: Option<String> }
fn op_undo_can(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOptionalPathReq = parse_req(p)?;
        Ok(undo::can_undo(&r.ctx.to_context(), r.path.as_deref()))
    })
}
fn op_undo_begin(payload: Value, _: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOptionalPathReq = parse_req(p)?;
        Ok(undo::begin(&r.ctx.to_context(), r.path.as_deref(), cancel))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UndoAdvanceReq {
    session_id: u64, #[serde(default)] callback_ok: Option<bool>,
    #[serde(default)] callback_error: Option<String>, #[serde(default)] callback_stage: Option<String>,
}
fn op_undo_advance(payload: Value, _: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: UndoAdvanceReq = parse_req(p)?;
        undo::advance(r.session_id, cancel, r.callback_ok, r.callback_error, r.callback_stage)
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct UndoFailReq { session_id: u64, message: String }
fn op_undo_fail(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: UndoFailReq = parse_req(p)?;
        undo::fail(r.session_id, &r.message)
    })
}
fn op_undo_find_latest_manifest(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxPlainRootReq = parse_req(p)?;
        Ok(obj(vec![("value", J::Str(undo::find_latest_manifest(&r.ctx.to_context(), &r.root)?))]))
    })
}

// ---------- extension ----------
#[derive(Deserialize, Clone)]
#[serde(rename_all = "camelCase")]
struct OutcomeReq {
    #[serde(default)] source: String,
    #[serde(default)] target: String,
    #[serde(default)] copied: bool,
    #[serde(default)] move_method: String,
    #[serde(default)] retained_copy: bool,
    #[serde(default)] cancelled: bool,
    #[serde(default)] archive: String,
    #[serde(default)] error: String,
}
impl OutcomeReq {
    fn into_outcome(self) -> extension::Outcome {
        extension::Outcome { source: self.source, target: self.target, copied: self.copied,
            move_method: self.move_method, retained_copy: self.retained_copy, cancelled: self.cancelled,
            archive: self.archive, error: self.error }
    }
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExtensionBeginReq {
    #[serde(flatten)] ctx: CtxReq, root: String, #[serde(default)] outcomes: Vec<OutcomeReq>,
}
fn op_extension_begin_prepare(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: ExtensionBeginReq = parse_req(p)?;
        let outcomes: Vec<extension::Outcome> = r.outcomes.into_iter().map(OutcomeReq::into_outcome).collect();
        let (path, json, temp_path) = extension::begin_prepare(&r.ctx.to_context(), &r.root, &outcomes)?;
        Ok(obj(vec![("path", J::Str(path)), ("json", J::Str(json)), ("tempPath", J::Str(temp_path))]))
    })
}
#[derive(Deserialize)]
#[serde(rename_all = "camelCase")]
struct ExtensionSaveReq {
    #[serde(flatten)] ctx: CtxReq, root: String, pending: String, #[serde(default)] outcomes: Vec<OutcomeReq>,
    success: bool, #[serde(default)] message: String, cancelled: bool,
    #[serde(default, rename = "errors")] enumeration_errors: Vec<String>,
}
fn op_extension_save_build(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: ExtensionSaveReq = parse_req(p)?;
        let outcomes: Vec<extension::Outcome> = r.outcomes.into_iter().map(OutcomeReq::into_outcome).collect();
        let (path, json, temp_path) = extension::save_build(&r.ctx.to_context(), &r.root, &r.pending,
            &outcomes, r.success, &r.message, r.cancelled, &r.enumeration_errors)?;
        Ok(obj(vec![("path", J::Str(path)), ("json", J::Str(json)), ("tempPath", J::Str(temp_path))]))
    })
}
fn op_extension_can(payload: Value, _: &[u8], _: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOptionalPathReq = parse_req(p)?;
        let (can, reason) = extension::can_undo_ctx(&r.ctx.to_context(), r.path.as_deref());
        Ok(obj(vec![("can", J::Bool(can)), ("reason", J::Str(reason))]))
    })
}
fn op_extension_undo(payload: Value, _: &[u8], cancel: &Cancellation) -> Result<Value, ProcessingError> {
    run_op(payload, |p| {
        let r: CtxOptionalPathReq = parse_req(p)?;
        let (result, logs) = extension::undo(&r.ctx.to_context(), r.path.as_deref(), cancel);
        Ok(obj(vec![("result", result.to_json()), ("logs", J::Arr(logs.into_iter().map(J::Str).collect()))]))
    })
}
