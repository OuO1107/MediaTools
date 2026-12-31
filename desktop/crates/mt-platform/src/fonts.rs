#[derive(Debug, Clone, PartialEq, Eq)]
pub struct UiFontOption {
    /// 写入 `settings.json` `UiFontFamily` 的规范名；空串表示系统默认。
    pub canonical_name: String,
    /// 下拉菜单展示名（中文本地化名 + 规范名）。
    pub display_name: String,
}

impl UiFontOption {
    pub fn system_default() -> Self {
        Self {
            canonical_name: String::new(),
            display_name: "系统默认（Segoe UI Variable）".to_string(),
        }
    }
}

pub trait FontCatalogProvider: Send + Sync {
    fn list_fonts(&self) -> Vec<UiFontOption>;
}

pub struct FakeFontCatalog {
    pub fonts: Vec<UiFontOption>,
}

impl Default for FakeFontCatalog {
    fn default() -> Self {
        Self {
            fonts: vec![
                UiFontOption::system_default(),
                UiFontOption {
                    canonical_name: "Microsoft YaHei UI".to_string(),
                    display_name: "微软雅黑 UI (Microsoft YaHei UI)".to_string(),
                },
                UiFontOption {
                    canonical_name: "Segoe UI".to_string(),
                    display_name: "Segoe UI".to_string(),
                },
            ],
        }
    }
}

impl FontCatalogProvider for FakeFontCatalog {
    fn list_fonts(&self) -> Vec<UiFontOption> {
        self.fonts.clone()
    }
}

#[cfg(windows)]
pub struct Win32FontCatalog;

#[cfg(windows)]
impl FontCatalogProvider for Win32FontCatalog {
    fn list_fonts(&self) -> Vec<UiFontOption> {
        use std::collections::BTreeMap;
        use windows::Win32::Graphics::DirectWrite::{
            DWRITE_FACTORY_TYPE_SHARED, DWriteCreateFactory, IDWriteFactory, IDWriteFontCollection,
            IDWriteLocalizedStrings,
        };
        use windows::core::HSTRING;

        let mut by_key: BTreeMap<String, UiFontOption> = BTreeMap::new();
        unsafe {
            let Ok(factory): Result<IDWriteFactory, _> =
                DWriteCreateFactory(DWRITE_FACTORY_TYPE_SHARED)
            else {
                return vec![UiFontOption::system_default()];
            };
            let mut collection: Option<IDWriteFontCollection> = None;
            if factory
                .GetSystemFontCollection(&mut collection, false)
                .is_err()
            {
                return vec![UiFontOption::system_default()];
            }
            let Some(collection) = collection else {
                return vec![UiFontOption::system_default()];
            };

            let read_locale = |names: &IDWriteLocalizedStrings, locale: &str| -> Option<String> {
                let mut index = 0u32;
                let mut exists = windows::Win32::Foundation::FALSE;
                let loc = HSTRING::from(locale);
                if names.FindLocaleName(&loc, &mut index, &mut exists).is_ok() && exists.as_bool() {
                    read_index(names, index)
                } else {
                    None
                }
            };

            let count = collection.GetFontFamilyCount();
            for i in 0..count {
                let Ok(family) = collection.GetFontFamily(i) else {
                    continue;
                };
                // 跳过纯符号字体族
                let font_count = family.GetFontCount();
                let mut has_non_symbol = false;
                for j in 0..font_count {
                    if let Ok(font) = family.GetFont(j)
                        && !font.IsSymbolFont().as_bool()
                    {
                        has_non_symbol = true;
                        break;
                    }
                }
                if !has_non_symbol {
                    continue;
                }
                let Ok(names) = family.GetFamilyNames() else {
                    continue;
                };
                let canonical = read_locale(&names, "en-us")
                    .or_else(|| read_index(&names, 0))
                    .unwrap_or_default();
                let canonical = canonical.trim().to_string();
                if canonical.is_empty() {
                    continue;
                }
                let zh = read_locale(&names, "zh-cn")
                    .or_else(|| read_locale(&names, "zh-hans"))
                    .unwrap_or_else(|| canonical.clone());
                let display_name = if zh.eq_ignore_ascii_case(&canonical) {
                    canonical.clone()
                } else {
                    format!("{zh} ({canonical})")
                };
                by_key
                    .entry(canonical.to_ascii_lowercase())
                    .or_insert(UiFontOption {
                        canonical_name: canonical,
                        display_name,
                    });
            }
        }

        let mut list: Vec<UiFontOption> = by_key.into_values().collect();
        list.sort_by(|a, b| a.display_name.cmp(&b.display_name));
        let mut out = Vec::with_capacity(list.len() + 1);
        out.push(UiFontOption::system_default());
        out.extend(list);
        out
    }
}

#[cfg(windows)]
unsafe fn read_index(
    names: &windows::Win32::Graphics::DirectWrite::IDWriteLocalizedStrings,
    index: u32,
) -> Option<String> {
    let len = unsafe { names.GetStringLength(index).ok()? };
    let mut buf = vec![0u16; len as usize + 1];
    unsafe { names.GetString(index, &mut buf).ok()? };
    if let Some(nul) = buf.iter().position(|&c| c == 0) {
        buf.truncate(nul);
    }
    String::from_utf16(&buf).ok()
}
