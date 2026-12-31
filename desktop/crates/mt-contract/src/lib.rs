pub mod batch;
pub mod envelope;
pub mod error;
pub mod format;
pub mod ingest;
pub mod lut;
pub mod ops;
pub mod parser;
pub mod photo_layout;
pub mod settings;
pub mod sorter;
pub mod timeline;
pub mod tools;
pub mod updates;
pub mod watermark;

use serde::Serialize;
use serde::de::DeserializeOwned;

pub const API_VERSION: u32 = 2;

pub trait Operation {
    const NAME: &'static str;
    type Request: Serialize;
    type Response: DeserializeOwned;
}
