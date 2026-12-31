use mt_backend::{Backend, BackendExt as _, CallControl, CancelToken};
use mt_contract::lut::{
    LutCubeBuiltInBuild, LutCubeBuiltInBuildRequest, LutCubeBuiltInEnsure,
    LutCubeBuiltInEnsureRequest, LutCubeDirCacheLoad, LutCubeDirCacheLoadRequest,
    LutCubeDirCacheSave, LutCubeDirCacheSaveRequest, LutCubeDropPlan, LutCubeDropPlanRequest,
    LutCubeDropPlanResponse, LutCubeFrameExtract, LutCubeFrameExtractRequest, LutCubeLoad,
    LutCubeLoadRequest, LutCubeMapperMap, LutCubeMapperMapRequest, LutCubePathRequest,
    LutCubeResampleRequest, LutCubeResamplerResample, LutCubeResamplerVerify,
    LutCubeResamplerWriteCube, LutCubeSizingResolve, LutCubeSizingResolveRequest,
    LutCubeSplitSuggestedFilename, LutCubeSplitTitle, LutCubeSplitTitleRequest,
    LutCubeSuggestedFilenameRequest, LutCubeTryReadGridSize, LutCubeVerifyRequest,
    LutCubeWriteCubeRequest, LutDirCacheEntry, PlayerClose, PlayerMpvOpen, PlayerMpvOpenRequest,
    PlayerMpvPause, PlayerMpvPauseRequest, PlayerMpvPosition, PlayerMpvProbe,
    PlayerMpvProbeRequest, PlayerMpvProperty, PlayerMpvPropertyRequest, PlayerMpvRender,
    PlayerMpvRenderRequest, PlayerMpvSeek, PlayerMpvSeekRequest, PlayerMpvWait,
    PlayerMpvWaitRequest, PlayerSessionRequest, PlayerVideoProbe, PlayerVideoProbeRequest,
    PlayerVideoProbeResponse,
};
use mt_platform::D3D11LutRenderer;
use sha2::{Digest, Sha256};
use std::num::NonZeroU64;
use std::path::Path;
use std::sync::{Arc, Mutex};
use std::time::Instant;

pub const BUILTIN_SLOG3_REC709: &str = "sony-slog3-rec709";
pub const BUILTIN_SLOG3_LC709: &str = "sony-slog3-lc709";

#[derive(Debug, Clone)]
pub struct CubeLutData {
    pub id: String,
    pub path: String,
    pub size: usize,
    pub title: String,
    pub domain_min: [f32; 3],
    pub domain_max: [f32; 3],
    pub values_f32: Vec<f32>,
    pub values_f64: Option<Vec<f64>>,
    pub key_hash: u64,
    pub is_builtin: bool,
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct LutPreviewParams {
    pub mode: String, // "color" | "light" | "original" | "rebuild"
    pub color_strength: i32,
    pub light_strength: i32,
    pub protect: i32,
    pub slog_conservative: bool,
    pub slog3_base: bool,
}

impl Default for LutPreviewParams {
    fn default() -> Self {
        Self {
            mode: "color".to_string(),
            color_strength: 100,
            light_strength: 100,
            protect: 0,
            slog_conservative: false,
            slog3_base: false,
        }
    }
}

#[derive(Debug, Clone)]
pub struct DeltaScopeStats {
    pub delta_luma_pct: f32,
    pub delta_chroma_pct: f32,
    pub summary: String,
}

#[derive(Debug, Clone)]
pub struct RenderedLutFrame {
    pub width: u32,
    pub height: u32,
    pub original_bgra: Vec<u8>,
    pub preview_bgra: Option<Vec<u8>>,
    pub backend_label: String,
    pub fallback_reason: Option<String>,
    pub elapsed_ms: f64,
    pub scope: Option<DeltaScopeStats>,
}

#[derive(Debug, Clone)]
pub struct LutDirectoryEntry {
    pub path: String,
    pub name: String,
    pub grid_size: usize,
    pub is_builtin: bool,
}

/// 精简无依赖标准 Base64 解码器（兼容 `lutcube.*` 返回的 f32/f64 小端序列）。
pub fn decode_base64(input: &str) -> Result<Vec<u8>, String> {
    fn val(b: u8) -> Option<u8> {
        match b {
            b'A'..=b'Z' => Some(b - b'A'),
            b'a'..=b'z' => Some(b - b'a' + 26),
            b'0'..=b'9' => Some(b - b'0' + 52),
            b'+' => Some(62),
            b'/' => Some(63),
            _ => None,
        }
    }
    let clean: Vec<u8> = input.bytes().filter(|b| !b.is_ascii_whitespace()).collect();
    if !clean.len().is_multiple_of(4) {
        return Err("Base64 长度无效".to_string());
    }
    let mut out = Vec::with_capacity((clean.len() / 4) * 3);
    for chunk in clean.as_chunks::<4>().0 {
        let a = val(chunk[0]).ok_or_else(|| "Base64 字符无效".to_string())?;
        let b = val(chunk[1]).ok_or_else(|| "Base64 字符无效".to_string())?;
        out.push((a << 2) | (b >> 4));
        if chunk[2] != b'=' {
            let c = val(chunk[2]).ok_or_else(|| "Base64 字符无效".to_string())?;
            out.push((b << 4) | (c >> 2));
            if chunk[3] != b'=' {
                let d = val(chunk[3]).ok_or_else(|| "Base64 字符无效".to_string())?;
                out.push((c << 6) | d);
            }
        }
    }
    Ok(out)
}

fn bytes_to_f32_vec(bytes: &[u8]) -> Result<Vec<f32>, String> {
    if !bytes.len().is_multiple_of(4) {
        return Err("LUT f32 字节长度未对齐".to_string());
    }
    Ok(bytes
        .as_chunks::<4>()
        .0
        .iter()
        .map(|c| f32::from_le_bytes([c[0], c[1], c[2], c[3]]))
        .collect())
}

fn bytes_to_f64_vec(bytes: &[u8]) -> Result<Vec<f64>, String> {
    if !bytes.len().is_multiple_of(8) {
        return Err("LUT f64 字节长度未对齐".to_string());
    }
    Ok(bytes
        .as_chunks::<8>()
        .0
        .iter()
        .map(|c| f64::from_le_bytes([c[0], c[1], c[2], c[3], c[4], c[5], c[6], c[7]]))
        .collect())
}

fn f32_slice_to_le_bytes(values: &[f32]) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(values.len() * 4);
    for &v in values {
        bytes.extend_from_slice(&v.to_le_bytes());
    }
    bytes
}

