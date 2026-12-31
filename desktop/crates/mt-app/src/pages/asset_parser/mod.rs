//! 媒体解析页与飞解析账号管理弹窗。

pub mod account;
pub mod page;
pub mod view;

pub use account::{FLYPARSE_HOME_URL, ParserAccountModal, open_parser_account_dialog};
pub use page::{
    AssetParserPage, DownloadState, FLYPARSE_PLATFORMS_SHORT, FLYPARSE_PLATFORMS_TOOLTIP,
    MODE_AUTOMATIC, MODE_MANUAL, ParserFilter, ParserMediaGroup, SOURCE_FLYPARSE,
    SOURCE_PARSE_VIDEO,
};
