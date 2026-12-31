//! 主进程与短生命周期 `MediaTools.DecryptWorker` 子进程之间的命名管道二进制协议。
//!
//! 与 .NET 版 `JianyingDecryptProtocol.cs` 逐字段一致：
//! 所有整数为小端序，字符串为 UTF-8，所有帧以魔数 `0x5244594A`（"JYDR"）开头。

use std::io::{self, Read, Write};

pub const MAGIC: i32 = 0x5244_594A; // "JYDR"
pub const CMD_DECRYPT: i32 = 1;
pub const CMD_QUIT: i32 = 2;

pub const STATUS_OK: u8 = 0;
pub const STATUS_FAILED: u8 = 1;
pub const STATUS_EXCEPTION: u8 = 2;

pub const MAX_PAYLOAD_BYTES: i32 = 256 * 1024 * 1024;
pub const MAX_TEXT_BYTES: i32 = 64 * 1024;

#[derive(Debug)]
pub enum ProtocolError {
    EndOfStream(&'static str),
    InvalidData(String),
    Io(io::Error),
}

impl std::fmt::Display for ProtocolError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::EndOfStream(message) => f.write_str(message),
            Self::InvalidData(message) => f.write_str(message),
            Self::Io(error) => write!(f, "{error}"),
        }
    }
}