fn f64_slice_to_le_bytes(values: &[f64]) -> Vec<u8> {
    let mut bytes = Vec::with_capacity(values.len() * 8);
    for &v in values {
        bytes.extend_from_slice(&v.to_le_bytes());
    }
    bytes
}

fn hash_lut_values(size: usize, values: &[f32]) -> u64 {
    let mut hasher = Sha256::new();
    hasher.update((size as u64).to_le_bytes());
    for &v in values.iter().step_by((values.len() / 512).max(1)) {
        hasher.update(v.to_le_bytes());
    }
    hasher.update((values.len() as u64).to_le_bytes());
    let digest = hasher.finalize();
    u64::from_le_bytes([
        digest[0], digest[1], digest[2], digest[3], digest[4], digest[5], digest[6], digest[7],
    ])
}

/// 将直通 RGBA8 转为 GPUI `RenderImage` 所需预乘 BGRA8。
pub fn rgba_to_premul_bgra(rgba: &[u8], out: &mut [u8]) {
    for (src, dst) in rgba
        .as_chunks::<4>()
        .0
        .iter()
        .zip(out.as_chunks_mut::<4>().0.iter_mut())
    {
        let r = src[0];
        let g = src[1];
        let b = src[2];
        let a = src[3];
        if a == 255 {
            dst[0] = b;
            dst[1] = g;
            dst[2] = r;
            dst[3] = 255;
        } else {
            let af = a as u16;
            dst[0] = ((b as u16 * af + 127) / 255) as u8;
            dst[1] = ((g as u16 * af + 127) / 255) as u8;
            dst[2] = ((r as u16 * af + 127) / 255) as u8;
            dst[3] = a;
        }
    }
}

/// 计算当前帧分离实测（对齐 `LutSplitPage.UpdateDeltaScope`：~1200 点采样 BT.709 ΔY% / ΔC%）。
pub fn compute_delta_scope(original_bgra: &[u8], preview_bgra: &[u8]) -> Option<DeltaScopeStats> {
    let pixel_count = original_bgra.len().min(preview_bgra.len()) / 4;
    if pixel_count == 0 {
        return None;
    }
    let step = (pixel_count / 1200).max(1);
    let mut sum_dy = 0.0_f64;
    let mut sum_dc = 0.0_f64;
    let mut sampled = 0usize;

    let mut idx = 0usize;
    while idx < pixel_count {
        let off = idx * 4;
        let ob = original_bgra[off] as f64 / 255.0;
        let og = original_bgra[off + 1] as f64 / 255.0;
        let or = original_bgra[off + 2] as f64 / 255.0;
        let pb = preview_bgra[off] as f64 / 255.0;
        let pg = preview_bgra[off + 1] as f64 / 255.0;
        let pr = preview_bgra[off + 2] as f64 / 255.0;

        let oy = 0.2126 * or + 0.7152 * og + 0.0722 * ob;
        let py = 0.2126 * pr + 0.7152 * pg + 0.0722 * pb;
        sum_dy += (py - oy).abs();

        let dc = ((pr - py) - (or - oy)).abs()
            + ((pg - py) - (og - oy)).abs()
            + ((pb - py) - (ob - oy)).abs();
        sum_dc += dc / 3.0;
        sampled += 1;
        idx += step;
    }
    if sampled == 0 {
        return None;
    }
    let dy_pct = ((sum_dy / sampled as f64) * 100.0) as f32;
    let dc_pct = ((sum_dc / sampled as f64) * 100.0) as f32;
    let summary = if dy_pct < 0.4 && dc_pct < 0.4 {
        "与原图基本一致".to_string()
    } else if dy_pct < 0.8 && dc_pct >= 0.8 {
        "明暗不变 · 仅调色彩".to_string()
    } else if dc_pct < 0.8 && dy_pct >= 0.8 {
        "色彩不变 · 仅调明暗".to_string()
    } else {
        "色彩与明暗联动".to_string()
    };
    Some(DeltaScopeStats {
        delta_luma_pct: dy_pct,
        delta_chroma_pct: dc_pct,
        summary,
    })
}

