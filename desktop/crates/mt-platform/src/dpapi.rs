/// Windows DPAPI 当前用户数据保护（兼容 `ParserAuthStore` 熵 `"MediaTools.AssetParser.Auth.v1"`）。
pub trait DpapiStore: Send + Sync {
    fn protect(&self, plain: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String>;
    fn unprotect(&self, cipher: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String>;
}

pub struct FakeDpapiStore;

impl DpapiStore for FakeDpapiStore {
    fn protect(&self, plain: &[u8], _entropy: &[u8]) -> Result<Vec<u8>, String> {
        Ok(plain.to_vec())
    }

    fn unprotect(&self, cipher: &[u8], _entropy: &[u8]) -> Result<Vec<u8>, String> {
        Ok(cipher.to_vec())
    }
}

#[cfg(windows)]
pub struct Win32DpapiStore;

#[cfg(windows)]
impl DpapiStore for Win32DpapiStore {
    fn protect(&self, plain: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
        use windows::Win32::Foundation::{HLOCAL, LocalFree};
        use windows::Win32::Security::Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptProtectData,
        };

        let in_blob = CRYPT_INTEGER_BLOB {
            cbData: plain.len() as u32,
            pbData: plain.as_ptr().cast_mut(),
        };
        let ent_blob = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_ptr().cast_mut(),
        };
        let mut out_blob = CRYPT_INTEGER_BLOB::default();
        let res = unsafe {
            CryptProtectData(
                &in_blob,
                None,
                Some(&ent_blob),
                None,
                None,
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out_blob,
            )
        };
        res.map_err(|e| format!("DPAPI 加密失败：{e}"))?;
        let bytes =
            unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) }
                .to_vec();
        unsafe {
            let _ = LocalFree(Some(HLOCAL(out_blob.pbData.cast())));
        }
        Ok(bytes)
    }

    fn unprotect(&self, cipher: &[u8], entropy: &[u8]) -> Result<Vec<u8>, String> {
        use windows::Win32::Foundation::{HLOCAL, LocalFree};
        use windows::Win32::Security::Cryptography::{
            CRYPT_INTEGER_BLOB, CRYPTPROTECT_UI_FORBIDDEN, CryptUnprotectData,
        };

        let in_blob = CRYPT_INTEGER_BLOB {
            cbData: cipher.len() as u32,
            pbData: cipher.as_ptr().cast_mut(),
        };
        let ent_blob = CRYPT_INTEGER_BLOB {
            cbData: entropy.len() as u32,
            pbData: entropy.as_ptr().cast_mut(),
        };
        let mut out_blob = CRYPT_INTEGER_BLOB::default();
        let res = unsafe {
            CryptUnprotectData(
                &in_blob,
                None,
                Some(&ent_blob),
                None,
                None,
                CRYPTPROTECT_UI_FORBIDDEN,
                &mut out_blob,
            )
        };
        res.map_err(|e| format!("DPAPI 解密失败：{e}"))?;
        let bytes =
            unsafe { std::slice::from_raw_parts(out_blob.pbData, out_blob.cbData as usize) }
                .to_vec();
        unsafe {
            let _ = LocalFree(Some(HLOCAL(out_blob.pbData.cast())));
        }
        Ok(bytes)
    }
}
