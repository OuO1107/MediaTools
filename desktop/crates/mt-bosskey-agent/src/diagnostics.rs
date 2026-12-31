use std::path::PathBuf;

use windows::Win32::System::SystemInformation::GetSystemTimePreciseAsFileTime;
use windows::Win32::System::Time::{GetTimeZoneInformation, TIME_ZONE_INFORMATION};

pub fn debug_write(text: &str) {
    let wide: Vec<u16> = text.encode_utf16().chain(std::iter::once(0)).collect();
    unsafe {
        windows::Win32::System::Diagnostics::Debug::OutputDebugStringW(windows::core::PCWSTR(
            wide.as_ptr(),
        ));
    }
}

pub fn report_startup_failure(reason: &str) {
    write_diagnostic("bosskey", reason);
}

pub fn report_diagnostic(note: &str) {
    write_diagnostic("bosskey-task", note);
}

fn write_diagnostic(prefix: &str, reason: &str) {
    let _ = (|| -> Option<()> {
        if std::env::var("MEDIA_TOOLS_TEST_NO_BOSSKEY")
            .map(|v| v == "1")
            .unwrap_or(false)
        {
            return None;
        }
        let stamp = local_timestamp();
        let diagnostics = std::env::var("MEDIATOOLS_DIAGNOSTICS_DIRECTORY").unwrap_or_default();
        let folder = if !diagnostics.trim().is_empty() {
            PathBuf::from(diagnostics)
        } else {
            let local = std::env::var("LOCALAPPDATA").ok()?;
            PathBuf::from(local)
                .join("MediaTools.WinUI")
                .join("StartupDiagnostics")
        };
        std::fs::create_dir_all(&folder).ok()?;
        let file = folder.join(format!(
            "{prefix}-{}-p{}.log",
            stamp.compact,
            std::process::id()
        ));
        let content = format!("{}\r\n{reason}", stamp.iso);
        std::fs::write(file, content).ok()?;
        Some(())
    })();
}

pub struct LocalTimestamp {
    pub iso: String,
    pub compact: String,
}

pub fn local_timestamp() -> LocalTimestamp {
    let ft = unsafe { GetSystemTimePreciseAsFileTime() };
    let utc = ((ft.dwHighDateTime as u64) << 32) | ft.dwLowDateTime as u64;
    let mut tz = TIME_ZONE_INFORMATION::default();
    let state = unsafe { GetTimeZoneInformation(&mut tz) };
    let bias = match state {
        2 => tz.Bias + tz.DaylightBias,
        _ => tz.Bias + tz.StandardBias,
    };
    let offset_minutes = -bias;
    let local = utc as i64 + offset_minutes as i64 * 60 * 10_000_000;
    format_ticks(local, offset_minutes)
}

fn format_ticks(local_ticks: i64, offset_minutes: i32) -> LocalTimestamp {
    let ticks_per_day = 86_400 * 10_000_000i64;
    let mut days = local_ticks.div_euclid(ticks_per_day);
    let mut rem = local_ticks.rem_euclid(ticks_per_day);
    let fraction = rem % 10_000_000;
    rem /= 10_000_000;
    let second = rem % 60;
    rem /= 60;
    let minute = rem % 60;
    let hour = rem / 60;

    // 1601-01-01 -> 1970-01-01 is 134774 days.
    days -= 134_774;
    let z = days + 719_468;
    let era = if z >= 0 { z } else { z - 146_096 }.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let mut year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    if month <= 2 {
        year += 1;
    }
    let sign = if offset_minutes >= 0 { '+' } else { '-' };
    let off = offset_minutes.unsigned_abs();
    let off_h = off / 60;
    let off_m = off % 60;
    let date = format!("{year:04}-{month:02}-{day:02}");
    let time = format!("{hour:02}:{minute:02}:{second:02}.{fraction:07}");
    LocalTimestamp {
        iso: format!("{date}T{time}{sign}{off_h:02}:{off_m:02}"),
        compact: format!("{year:04}{month:02}{day:02}-{hour:02}{minute:02}{second:02}"),
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn timestamp_shape() {
        let t = local_timestamp();
        assert_eq!(t.iso.len(), 33, "iso={}", t.iso);
        assert_eq!(t.compact.len(), 15);
        assert_eq!(&t.iso[4..5], "-");
        assert_eq!(&t.iso[10..11], "T");
        let sign = &t.iso[27..28];
        assert!(sign == "+" || sign == "-");
    }

    #[test]
    fn formats_known_offset() {
        // 2026-12-31T12:34:56.1234567+08:00 => UTC 2026-12-31T04:34:56.1234567
        // FILETIME ticks from 1601 to 1970: 116444736000000000
        let unix_100ns = 17_986_916_961_234_567_i64;
        let utc = unix_100ns + 116_444_736_000_000_000;
        let local = utc + 480 * 60 * 10_000_000;
        let t = format_ticks(local, 480);
        assert_eq!(t.iso, "2026-12-31T12:34:56.1234567+08:00");
        assert_eq!(t.compact, "20261231-123456");
    }
}