struct GpuState {
    renderer: Option<D3D11LutRenderer>,
    failed_reason: Option<String>,
}

pub struct LutSplitService {
    backend: Arc<dyn Backend>,
    gpu: Mutex<GpuState>,
}

impl LutSplitService {
    pub fn new(backend: Arc<dyn Backend>) -> Self {
        Self {
            backend,
            gpu: Mutex::new(GpuState {
                renderer: None,
                failed_reason: None,
            }),
        }
    }

    pub fn release_gpu_media(&self) {
        if let Ok(mut g) = self.gpu.lock() {
            if let Some(r) = g.renderer.as_mut() {
                r.release_media();
            }
            // 离页重入时允许重新尝试硬件初始化
            g.failed_reason = None;
        }
    }

    pub fn load_cube(&self, path: &str) -> Result<CubeLutData, String> {
        let resp = self
            .backend
            .call::<LutCubeLoad>(
                &LutCubeLoadRequest {
                    path: path.to_string(),
                    require_float_finite: false,
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("读取 .cube 失败：{e}"))?;
        let raw = decode_base64(&resp.values_base64)?;
        let f64s = bytes_to_f64_vec(&raw)?;
        let f32s: Vec<f32> = f64s.iter().map(|&v| v as f32).collect();
        let key_hash = hash_lut_values(resp.size, &f32s);
        let title = if resp.title.trim().is_empty() {
            Path::new(path)
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("LUT")
                .to_string()
        } else {
            resp.title
        };
        Ok(CubeLutData {
            id: path.to_string(),
            path: path.to_string(),
            size: resp.size,
            title,
            domain_min: [
                resp.domain_min[0] as f32,
                resp.domain_min[1] as f32,
                resp.domain_min[2] as f32,
            ],
            domain_max: [
                resp.domain_max[0] as f32,
                resp.domain_max[1] as f32,
                resp.domain_max[2] as f32,
            ],
            values_f32: f32s,
            values_f64: Some(f64s),
            key_hash,
            is_builtin: false,
        })
    }

    pub fn load_builtin(&self, id: &str) -> Result<CubeLutData, String> {
        let resp = self
            .backend
            .call::<LutCubeBuiltInBuild>(
                &LutCubeBuiltInBuildRequest { id: id.to_string() },
                &CallControl::new(),
            )
            .map_err(|e| format!("构造内置 LUT 失败：{e}"))?;
        let raw = decode_base64(&resp.values_base64)?;
        let f32s = bytes_to_f32_vec(&raw)?;
        let f64s: Vec<f64> = f32s.iter().map(|&v| v as f64).collect();
        let key_hash = hash_lut_values(resp.size, &f32s);
        Ok(CubeLutData {
            id: id.to_string(),
            path: format!("builtin:{id}"),
            size: resp.size,
            title: resp.title,
            domain_min: [0.0, 0.0, 0.0],
            domain_max: [1.0, 1.0, 1.0],
            values_f32: f32s,
            values_f64: Some(f64s),
            key_hash,
            is_builtin: true,
        })
    }

    pub fn ensure_builtin_file(&self, id: &str, cache_dir: &Path) -> Result<String, String> {
        let resp = self
            .backend
            .call::<LutCubeBuiltInEnsure>(
                &LutCubeBuiltInEnsureRequest {
                    id: id.to_string(),
                    cache_directory: Some(cache_dir.to_string_lossy().into_owned()),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        Ok(resp.path)
    }

    pub fn map_lut(
        &self,
        source: &CubeLutData,
        params: &LutPreviewParams,
    ) -> Result<CubeLutData, String> {
        let bin = f32_slice_to_le_bytes(&source.values_f32);
        let resp = self
            .backend
            .call_binary::<LutCubeMapperMap>(
                &LutCubeMapperMapRequest {
                    size: source.size as i64,
                    mode: params.mode.clone(),
                    color_strength: params.color_strength as i64,
                    light_strength: params.light_strength as i64,
                    protect: params.protect as i64,
                    slog_conservative: params.slog_conservative,
                },
                &bin,
                &CallControl::new(),
            )
            .map_err(|e| format!("映射分离 LUT 失败：{e}"))?;
        let raw = decode_base64(&resp.values_base64)?;
        let mapped_f32 = bytes_to_f32_vec(&raw)?;
        let key_hash = hash_lut_values(source.size, &mapped_f32);
        Ok(CubeLutData {
            id: format!("{}:mapped:{key_hash:x}", source.id),
            path: source.path.clone(),
            size: source.size,
            title: source.title.clone(),
            domain_min: source.domain_min,
            domain_max: source.domain_max,
            values_f32: mapped_f32,
            values_f64: None,
            key_hash,
            is_builtin: source.is_builtin,
        })
    }

    /// 渲染单帧：主路 D3D11 GPU LUT（与原图 BGRA 转换重叠），失败时降级 CPU 并记录真实原因。
    #[allow(clippy::too_many_arguments)]
    pub fn render_frame(
        &self,
        input_rgba: &[u8],
        width: u32,
        height: u32,
        mapped_lut: Option<&CubeLutData>,
        base_slog3_lut: Option<&CubeLutData>,
        gpu_enabled: bool,
        cancel: &CancelToken,
    ) -> Result<RenderedLutFrame, String> {
        let started = Instant::now();
        let byte_len = (width as usize)
            .saturating_mul(height as usize)
            .saturating_mul(4);
        if input_rgba.len() != byte_len || byte_len == 0 {
            return Err("输入帧字节长度与尺寸不匹配".to_string());
        }

        // 无主 LUT 且无前置 S-Log3 还原 -> 直接输出原图 BGRA
        if mapped_lut.is_none() && base_slog3_lut.is_none() {
            let mut orig = vec![0u8; byte_len];
            rgba_to_premul_bgra(input_rgba, &mut orig);
            return Ok(RenderedLutFrame {
                width,
                height,
                original_bgra: orig,
                preview_bgra: None,
                backend_label: "原图".to_string(),
                fallback_reason: None,
                elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
                scope: None,
            });
        }

        // 情况 A：有前置 S-Log3 还原，无主 LUT -> 原图=原始 S-Log3，成片=S-Log3→Rec.709
        if mapped_lut.is_none()
            && let Some(base) = base_slog3_lut
        {
            let mut orig_bgra = vec![0u8; byte_len];
            let mut prev_bgra = vec![0u8; byte_len];
            let (label, fallback) = self.apply_single_lut(
                input_rgba,
                width,
                height,
                base,
                true,
                gpu_enabled,
                cancel,
                &mut prev_bgra,
                || rgba_to_premul_bgra(input_rgba, &mut orig_bgra),
            )?;
            let scope = compute_delta_scope(&orig_bgra, &prev_bgra);
            return Ok(RenderedLutFrame {
                width,
                height,
                original_bgra: orig_bgra,
                preview_bgra: Some(prev_bgra),
                backend_label: label,
                fallback_reason: fallback,
                elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
                scope,
            });
        }

        let main_lut = mapped_lut.ok_or_else(|| "缺少主 LUT".to_string())?;

        // 若开启前置 S-Log3 还原，先做 Pass 1 (RGBA -> RGBA)
        let working_rgba: std::borrow::Cow<'_, [u8]> = if let Some(base) = base_slog3_lut {
            let mut restored = vec![0u8; byte_len];
            let _ = self.apply_single_lut(
                input_rgba,
                width,
                height,
                base,
                false,
                gpu_enabled,
                cancel,
                &mut restored,
                || {},
            )?;
            std::borrow::Cow::Owned(restored)
        } else {
            std::borrow::Cow::Borrowed(input_rgba)
        };

        let mut orig_bgra = vec![0u8; byte_len];
        let mut prev_bgra = vec![0u8; byte_len];
        let (label, fallback) = self.apply_single_lut(
            &working_rgba,
            width,
            height,
            main_lut,
            true,
            gpu_enabled,
            cancel,
            &mut prev_bgra,
            || rgba_to_premul_bgra(&working_rgba, &mut orig_bgra),
        )?;
        let scope = compute_delta_scope(&orig_bgra, &prev_bgra);
        Ok(RenderedLutFrame {
            width,
            height,
            original_bgra: orig_bgra,
            preview_bgra: Some(prev_bgra),
            backend_label: label,
            fallback_reason: fallback,
            elapsed_ms: started.elapsed().as_secs_f64() * 1000.0,
            scope,
        })
    }

    #[allow(clippy::too_many_arguments)]
    fn apply_single_lut<F>(
        &self,
        input_rgba: &[u8],
        width: u32,
        height: u32,
        lut: &CubeLutData,
        premul_bgra: bool,
        gpu_enabled: bool,
        cancel: &CancelToken,
        output: &mut [u8],
        before_map: F,
    ) -> Result<(String, Option<String>), String>
    where
        F: FnOnce(),
    {
        let mut before = Some(before_map);
        let mut fallback_reason: Option<String> = None;

        if gpu_enabled && let Ok(mut g) = self.gpu.lock() {
            if g.renderer.is_none() && g.failed_reason.is_none() {
                match D3D11LutRenderer::new() {
                    Ok(r) => g.renderer = Some(r),
                    Err(e) => g.failed_reason = Some(e),
                }
            }
            if let Some(renderer) = g.renderer.as_mut() {
                let res = renderer.render_with_overlap(
                    input_rgba,
                    width,
                    height,
                    lut.key_hash,
                    lut.size as u32,
                    &lut.values_f32,
                    lut.domain_min,
                    lut.domain_max,
                    1.0,
                    premul_bgra,
                    output,
                    || {
                        if let Some(f) = before.take() {
                            f();
                        }
                    },
                );
                match res {
                    Ok(()) => {
                        return Ok(("D3D11-GPU".to_string(), None));
                    }
                    Err(err) => {
                        g.renderer = None;
                        g.failed_reason = Some(err.clone());
                        fallback_reason = Some(err);
                    }
                }
            } else {
                fallback_reason = g.failed_reason.clone();
            }
        }

        // 若 GPU 不可用或出错，先补跑原图转换，再安全回退至 CPU DLL
        if let Some(f) = before.take() {
            f();
        }
        output.copy_from_slice(input_rgba);
        let domain = [
            lut.domain_min[0],
            lut.domain_min[1],
            lut.domain_min[2],
            lut.domain_max[0],
            lut.domain_max[1],
            lut.domain_max[2],
        ];
        let flags = if premul_bgra { 1 } else { 0 };
        self.backend
            .render_lut_rgba_cpu(
                output,
                &lut.values_f32,
                lut.size as u32,
                domain,
                1.0,
                flags,
                cancel,
            )
            .map_err(|e| format!("CPU 回退 LUT 渲染失败：{e}"))?;
        let label = if gpu_enabled {
            "CPU 回退".to_string()
        } else {
            "CPU".to_string()
        };
        Ok((label, fallback_reason))
    }

    /// 供像素级对照验证直接调用 CPU 通道（禁止用作主路）。
    pub fn render_cpu_reference(
        &self,
        input_rgba: &[u8],
        lut: &CubeLutData,
        premul_bgra: bool,
    ) -> Result<Vec<u8>, String> {
        let mut out = input_rgba.to_vec();
        let domain = [
            lut.domain_min[0],
            lut.domain_min[1],
            lut.domain_min[2],
            lut.domain_max[0],
            lut.domain_max[1],
            lut.domain_max[2],
        ];
        self.backend
            .render_lut_rgba_cpu(
                &mut out,
                &lut.values_f32,
                lut.size as u32,
                domain,
                1.0,
                if premul_bgra { 1 } else { 0 },
                &CancelToken::new(),
            )
            .map_err(|e| e.to_string())?;
        Ok(out)
    }

    /// 解析预览目标尺寸（对齐 `lutcube.sizing.resolve`）。
    pub fn resolve_preview_size(&self, src_w: i64, src_h: i64, vp_w: f64, vp_h: f64) -> (u32, u32) {
        self.backend
            .call::<LutCubeSizingResolve>(
                &LutCubeSizingResolveRequest {
                    source_width: src_w,
                    source_height: src_h,
                    viewport_width_px: Some(vp_w),
                    viewport_height_px: Some(vp_h),
                },
                &CallControl::new(),
            )
            .map(|r| (r.width.max(2) as u32, r.height.max(2) as u32))
            .unwrap_or_else(|_| {
                let w = src_w.clamp(2, 1600) as u32 & !1;
                let h = src_h.clamp(2, 1600) as u32 & !1;
                (w.max(2), h.max(2))
            })
    }

    pub fn plan_drop(&self, paths: &[String]) -> LutCubeDropPlanResponse {
        self.backend
            .call::<LutCubeDropPlan>(
                &LutCubeDropPlanRequest {
                    paths: paths.to_vec(),
                },
                &CallControl::new(),
            )
            .unwrap_or(LutCubeDropPlanResponse {
                lut_path: None,
                media_path: None,
                media_is_video: false,
                ignored: 0,
                rejected: 0,
            })
    }

    /// 解码本地静态图片到 RGBA8（自动按预览尺寸缩放）。
    pub fn decode_static_image_rgba(
        &self,
        path: &str,
        vp_w: f64,
        vp_h: f64,
    ) -> Result<(Vec<u8>, u32, u32), String> {
        let img = image::open(path).map_err(|e| format!("解码图片失败：{e}"))?;
        let (tw, th) =
            self.resolve_preview_size(img.width() as i64, img.height() as i64, vp_w, vp_h);
        let resized = if img.width() != tw || img.height() != th {
            img.resize_exact(tw, th, image::imageops::FilterType::Triangle)
        } else {
            img
        };
        let rgba = resized.to_rgba8();
        let (w, h) = rgba.dimensions();
        Ok((rgba.into_raw(), w, h))
    }

    // --- libmpv 播放接口（严守 D4：无 libmpv 时仅走静帧，不做 FFmpeg 播放兜底） ---

    pub fn probe_mpv(&self, dll_path: &str) -> Result<bool, String> {
        if dll_path.trim().is_empty() || !Path::new(dll_path).is_file() {
            return Ok(false);
        }
        let resp = self
            .backend
            .call::<PlayerMpvProbe>(
                &PlayerMpvProbeRequest {
                    path: dll_path.to_string(),
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        Ok(resp.ok)
    }

    pub fn probe_video(
        &self,
        ffmpeg: &str,
        video_path: &str,
    ) -> Result<PlayerVideoProbeResponse, String> {
        self.backend
            .call::<PlayerVideoProbe>(
                &PlayerVideoProbeRequest {
                    ffmpeg: ffmpeg.to_string(),
                    path: video_path.to_string(),
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("探测视频信息失败：{e}"))
    }

    #[allow(clippy::too_many_arguments)]
    pub fn extract_static_frame(
        &self,
        ffmpeg: &str,
        video_path: &str,
        output_png: &Path,
        position_ms: i64,
        duration_ms: i64,
        max_width: i64,
        cancel: CancelToken,
    ) -> Result<(Vec<u8>, u32, u32), String> {
        let resp = self
            .backend
            .call::<LutCubeFrameExtract>(
                &LutCubeFrameExtractRequest {
                    ffmpeg_path: ffmpeg.to_string(),
                    video_path: video_path.to_string(),
                    output_path: output_png.to_string_lossy().into_owned(),
                    position: position_ms,
                    duration: duration_ms,
                    max_width,
                    filter: None,
                    per_attempt_timeout_ms: Some(15_000.0),
                },
                &CallControl::with_cancel(cancel),
            )
            .map_err(|e| format!("视频静帧抽取失败：{e}"))?;
        if !resp.success {
            return Err(if resp.error.is_empty() {
                "视频静帧抽取失败".to_string()
            } else {
                resp.error
            });
        }
        let img = image::open(output_png).map_err(|e| format!("读取抽取静帧失败：{e}"))?;
        let rgba = img.to_rgba8();
        let (w, h) = rgba.dimensions();
        let _ = std::fs::remove_file(output_png);
        Ok((rgba.into_raw(), w, h))
    }

    pub fn open_mpv(
        &self,
        dll_path: &str,
        video_path: &str,
        width: u32,
        height: u32,
        position_ms: Option<i64>,
    ) -> Result<NonZeroU64, String> {
        let resp = self
            .backend
            .call::<PlayerMpvOpen>(
                &PlayerMpvOpenRequest {
                    dll_path: dll_path.to_string(),
                    path: video_path.to_string(),
                    width: width as i32,
                    height: height as i32,
                    position_ms,
                },
                &CallControl::new(),
            )
            .map_err(|e| format!("打开 libmpv 播放会话失败：{e}"))?;
        NonZeroU64::new(resp.session_id).ok_or_else(|| "libmpv 返回空会话编号".to_string())
    }

    pub fn mpv_wait(
        &self,
        session: NonZeroU64,
        timeout_ms: i64,
        cancel: &CancelToken,
    ) -> Result<bool, String> {
        let resp = self
            .backend
            .call::<PlayerMpvWait>(
                &PlayerMpvWaitRequest {
                    session_id: session.get(),
                    timeout_ms,
                },
                &CallControl::with_cancel(cancel.clone()),
            )
            .map_err(|e| e.to_string())?;
        Ok(resp.signaled)
    }

    pub fn mpv_render(
        &self,
        session: NonZeroU64,
        require_update: bool,
        cancel: &CancelToken,
    ) -> Result<bool, String> {
        let resp = self
            .backend
            .call::<PlayerMpvRender>(
                &PlayerMpvRenderRequest {
                    session_id: session.get(),
                    require_update,
                },
                &CallControl::with_cancel(cancel.clone()),
            )
            .map_err(|e| e.to_string())?;
        Ok(resp.ok && resp.frame_ready)
    }

    pub fn copy_mpv_frame(&self, session: NonZeroU64, dst_rgba: &mut [u8]) -> Result<(), String> {
        self.backend
            .copy_session_frame(session, dst_rgba)
            .map_err(|e| e.to_string())
    }

    pub fn mpv_pause(&self, session: NonZeroU64, paused: bool) -> Result<(), String> {
        let _ = self
            .backend
            .call::<PlayerMpvPause>(
                &PlayerMpvPauseRequest {
                    session_id: session.get(),
                    paused,
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        Ok(())
    }

    pub fn mpv_seek(
        &self,
        session: NonZeroU64,
        position_ms: i64,
        exact: bool,
    ) -> Result<(), String> {
        let _ = self
            .backend
            .call::<PlayerMpvSeek>(
                &PlayerMpvSeekRequest {
                    session_id: session.get(),
                    position_ms,
                    exact,
                },
                &CallControl::new(),
            )
            .map_err(|e| e.to_string())?;
        Ok(())
    }

    pub fn mpv_position(&self, session: NonZeroU64) -> Option<i64> {
        self.backend
            .call::<PlayerMpvPosition>(
                &PlayerSessionRequest {
                    session_id: session.get(),
                },
                &CallControl::new(),
            )
            .ok()
            .map(|r| r.position_ms)
    }

    pub fn mpv_property(&self, session: NonZeroU64, name: &str) -> Option<String> {
        self.backend
            .call::<PlayerMpvProperty>(
                &PlayerMpvPropertyRequest {
                    session_id: session.get(),
                    name: name.to_string(),
                },
                &CallControl::new(),
            )
            .ok()
            .and_then(|r| r.value)
    }

    pub fn close_player(&self, session: NonZeroU64) {
        let _ = self.backend.call::<PlayerClose>(
            &PlayerSessionRequest {
                session_id: session.get(),
            },
            &CallControl::new(),
        );
    }

    /// 扫描目录内全部 `.cube` 文件并复用/刷新目录缓存。
    pub fn scan_lut_directory(&self, dir: &Path, cache_path: &Path) -> Vec<LutDirectoryEntry> {
        let cached = self
            .backend
            .call::<LutCubeDirCacheLoad>(
                &LutCubeDirCacheLoadRequest {
                    cache_path: cache_path.to_string_lossy().into_owned(),
                    root_path: Some(dir.to_string_lossy().into_owned()),
                },
                &CallControl::new(),
            )
            .map(|r| r.entries)
            .unwrap_or_default();
        let mut cache_map: std::collections::HashMap<String, LutDirCacheEntry> = cached
            .into_iter()
            .map(|e| (e.path.to_ascii_lowercase(), e))
            .collect();

        let mut files = Vec::new();
        collect_cube_files(dir, 3, &mut files);
        files.sort();

        let mut out = Vec::new();
        let mut save_entries = Vec::new();
        for p in files {
            let p_str = p.to_string_lossy().into_owned();
            let meta = std::fs::metadata(&p).ok();
            let file_len = meta.as_ref().map(|m| m.len() as i64).unwrap_or(0);
            let grid_size = if let Some(hit) = cache_map.remove(&p_str.to_ascii_lowercase())
                && hit.file_length == file_len
            {
                hit.grid_size
            } else {
                self.backend
                    .call::<LutCubeTryReadGridSize>(
                        &LutCubePathRequest {
                            path: p_str.clone(),
                        },
                        &CallControl::new(),
                    )
                    .map(|r| if r.ok { r.size } else { 0 })
                    .unwrap_or(0)
            };
            let name = p
                .file_stem()
                .and_then(|s| s.to_str())
                .unwrap_or("LUT")
                .to_string();
            save_entries.push(LutDirCacheEntry {
                path: p_str.clone(),
                file_length: file_len,
                last_write_time_utc_ticks: 0,
                grid_size,
            });
            out.push(LutDirectoryEntry {
                path: p_str,
                name,
                grid_size,
                is_builtin: false,
            });
        }
        let _ = self.backend.call::<LutCubeDirCacheSave>(
            &LutCubeDirCacheSaveRequest {
                cache_path: cache_path.to_string_lossy().into_owned(),
                root_path: Some(dir.to_string_lossy().into_owned()),
                saved_at: "2026-12-31T00:00:00Z".to_string(),
                entries: save_entries,
            },
            &CallControl::new(),
        );
        out
    }

    pub fn suggested_filename(
        &self,
        source: &CubeLutData,
        params: &LutPreviewParams,
        target_size: Option<i64>,
    ) -> String {
        self.backend
            .call::<LutCubeSplitSuggestedFilename>(
                &LutCubeSuggestedFilenameRequest {
                    input: source.path.clone(),
                    mode: params.mode.clone(),
                    color: params.color_strength as i64,
                    light: params.light_strength as i64,
                    protect: params.protect as i64,
                    target_size,
                    source_size: Some(source.size as i64),
                },
                &CallControl::new(),
            )
            .map(|r| r.name)
            .unwrap_or_else(|_| format!("{}_{}.cube", source.title, params.mode))
    }

    /// 高精度 `.cube` 导出：分离 → 重采样 → 写入临时文件 → 38³ 探针误差校验 → 原子落盘。
    #[allow(clippy::too_many_arguments)]
    pub fn export_cube(
        &self,
        source: &CubeLutData,
        params: &LutPreviewParams,
        target_size: Option<i64>,
        interpolation: i64,
        decimal_places: i64,
        destination: &Path,
        cancel: CancelToken,
    ) -> Result<String, String> {
        self.export_cube_verified(
            source,
            params,
            target_size,
            interpolation,
            decimal_places,
            destination,
            cancel,
            true,
        )
        .map(|(path, _)| path)
    }

    #[allow(clippy::too_many_arguments)]
    pub(crate) fn export_cube_verified(
        &self,
        source: &CubeLutData,
        params: &LutPreviewParams,
        target_size: Option<i64>,
        interpolation: i64,
        decimal_places: i64,
        destination: &Path,
        cancel: CancelToken,
        overwrite: bool,
    ) -> Result<(String, mt_contract::lut::LutCubeVerifyResponse), String> {
        let ctl = CallControl::with_cancel(cancel);
        let mapped = if params.mode == "original" {
            source.clone()
        } else {
            self.map_lut(source, params)?
        };
        let ref_f64: Vec<f64> = if params.mode == "original" {
            mapped
                .values_f64
                .clone()
                .unwrap_or_else(|| mapped.values_f32.iter().map(|&v| v as f64).collect())
        } else {
            mapped.values_f32.iter().map(|&v| v as f64).collect()
        };

        let ref_bin = f64_slice_to_le_bytes(&ref_f64);
        let dmin = [
            mapped.domain_min[0] as f64,
            mapped.domain_min[1] as f64,
            mapped.domain_min[2] as f64,
        ];
        let dmax = [
            mapped.domain_max[0] as f64,
            mapped.domain_max[1] as f64,
            mapped.domain_max[2] as f64,
        ];

        let (out_size, out_f64) = if let Some(ts) = target_size
            && ts as usize != mapped.size
            && interpolation != 2
        {
            let res = self
                .backend
                .call_binary::<LutCubeResamplerResample>(
                    &LutCubeResampleRequest {
                        size: mapped.size as i64,
                        domain_min: dmin,
                        domain_max: dmax,
                        target_size: Some(ts),
                        interpolation: Some(interpolation),
                        decimal_places: Some(decimal_places),
                    },
                    &ref_bin,
                    &ctl,
                )
                .map_err(|e| format!("LUT 重采样失败：{e}"))?;
            let bytes = decode_base64(&res.values_base64)?;
            (res.size, bytes_to_f64_vec(&bytes)?)
        } else {
            (mapped.size, ref_f64.clone())
        };

        let title = self
            .backend
            .call::<LutCubeSplitTitle>(
                &LutCubeSplitTitleRequest {
                    mode: params.mode.clone(),
                    color: params.color_strength as i64,
                    light: params.light_strength as i64,
                    protect: params.protect as i64,
                    source_title: Some(source.title.clone()),
                },
                &ctl,
            )
            .map(|r| r.title)
            .unwrap_or_else(|_| source.title.clone());

        let out_bin = f64_slice_to_le_bytes(&out_f64);
        let written = self
            .backend
            .call_binary::<LutCubeResamplerWriteCube>(
                &LutCubeWriteCubeRequest {
                    size: out_size as i64,
                    domain_min: dmin,
                    domain_max: dmax,
                    decimal_places,
                    title: Some(title),
                    title_override: None,
                },
                &out_bin,
                &ctl,
            )
            .map_err(|e| format!("生成 .cube 文本失败：{e}"))?;

        if let Some(parent) = destination.parent() {
            std::fs::create_dir_all(parent).map_err(|e| format!("创建导出目录失败：{e}"))?;
        }
        let tmp = destination.with_extension(format!("cube.{}.tmp", uuid::Uuid::new_v4().simple()));
        std::fs::write(&tmp, written.text.as_bytes()).map_err(|e| format!("写入暂存失败：{e}"))?;

        // 回读校验（38³ 探针）
        let reloaded = self.load_cube(&tmp.to_string_lossy()).inspect_err(|_| {
            let _ = std::fs::remove_file(&tmp);
        })?;
        let cand_f64 = reloaded
            .values_f64
            .unwrap_or_else(|| reloaded.values_f32.iter().map(|&v| v as f64).collect());
        let mut combined_bin = Vec::with_capacity((ref_f64.len() + cand_f64.len()) * 8);
        combined_bin.extend_from_slice(&ref_bin);
        combined_bin.extend_from_slice(&f64_slice_to_le_bytes(&cand_f64));
        let verify = self
            .backend
            .call_binary::<LutCubeResamplerVerify>(
                &LutCubeVerifyRequest {
                    ref_size: mapped.size as i64,
                    ref_domain_min: dmin,
                    ref_domain_max: dmax,
                    candidate_size: reloaded.size as i64,
                    candidate_domain_min: [
                        reloaded.domain_min[0] as f64,
                        reloaded.domain_min[1] as f64,
                        reloaded.domain_min[2] as f64,
                    ],
                    candidate_domain_max: [
                        reloaded.domain_max[0] as f64,
                        reloaded.domain_max[1] as f64,
                        reloaded.domain_max[2] as f64,
                    ],
                    expected_size: out_size as i64,
                    interpolation,
                    decimal_places,
                    probe_grid_size: 38,
                    // ABI 按 RGB 三元组计数，二进制缓冲按通道存储。
                    ref_value_count: (ref_f64.len() / 3) as i64,
                    candidate_value_count: (cand_f64.len() / 3) as i64,
                },
                &combined_bin,
                &ctl,
            )
            .inspect_err(|_| {
                let _ = std::fs::remove_file(&tmp);
            })
            .map_err(|e| format!("导出 LUT 校验失败：{e}"))?;
        if !verify.grid_count_valid || !verify.all_finite || !verify.domain_preserved {
            let _ = std::fs::remove_file(&tmp);
            return Err("导出 .cube 校验未通过（网格数或定义域异常）".to_string());
        }

        // 同目录发布。禁止覆盖时由文件系统保证排他创建，避免检查后被同名文件抢占。
        let published = if overwrite {
            std::fs::rename(&tmp, destination)
        } else {
            std::fs::hard_link(&tmp, destination)
        };
        if !overwrite || published.is_err() {
            let _ = std::fs::remove_file(&tmp);
        }
        published.map_err(|e| format!("发布导出 .cube 失败：{e}"))?;
        Ok((destination.to_string_lossy().into_owned(), verify))
    }
}

fn collect_cube_files(dir: &Path, depth: usize, out: &mut Vec<std::path::PathBuf>) {
    if depth == 0 {
        return;
    }
    let Ok(rd) = std::fs::read_dir(dir) else {
        return;
    };
    for entry in rd.flatten() {
        let p = entry.path();
        if p.is_dir() {
            collect_cube_files(&p, depth - 1, out);
        } else if p
            .extension()
            .and_then(|e| e.to_str())
            .is_some_and(|e| e.eq_ignore_ascii_case("cube"))
        {
            out.push(p);
        }
    }
}
