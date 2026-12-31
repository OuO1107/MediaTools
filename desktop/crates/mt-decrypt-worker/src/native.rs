//! 剪映解密组件的本机互操作层（Win32 + MSVC `std::string` 内存布局）。
//!
//! 与 .NET 版 `JianyingDecryptNative.cs` 行为一致：加载 `videoeditor.dll`、解析两个
//! MSVC 修饰导出符号、按 x64 `std::string` 32 字节布局传递实参并读取返回值。

use std::collections::HashMap;
use std::ffi::c_void;
use std::path::Path;
use std::ptr;
use std::sync::{Mutex, MutexGuard, OnceLock};

use windows::Win32::Foundation::GetLastError;
use windows::Win32::System::LibraryLoader::{
    AddDllDirectory, GetProcAddress, LOAD_LIBRARY_FLAGS, LoadLibraryExW,
};
use windows::Win32::System::Registry::{
    HKEY, HKEY_CURRENT_USER, HKEY_LOCAL_MACHINE, KEY_READ, REG_VALUE_TYPE, RegCloseKey,
    RegEnumKeyExW, RegOpenKeyExW, RegQueryValueExW,
};
use windows::core::{PCSTR, PCWSTR, PWSTR};

const DECRYPT_SYMBOL: &[u8] =
    b"?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0AEA_N@Z\0";
const DECRYPT_PLAIN_SYMBOL: &[u8] =
    b"?decrypt@EncryptUtils@lvve@@QEAA?AV?$basic_string@DU?$char_traits@D@std@@V?$allocator@D@2@@std@@AEBV34@0@Z\0";

const LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR: u32 = 0x0000_0100;
const LOAD_LIBRARY_SEARCH_USER_DIRS: u32 = 0x0000_0400;
const LOAD_LIBRARY_SEARCH_DEFAULT_DIRS: u32 = 0x0000_1000;

const ABI_MAX_BYTES: usize = 256 * 1024 * 1024;
const MSVC_SSO_CAPACITY: i64 = 15;

type DecryptFlagFn = unsafe extern "system" fn(*mut c_void, *mut u8, *mut u8, *mut u8, *mut u8);
type DecryptPlainFn = unsafe extern "system" fn(*mut c_void, *mut u8, *mut u8, *mut u8);

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct DecryptAttempt {
    pub succeeded: bool,
    pub plaintext: Vec<u8>,
    pub detail: String,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct NativeError {
    message: String,
}

impl NativeError {
    fn new(message: impl Into<String>) -> Self {
        Self {
            message: message.into(),
        }
    }

    pub fn message(&self) -> &str {
        &self.message
    }
}

fn module_cache() -> &'static Mutex<HashMap<String, usize>> {
    static MODULES: OnceLock<Mutex<HashMap<String, usize>>> = OnceLock::new();
    MODULES.get_or_init(|| Mutex::new(HashMap::new()))
}

fn lock_modules() -> MutexGuard<'static, HashMap<String, usize>> {
    match module_cache().lock() {
        Ok(guard) => guard,
        Err(poisoned) => poisoned.into_inner(),
    }
}

