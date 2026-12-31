use std::path::Path;
use std::sync::Mutex;

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct RemovableDriveInfo {
    pub root: String,
    pub label: String,
    pub total_bytes: u64,
    pub free_bytes: u64,
    pub volume_identity: String,
}

impl RemovableDriveInfo {
    pub fn used_bytes(&self) -> u64 {
        self.total_bytes.saturating_sub(self.free_bytes)
    }

    pub fn used_ratio(&self) -> f32 {
        if self.total_bytes == 0 {
            0.0
        } else {
            (self.used_bytes() as f64 / self.total_bytes as f64).clamp(0.0, 1.0) as f32
        }
    }
}

/// 可移动存储卡与磁盘几何探针（严格遵守不枚举源卡目录的不变式）。
pub trait DriveProvider: Send + Sync {
    fn list_removable_drives(&self) -> Vec<RemovableDriveInfo>;
    fn available_free_bytes(&self, path: &Path) -> Option<u64>;
    /// 返回可用字节与卷总容量，供 MCP 收卡状态查询。
    fn disk_space(&self, path: &Path) -> Option<(u64, u64)> {
        self.list_removable_drives()
            .into_iter()
            .find(|drive| path.starts_with(&drive.root))
            .map(|drive| (drive.free_bytes, drive.total_bytes))
    }
    fn volume_identity(&self, root: &str) -> Option<String>;
    fn disk_seek_penalty(&self, path: &Path) -> Option<bool>;
}

#[derive(Default)]
pub struct FakeDriveProvider {
    pub drives: Mutex<Vec<RemovableDriveInfo>>,
    pub free_bytes: Mutex<Option<u64>>,
    pub seek_penalty: Mutex<Option<bool>>,
}

impl FakeDriveProvider {
    pub fn set_drives(&self, drives: Vec<RemovableDriveInfo>) {
        if let Ok(mut g) = self.drives.lock() {
            *g = drives;
        }
    }
}

impl DriveProvider for FakeDriveProvider {
    fn list_removable_drives(&self) -> Vec<RemovableDriveInfo> {
        self.drives.lock().map(|g| g.clone()).unwrap_or_default()
    }

    fn available_free_bytes(&self, _path: &Path) -> Option<u64> {
        self.free_bytes
            .lock()
            .ok()
            .and_then(|g| *g)
            .or(Some(512 * 1024 * 1024 * 1024))
    }

    fn volume_identity(&self, root: &str) -> Option<String> {
        self.drives.lock().ok().and_then(|g| {
            g.iter()
                .find(|d| d.root.eq_ignore_ascii_case(root))
                .map(|d| d.volume_identity.clone())
        })
    }

    fn disk_seek_penalty(&self, _path: &Path) -> Option<bool> {
        self.seek_penalty
            .lock()
            .ok()
            .and_then(|g| *g)
            .or(Some(false))
    }
}

#[cfg(windows)]
pub struct Win32DriveProvider;

#[cfg(windows)]
impl Win32DriveProvider {
    fn query_volume_identity(root: &str) -> Option<String> {
        use windows::Win32::Storage::FileSystem::{
            GetVolumeInformationW, GetVolumeNameForVolumeMountPointW,
        };
        use windows::core::{HSTRING, PCWSTR};

        let norm = if root.ends_with('\\') {
            root.to_string()
        } else {
            format!("{root}\\")
        };
        let root_w = HSTRING::from(norm.as_str());
        let mut vol_guid = [0u16; 128];
        let mut serial: u32 = 0;
        unsafe {
            let guid_ok =
                GetVolumeNameForVolumeMountPointW(PCWSTR(root_w.as_ptr()), &mut vol_guid).is_ok();
            let info_ok = GetVolumeInformationW(
                PCWSTR(root_w.as_ptr()),
                None,
                Some(&mut serial),
                None,
                None,
                None,
            )
            .is_ok();
            if !guid_ok && !info_ok {
                return None;
            }
            let end = vol_guid
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(vol_guid.len());
            let guid_str = String::from_utf16_lossy(&vol_guid[..end]);
            Some(format!("{guid_str}|{serial:08X}"))
        }
    }
}

