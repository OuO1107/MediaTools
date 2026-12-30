use super::text::{html_decode, percent_decode};
use regex::Regex;
use std::sync::LazyLock;

const REPOSITORY: &str = "OuO1107/MediaTools";
const GITHUB_ORIGIN: &str = "https://github.com";

static PRERELEASE_LABEL: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(r"(?i)>\s*Pre-release\s*</span>").expect("prerelease label pattern")
});
static ASSET_HREF: LazyLock<Regex> =
    LazyLock::new(|| Regex::new(r#"href="([^"]+)""#).expect("asset href pattern"));

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct SelectedAsset {
    pub name: String,
    pub download_uri: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct SelectedAssets {
    pub package: SelectedAsset,
    pub checksums: SelectedAsset,
}

fn starts_with_ignore_case(value: &str, prefix: &str) -> bool {
    value.len() >= prefix.len()
        && value.as_bytes()[..prefix.len()].eq_ignore_ascii_case(prefix.as_bytes())
}

fn equals_ignore_case(left: &str, right: &str) -> bool {
    if left.is_ascii() && right.is_ascii() {
        left.eq_ignore_ascii_case(right)
    } else {
        left.to_lowercase() == right.to_lowercase()
    }
}

pub(super) fn inspect_page(html: &str, channel: &str) -> Result<(bool, bool), String> {
    let prerelease = PRERELEASE_LABEL.is_match(html);
    let eligible = match channel {
        "Stable" => !prerelease,
        "Prerelease" => true,
        other => return Err(format!("未知更新渠道：{other}")),
    };
    Ok((prerelease, eligible))
}

pub(super) fn select_assets(
    html: &str,
    tag: &str,
    version: &str,
) -> Result<SelectedAssets, String> {
    let prefix = format!("/{REPOSITORY}/releases/download/");
    let expected_prefix = format!("{prefix}{tag}/");
    let mut assets: Vec<SelectedAsset> = Vec::new();
    for captures in ASSET_HREF.captures_iter(html) {
        let href = html_decode(captures.get(1).expect("href group").as_str());
        if !starts_with_ignore_case(&href, &prefix) {
            continue;
        }
        let download_uri = format!("{GITHUB_ORIGIN}{href}");
        let raw_path = href
            .split(|character| character == '?' || character == '#')
            .next()
            .unwrap_or("");
        let path = percent_decode(raw_path);
        if !starts_with_ignore_case(&path, &expected_prefix) {
            continue;
        }
        let last_segment = path.rsplit('/').next().unwrap_or("");
        let name = percent_decode(last_segment);
        if name.is_empty()
            || assets
                .iter()
                .any(|existing| equals_ignore_case(&existing.name, &name))
        {
            continue;
        }
        assets.push(SelectedAsset { name, download_uri });
    }
    let package_name = format!("MediaTools-{version}-win-x64.zip");
    let package = assets
        .iter()
        .find(|asset| equals_ignore_case(&asset.name, &package_name))
        .cloned()
        .ok_or_else(|| {
            format!(
                "版本 v{version} 缺少 {package_name}，无法应用内更新，请前往发布页手动下载。"
            )
        })?;
    let checksums = assets
        .iter()
        .find(|asset| equals_ignore_case(&asset.name, "SHA256SUMS.txt"))
        .cloned()
        .ok_or_else(|| format!("版本 v{version} 缺少 SHA256SUMS.txt，已拒绝下载和安装。"))?;
    Ok(SelectedAssets {
        package,
        checksums,
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    fn links(tag: &str, package: &str) -> String {
        format!(
            r#"<a href="/OuO1107/MediaTools/releases/download/{tag}/{package}">{package}</a><a href="/OuO1107/MediaTools/releases/download/{tag}/SHA256SUMS.txt">SHA256SUMS.txt</a>"#
        )
    }

    #[test]
    fn detects_prerelease_and_channel_eligibility() {
        let pre = r#"<span class="Label Label--warning">Pre-release</span>"#;
        let stable = "<h1>MediaTools v1.2.0</h1>";
        assert_eq!(inspect_page(pre, "Stable").unwrap(), (true, false));
        assert_eq!(inspect_page(pre, "Prerelease").unwrap(), (true, true));
        assert_eq!(inspect_page(stable, "Stable").unwrap(), (false, true));
        assert!(inspect_page(stable, "Beta").is_err());
    }

    #[test]
    fn selects_package_and_checksums_from_expanded_assets() {
        let html = links("v1.2.0", "MediaTools-1.2.0-win-x64.zip");
        let selected = select_assets(&html, "v1.2.0", "1.2.0").expect("assets");
        assert_eq!(selected.package.name, "MediaTools-1.2.0-win-x64.zip");
        assert_eq!(
            selected.package.download_uri,
            "https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip"
        );
        assert_eq!(selected.checksums.name, "SHA256SUMS.txt");
        assert_eq!(
            selected.checksums.download_uri,
            "https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/SHA256SUMS.txt"
        );
    }

    #[test]
    fn decodes_entities_and_percent_encoded_asset_names() {
        let html = r#"<a href="/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64%2520.zip?x=1&amp;y=2">x</a>
<a href="/OuO1107/MediaTools/releases/download/v1.2.0/SHA256SUMS.txt">s</a>
<a href="/OuO1107/MediaTools/releases/download/v1.2.0/%4D%65%64%69%61%54%6f%6f%6c%73%2d%31%2e%32%2e%30%2d%77%69%6e%2d%78%36%34%2e%7a%69%70">p</a>"#;
        let selected = select_assets(html, "v1.2.0", "1.2.0").expect("assets");
        assert_eq!(selected.package.name, "MediaTools-1.2.0-win-x64.zip");
        assert_eq!(
            selected.package.download_uri,
            "https://github.com/OuO1107/MediaTools/releases/download/v1.2.0/%4D%65%64%69%61%54%6f%6f%6c%73%2d%31%2e%32%2e%30%2d%77%69%6e%2d%78%36%34%2e%7a%69%70"
        );
    }

    #[test]
    fn skips_duplicate_wrong_prefix_and_empty_names() {
        let html = r#"<a href="/OuO1107/MediaTools/releases/download/v1.2.0//">empty</a>
<a href="/OuO1107/MediaTools/releases/download/other/MediaTools-1.2.0-win-x64.zip">wrong tag</a>
<a href="/ouo1107/mediatools/releases/download/V1.2.0/mediatools-1.2.0-win-x64.zip">first</a>
<a href="/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip">second</a>
<a href="/OuO1107/MediaTools/releases/download/v1.2.0/sha256sums.txt">s</a>"#;
        let selected = select_assets(html, "v1.2.0", "1.2.0").expect("assets");
        assert_eq!(
            selected.package.download_uri,
            "https://github.com/ouo1107/mediatools/releases/download/V1.2.0/mediatools-1.2.0-win-x64.zip"
        );
        assert_eq!(selected.checksums.name, "sha256sums.txt");
    }

    #[test]
    fn missing_assets_use_exact_chinese_messages() {
        let only_sums = r#"<a href="/OuO1107/MediaTools/releases/download/v1.2.0/SHA256SUMS.txt">s</a>"#;
        assert_eq!(
            select_assets(only_sums, "v1.2.0", "1.2.0").unwrap_err(),
            "版本 v1.2.0 缺少 MediaTools-1.2.0-win-x64.zip，无法应用内更新，请前往发布页手动下载。"
        );
        let only_package =
            r#"<a href="/OuO1107/MediaTools/releases/download/v1.2.0/MediaTools-1.2.0-win-x64.zip">p</a>"#;
        assert_eq!(
            select_assets(only_package, "v1.2.0", "1.2.0").unwrap_err(),
            "版本 v1.2.0 缺少 SHA256SUMS.txt，已拒绝下载和安装。"
        );
    }
}