/// 双入口调用 `videoeditor.dll` 解密：优先带 `bool&` 标志的 5 参入口，缺失或未得到 JSON 明文时回退 4 参入口。
pub fn invoke_decrypt_detailed(
    directory: &str,
    payload: &[u8],
) -> Result<DecryptAttempt, NativeError> {
    let module = load_module(directory)?;
    let flag_entry = proc_address(module, DECRYPT_SYMBOL);
    let plain_entry = proc_address(module, DECRYPT_PLAIN_SYMBOL);
    if flag_entry == 0 && plain_entry == 0 {
        return Err(NativeError::new(
            "该版本没有受支持的 decrypt 导出符号，解密接口与工具不匹配",
        ));
    }

    let mut details: Vec<String> = Vec::with_capacity(2);
    let mut last_non_empty: Vec<u8> = Vec::new();

    if flag_entry != 0 {
        match call_decrypt_flag(flag_entry, payload) {
            Ok((plain, ok_flag)) => {
                let len = plain.len();
                if ok_flag && len > 0 && crate::protocol::looks_like_json(&plain) {
                    return Ok(DecryptAttempt {
                        succeeded: true,
                        plaintext: plain,
                        detail: format!("decrypt(flag) ok=True len={len}"),
                    });
                }
                let ok_text = if ok_flag { "True" } else { "False" };
                if len > 0 {
                    details.push(format!("decrypt(flag) ok={ok_text} len={len} non-json"));
                    last_non_empty = plain;
                } else {
                    details.push(format!("decrypt(flag) ok={ok_text} len={len}"));
                }
            }
            Err(message) => details.push(format!("decrypt(flag) 异常：{message}")),
        }
    } else {
        details.push("decrypt(flag) 未导出".to_string());
    }

    if plain_entry != 0 {
        match call_decrypt_plain(plain_entry, payload) {
            Ok(plain) => {
                let len = plain.len();
                if len > 0 && crate::protocol::looks_like_json(&plain) {
                    return Ok(DecryptAttempt {
                        succeeded: true,
                        plaintext: plain,
                        detail: format!("decrypt(plain) len={len}"),
                    });
                }
                if len > 0 {
                    details.push(format!("decrypt(plain) len={len} non-json"));
                    last_non_empty = plain;
                } else {
                    details.push(format!("decrypt(plain) len={len}"));
                }
            }
            Err(message) => details.push(format!("decrypt(plain) 异常：{message}")),
        }
    } else {
        details.push("decrypt(plain) 未导出".to_string());
    }

    Ok(DecryptAttempt {
        succeeded: false,
        plaintext: last_non_empty,
        detail: details.join("，"),
    })
}

/// 对齐 MSVC x64 `std::string`：`buf[16] + size@16 + capacity@24`，对齐 8 字节。
#[repr(C, align(8))]
struct MsvcStringLayout {
    bytes: [u8; 32],
}

impl MsvcStringLayout {
    fn zeroed() -> Self {
        Self { bytes: [0u8; 32] }
    }
}

struct MsvcStringArg {
    layout: MsvcStringLayout,
    _heap: Option<Vec<u8>>,
}

impl MsvcStringArg {
    fn new(data: &[u8]) -> Result<Self, String> {
        if data.len() > ABI_MAX_BYTES {
            return Err("剪映解密输入超过 256 MiB ABI 安全边界。".to_string());
        }
        let mut layout = MsvcStringLayout::zeroed();
        let heap = write_msvc_string(&mut layout.bytes, data)?;
        Ok(Self {
            layout,
            _heap: heap,
        })
    }

    fn as_mut_ptr(&self) -> *mut u8 {
        self.layout.bytes.as_ptr().cast_mut()
    }
}

fn call_decrypt_flag(entry: usize, payload: &[u8]) -> Result<(Vec<u8>, bool), String> {
    let encrypted = MsvcStringArg::new(payload)?;
    let parameters = MsvcStringArg::new(b"{}")?;
    let mut result = MsvcStringLayout::zeroed();
    let mut ok: u8 = 0;
    // SAFETY: entry 来自 GetProcAddress 的非零地址，签名为 MSVC x64 成员函数调用约定。
    let decrypt: DecryptFlagFn = unsafe { std::mem::transmute::<usize, DecryptFlagFn>(entry) };
    // SAFETY: 所有指针均指向在调用期间有效的 32 字节对齐布局；result/ok 可写，encrypted/parameters 只读。
    unsafe {
        decrypt(
            ptr::null_mut(),
            result.bytes.as_mut_ptr(),
            encrypted.as_mut_ptr(),
            parameters.as_mut_ptr(),
            &mut ok,
        );
    }
    let ok_flag = ok != 0;
    let plaintext = if ok_flag {
        read_msvc_string(&result.bytes)?
    } else {
        Vec::new()
    };
    Ok((plaintext, ok_flag))
}

fn call_decrypt_plain(entry: usize, payload: &[u8]) -> Result<Vec<u8>, String> {
    let encrypted = MsvcStringArg::new(payload)?;
    let parameters = MsvcStringArg::new(b"{}")?;
    let mut result = MsvcStringLayout::zeroed();
    // SAFETY: entry 来自 GetProcAddress 的非零地址，签名为 MSVC x64 成员函数调用约定。
    let decrypt: DecryptPlainFn = unsafe { std::mem::transmute::<usize, DecryptPlainFn>(entry) };
    // SAFETY: 所有指针均指向在调用期间有效的 32 字节对齐布局；result 可写，encrypted/parameters 只读。
    unsafe {
        decrypt(
            ptr::null_mut(),
            result.bytes.as_mut_ptr(),
            encrypted.as_mut_ptr(),
            parameters.as_mut_ptr(),
        );
    }
    read_msvc_string(&result.bytes)
}

