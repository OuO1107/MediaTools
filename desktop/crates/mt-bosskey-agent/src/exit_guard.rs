use std::sync::Arc;
use std::sync::atomic::{AtomicBool, Ordering};

use windows::Win32::Foundation::{HINSTANCE, HWND, LPARAM, LRESULT, WPARAM};
use windows::Win32::System::Diagnostics::Debug::OutputDebugStringW;
use windows::Win32::System::LibraryLoader::GetModuleHandleW;
use windows::Win32::UI::WindowsAndMessaging::{
    CREATESTRUCTW, CreateWindowExW, DefWindowProcW, DestroyWindow, GWLP_USERDATA,
    GetWindowLongPtrW, HICON, RegisterClassExW, SetWindowLongPtrW, UnregisterClassW,
    WINDOW_EX_STYLE, WINDOW_STYLE, WNDCLASS_STYLES, WNDCLASSEXW,
};
use windows::core::PCWSTR;

use crate::error::AppError;
use crate::winutil::{last_error_code, pcwstr, to_wide};

struct ExitGuardContext {
    restore: Box<dyn FnMut() -> Result<(), AppError>>,
    recovering: bool,
    ending: Arc<AtomicBool>,
}

unsafe extern "system" fn exit_guard_proc(
    hwnd: HWND,
    message: u32,
    wparam: WPARAM,
    lparam: LPARAM,
) -> LRESULT {
    if message == 0x0081 {
        // WM_NCCREATE
        let create = unsafe { &*(lparam.0 as *const CREATESTRUCTW) };
        unsafe {
            SetWindowLongPtrW(hwnd, GWLP_USERDATA, create.lpCreateParams as isize);
        }
        return unsafe { DefWindowProcW(hwnd, message, wparam, lparam) };
    }
    let pointer = unsafe { GetWindowLongPtrW(hwnd, GWLP_USERDATA) } as *mut ExitGuardContext;
    if pointer.is_null() {
        return unsafe { DefWindowProcW(hwnd, message, wparam, lparam) };
    }
    let context = unsafe { &mut *pointer };
    let query = message == 0x0011; // WM_QUERYENDSESSION
    let ending = (message == 0x0016 && wparam.0 != 0) || message == 0x0010; // WM_ENDSESSION / WM_DESTROY
    if (query || ending) && !context.recovering {
        context.recovering = true;
        if let Err(error) = (context.restore)() {
            let text = format!("老板键退出恢复失败：0x{:08X}", error.hresult);
            let wide = to_wide(&text);
            unsafe {
                OutputDebugStringW(pcwstr(&wide));
            }
        }
        context.recovering = false;
    }
    if ending {
        context.ending.store(true, Ordering::SeqCst);
    }
    if query {
        LRESULT(1)
    } else {
        unsafe { DefWindowProcW(hwnd, message, wparam, lparam) }
    }
}

pub struct ExitGuard {
    handle: HWND,
    class_name: String,
    instance: HINSTANCE,
    _context: Option<Box<ExitGuardContext>>,
    ending: Arc<AtomicBool>,
}

impl ExitGuard {
    pub fn new(restore: Box<dyn FnMut() -> Result<(), AppError>>) -> Result<Self, AppError> {
        let class_name = format!("MediaTools.BossKey.Exit.{}", uuid::Uuid::new_v4().simple());
        let wide_class = to_wide(&class_name);
        let wide_title = to_wide("老板键退出保护");
        let module = unsafe { GetModuleHandleW(None) }.map_err(|e| AppError::windows(&e, None))?;
        let instance = HINSTANCE(module.0);
        let ending = Arc::new(AtomicBool::new(false));
        let mut context = Box::new(ExitGuardContext {
            restore,
            recovering: false,
            ending: ending.clone(),
        });
        let context_pointer = &mut *context as *mut ExitGuardContext as *const core::ffi::c_void;
        let definition = WNDCLASSEXW {
            cbSize: std::mem::size_of::<WNDCLASSEXW>() as u32,
            style: WNDCLASS_STYLES(0),
            lpfnWndProc: Some(exit_guard_proc),
            cbClsExtra: 0,
            cbWndExtra: 0,
            hInstance: instance,
            hIcon: HICON::default(),
            hCursor: windows::Win32::UI::WindowsAndMessaging::HCURSOR::default(),
            hbrBackground: windows::Win32::Graphics::Gdi::HBRUSH::default(),
            lpszMenuName: PCWSTR::null(),
            lpszClassName: PCWSTR(wide_class.as_ptr()),
            hIconSm: HICON::default(),
        };
        let atom = unsafe { RegisterClassExW(&definition) };
        if atom == 0 {
            let code = last_error_code();
            return Err(AppError::win32(code, "注册老板键退出保护窗口类失败。"));
        }
        let handle = match unsafe {
            CreateWindowExW(
                WINDOW_EX_STYLE(0),
                PCWSTR(wide_class.as_ptr()),
                PCWSTR(wide_title.as_ptr()),
                WINDOW_STYLE(0),
                0,
                0,
                0,
                0,
                None,
                None,
                Some(instance),
                Some(context_pointer),
            )
        } {
            Ok(handle) => handle,
            Err(error) => {
                unsafe {
                    let _ = UnregisterClassW(PCWSTR(wide_class.as_ptr()), Some(instance));
                }
                return Err(AppError::windows(&error, None));
            }
        };
        Ok(Self {
            handle,
            class_name,
            instance,
            _context: Some(context),
            ending,
        })
    }

    pub fn ending(&self) -> bool {
        self.ending.load(Ordering::SeqCst)
    }

    pub fn ending_flag(&self) -> Arc<AtomicBool> {
        self.ending.clone()
    }
}

impl Drop for ExitGuard {
    fn drop(&mut self) {
        if !self.handle.0.is_null() {
            unsafe {
                let _ = DestroyWindow(self.handle);
            }
            self.handle = HWND::default();
            let wide = to_wide(&self.class_name);
            unsafe {
                let _ = UnregisterClassW(PCWSTR(wide.as_ptr()), Some(self.instance));
            }
        }
        // Context stays alive until after DestroyWindow so WM_DESTROY can restore.
        self._context = None;
    }
}
