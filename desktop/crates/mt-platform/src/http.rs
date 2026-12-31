use std::collections::HashMap;
use std::path::Path;
use std::sync::Mutex;

#[derive(Debug, Clone)]
pub struct HttpResponse {
    pub status: u16,
    pub content_length: Option<u64>,
    pub body: Vec<u8>,
}

pub type HttpProgressFn<'a> = &'a (dyn Fn(u64, Option<u64>) + Send + Sync);
pub type HttpCancelFn<'a> = &'a (dyn Fn() -> bool + Send + Sync);

/// HTTPS 客户端抽象（Windows 下基于 WinHTTP 自动走系统代理，测试中走假实现）。
pub trait HttpClient: Send + Sync {
    fn get_bytes(&self, url: &str, max_bytes: usize) -> Result<HttpResponse, String>;
    fn head(&self, url: &str) -> Result<HttpResponse, String>;
    fn download_to_file(
        &self,
        url: &str,
        dest: &Path,
        range: Option<(u64, u64)>,
        max_bytes: u64,
        on_progress: HttpProgressFn<'_>,
        is_cancelled: HttpCancelFn<'_>,
    ) -> Result<u64, String>;

    fn get_bytes_with_headers(
        &self,
        url: &str,
        _headers: &[(&str, &str)],
        max_bytes: usize,
    ) -> Result<HttpResponse, String> {
        self.get_bytes(url, max_bytes)
    }

    fn post_json(
        &self,
        url: &str,
        _json_body: &str,
        _headers: &[(&str, &str)],
        max_bytes: usize,
    ) -> Result<HttpResponse, String> {
        self.get_bytes(url, max_bytes)
    }

    #[allow(clippy::too_many_arguments)]
    fn download_to_file_with_headers(
        &self,
        url: &str,
        dest: &Path,
        _headers: &[(&str, &str)],
        range: Option<(u64, u64)>,
        max_bytes: u64,
        on_progress: HttpProgressFn<'_>,
        is_cancelled: HttpCancelFn<'_>,
    ) -> Result<u64, String> {
        self.download_to_file(url, dest, range, max_bytes, on_progress, is_cancelled)
    }
}

#[derive(Default)]
pub struct FakeHttpClient {
    pub responses: Mutex<HashMap<String, HttpResponse>>,
}

impl FakeHttpClient {
    pub fn insert(&self, url: impl Into<String>, status: u16, body: Vec<u8>) {
        let len = body.len() as u64;
        if let Ok(mut g) = self.responses.lock() {
            g.insert(
                url.into(),
                HttpResponse {
                    status,
                    content_length: Some(len),
                    body,
                },
            );
        }
    }
}

impl HttpClient for FakeHttpClient {
    fn get_bytes(&self, url: &str, max_bytes: usize) -> Result<HttpResponse, String> {
        let g = self.responses.lock().map_err(|_| "锁异常".to_string())?;
        let resp = g
            .get(url)
            .cloned()
            .ok_or_else(|| format!("假 HTTP 未配置地址：{url}"))?;
        if resp.body.len() > max_bytes {
            return Err("响应体超出大小上限".to_string());
        }
        Ok(resp)
    }

    fn head(&self, url: &str) -> Result<HttpResponse, String> {
        let resp = self.get_bytes(url, usize::MAX)?;
        Ok(HttpResponse {
            status: resp.status,
            content_length: resp.content_length,
            body: Vec::new(),
        })
    }

    fn download_to_file(
        &self,
        url: &str,
        dest: &Path,
        range: Option<(u64, u64)>,
        max_bytes: u64,
        on_progress: HttpProgressFn<'_>,
        is_cancelled: HttpCancelFn<'_>,
    ) -> Result<u64, String> {
        if is_cancelled() {
            return Err("已取消".to_string());
        }
        let resp = self.get_bytes(url, max_bytes as usize)?;
        let slice = if let Some((start, end)) = range {
            let s = start as usize;
            let e = (end as usize + 1).min(resp.body.len());
            if s > e {
                return Err("Range 越界".to_string());
            }
            &resp.body[s..e]
        } else {
            &resp.body[..]
        };
        if let Some(parent) = dest.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("创建目录失败：{e}"))?;
        }
        std::fs::write(dest, slice).map_err(|e| format!("写入下载文件失败：{e}"))?;
        let n = slice.len() as u64;
        on_progress(n, Some(n));
        Ok(n)
    }
}