/// 组件目录里是否有 `videoeditor.dll`（常规安装会藏成 `videoeditor.dll_d_<hash>`）。
#[allow(dead_code)]
pub fn has_component(directory: &str) -> bool {
    if file_exists(&combine_path(directory, "videoeditor.dll")) {
        return true;
    }
    let Ok(entries) = std::fs::read_dir(directory) else {
        return false;
    };
    for entry in entries.flatten() {
        let name = entry.file_name().to_string_lossy().to_lowercase();
        if name.starts_with("videoeditor.dll_d_") && entry.path().is_file() {
            return true;
        }
    }
    false
}

fn load_module(directory: &str) -> Result<usize, NativeError> {
    let loadable = ensure_loadable(directory)?;
    let library = combine_path(&loadable, "videoeditor.dll");
    if !file_exists(&library) {
        return Err(NativeError::new("组件目录里没有 videoeditor.dll"));
    }
    let cache_key = library.to_lowercase();
    if let Some(cached) = lock_modules().get(&cache_key).copied() {
        return Ok(cached);
    }

    let loadable_wide = to_wide(&loadable);
    // SAFETY: loadable_wide 是以 NUL 结尾的 UTF-16 字符串；返回值忽略，与 .NET 原实现一致。
    let _ = unsafe { AddDllDirectory(PCWSTR(loadable_wide.as_ptr())) };
    let library_wide = to_wide(&library);
    let flags = LOAD_LIBRARY_FLAGS(
        LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR
            | LOAD_LIBRARY_SEARCH_USER_DIRS
            | LOAD_LIBRARY_SEARCH_DEFAULT_DIRS,
    );
    // SAFETY: library_wide 是以 NUL 结尾的 UTF-16 路径。
    let loaded = unsafe { LoadLibraryExW(PCWSTR(library_wide.as_ptr()), None, flags) };
    match loaded {
        Ok(module) if !module.is_invalid() => {
            let address = module.0 as usize;
            lock_modules().insert(cache_key, address);
            Ok(address)
        }
        _ => {
            // SAFETY: 紧随失败的 LoadLibraryExW 读取最后错误码。
            let code = unsafe { GetLastError() }.0;
            Err(NativeError::new(format!(
                "加载 videoeditor.dll 失败（Win32 {code}）"
            )))
        }
    }
}

fn proc_address(module: usize, symbol: &[u8]) -> usize {
    // SAFETY: module 是 LoadLibraryExW 成功返回的模块句柄，symbol 是以 NUL 结尾的导出名。
    let proc = unsafe {
        GetProcAddress(
            windows::Win32::Foundation::HMODULE(module as *mut c_void),
            PCSTR(symbol.as_ptr()),
        )
    };
    proc.map_or(0, |function| function as usize)
}

/// 常规安装把 DLL 藏成 `videoeditor.dll_d_<hash>`，复制到临时桥目录并还原 `.dll` 名。
fn ensure_loadable(directory: &str) -> Result<String, NativeError> {
    let disguised = find_disguised_dlls(directory);
    if disguised.is_empty() {
        return Ok(directory.to_string());
    }

    let temp = std::env::temp_dir().to_string_lossy().into_owned();
    let dir_name = directory_info_name(directory);
    let bridge = combine_paths(&[&temp, "MediaTools", "jianying-bridge", &dir_name]);
    std::fs::create_dir_all(&bridge).map_err(|error| NativeError::new(error.to_string()))?;

    for source in disguised {
        let file_name = file_name_of(&source);
        let target_name = disguised_target_name(file_name);
        let target = combine_path(&bridge, &target_name);
        if file_exists(&target) {
            continue;
        }
        if let Err(error) = std::fs::copy(&source, &target) {
            return Err(NativeError::new(format!(
                "把组件 DLL 复制到临时桥目录失败：{source} → {target}：{error}"
            )));
        }
    }
    Ok(bridge)
}

