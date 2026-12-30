//! Local dependency tool catalog, location, validation, install decisions,
//! rollback, and latest-version resolution.

mod install;
mod locate;
mod model;
mod validate;
mod version;

#[cfg(test)]
mod tests;

use crate::{Cancellation, Handler, ProcessingError};
use model::{
    deserialize, load_catalog, select_tool, serialize, OperationOutcome, ToolCatalog,
    ToolDefinition,
};
use serde::{Deserialize, Serialize};
use serde_json::Value;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("tools.catalog.load", execute_catalog_load),
    ("tools.catalog.get", execute_catalog_get),
    ("tools.cache.find", locate::execute_cache_find),
    ("tools.locate.local", locate::execute_local),
    ("tools.locate.folder", locate::execute_folder),
    ("tools.locate.find", locate::execute_find),
    ("tools.validate.start", validate::execute_start),
    ("tools.validate.finish", validate::execute_finish),
    ("tools.install.begin", install::execute_begin),
    ("tools.install.package", install::execute_package),
    ("tools.install.commit", install::execute_commit),
    ("tools.install.cleanup", install::execute_cleanup),
    ("tools.install.range-head", install::execute_range_head),
    ("tools.install.range-accept", install::execute_range_accept),
    ("tools.version.latest", version::execute_latest),
];

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct CatalogLoadRequest {
    text: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CatalogLoadResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    catalog: Option<ToolCatalog>,
}

fn execute_catalog_load(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CatalogLoadRequest = deserialize(payload, "tools.catalog.load")?;
    let text = request.text.unwrap_or_default();
    match load_catalog(&text) {
        Ok(catalog) => serialize(CatalogLoadResponse {
            outcome: OperationOutcome::ok(),
            catalog: Some(catalog),
        }),
        Err((code, message)) => serialize(CatalogLoadResponse {
            outcome: OperationOutcome::error(code, message),
            catalog: None,
        }),
    }
}

#[derive(Default, Deserialize)]
#[serde(rename_all = "camelCase", default)]
struct CatalogGetRequest {
    tools: Vec<ToolDefinition>,
    id: Option<String>,
}

#[derive(Serialize)]
#[serde(rename_all = "camelCase")]
struct CatalogGetResponse {
    #[serde(flatten)]
    outcome: OperationOutcome,
    #[serde(skip_serializing_if = "Option::is_none")]
    tool: Option<ToolDefinition>,
}

fn execute_catalog_get(
    payload: Value,
    _binary: &[u8],
    _cancel: &Cancellation,
) -> Result<Value, ProcessingError> {
    let request: CatalogGetRequest = deserialize(payload, "tools.catalog.get")?;
    let id = request.id.unwrap_or_default();
    match select_tool(&request.tools, &id) {
        Some(tool) => serialize(CatalogGetResponse {
            outcome: OperationOutcome::ok(),
            tool: Some(tool.clone()),
        }),
        None => serialize(CatalogGetResponse {
            outcome: OperationOutcome::error("keyNotFound", format!("工具清单中没有 {id}。")),
            tool: None,
        }),
    }
}