#[cfg(windows)]
pub struct WinHttpClient;

#[cfg(windows)]
struct ParsedUrl {
    https: bool,
    host: String,
    port: u16,
    path_and_query: String,
}

#[cfg(windows)]
fn parse_http_url(url: &str) -> Result<ParsedUrl, String> {
    let trimmed = url.trim();
    let (https, rest) = if let Some(r) = trimmed.strip_prefix("https://") {
        (true, r)
    } else if let Some(r) = trimmed.strip_prefix("http://") {
        (false, r)
    } else {
        return Err(format!("不支持的协议：{trimmed}"));
    };
    let (authority, path_and_query) = match rest.find('/') {
        Some(idx) => (&rest[..idx], rest[idx..].to_string()),
        None => (rest, "/".to_string()),
    };
    let (host, port) = match authority.rsplit_once(':') {
        Some((h, p)) if !h.contains(']') => {
            let port = p
                .parse::<u16>()
                .map_err(|_| format!("无效端口：{authority}"))?;
            (h.to_string(), port)
        }
        _ => (authority.to_string(), if https { 443 } else { 80 }),
    };
    if host.is_empty() {
        return Err(format!("无效主机名：{trimmed}"));
    }
    Ok(ParsedUrl {
        https,
        host,
        port,
        path_and_query,
    })
}

#[cfg(windows)]
struct WinHttpHandle(*mut core::ffi::c_void);

#[cfg(windows)]
impl Drop for WinHttpHandle {
    fn drop(&mut self) {
        if !self.0.is_null() {
            unsafe {
                let _ = windows::Win32::Networking::WinHttp::WinHttpCloseHandle(self.0);
            }
        }
    }
}