/// 从注册表卸载表读剪映安装位置（非主进程当前使用路径，但完整保留原实现）。
#[allow(dead_code)]
pub fn registry_install_roots() -> Vec<String> {
    let parents = [
        (
            HKEY_LOCAL_MACHINE,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        ),
        (
            HKEY_LOCAL_MACHINE,
            r"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        ),
        (
            HKEY_CURRENT_USER,
            r"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
        ),
    ];

    let mut roots: Vec<String> = Vec::new();
    for (hive, path) in parents {
        let path_wide = to_wide(path);
        let mut parent = HKEY::default();
        // SAFETY: path_wide 是以 NUL 结尾的 UTF-16 字符串，parent 是可写输出。
        let opened = unsafe {
            RegOpenKeyExW(
                hive,
                PCWSTR(path_wide.as_ptr()),
                None,
                KEY_READ,
                &mut parent,
            )
        };
        if opened.0 != 0 {
            continue;
        }

        let mut index = 0u32;
        loop {
            let mut name_buffer = vec![0u16; 256];
            let mut length = 256u32;
            // SAFETY: name_buffer 至少可容纳 256 个 UTF-16 单元，length 为其容量。
            let enumerated = unsafe {
                RegEnumKeyExW(
                    parent,
                    index,
                    Some(PWSTR(name_buffer.as_mut_ptr())),
                    &mut length,
                    None,
                    None,
                    None,
                    None,
                )
            };
            index = index.wrapping_add(1);
            if enumerated.0 != 0 {
                break;
            }
            let name = String::from_utf16_lossy(&name_buffer[..length as usize]);
            let name_wide = to_wide(&name);
            let mut item = HKEY::default();
            // SAFETY: name_wide 是有效的以 NUL 结尾的 UTF-16 子键名。
            let opened_item = unsafe {
                RegOpenKeyExW(
                    parent,
                    PCWSTR(name_wide.as_ptr()),
                    None,
                    KEY_READ,
                    &mut item,
                )
            };
            if opened_item.0 != 0 {
                continue;
            }

            let display = read_registry_string(item, "DisplayName");
            if !display.is_empty() {
                let lower = display.to_lowercase();
                if display.contains("剪映")
                    || lower.contains("jianying")
                    || lower.contains("capcut")
                {
                    let icon = read_registry_string(item, "DisplayIcon");
                    let icon = icon.trim_matches('"');
                    if !icon.is_empty() {
                        roots.push(path_dirname(icon));
                    }
                    let install = read_registry_string(item, "InstallLocation");
                    let install = install.trim().trim_end_matches('\\');
                    if !install.is_empty() {
                        roots.push(install.to_string());
                    }
                }
            }
            // SAFETY: item 是成功打开且尚未关闭的注册表键。
            let _ = unsafe { RegCloseKey(item) };
        }
        // SAFETY: parent 是成功打开且尚未关闭的注册表键。
        let _ = unsafe { RegCloseKey(parent) };
    }

    let mut seen: Vec<String> = Vec::new();
    let mut result: Vec<String> = Vec::new();
    for root in roots {
        if root.is_empty() || !Path::new(&root).is_dir() {
            continue;
        }
        let key = root.to_lowercase();
        if seen.iter().any(|existing| existing == &key) {
            continue;
        }
        seen.push(key);
        result.push(root);
    }
    result
}

fn read_registry_string(key: HKEY, name: &str) -> String {
    let name_wide = to_wide(name);
    let mut length = 0u32;
    let mut value_type = REG_VALUE_TYPE(0);
    // SAFETY: name_wide 是有效的以 NUL 结尾的 UTF-16 值名；第一次调用查询所需字节数。
    let query_length = unsafe {
        RegQueryValueExW(
            key,
            PCWSTR(name_wide.as_ptr()),
            None,
            Some(&mut value_type),
            None,
            Some(&mut length),
        )
    };
    if query_length.0 != 0 || length == 0 || length > 8192 {
        return String::new();
    }
    let mut data = vec![0u8; length as usize];
    // SAFETY: data 长度为上一次查询得到的字节数，足够接收值数据。
    let query_data = unsafe {
        RegQueryValueExW(
            key,
            PCWSTR(name_wide.as_ptr()),
            None,
            Some(&mut value_type),
            Some(data.as_mut_ptr()),
            Some(&mut length),
        )
    };
    if query_data.0 != 0 {
        return String::new();
    }
    let usable = (length as usize).min(data.len());
    let bytes = &data[..usable];
    let units: Vec<u16> = bytes
        .as_chunks::<2>()
        .0
        .iter()
        .map(|pair| u16::from_le_bytes(*pair))
        .collect();
    let mut value: String = char::decode_utf16(units)
        .map(|unit| unit.unwrap_or(char::REPLACEMENT_CHARACTER))
        .collect();
    if usable % 2 == 1 {
        value.push(char::REPLACEMENT_CHARACTER);
    }
    let before_terminator = match value.find('\0') {
        Some(position) => &value[..position],
        None => &value,
    };
    before_terminator.trim().to_string()
}

/// 按 MSVC x64 `std::string` 布局（`buf[16] + size@16 + capacity@24`，SSO 阈值 15）写实参。
fn write_msvc_string(target: &mut [u8; 32], data: &[u8]) -> Result<Option<Vec<u8>>, String> {
    if data.len() > ABI_MAX_BYTES {
        return Err("剪映解密输入超过 256 MiB ABI 安全边界。".to_string());
    }
    if data.len() <= MSVC_SSO_CAPACITY as usize {
        target[..data.len()].copy_from_slice(data);
        write_i64(target, 16, data.len() as i64);
        write_i64(target, 24, MSVC_SSO_CAPACITY);
        Ok(None)
    } else {
        let mut heap = vec![0u8; data.len() + 1];
        heap[..data.len()].copy_from_slice(data);
        let pointer = heap.as_ptr() as usize as i64;
        write_i64(target, 0, pointer);
        write_i64(target, 16, data.len() as i64);
        write_i64(target, 24, data.len() as i64);
        Ok(Some(heap))
    }
}

fn read_msvc_string(source: &[u8; 32]) -> Result<Vec<u8>, String> {
    let size = read_i64(source, 16);
    let capacity = read_i64(source, 24);
    if size == 0 {
        return Ok(Vec::new());
    }
    if size < 0 || size > ABI_MAX_BYTES as i64 {
        return Err("剪映返回内容超过 256 MiB 解密 ABI 安全边界。".to_string());
    }
    if capacity < size || capacity < 0 {
        return Err("剪映返回的 std::string 容量小于内容长度。".to_string());
    }
    let pointer = if capacity <= MSVC_SSO_CAPACITY {
        source.as_ptr()
    } else {
        let address = read_i64(source, 0);
        if address == 0 {
            return Err("剪映返回的 std::string 堆地址为空。".to_string());
        }
        address as usize as *const u8
    };
    let mut buffer = vec![0u8; size as usize];
    // SAFETY: 指针由本机 SDK 返回的 std::string 布局给出，size 已经过上限校验。
    unsafe {
        ptr::copy_nonoverlapping(pointer, buffer.as_mut_ptr(), size as usize);
    }
    Ok(buffer)
}

fn write_i64(target: &mut [u8; 32], offset: usize, value: i64) {
    target[offset..offset + 8].copy_from_slice(&value.to_le_bytes());
}

fn read_i64(source: &[u8; 32], offset: usize) -> i64 {
    let mut bytes = [0u8; 8];
    bytes.copy_from_slice(&source[offset..offset + 8]);
    i64::from_le_bytes(bytes)
}

fn to_wide(value: &str) -> Vec<u16> {
    value.encode_utf16().chain(std::iter::once(0)).collect()
}

fn file_exists(path: &str) -> bool {
    Path::new(path).is_file()
}

fn is_path_rooted(path: &str) -> bool {
    let bytes = path.as_bytes();
    if bytes.is_empty() {
        return false;
    }
    if bytes[0] == b'\\' || bytes[0] == b'/' {
        return true;
    }
    bytes.len() >= 2 && bytes[1] == b':' && bytes[0].is_ascii_alphabetic()
}

fn combine_path(first: &str, second: &str) -> String {
    if first.is_empty() {
        return second.to_string();
    }
    if second.is_empty() {
        return first.to_string();
    }
    if is_path_rooted(second) {
        return second.to_string();
    }
    let first_ends_separator = first.ends_with('\\') || first.ends_with('/');
    let second_starts_separator = second.starts_with('\\') || second.starts_with('/');
    let mut combined = String::with_capacity(first.len() + second.len() + 1);
    combined.push_str(first);
    if !first_ends_separator && !second_starts_separator {
        combined.push('\\');
    }
    combined.push_str(second);
    combined
}

fn combine_paths(parts: &[&str]) -> String {
    let mut combined = String::new();
    for part in parts {
        combined = combine_path(&combined, part);
    }
    combined
}

fn file_name_of(path: &str) -> &str {
    path.rsplit(['\\', '/']).next().unwrap_or(path)
}

fn directory_info_name(path: &str) -> String {
    let trimmed = path.trim_end_matches(['\\', '/']);
    if trimmed.is_empty() {
        return path.to_string();
    }
    match trimmed.rsplit(['\\', '/']).next() {
        Some(name) if !name.is_empty() && !name.ends_with(':') => name.to_string(),
        _ => path.to_string(),
    }
}

fn path_dirname(path: &str) -> String {
    Path::new(path)
        .parent()
        .map(|parent| parent.to_string_lossy().into_owned())
        .unwrap_or_default()
}

fn disguised_target_name(file_name: &str) -> String {
    let stem = match file_name.split_once(".dll_d_") {
        Some((before, _)) => before,
        None => file_name,
    };
    format!("{stem}.dll")
}

fn find_disguised_dlls(directory: &str) -> Vec<String> {
    let mut files = Vec::new();
    let Ok(entries) = std::fs::read_dir(directory) else {
        return files;
    };
    for entry in entries.flatten() {
        let name = entry.file_name();
        let name = name.to_string_lossy();
        if !name.to_lowercase().contains(".dll_d_") {
            continue;
        }
        let path = entry.path();
        if !path.is_file() {
            continue;
        }
        files.push(path.to_string_lossy().into_owned());
    }
    files.sort();
    files
}

#[cfg(test)]
mod tests {
    use super::*;

    fn layout_with(size: i64, capacity: i64, pointer: i64) -> [u8; 32] {
        let mut layout = [0u8; 32];
        write_i64(&mut layout, 0, pointer);
        write_i64(&mut layout, 16, size);
        write_i64(&mut layout, 24, capacity);
        layout
    }

    #[test]
    fn msvc_string_sso_layout_roundtrip() {
        for data in [
            b"".as_slice(),
            b"a".as_slice(),
            b"123456789012345".as_slice(),
        ] {
            let mut layout = [0u8; 32];
            let heap = match write_msvc_string(&mut layout, data) {
                Ok(heap) => heap,
                Err(error) => panic!("write failed: {error}"),
            };
            assert!(heap.is_none());
            assert_eq!(&layout[..data.len()], data);
            assert_eq!(read_i64(&layout, 16), data.len() as i64);
            assert_eq!(read_i64(&layout, 24), 15);
            let read = match read_msvc_string(&layout) {
                Ok(read) => read,
                Err(error) => panic!("read failed: {error}"),
            };
            assert_eq!(read, data);
        }
    }

    #[test]
    fn msvc_string_heap_layout_roundtrip() {
        let data = b"1234567890123456";
        let mut layout = [0u8; 32];
        let heap = match write_msvc_string(&mut layout, data) {
            Ok(heap) => heap,
            Err(error) => panic!("write failed: {error}"),
        };
        let Some(heap) = heap else {
            panic!("expected heap allocation");
        };
        assert_eq!(heap.len(), data.len() + 1);
        assert_eq!(heap[data.len()], 0);
        assert_eq!(read_i64(&layout, 0) as usize as *const u8, heap.as_ptr());
        assert_eq!(read_i64(&layout, 16), data.len() as i64);
        assert_eq!(read_i64(&layout, 24), data.len() as i64);
        let read = match read_msvc_string(&layout) {
            Ok(read) => read,
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(read, data);
    }

    #[test]
    fn msvc_string_read_rejects_invalid_layouts() {
        let too_big = layout_with(256 * 1024 * 1024 + 1, 256 * 1024 * 1024 + 1, 0);
        assert_eq!(
            read_msvc_string(&too_big).err().as_deref(),
            Some("剪映返回内容超过 256 MiB 解密 ABI 安全边界。")
        );

        let negative_size = layout_with(-1, 15, 0);
        assert_eq!(
            read_msvc_string(&negative_size).err().as_deref(),
            Some("剪映返回内容超过 256 MiB 解密 ABI 安全边界。")
        );

        let small_capacity = layout_with(5, 3, 0);
        assert_eq!(
            read_msvc_string(&small_capacity).err().as_deref(),
            Some("剪映返回的 std::string 容量小于内容长度。")
        );

        let negative_capacity = layout_with(5, -1, 0);
        assert_eq!(
            read_msvc_string(&negative_capacity).err().as_deref(),
            Some("剪映返回的 std::string 容量小于内容长度。")
        );

        let null_heap = layout_with(16, 16, 0);
        assert_eq!(
            read_msvc_string(&null_heap).err().as_deref(),
            Some("剪映返回的 std::string 堆地址为空。")
        );

        let empty = layout_with(0, -1, 0);
        assert_eq!(read_msvc_string(&empty).ok(), Some(Vec::new()));
    }

    #[test]
    fn path_helpers_match_dotnet_behavior() {
        assert_eq!(combine_path("C:\\a", "b"), "C:\\a\\b");
        assert_eq!(combine_path("C:\\a\\", "b"), "C:\\a\\b");
        assert_eq!(combine_path("C:\\a/", "b"), "C:\\a/b");
        assert_eq!(combine_path("", "b"), "b");
        assert_eq!(combine_path("C:\\a", ""), "C:\\a");
        assert_eq!(combine_path("C:\\a", "D:\\b"), "D:\\b");
        assert_eq!(
            combine_paths(&["C:\\Temp\\", "MediaTools", "jianying-bridge", "11.8.0"]),
            "C:\\Temp\\MediaTools\\jianying-bridge\\11.8.0"
        );
        assert_eq!(directory_info_name("C:\\Apps\\11.8.0.1"), "11.8.0.1");
        assert_eq!(directory_info_name("C:\\Apps\\11.8.0.1\\"), "11.8.0.1");
        assert_eq!(directory_info_name("plain"), "plain");
        assert_eq!(directory_info_name("C:\\"), "C:\\");
        assert_eq!(file_name_of("C:\\a\\b.dll"), "b.dll");
        assert_eq!(file_name_of("C:\\a\\b.dll"), "b.dll");
        assert_eq!(path_dirname("C:\\Apps\\JianyingPro.exe"), "C:\\Apps");
    }

    #[test]
    fn disguised_target_name_restores_dll_extension() {
        assert_eq!(
            disguised_target_name("videoeditor.dll_d_abc123"),
            "videoeditor.dll"
        );
        assert_eq!(disguised_target_name("foo.dll_d_a.dll_d_b"), "foo.dll");
        assert_eq!(disguised_target_name("bar.dll_d_"), "bar.dll");
        assert_eq!(disguised_target_name(".dll_d_x"), ".dll");
        assert_eq!(
            disguised_target_name("VIDEOEDITOR.DLL_D_x"),
            "VIDEOEDITOR.DLL_D_x.dll"
        );
        assert_eq!(disguised_target_name("plain.dll"), "plain.dll.dll");
    }

    #[test]
    fn has_component_checks_plain_and_disguised_names() {
        let base = std::env::temp_dir().join(format!(
            "mt-decrypt-worker-test-{}-{}",
            std::process::id(),
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|duration| duration.as_nanos())
                .unwrap_or(0)
        ));
        if let Err(error) = std::fs::create_dir_all(&base) {
            panic!("create temp dir failed: {error}");
        }
        let base_text = base.to_string_lossy().into_owned();
        assert!(!has_component(&base_text));
        let disguised = base.join("videoeditor.dll_d_abc");
        if let Err(error) = std::fs::write(&disguised, b"x") {
            panic!("write disguised dll failed: {error}");
        }
        assert!(has_component(&base_text));
        if let Err(error) = std::fs::remove_file(&disguised) {
            panic!("remove disguised dll failed: {error}");
        }
        let plain = base.join("videoeditor.dll");
        if let Err(error) = std::fs::write(&plain, b"x") {
            panic!("write plain dll failed: {error}");
        }
        assert!(has_component(&base_text));
        if let Err(error) = std::fs::remove_dir_all(&base) {
            panic!("cleanup temp dir failed: {error}");
        }
    }
}