#[cfg(windows)]
impl DriveProvider for Win32DriveProvider {
    fn list_removable_drives(&self) -> Vec<RemovableDriveInfo> {
        use windows::Win32::Storage::FileSystem::{
            GetDiskFreeSpaceExW, GetDriveTypeW, GetLogicalDriveStringsW, GetVolumeInformationW,
        };
        use windows::core::{HSTRING, PCWSTR};

        const DRIVE_REMOVABLE: u32 = 2;
        let mut buf = [0u16; 512];
        let len = unsafe { GetLogicalDriveStringsW(Some(&mut buf)) } as usize;
        if len == 0 || len > buf.len() {
            return Vec::new();
        }

        let mut drives = Vec::new();
        for slice in buf[..len].split(|&c| c == 0) {
            if slice.is_empty() {
                continue;
            }
            let root = String::from_utf16_lossy(slice);
            let root_w = HSTRING::from(root.as_str());
            let kind = unsafe { GetDriveTypeW(PCWSTR(root_w.as_ptr())) };
            if kind != DRIVE_REMOVABLE {
                continue;
            }
            let mut label_buf = [0u16; 128];
            let mut serial: u32 = 0;
            let info_ok = unsafe {
                GetVolumeInformationW(
                    PCWSTR(root_w.as_ptr()),
                    Some(&mut label_buf),
                    Some(&mut serial),
                    None,
                    None,
                    None,
                )
                .is_ok()
            };
            if !info_ok {
                continue;
            }
            let label_end = label_buf
                .iter()
                .position(|&c| c == 0)
                .unwrap_or(label_buf.len());
            let label = String::from_utf16_lossy(&label_buf[..label_end]);

            let mut avail: u64 = 0;
            let mut total: u64 = 0;
            let mut free: u64 = 0;
            let _ = unsafe {
                GetDiskFreeSpaceExW(
                    PCWSTR(root_w.as_ptr()),
                    Some(&mut avail),
                    Some(&mut total),
                    Some(&mut free),
                )
            };
            let identity = Self::query_volume_identity(&root)
                .unwrap_or_else(|| format!("{root}|{serial:08X}"));
            drives.push(RemovableDriveInfo {
                root,
                label,
                total_bytes: total,
                free_bytes: avail,
                volume_identity: identity,
            });
        }
        drives
    }

    fn available_free_bytes(&self, path: &Path) -> Option<u64> {
        self.disk_space(path).map(|(free, _)| free)
    }

    fn disk_space(&self, path: &Path) -> Option<(u64, u64)> {
        use windows::Win32::Storage::FileSystem::GetDiskFreeSpaceExW;
        use windows::core::{HSTRING, PCWSTR};

        // 向上找到已存在的最近目录或盘符根
        let mut probe = path.to_path_buf();
        while !probe.exists() {
            if let Some(p) = probe.parent() {
                probe = p.to_path_buf();
            } else {
                break;
            }
        }
        let target = probe.to_string_lossy().into_owned();
        let w = HSTRING::from(target.as_str());
        let mut avail: u64 = 0;
        let mut total = 0;
        let ok = unsafe {
            GetDiskFreeSpaceExW(PCWSTR(w.as_ptr()), Some(&mut avail), Some(&mut total), None)
                .is_ok()
        };
        ok.then_some((avail, total))
    }

    fn volume_identity(&self, root: &str) -> Option<String> {
        Self::query_volume_identity(root)
    }

    fn disk_seek_penalty(&self, path: &Path) -> Option<bool> {
        use windows::Win32::Foundation::CloseHandle;
        use windows::Win32::Storage::FileSystem::{
            CreateFileW, FILE_FLAGS_AND_ATTRIBUTES, FILE_SHARE_DELETE, FILE_SHARE_READ,
            FILE_SHARE_WRITE, OPEN_EXISTING,
        };
        use windows::Win32::System::IO::DeviceIoControl;
        use windows::core::{HSTRING, PCWSTR};

        let s = path.to_string_lossy();
        let bytes = s.as_bytes();
        if bytes.len() < 2 || bytes[1] != b':' || !bytes[0].is_ascii_alphabetic() {
            return None;
        }
        let drive_letter = bytes[0] as char;
        let dev_path = HSTRING::from(format!("\\\\.\\{drive_letter}:"));

        #[repr(C)]
        struct StoragePropertyQuery {
            property_id: u32,
            query_type: u32,
            additional_parameters: [u8; 4],
        }
        #[repr(C)]
        struct SeekPenaltyDescriptor {
            version: u32,
            size: u32,
            incurs_seek_penalty: u8,
            _pad: [u8; 3],
        }

        const IOCTL_STORAGE_QUERY_PROPERTY: u32 = 0x002D_1400;
        unsafe {
            let handle = CreateFileW(
                PCWSTR(dev_path.as_ptr()),
                0,
                FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
                None,
                OPEN_EXISTING,
                FILE_FLAGS_AND_ATTRIBUTES(0),
                None,
            )
            .ok()?;
            let query = StoragePropertyQuery {
                property_id: 7, // StorageDeviceSeekPenaltyProperty
                query_type: 0,
                additional_parameters: [0; 4],
            };
            let mut out = SeekPenaltyDescriptor {
                version: 0,
                size: 0,
                incurs_seek_penalty: 0,
                _pad: [0; 3],
            };
            let mut returned: u32 = 0;
            let ok = DeviceIoControl(
                handle,
                IOCTL_STORAGE_QUERY_PROPERTY,
                Some((&query as *const StoragePropertyQuery).cast()),
                std::mem::size_of::<StoragePropertyQuery>() as u32,
                Some((&mut out as *mut SeekPenaltyDescriptor).cast()),
                std::mem::size_of::<SeekPenaltyDescriptor>() as u32,
                Some(&mut returned),
                None,
            )
            .is_ok();
            let _ = CloseHandle(handle);
            if ok && returned >= 9 {
                Some(out.incurs_seek_penalty != 0)
            } else {
                None
            }
        }
    }
}