#[cfg(windows)]
impl WinHttpClient {
    fn send_request(
        method: &str,
        url: &str,
        headers: &[(&str, &str)],
        body: Option<&[u8]>,
        range: Option<(u64, u64)>,
        mut on_chunk: impl FnMut(&[u8]) -> Result<(), String>,
    ) -> Result<(u16, Option<u64>), String> {
        use windows::Win32::Networking::WinHttp::{
            WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY, WINHTTP_ADDREQ_FLAG_ADD, WINHTTP_FLAG_REFRESH,
            WINHTTP_FLAG_SECURE, WINHTTP_QUERY_CONTENT_LENGTH, WINHTTP_QUERY_FLAG_NUMBER,
            WINHTTP_QUERY_STATUS_CODE, WinHttpAddRequestHeaders, WinHttpConnect, WinHttpOpen,
            WinHttpOpenRequest, WinHttpQueryDataAvailable, WinHttpQueryHeaders, WinHttpReadData,
            WinHttpReceiveResponse, WinHttpSendRequest, WinHttpSetTimeouts,
        };
        use windows::core::{HSTRING, PCWSTR};

        let parsed = parse_http_url(url)?;
        let ua = HSTRING::from("MediaTools/GPUI");
        let host_w = HSTRING::from(parsed.host.as_str());
        let method_w = HSTRING::from(method);
        let path_w = HSTRING::from(parsed.path_and_query.as_str());

        unsafe {
            let session = WinHttpHandle(WinHttpOpen(
                PCWSTR(ua.as_ptr()),
                WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                PCWSTR::null(),
                PCWSTR::null(),
                0,
            ));
            if session.0.is_null() {
                return Err("初始化 WinHTTP 会话失败".to_string());
            }
            let _ = WinHttpSetTimeouts(session.0, 10_000, 15_000, 15_000, 30_000);

            let connect = WinHttpHandle(WinHttpConnect(
                session.0,
                PCWSTR(host_w.as_ptr()),
                parsed.port,
                0,
            ));
            if connect.0.is_null() {
                return Err(format!("连接主机失败：{}", parsed.host));
            }

            let flags = if parsed.https {
                WINHTTP_FLAG_SECURE | WINHTTP_FLAG_REFRESH
            } else {
                WINHTTP_FLAG_REFRESH
            };
            let request = WinHttpHandle(WinHttpOpenRequest(
                connect.0,
                PCWSTR(method_w.as_ptr()),
                PCWSTR(path_w.as_ptr()),
                PCWSTR::null(),
                PCWSTR::null(),
                std::ptr::null(),
                flags,
            ));
            if request.0.is_null() {
                return Err(format!("创建 HTTP 请求失败：{url}"));
            }

            for (k, v) in headers {
                let hdr: Vec<u16> = format!("{k}: {v}\r\n").encode_utf16().collect();
                let _ = WinHttpAddRequestHeaders(request.0, &hdr, WINHTTP_ADDREQ_FLAG_ADD);
            }
            if let Some((start, end)) = range {
                let hdr: Vec<u16> = format!("Range: bytes={start}-{end}\r\n")
                    .encode_utf16()
                    .collect();
                let _ = WinHttpAddRequestHeaders(request.0, &hdr, WINHTTP_ADDREQ_FLAG_ADD);
            }

            let (opt_ptr, opt_len) = match body {
                Some(b) if !b.is_empty() => (Some(b.as_ptr().cast()), b.len() as u32),
                _ => (None, 0),
            };
            WinHttpSendRequest(request.0, None, opt_ptr, opt_len, opt_len, 0)
                .map_err(|e| format!("发送请求失败：{e}"))?;
            WinHttpReceiveResponse(request.0, std::ptr::null_mut())
                .map_err(|e| format!("接收响应失败：{e}"))?;

            let mut status: u32 = 0;
            let mut status_len = std::mem::size_of::<u32>() as u32;
            WinHttpQueryHeaders(
                request.0,
                WINHTTP_QUERY_STATUS_CODE | WINHTTP_QUERY_FLAG_NUMBER,
                PCWSTR::null(),
                Some((&mut status as *mut u32).cast()),
                &mut status_len,
                std::ptr::null_mut(),
            )
            .map_err(|e| format!("读取 HTTP 状态码失败：{e}"))?;

            let mut cl_buf = [0u16; 64];
            let mut cl_bytes = (cl_buf.len() * 2) as u32;
            let content_length = if WinHttpQueryHeaders(
                request.0,
                WINHTTP_QUERY_CONTENT_LENGTH,
                PCWSTR::null(),
                Some(cl_buf.as_mut_ptr().cast()),
                &mut cl_bytes,
                std::ptr::null_mut(),
            )
            .is_ok()
            {
                let units = (cl_bytes as usize) / 2;
                String::from_utf16(&cl_buf[..units])
                    .ok()
                    .and_then(|s| s.trim_matches('\0').trim().parse::<u64>().ok())
            } else {
                None
            };

            if method.eq_ignore_ascii_case("HEAD") {
                return Ok((status as u16, content_length));
            }

            let mut buf = vec![0u8; 64 * 1024];
            loop {
                let mut avail: u32 = 0;
                WinHttpQueryDataAvailable(request.0, &mut avail)
                    .map_err(|e| format!("查询可读数据失败：{e}"))?;
                if avail == 0 {
                    break;
                }
                let to_read = (avail as usize).min(buf.len()) as u32;
                let mut read: u32 = 0;
                WinHttpReadData(request.0, buf.as_mut_ptr().cast(), to_read, &mut read)
                    .map_err(|e| format!("读取响应数据失败：{e}"))?;
                if read == 0 {
                    break;
                }
                on_chunk(&buf[..read as usize])?;
            }

            Ok((status as u16, content_length))
        }
    }
}

