//! Still-image operations: watermark rendering, photo-layout export and format
//! conversion share WIC decoding, EXIF orientation, alpha and encoding helpers.

mod codec;
mod convert;
mod layout;
mod scale;
mod watermark;

use crate::Handler;

pub(crate) const OPERATIONS: &[(&str, Handler)] = &[
    ("watermark.render.batch", watermark::execute),
    ("layout.export.batch", layout::execute),
    ("image.convert.batch", convert::execute),
];
