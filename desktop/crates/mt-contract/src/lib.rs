pub mod batch;
pub mod envelope;
pub mod error;
pub mod format;
pub mod ops;
pub mod settings;

use serde::Serialize;
use serde::de::DeserializeOwned;

pub const API_VERSION: u32 = 2;

pub trait Operation {
    const NAME: &'static str;
    type Request: Serialize;
    type Response: DeserializeOwned;
}