#[cfg(windows)]
impl HttpClient for WinHttpClient {
    fn get_bytes(&self, url: &str, max_bytes: usize) -> Result<HttpResponse, String> {
        self.get_bytes_with_headers(url, &[], max_bytes)
    }

    fn get_bytes_with_headers(
        &self,
        url: &str,
        headers: &[(&str, &str)],
        max_bytes: usize,
    ) -> Result<HttpResponse, String> {
        let mut body = Vec::new();
        let (status, content_length) =
            Self::send_request("GET", url, headers, None, None, |chunk| {
                if body.len() + chunk.len() > max_bytes {
                    return Err(format!("响应体超过上限 {max_bytes} 字节"));
                }
                body.extend_from_slice(chunk);
                Ok(())
            })?;
        Ok(HttpResponse {
            status,
            content_length,
            body,
        })
    }

    fn post_json(
        &self,
        url: &str,
        json_body: &str,
        headers: &[(&str, &str)],
        max_bytes: usize,
    ) -> Result<HttpResponse, String> {
        let mut all_headers = vec![("Content-Type", "application/json; charset=utf-8")];
        all_headers.extend_from_slice(headers);
        let mut body = Vec::new();
        let (status, content_length) = Self::send_request(
            "POST",
            url,
            &all_headers,
            Some(json_body.as_bytes()),
            None,
            |chunk| {
                if body.len() + chunk.len() > max_bytes {
                    return Err(format!("响应体超过上限 {max_bytes} 字节"));
                }
                body.extend_from_slice(chunk);
                Ok(())
            },
        )?;
        Ok(HttpResponse {
            status,
            content_length,
            body,
        })
    }

    fn head(&self, url: &str) -> Result<HttpResponse, String> {
        let (status, content_length) =
            Self::send_request("HEAD", url, &[], None, None, |_| Ok(()))?;
        Ok(HttpResponse {
            status,
            content_length,
            body: Vec::new(),
        })
    }

    fn download_to_file(
        &self,
        url: &str,
        dest: &Path,
        range: Option<(u64, u64)>,
        max_bytes: u64,
        on_progress: HttpProgressFn<'_>,
        is_cancelled: HttpCancelFn<'_>,
    ) -> Result<u64, String> {
        self.download_to_file_with_headers(
            url,
            dest,
            &[],
            range,
            max_bytes,
            on_progress,
            is_cancelled,
        )
    }

    fn download_to_file_with_headers(
        &self,
        url: &str,
        dest: &Path,
        headers: &[(&str, &str)],
        range: Option<(u64, u64)>,
        max_bytes: u64,
        on_progress: HttpProgressFn<'_>,
        is_cancelled: HttpCancelFn<'_>,
    ) -> Result<u64, String> {
        use std::io::Write;

        if let Some(parent) = dest.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("创建目录失败：{e}"))?;
        }
        let mut file =
            std::fs::File::create(dest).map_err(|e| format!("创建下载目标文件失败：{e}"))?;
        let mut written: u64 = 0;
        let expected_range = range.map(|(s, e)| e.saturating_sub(s) + 1);

        let (status, content_length) =
            Self::send_request("GET", url, headers, None, range, |chunk| {
                if is_cancelled() {
                    return Err("已取消下载".to_string());
                }
                written = written.saturating_add(chunk.len() as u64);
                if written > max_bytes {
                    return Err(format!("下载大小超过上限 {max_bytes} 字节"));
                }
                file.write_all(chunk)
                    .map_err(|e| format!("写入下载文件失败：{e}"))?;
                on_progress(written, expected_range);
                Ok(())
            })?;

        if !(200..300).contains(&status) {
            let _ = std::fs::remove_file(dest);
            return Err(format!("服务器返回 HTTP {status}"));
        }
        let _ = file.flush();
        on_progress(written, expected_range.or(content_length));
        Ok(written)
    }
}