impl std::error::Error for ProtocolError {
    fn source(&self) -> Option<&(dyn std::error::Error + 'static)> {
        match self {
            Self::Io(error) => Some(error),
            _ => None,
        }
    }
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Request {
    pub command: i32,
    pub directory: String,
    pub payload: Vec<u8>,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Response {
    pub status: u8,
    pub detail: String,
    pub plaintext: Vec<u8>,
}

/// 草稿是否加密（跳过可选 UTF-8 BOM 与空白后，首字节不是 `{` / `[`）。
pub fn looks_like_json(payload: &[u8]) -> bool {
    let mut index = 0usize;
    if payload.len() >= 3 && payload[0] == 0xEF && payload[1] == 0xBB && payload[2] == 0xBF {
        index = 3;
    }
    while index < payload.len() && matches!(payload[index], b' ' | b'\t' | b'\r' | b'\n') {
        index += 1;
    }
    index < payload.len() && (payload[index] == b'{' || payload[index] == b'[')
}

#[allow(dead_code)]
pub fn write_decrypt_request<W: Write + ?Sized>(
    stream: &mut W,
    directory: &str,
    payload: &[u8],
) -> Result<(), ProtocolError> {
    if payload.len() > MAX_PAYLOAD_BYTES as usize {
        return Err(ProtocolError::InvalidData(
            "剪映解密输入超过 256 MiB 协议上限。".to_string(),
        ));
    }
    let dir_bytes = directory.as_bytes();
    if dir_bytes.len() > MAX_TEXT_BYTES as usize {
        return Err(ProtocolError::InvalidData("剪映组件路径过长。".to_string()));
    }
    write_i32(stream, MAGIC)?;
    write_i32(stream, CMD_DECRYPT)?;
    write_i32(stream, dir_bytes.len() as i32)?;
    stream.write_all(dir_bytes).map_err(ProtocolError::Io)?;
    write_i32(stream, payload.len() as i32)?;
    stream.write_all(payload).map_err(ProtocolError::Io)?;
    stream.flush().map_err(ProtocolError::Io)?;
    Ok(())
}

#[allow(dead_code)]
pub fn write_quit_request<W: Write + ?Sized>(stream: &mut W) -> Result<(), ProtocolError> {
    write_i32(stream, MAGIC)?;
    write_i32(stream, CMD_QUIT)?;
    stream.flush().map_err(ProtocolError::Io)?;
    Ok(())
}

pub fn try_read_request<R: Read + ?Sized>(
    stream: &mut R,
) -> Result<Option<Request>, ProtocolError> {
    let mut header = [0u8; 8];
    let read = read_header(stream, &mut header)?;
    if read == 0 {
        return Ok(None);
    }
    if read < 8 {
        return Err(ProtocolError::EndOfStream("解密请求帧头不完整。"));
    }
    let magic = i32::from_le_bytes([header[0], header[1], header[2], header[3]]);
    if magic != MAGIC {
        return Err(ProtocolError::InvalidData(
            "解密协议魔数不匹配。".to_string(),
        ));
    }
    let command = i32::from_le_bytes([header[4], header[5], header[6], header[7]]);
    if command == CMD_QUIT {
        return Ok(Some(Request {
            command,
            directory: String::new(),
            payload: Vec::new(),
        }));
    }
    if command != CMD_DECRYPT {
        return Err(ProtocolError::InvalidData(format!(
            "未知解密指令：{command}"
        )));
    }

    let dir_len = read_i32(stream)?;
    if !(0..=MAX_TEXT_BYTES).contains(&dir_len) {
        return Err(ProtocolError::InvalidData("组件目录长度非法。".to_string()));
    }
    let dir_bytes = read_exact_bytes(stream, dir_len as usize)?;
    let directory = String::from_utf8_lossy(&dir_bytes).into_owned();

    let payload_len = read_i32(stream)?;
    if !(0..=MAX_PAYLOAD_BYTES).contains(&payload_len) {
        return Err(ProtocolError::InvalidData(
            "密文长度超出协议上限。".to_string(),
        ));
    }
    let payload = read_exact_bytes(stream, payload_len as usize)?;
    Ok(Some(Request {
        command,
        directory,
        payload,
    }))
}

pub fn write_response<W: Write + ?Sized>(
    stream: &mut W,
    status: u8,
    detail: &str,
    plaintext: &[u8],
) -> Result<(), ProtocolError> {
    if plaintext.len() > MAX_PAYLOAD_BYTES as usize {
        return Err(ProtocolError::InvalidData(
            "解密明文超过 256 MiB 协议上限。".to_string(),
        ));
    }
    let detail_bytes = detail.as_bytes();
    let detail_bytes = if detail_bytes.len() > MAX_TEXT_BYTES as usize {
        &detail_bytes[..MAX_TEXT_BYTES as usize]
    } else {
        detail_bytes
    };

    let mut header = [0u8; 9];
    header[0..4].copy_from_slice(&MAGIC.to_le_bytes());
    header[4] = status;
    header[5..9].copy_from_slice(&(detail_bytes.len() as i32).to_le_bytes());
    stream.write_all(&header).map_err(ProtocolError::Io)?;
    stream.write_all(detail_bytes).map_err(ProtocolError::Io)?;
    write_i32(stream, plaintext.len() as i32)?;
    stream.write_all(plaintext).map_err(ProtocolError::Io)?;
    stream.flush().map_err(ProtocolError::Io)?;
    Ok(())
}

#[allow(dead_code)]
pub fn read_response<R: Read + ?Sized>(stream: &mut R) -> Result<Response, ProtocolError> {
    let header = read_exact_bytes(stream, 5)?;
    let magic = i32::from_le_bytes([header[0], header[1], header[2], header[3]]);
    if magic != MAGIC {
        return Err(ProtocolError::InvalidData(
            "解密响应魔数不匹配。".to_string(),
        ));
    }
    let status = header[4];

    let detail_len = read_i32(stream)?;
    if !(0..=MAX_TEXT_BYTES).contains(&detail_len) {
        return Err(ProtocolError::InvalidData(
            "响应诊断文本长度非法。".to_string(),
        ));
    }
    let detail = if detail_len == 0 {
        String::new()
    } else {
        let bytes = read_exact_bytes(stream, detail_len as usize)?;
        String::from_utf8_lossy(&bytes).into_owned()
    };

    let plain_len = read_i32(stream)?;
    if !(0..=MAX_PAYLOAD_BYTES).contains(&plain_len) {
        return Err(ProtocolError::InvalidData(
            "响应明文长度超出协议上限。".to_string(),
        ));
    }
    let plaintext = if plain_len == 0 {
        Vec::new()
    } else {
        read_exact_bytes(stream, plain_len as usize)?
    };
    Ok(Response {
        status,
        detail,
        plaintext,
    })
}

fn read_header<R: Read + ?Sized>(
    stream: &mut R,
    buffer: &mut [u8; 8],
) -> Result<usize, ProtocolError> {
    let mut total = 0usize;
    while total < buffer.len() {
        match stream.read(&mut buffer[total..]) {
            Ok(0) => return Ok(total),
            Ok(n) => total += n,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
            Err(error) => return Err(ProtocolError::Io(error)),
        }
    }
    Ok(total)
}

fn read_i32<R: Read + ?Sized>(stream: &mut R) -> Result<i32, ProtocolError> {
    let bytes = read_exact_bytes(stream, 4)?;
    Ok(i32::from_le_bytes([bytes[0], bytes[1], bytes[2], bytes[3]]))
}

fn read_exact_bytes<R: Read + ?Sized>(
    stream: &mut R,
    count: usize,
) -> Result<Vec<u8>, ProtocolError> {
    if count == 0 {
        return Ok(Vec::new());
    }
    let mut buffer = vec![0u8; count];
    let mut offset = 0usize;
    while offset < count {
        match stream.read(&mut buffer[offset..]) {
            Ok(0) => return Err(ProtocolError::EndOfStream("解密子进程管道提前关闭。")),
            Ok(n) => offset += n,
            Err(error) if error.kind() == io::ErrorKind::Interrupted => {}
            Err(error) => return Err(ProtocolError::Io(error)),
        }
    }
    Ok(buffer)
}

fn write_i32<W: Write + ?Sized>(stream: &mut W, value: i32) -> Result<(), ProtocolError> {
    stream
        .write_all(&value.to_le_bytes())
        .map_err(ProtocolError::Io)
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;

    fn decode_error_text(error: ProtocolError) -> String {
        match error {
            ProtocolError::InvalidData(message) => message,
            ProtocolError::EndOfStream(message) => message.to_string(),
            ProtocolError::Io(io_error) => format!("io: {io_error}"),
        }
    }

    #[test]
    fn looks_like_json_handles_bom_whitespace_and_prefixes() {
        assert!(!looks_like_json(b""));
        assert!(!looks_like_json(b"   \r\n\t"));
        assert!(!looks_like_json(&[0xEF, 0xBB, 0xBF]));
        assert!(looks_like_json(b"{}"));
        assert!(looks_like_json(b"[1,2,3]"));
        assert!(looks_like_json(b" \t\r\n{"));
        assert!(looks_like_json(b"\xEF\xBB\xBF{}"));
        assert!(looks_like_json(b"\xEF\xBB\xBF \t\r\n["));
        assert!(looks_like_json(b"{\x00\xff"));
        assert!(!looks_like_json(b"x{}"));
        assert!(!looks_like_json(b"\xEF\xBB{}"));
        assert!(!looks_like_json(b" \xEF\xBB\xBF{}"));
    }

    #[test]
    fn decrypt_request_wire_layout_and_roundtrip() {
        let mut stream = Cursor::new(Vec::new());
        let directory = "C:\\剪映\\Apps\\11.8.0";
        let payload = b"\x01\x02encrypted";
        if let Err(error) = write_decrypt_request(&mut stream, directory, payload) {
            panic!("write failed: {error}");
        }
        let bytes = stream.get_ref();
        assert_eq!(&bytes[0..4], &MAGIC.to_le_bytes());
        assert_eq!(&bytes[4..8], &CMD_DECRYPT.to_le_bytes());
        let dir_len = i32::from_le_bytes([bytes[8], bytes[9], bytes[10], bytes[11]]);
        assert_eq!(dir_len as usize, directory.len());
        let dir_end = 12 + dir_len as usize;
        assert_eq!(&bytes[12..dir_end], directory.as_bytes());
        let payload_len = i32::from_le_bytes([
            bytes[dir_end],
            bytes[dir_end + 1],
            bytes[dir_end + 2],
            bytes[dir_end + 3],
        ]);
        assert_eq!(payload_len as usize, payload.len());
        assert_eq!(&bytes[dir_end + 4..], payload);

        stream.set_position(0);
        let request = match try_read_request(&mut stream) {
            Ok(Some(request)) => request,
            Ok(None) => panic!("expected request"),
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(request.command, CMD_DECRYPT);
        assert_eq!(request.directory, directory);
        assert_eq!(request.payload, payload);
    }

    #[test]
    fn decrypt_request_empty_directory_and_payload_roundtrip() {
        let mut stream = Cursor::new(Vec::new());
        assert!(write_decrypt_request(&mut stream, "", &[]).is_ok());
        stream.set_position(0);
        let request = try_read_request(&mut stream)
            .map_err(|e| e.to_string())
            .ok()
            .flatten();
        let Some(request) = request else {
            panic!("expected request");
        };
        assert_eq!(request.directory, "");
        assert!(request.payload.is_empty());
    }

    #[test]
    fn quit_request_wire_layout_and_roundtrip() {
        let mut stream = Cursor::new(Vec::new());
        assert!(write_quit_request(&mut stream).is_ok());
        assert_eq!(
            stream.get_ref(),
            &[
                MAGIC.to_le_bytes()[0],
                MAGIC.to_le_bytes()[1],
                MAGIC.to_le_bytes()[2],
                MAGIC.to_le_bytes()[3],
                2,
                0,
                0,
                0
            ]
        );
        stream.set_position(0);
        let request = match try_read_request(&mut stream) {
            Ok(Some(request)) => request,
            Ok(None) => panic!("expected quit"),
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(request.command, CMD_QUIT);
        assert_eq!(request.directory, "");
        assert!(request.payload.is_empty());
    }

    #[test]
    fn response_roundtrip_and_wire_layout() {
        let mut stream = Cursor::new(Vec::new());
        let detail = "decrypt(flag) ok=True len=12";
        let plaintext = b"{\"ok\":true}";
        if let Err(error) = write_response(&mut stream, STATUS_OK, detail, plaintext) {
            panic!("write failed: {error}");
        }
        let bytes = stream.get_ref();
        assert_eq!(&bytes[0..4], &MAGIC.to_le_bytes());
        assert_eq!(bytes[4], STATUS_OK);
        let detail_len = i32::from_le_bytes([bytes[5], bytes[6], bytes[7], bytes[8]]);
        assert_eq!(detail_len as usize, detail.len());
        assert_eq!(&bytes[9..9 + detail_len as usize], detail.as_bytes());

        stream.set_position(0);
        let response = match read_response(&mut stream) {
            Ok(response) => response,
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(response.status, STATUS_OK);
        assert_eq!(response.detail, detail);
        assert_eq!(response.plaintext, plaintext);
    }

    #[test]
    fn response_empty_detail_and_plaintext_roundtrip() {
        let mut stream = Cursor::new(Vec::new());
        assert!(write_response(&mut stream, STATUS_FAILED, "", &[]).is_ok());
        stream.set_position(0);
        let response = match read_response(&mut stream) {
            Ok(response) => response,
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(response.status, STATUS_FAILED);
        assert_eq!(response.detail, "");
        assert!(response.plaintext.is_empty());
    }

    #[test]
    fn response_truncates_detail_to_64k() {
        let mut stream = Cursor::new(Vec::new());
        let detail = "a".repeat(70_000);
        assert!(write_response(&mut stream, STATUS_EXCEPTION, &detail, &[]).is_ok());
        stream.set_position(0);
        let response = match read_response(&mut stream) {
            Ok(response) => response,
            Err(error) => panic!("read failed: {error}"),
        };
        assert_eq!(response.detail.len(), MAX_TEXT_BYTES as usize);
        assert!(response.detail.bytes().all(|b| b == b'a'));
    }

    #[test]
    fn decrypt_request_rejects_oversized_directory() {
        let mut stream = Cursor::new(Vec::new());
        let directory = "a".repeat((MAX_TEXT_BYTES + 1) as usize);
        let error = write_decrypt_request(&mut stream, &directory, &[]);
        let text = decode_error_text(match error {
            Err(error) => error,
            Ok(()) => panic!("expected error"),
        });
        assert_eq!(text, "剪映组件路径过长。");
    }

    #[test]
    fn try_read_request_rejects_bad_frames() {
        let mut bad_magic = Cursor::new(vec![0u8; 8]);
        let text = decode_error_text(
            try_read_request(&mut bad_magic)
                .err()
                .unwrap_or(ProtocolError::Io(io::Error::other("none"))),
        );
        assert_eq!(text, "解密协议魔数不匹配。");

        let mut unknown = Cursor::new(Vec::new());
        unknown.get_mut().extend_from_slice(&MAGIC.to_le_bytes());
        unknown.get_mut().extend_from_slice(&7i32.to_le_bytes());
        let text = decode_error_text(match try_read_request(&mut unknown) {
            Err(error) => error,
            _ => panic!("expected unknown command"),
        });
        assert_eq!(text, "未知解密指令：7");

        let mut partial = Cursor::new(vec![MAGIC.to_le_bytes()[0], 2, 3]);
        let text = decode_error_text(match try_read_request(&mut partial) {
            Err(error) => error,
            _ => panic!("expected partial header"),
        });
        assert_eq!(text, "解密请求帧头不完整。");

        let mut empty = Cursor::new(Vec::new());
        assert!(matches!(try_read_request(&mut empty), Ok(None)));

        let mut truncated = Cursor::new(Vec::new());
        truncated.get_mut().extend_from_slice(&MAGIC.to_le_bytes());
        truncated
            .get_mut()
            .extend_from_slice(&CMD_DECRYPT.to_le_bytes());
        truncated.get_mut().extend_from_slice(&10i32.to_le_bytes());
        truncated.get_mut().extend_from_slice(b"abc");
        let text = decode_error_text(match try_read_request(&mut truncated) {
            Err(error) => error,
            _ => panic!("expected eof"),
        });
        assert_eq!(text, "解密子进程管道提前关闭。");
    }

    #[test]
    fn try_read_request_rejects_invalid_lengths() {
        let build = |dir_len: i32, payload_len: i32| {
            let mut bytes = Vec::new();
            bytes.extend_from_slice(&MAGIC.to_le_bytes());
            bytes.extend_from_slice(&CMD_DECRYPT.to_le_bytes());
            bytes.extend_from_slice(&dir_len.to_le_bytes());
            if dir_len > 0 && dir_len <= MAX_TEXT_BYTES {
                bytes.extend(std::iter::repeat_n(b'a', dir_len as usize));
            }
            bytes.extend_from_slice(&payload_len.to_le_bytes());
            Cursor::new(bytes)
        };

        let mut bad_dir_len = build(-1, 0);
        let text = decode_error_text(match try_read_request(&mut bad_dir_len) {
            Err(error) => error,
            _ => panic!("expected bad dir len"),
        });
        assert_eq!(text, "组件目录长度非法。");

        let mut too_long_dir = build(MAX_TEXT_BYTES + 1, 0);
        let text = decode_error_text(match try_read_request(&mut too_long_dir) {
            Err(error) => error,
            _ => panic!("expected bad dir len"),
        });
        assert_eq!(text, "组件目录长度非法。");

        let mut bad_payload_len = build(0, -1);
        let text = decode_error_text(match try_read_request(&mut bad_payload_len) {
            Err(error) => error,
            _ => panic!("expected bad payload len"),
        });
        assert_eq!(text, "密文长度超出协议上限。");

        let mut too_long_payload = build(0, MAX_PAYLOAD_BYTES + 1);
        let text = decode_error_text(match try_read_request(&mut too_long_payload) {
            Err(error) => error,
            _ => panic!("expected bad payload len"),
        });
        assert_eq!(text, "密文长度超出协议上限。");
    }

    #[test]
    fn read_response_rejects_bad_frames() {
        let mut bad_magic = Cursor::new(vec![0u8; 20]);
        let text = decode_error_text(match read_response(&mut bad_magic) {
            Err(error) => error,
            _ => panic!("expected bad magic"),
        });
        assert_eq!(text, "解密响应魔数不匹配。");

        let mut bad_detail_len = Cursor::new(Vec::new());
        bad_detail_len
            .get_mut()
            .extend_from_slice(&MAGIC.to_le_bytes());
        bad_detail_len.get_mut().push(STATUS_OK);
        bad_detail_len
            .get_mut()
            .extend_from_slice(&(-1i32).to_le_bytes());
        let text = decode_error_text(match read_response(&mut bad_detail_len) {
            Err(error) => error,
            _ => panic!("expected bad detail len"),
        });
        assert_eq!(text, "响应诊断文本长度非法。");

        let mut bad_plain_len = Cursor::new(Vec::new());
        bad_plain_len
            .get_mut()
            .extend_from_slice(&MAGIC.to_le_bytes());
        bad_plain_len.get_mut().push(STATUS_OK);
        bad_plain_len
            .get_mut()
            .extend_from_slice(&0i32.to_le_bytes());
        bad_plain_len
            .get_mut()
            .extend_from_slice(&(MAX_PAYLOAD_BYTES + 1).to_le_bytes());
        let text = decode_error_text(match read_response(&mut bad_plain_len) {
            Err(error) => error,
            _ => panic!("expected bad plain len"),
        });
        assert_eq!(text, "响应明文长度超出协议上限。");
    }
}
