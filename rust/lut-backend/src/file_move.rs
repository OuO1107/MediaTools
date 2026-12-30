use std::io;
use std::path;

#[link(name = "kernel32")]
unsafe extern "system" {
    fn MoveFileExW(existing: *const u16, new_name: *const u16, flags: u32) -> i32;
}

// WinUI 与自测宿主的 longPathAware 清单可能不同。先规范相对路径和分隔符，
// 再给长路径增加扩展前缀，避免 .NET 能写出暂存件而 MoveFileExW 无法发布。
fn wide_path(input: &str) -> io::Result<Vec<u16>> {
    if input.is_empty() || input.contains('\0') {
        return Err(io::Error::from(io::ErrorKind::InvalidInput));
    }
    let absolute = path::absolute(input)?;
    let full = absolute.to_str().ok_or(io::ErrorKind::InvalidInput)?;
    let extended;
    let name = if full.encode_utf16().count() < 260
        || full.starts_with(r"\\?\")
        || full.starts_with(r"\\.\")
    {
        full
    } else {
        extended = match full.strip_prefix(r"\\") {
            Some(unc) => format!(r"\\?\UNC\{unc}"),
            None => format!(r"\\?\{full}"),
        };
        &extended
    };
    Ok(name.encode_utf16().chain([0]).collect())
}

pub(crate) fn move_file(
    from: &str,
    to: &str,
    replace: bool,
    write_through: bool,
) -> io::Result<()> {
    use windows::Win32::Storage::FileSystem::{MOVEFILE_REPLACE_EXISTING, MOVEFILE_WRITE_THROUGH};
    let source = wide_path(from)?;
    let destination = wide_path(to)?;
    let mut flags = 0;
    if replace {
        flags |= MOVEFILE_REPLACE_EXISTING.0;
    }
    if write_through {
        flags |= MOVEFILE_WRITE_THROUGH.0;
    }
    // SAFETY: 两个缓冲都以 NUL 结尾，并持有至同步系统调用返回。
    if unsafe { MoveFileExW(source.as_ptr(), destination.as_ptr(), flags) } == 0 {
        return Err(io::Error::last_os_error());
    }
    Ok(())
}
