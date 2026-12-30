use regex::Regex;
use std::cmp::Ordering;
use std::sync::LazyLock;

static SEMVER_PATTERN: LazyLock<Regex> = LazyLock::new(|| {
    Regex::new(
        r"\Av?(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z",
    )
    .expect("semver pattern")
});

#[derive(Debug, Clone, PartialEq, Eq)]
pub(super) struct ParsedVersion {
    value: String,
    major: String,
    minor: String,
    patch: String,
    prerelease: Vec<String>,
}

impl ParsedVersion {
    pub(super) fn value(&self) -> &str {
        &self.value
    }
}

pub(super) fn parse(text: Option<&str>) -> Option<ParsedVersion> {
    let text = text?;
    if text.encode_utf16().count() > 256 {
        return None;
    }
    let captures = SEMVER_PATTERN.captures(text)?;
    let prerelease = match captures.get(4) {
        Some(group) => group
            .as_str()
            .split('.')
            .map(str::to_owned)
            .collect::<Vec<_>>(),
        None => Vec::new(),
    };
    if prerelease.iter().any(|identifier| {
        identifier.len() > 1
            && identifier.bytes().all(|byte| byte.is_ascii_digit())
            && identifier.starts_with('0')
    }) {
        return None;
    }
    Some(ParsedVersion {
        value: text.strip_prefix('v').unwrap_or(text).to_owned(),
        major: captures.get(1)?.as_str().to_owned(),
        minor: captures.get(2)?.as_str().to_owned(),
        patch: captures.get(3)?.as_str().to_owned(),
        prerelease,
    })
}

fn compare_decimal(left: &str, right: &str) -> Ordering {
    left.len()
        .cmp(&right.len())
        .then_with(|| left.as_bytes().cmp(right.as_bytes()))
}

fn is_numeric(identifier: &str) -> bool {
    identifier.bytes().all(|byte| byte.is_ascii_digit())
}

pub(super) fn compare(left: &ParsedVersion, right: Option<&ParsedVersion>) -> i32 {
    let Some(right) = right else {
        return 1;
    };
    for (a, b) in [
        (left.major.as_str(), right.major.as_str()),
        (left.minor.as_str(), right.minor.as_str()),
        (left.patch.as_str(), right.patch.as_str()),
    ] {
        let ordering = compare_decimal(a, b);
        if ordering != Ordering::Equal {
            return ordering_code(ordering);
        }
    }
    if left.prerelease.is_empty() || right.prerelease.is_empty() {
        return match left.prerelease.is_empty() {
            true if right.prerelease.is_empty() => 0,
            true => 1,
            false => -1,
        };
    }
    for (a, b) in left.prerelease.iter().zip(right.prerelease.iter()) {
        let a_numeric = is_numeric(a);
        let b_numeric = is_numeric(b);
        let ordering = match (a_numeric, b_numeric) {
            (true, true) => compare_decimal(a, b),
            (true, false) => Ordering::Less,
            (false, true) => Ordering::Greater,
            (false, false) => a.as_bytes().cmp(b.as_bytes()),
        };
        if ordering != Ordering::Equal {
            return ordering_code(ordering);
        }
    }
    ordering_code(left.prerelease.len().cmp(&right.prerelease.len()))
}

fn ordering_code(ordering: Ordering) -> i32 {
    match ordering {
        Ordering::Less => -1,
        Ordering::Equal => 0,
        Ordering::Greater => 1,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn version(text: &str) -> ParsedVersion {
        parse(Some(text)).expect("valid version")
    }

    #[test]
    fn parses_valid_and_strips_leading_v() {
        for valid in [
            "v1.2.3",
            "0.0.0",
            "1.2.3-rc.1+001",
            "999999999999999999999.2.3",
            "1.0.0-0",
            "1.0.0+build.5",
        ] {
            assert!(parse(Some(valid)).is_some(), "{valid}");
        }
        assert_eq!(version("v1.2.3").value(), "1.2.3");
        assert_eq!(version("1.2.3+aaa").value(), "1.2.3+aaa");
    }

    #[test]
    fn rejects_invalid_forms_and_prerelease_leading_zero() {
        for invalid in [
            "1.2",
            "1.2.3.4",
            "01.2.3",
            "1.02.3",
            "1.2.3-01",
            "1.2.3-",
            "1.2.3+",
            " 1.2.3",
            "1.2.3\n",
            "V1.2.3",
            "1.2.3-a..b",
            "1.2.3-alpha.01",
        ] {
            assert!(parse(Some(invalid)).is_none(), "{invalid}");
        }
        assert!(parse(None).is_none());
        assert!(parse(Some(&"1".repeat(257))).is_none());
    }

    #[test]
    fn orders_semver_precedence_and_ignores_build() {
        let ordered = [
            "1.0.0-alpha",
            "1.0.0-alpha.1",
            "1.0.0-alpha.beta",
            "1.0.0-beta",
            "1.0.0-beta.2",
            "1.0.0-beta.11",
            "1.0.0-rc.1",
            "1.0.0",
            "1.0.1",
            "1.2.0",
            "1.10.0",
        ]
        .map(version);
        for pair in ordered.windows(2) {
            assert!(compare(&pair[0], Some(&pair[1])) < 0);
        }
        assert_eq!(
            compare(&version("1.2.3+aaa"), Some(&version("1.2.3+bbb"))),
            0
        );
        assert_eq!(compare(&version("2.0.0"), None), 1);
    }

    #[test]
    fn compares_arbitrary_precision_numbers() {
        assert!(
            compare(
                &version("999999999999999999999.2.3"),
                Some(&version("1000000000000000000000.0.0"))
            ) < 0
        );
        assert!(
            compare(
                &version("1.0.0-999999999999999999999999"),
                Some(&version("1.0.0-1000000000000000000000000"))
            ) < 0
        );
    }
}
