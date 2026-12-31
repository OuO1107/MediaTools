//! D3D11 Compute Shader 3D LUT 渲染器（生产实现，按 `D3D11LutRenderer.cs` 与门禁探针 `lut_gpu.rs` 定版路线）。
//!
//! 硬件路径为主路：输入 RGBA8，输出预乘 BGRA8（或直通 RGBA8），手写三线性 3D LUT 查表
//! 保证与 CPU DLL (`mt_backend_render_lut_rgba`) 逐字节等价。

#[cfg(windows)]
mod win_impl {
    use windows::Win32::Foundation::HMODULE;
    use windows::Win32::Graphics::Direct3D::Fxc::D3DCompile;
    use windows::Win32::Graphics::Direct3D::{
        D3D_DRIVER_TYPE_UNKNOWN, D3D_FEATURE_LEVEL, D3D_FEATURE_LEVEL_11_0,
    };
    use windows::Win32::Graphics::Direct3D11::{
        D3D11_BIND_CONSTANT_BUFFER, D3D11_BIND_SHADER_RESOURCE, D3D11_BIND_UNORDERED_ACCESS,
        D3D11_BUFFER_DESC, D3D11_COMPARISON_NEVER, D3D11_CPU_ACCESS_READ,
        D3D11_FILTER_MIN_MAG_MIP_LINEAR, D3D11_MAP_READ, D3D11_MAPPED_SUBRESOURCE,
        D3D11_SAMPLER_DESC, D3D11_SDK_VERSION, D3D11_SUBRESOURCE_DATA, D3D11_TEXTURE_ADDRESS_CLAMP,
        D3D11_TEXTURE2D_DESC, D3D11_TEXTURE3D_DESC, D3D11_USAGE_DEFAULT, D3D11_USAGE_IMMUTABLE,
        D3D11_USAGE_STAGING, D3D11CreateDevice, ID3D11Buffer, ID3D11ComputeShader, ID3D11Device,
        ID3D11DeviceContext, ID3D11SamplerState, ID3D11ShaderResourceView, ID3D11Texture2D,
        ID3D11Texture3D, ID3D11UnorderedAccessView,
    };
    use windows::Win32::Graphics::Dxgi::Common::{
        DXGI_FORMAT_R8G8B8A8_UNORM, DXGI_FORMAT_R32_UINT, DXGI_FORMAT_R32G32B32A32_FLOAT,
        DXGI_SAMPLE_DESC,
    };
    use windows::Win32::Graphics::Dxgi::{
        CreateDXGIFactory1, DXGI_ADAPTER_FLAG_SOFTWARE, IDXGIAdapter1, IDXGIFactory1,
    };
    use windows::core::PCSTR;

    const HLSL: &str = r#"
Texture2D<float4> Source : register(t0);
Texture3D<float4> Grid : register(t1);
RWTexture2D<uint> Target : register(u0);
cbuffer Parameters : register(b0) {
    float4 MinimumStrength;
    float4 InverseSpanSize;
    float4 OutputOptions;
};
[numthreads(16, 16, 1)]
void main(uint3 id : SV_DispatchThreadID) {
    uint width, height;
    Source.GetDimensions(width, height);
    if (id.x >= width || id.y >= height) return;
    float4 source = Source.Load(int3(id.xy, 0));
    float gridSize = InverseSpanSize.w;
    float3 position = saturate((source.rgb - MinimumStrength.xyz) * InverseSpanSize.xyz);
    float3 coord = position * (gridSize - 1.0);
    float3 baseCoord = floor(coord);
    float3 fraction = coord - baseCoord;
    int3 low = int3(baseCoord);
    int maxIndex = int(gridSize - 1.0);
    int3 high = min(low + 1, int3(maxIndex, maxIndex, maxIndex));
    float3 c000 = Grid.Load(int4(low.x, low.y, low.z, 0)).rgb;
    float3 c100 = Grid.Load(int4(high.x, low.y, low.z, 0)).rgb;
    float3 c010 = Grid.Load(int4(low.x, high.y, low.z, 0)).rgb;
    float3 c110 = Grid.Load(int4(high.x, high.y, low.z, 0)).rgb;
    float3 c001 = Grid.Load(int4(low.x, low.y, high.z, 0)).rgb;
    float3 c101 = Grid.Load(int4(high.x, low.y, high.z, 0)).rgb;
    float3 c011 = Grid.Load(int4(low.x, high.y, high.z, 0)).rgb;
    float3 c111 = Grid.Load(int4(high.x, high.y, high.z, 0)).rgb;
    float3 c00 = lerp(c000, c100, fraction.x);
    float3 c10 = lerp(c010, c110, fraction.x);
    float3 c01 = lerp(c001, c101, fraction.x);
    float3 c11 = lerp(c011, c111, fraction.x);
    float3 c0 = lerp(c00, c10, fraction.y);
    float3 c1 = lerp(c01, c11, fraction.y);
    float3 mapped = saturate(lerp(c0, c1, fraction.z));
    float3 blended = saturate(lerp(source.rgb, mapped, MinimumStrength.w));
    uint alpha = uint(round(source.a * 255.0));
    if (OutputOptions.x > 0.5) {
        float3 premul = round(blended * source.a * 255.0);
        uint3 rgb = uint3(uint(premul.r), uint(premul.g), uint(premul.b));
        Target[id.xy] = rgb.b | (rgb.g << 8) | (rgb.r << 16) | (alpha << 24);
    } else {
        float3 full = round(blended * 255.0);
        uint3 rgb = uint3(uint(full.r), uint(full.g), uint(full.b));
        Target[id.xy] = rgb.r | (rgb.g << 8) | (rgb.b << 16) | (alpha << 24);
    }
}
"#;

    struct FrameBuffers {
        width: u32,
        height: u32,
        input: ID3D11Texture2D,
        input_view: ID3D11ShaderResourceView,
        output: ID3D11Texture2D,
        output_view: ID3D11UnorderedAccessView,
        staging: ID3D11Texture2D,
    }

    struct UploadedLut {
        key: u64,
        size: u32,
        _texture: ID3D11Texture3D,
        view: ID3D11ShaderResourceView,
    }

    pub struct D3D11LutRenderer {
        device: ID3D11Device,
        context: ID3D11DeviceContext,
        shader: ID3D11ComputeShader,
        sampler: ID3D11SamplerState,
        constants: ID3D11Buffer,
        lut: Option<UploadedLut>,
        frame: Option<FrameBuffers>,
        adapter_name: String,
        feature_level: u32,
        in_flight: bool,
    }

    // D3D11 设备/上下文由渲染器单所有权独占持有，在单一渲染线程或 Mutex 保护下使用。
    unsafe impl Send for D3D11LutRenderer {}

    impl D3D11LutRenderer {
        pub fn new() -> Result<Self, String> {
            unsafe {
                let factory: IDXGIFactory1 =
                    CreateDXGIFactory1().map_err(|e| format!("CreateDXGIFactory1 失败：{e}"))?;

                let mut chosen: Option<(IDXGIAdapter1, String, usize)> = None;
                for idx in 0..64u32 {
                    let Ok(adapter) = factory.EnumAdapters1(idx) else {
                        break;
                    };
                    let Ok(desc) = adapter.GetDesc1() else {
                        continue;
                    };
                    if (desc.Flags & (DXGI_ADAPTER_FLAG_SOFTWARE.0 as u32)) != 0 {
                        continue;
                    }
                    let mem = desc.DedicatedVideoMemory;
                    let take = chosen.as_ref().is_none_or(|(_, _, best)| mem > *best);
                    if take {
                        let len = desc
                            .Description
                            .iter()
                            .position(|&c| c == 0)
                            .unwrap_or(desc.Description.len());
                        let name = String::from_utf16_lossy(&desc.Description[..len]);
                        chosen = Some((adapter, name, mem));
                    }
                }
                let (adapter, adapter_name, _) =
                    chosen.ok_or_else(|| "未找到可用硬件 D3D11 适配器".to_string())?;

                let levels = [D3D_FEATURE_LEVEL_11_0];
                let mut device: Option<ID3D11Device> = None;
                let mut context: Option<ID3D11DeviceContext> = None;
                let mut actual_level = D3D_FEATURE_LEVEL(0);
                D3D11CreateDevice(
                    &adapter,
                    D3D_DRIVER_TYPE_UNKNOWN,
                    HMODULE::default(),
                    Default::default(),
                    Some(&levels),
                    D3D11_SDK_VERSION,
                    Some(&mut device),
                    Some(&mut actual_level),
                    Some(&mut context),
                )
                .map_err(|e| format!("D3D11CreateDevice 失败：{e}"))?;

                let device = device.ok_or_else(|| "D3D11CreateDevice 返回空设备".to_string())?;
                let context =
                    context.ok_or_else(|| "D3D11CreateDevice 返回空上下文".to_string())?;

                // 编译 cs_5_0 compute shader
                let mut code_blob = None;
                let mut error_blob = None;
                let compile_res = D3DCompile(
                    HLSL.as_ptr().cast(),
                    HLSL.len(),
                    PCSTR(c"MediaTools.LutPreview".as_ptr().cast()),
                    None,
                    None,
                    PCSTR(c"main".as_ptr().cast()),
                    PCSTR(c"cs_5_0".as_ptr().cast()),
                    0x8800,
                    0,
                    &mut code_blob,
                    Some(&mut error_blob),
                );
                if let Err(e) = compile_res {
                    let msg = error_blob
                        .map(|b| {
                            let bytes = std::slice::from_raw_parts(
                                b.GetBufferPointer().cast::<u8>(),
                                b.GetBufferSize(),
                            );
                            String::from_utf8_lossy(bytes).into_owned()
                        })
                        .unwrap_or_default();
                    return Err(format!("D3DCompile 失败：{e} {msg}"));
                }
                let blob = code_blob.ok_or_else(|| "着色器编译结果为空".to_string())?;
                let shader_bytes = std::slice::from_raw_parts(
                    blob.GetBufferPointer().cast::<u8>(),
                    blob.GetBufferSize(),
                );
                let mut shader: Option<ID3D11ComputeShader> = None;
                device
                    .CreateComputeShader(shader_bytes, None, Some(&mut shader))
                    .map_err(|e| format!("CreateComputeShader 失败：{e}"))?;
                let shader = shader.ok_or_else(|| "CreateComputeShader 返回空对象".to_string())?;

                let sampler_desc = D3D11_SAMPLER_DESC {
                    Filter: D3D11_FILTER_MIN_MAG_MIP_LINEAR,
                    AddressU: D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressV: D3D11_TEXTURE_ADDRESS_CLAMP,
                    AddressW: D3D11_TEXTURE_ADDRESS_CLAMP,
                    MipLODBias: 0.0,
                    MaxAnisotropy: 1,
                    ComparisonFunc: D3D11_COMPARISON_NEVER,
                    BorderColor: [0.0; 4],
                    MinLOD: 0.0,
                    MaxLOD: f32::MAX,
                };
                let mut sampler: Option<ID3D11SamplerState> = None;
                device
                    .CreateSamplerState(&sampler_desc, Some(&mut sampler))
                    .map_err(|e| format!("CreateSamplerState 失败：{e}"))?;
                let sampler = sampler.ok_or_else(|| "CreateSamplerState 返回空对象".to_string())?;

                let cb_desc = D3D11_BUFFER_DESC {
                    ByteWidth: 48,
                    Usage: D3D11_USAGE_DEFAULT,
                    BindFlags: D3D11_BIND_CONSTANT_BUFFER.0 as u32,
                    CPUAccessFlags: 0,
                    MiscFlags: 0,
                    StructureByteStride: 0,
                };
                let mut constants: Option<ID3D11Buffer> = None;
                device
                    .CreateBuffer(&cb_desc, None, Some(&mut constants))
                    .map_err(|e| format!("CreateBuffer 常量缓冲失败：{e}"))?;
                let constants = constants.ok_or_else(|| "CreateBuffer 返回空对象".to_string())?;

                let mut renderer = Self {
                    device,
                    context,
                    shader,
                    sampler,
                    constants,
                    lut: None,
                    frame: None,
                    adapter_name,
                    feature_level: actual_level.0 as u32,
                    in_flight: false,
                };
                renderer.self_test()?;
                Ok(renderer)
            }
        }

        pub fn adapter_name(&self) -> &str {
            &self.adapter_name
        }

        pub fn feature_level(&self) -> u32 {
            self.feature_level
        }

        pub fn release_media(&mut self) {
            self.in_flight = false;
            self.frame = None;
            self.lut = None;
            unsafe {
                if self.device.GetDeviceRemovedReason().is_ok() {
                    self.context.Flush();
                }
            }
        }

        fn check_device(&self) -> Result<(), String> {
            unsafe {
                self.device
                    .GetDeviceRemovedReason()
                    .map_err(|e| format!("D3D11 设备已移除：{e}"))
            }
        }

        fn ensure_lut(
            &mut self,
            lut_key: u64,
            lut_size: u32,
            lut_rgb: &[f32],
        ) -> Result<(), String> {
            let expected = (lut_size as usize)
                .saturating_mul(lut_size as usize)
                .saturating_mul(lut_size as usize)
                .saturating_mul(3);
            if lut_size < 2 || lut_rgb.len() != expected {
                return Err("3D LUT 数据尺寸不匹配".to_string());
            }
            if let Some(cached) = &self.lut
                && cached.key == lut_key
                && cached.size == lut_size
            {
                return Ok(());
            }

            let mut rgba = Vec::with_capacity((lut_rgb.len() / 3) * 4);
            for rgb in lut_rgb.as_chunks::<3>().0 {
                rgba.extend_from_slice(&[rgb[0], rgb[1], rgb[2], 1.0]);
            }
            let desc = D3D11_TEXTURE3D_DESC {
                Width: lut_size,
                Height: lut_size,
                Depth: lut_size,
                MipLevels: 1,
                Format: DXGI_FORMAT_R32G32B32A32_FLOAT,
                Usage: D3D11_USAGE_IMMUTABLE,
                BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
                CPUAccessFlags: 0,
                MiscFlags: 0,
            };
            let init = D3D11_SUBRESOURCE_DATA {
                pSysMem: rgba.as_ptr().cast(),
                SysMemPitch: lut_size * 16,
                SysMemSlicePitch: lut_size * lut_size * 16,
            };
            unsafe {
                let mut tex: Option<ID3D11Texture3D> = None;
                self.device
                    .CreateTexture3D(&desc, Some(&init), Some(&mut tex))
                    .map_err(|e| format!("CreateTexture3D(LUT) 失败：{e}"))?;
                let tex = tex.ok_or_else(|| "CreateTexture3D 返回空对象".to_string())?;
                let mut view: Option<ID3D11ShaderResourceView> = None;
                self.device
                    .CreateShaderResourceView(&tex, None, Some(&mut view))
                    .map_err(|e| format!("CreateShaderResourceView(LUT) 失败：{e}"))?;
                let view = view.ok_or_else(|| "LUT SRV 为空".to_string())?;
                self.lut = Some(UploadedLut {
                    key: lut_key,
                    size: lut_size,
                    _texture: tex,
                    view,
                });
            }
            Ok(())
        }

        fn ensure_frame(&mut self, width: u32, height: u32) -> Result<(), String> {
            if width == 0 || height == 0 {
                return Err("无效渲染帧尺寸".to_string());
            }
            if let Some(f) = &self.frame
                && f.width == width
                && f.height == height
            {
                return Ok(());
            }
            self.frame = None;
            let sample = DXGI_SAMPLE_DESC {
                Count: 1,
                Quality: 0,
            };
            let input_desc = D3D11_TEXTURE2D_DESC {
                Width: width,
                Height: height,
                MipLevels: 1,
                ArraySize: 1,
                Format: DXGI_FORMAT_R8G8B8A8_UNORM,
                SampleDesc: sample,
                Usage: D3D11_USAGE_DEFAULT,
                BindFlags: D3D11_BIND_SHADER_RESOURCE.0 as u32,
                CPUAccessFlags: 0,
                MiscFlags: 0,
            };
            let output_desc = D3D11_TEXTURE2D_DESC {
                Format: DXGI_FORMAT_R32_UINT,
                BindFlags: D3D11_BIND_UNORDERED_ACCESS.0 as u32,
                ..input_desc
            };
            let staging_desc = D3D11_TEXTURE2D_DESC {
                Format: DXGI_FORMAT_R32_UINT,
                Usage: D3D11_USAGE_STAGING,
                BindFlags: 0,
                CPUAccessFlags: D3D11_CPU_ACCESS_READ.0 as u32,
                ..input_desc
            };
            unsafe {
                let mut input = None;
                self.device
                    .CreateTexture2D(&input_desc, None, Some(&mut input))
                    .map_err(|e| format!("CreateTexture2D(input) 失败：{e}"))?;
                let input = input.ok_or_else(|| "input 纹理为空".to_string())?;
                let mut input_view = None;
                self.device
                    .CreateShaderResourceView(&input, None, Some(&mut input_view))
                    .map_err(|e| format!("CreateShaderResourceView(input) 失败：{e}"))?;
                let input_view = input_view.ok_or_else(|| "input SRV 为空".to_string())?;

                let mut output = None;
                self.device
                    .CreateTexture2D(&output_desc, None, Some(&mut output))
                    .map_err(|e| format!("CreateTexture2D(output) 失败：{e}"))?;
                let output = output.ok_or_else(|| "output 纹理为空".to_string())?;
                let mut output_view = None;
                self.device
                    .CreateUnorderedAccessView(&output, None, Some(&mut output_view))
                    .map_err(|e| format!("CreateUnorderedAccessView(output) 失败：{e}"))?;
                let output_view = output_view.ok_or_else(|| "output UAV 为空".to_string())?;

                let mut staging = None;
                self.device
                    .CreateTexture2D(&staging_desc, None, Some(&mut staging))
                    .map_err(|e| format!("CreateTexture2D(staging) 失败：{e}"))?;
                let staging = staging.ok_or_else(|| "staging 纹理为空".to_string())?;

                self.frame = Some(FrameBuffers {
                    width,
                    height,
                    input,
                    input_view,
                    output,
                    output_view,
                    staging,
                });
            }
            Ok(())
        }

        /// 单阶段渲染（并在 GPU 计算期间允许 `before_map` 并行执行原图 BGRA 转换）。
        #[allow(clippy::too_many_arguments)]
        pub fn render_with_overlap<F>(
            &mut self,
            input_rgba: &[u8],
            width: u32,
            height: u32,
            lut_key: u64,
            lut_size: u32,
            lut_rgb: &[f32],
            domain_min: [f32; 3],
            domain_max: [f32; 3],
            strength: f32,
            bgra_premultiplied: bool,
            output: &mut [u8],
            before_map: F,
        ) -> Result<(), String>
        where
            F: FnOnce(),
        {
            let byte_len = (width as usize)
                .saturating_mul(height as usize)
                .saturating_mul(4);
            if input_rgba.len() != byte_len || output.len() != byte_len {
                return Err("输入/输出像素缓冲区长度与分辨率不匹配".to_string());
            }
            self.check_device()?;
            self.ensure_lut(lut_key, lut_size, lut_rgb)?;
            self.ensure_frame(width, height)?;

            let inv_x = 1.0 / (domain_max[0] - domain_min[0]).max(1e-6);
            let inv_y = 1.0 / (domain_max[1] - domain_min[1]).max(1e-6);
            let inv_z = 1.0 / (domain_max[2] - domain_min[2]).max(1e-6);
            let consts: [f32; 12] = [
                domain_min[0],
                domain_min[1],
                domain_min[2],
                strength.clamp(0.0, 1.0),
                inv_x,
                inv_y,
                inv_z,
                lut_size as f32,
                if bgra_premultiplied { 1.0 } else { 0.0 },
                0.0,
                0.0,
                0.0,
            ];

            let (frame, lut) = match (&self.frame, &self.lut) {
                (Some(f), Some(l)) => (f, l),
                _ => return Err("GPU LUT 帧或查找表资源未就绪".to_string()),
            };

            unsafe {
                self.context.UpdateSubresource(
                    &frame.input,
                    0,
                    None,
                    input_rgba.as_ptr().cast(),
                    width * 4,
                    0,
                );
                self.context.UpdateSubresource(
                    &self.constants,
                    0,
                    None,
                    consts.as_ptr().cast(),
                    0,
                    0,
                );

                let srvs = [Some(frame.input_view.clone()), Some(lut.view.clone())];
                let uavs = [Some(frame.output_view.clone())];
                let samplers = [Some(self.sampler.clone())];
                let cbs = [Some(self.constants.clone())];
                self.context.CSSetShaderResources(0, Some(&srvs));
                self.context
                    .CSSetUnorderedAccessViews(0, 1, Some(uavs.as_ptr()), None);
                self.context.CSSetShader(&self.shader, None);
                self.context.CSSetSamplers(0, Some(&samplers));
                self.context.CSSetConstantBuffers(0, Some(&cbs));

                self.context
                    .Dispatch(width.div_ceil(16), height.div_ceil(16), 1);

                let null_uav: [Option<ID3D11UnorderedAccessView>; 1] = [None];
                self.context
                    .CSSetUnorderedAccessViews(0, 1, Some(null_uav.as_ptr()), None);
                self.context.CopyResource(&frame.staging, &frame.output);
                self.context.Flush();
            }
            self.in_flight = true;

            // GPU 在硬件队列计算并复制暂存期间，宿主线程可并行执行只读原图转 BGRA
            before_map();

            let mut mapped = D3D11_MAPPED_SUBRESOURCE::default();
            let map_res = unsafe {
                self.context
                    .Map(&frame.staging, 0, D3D11_MAP_READ, 0, Some(&mut mapped))
            };
            if let Err(e) = map_res {
                self.in_flight = false;
                self.unbind();
                return Err(format!("Map(staging) 失败：{e}"));
            }

            let device_ok = self.check_device();
            let row_bytes = (width * 4) as usize;
            let pitch = mapped.RowPitch as usize;
            let copy_res = if mapped.pData.is_null() || pitch < row_bytes {
                Err(format!("Map 返回异常行距 pitch={pitch} < {row_bytes}"))
            } else {
                unsafe {
                    if pitch == row_bytes {
                        std::ptr::copy_nonoverlapping(
                            mapped.pData.cast::<u8>(),
                            output.as_mut_ptr(),
                            byte_len,
                        );
                    } else {
                        for row in 0..height as usize {
                            let src = mapped.pData.cast::<u8>().add(row * pitch);
                            let dst = output.as_mut_ptr().add(row * row_bytes);
                            std::ptr::copy_nonoverlapping(src, dst, row_bytes);
                        }
                    }
                }
                Ok(())
            };

            unsafe {
                self.context.Unmap(&frame.staging, 0);
            }
            self.in_flight = false;
            self.unbind();

            device_ok?;
            copy_res
        }

        fn unbind(&self) {
            unsafe {
                let clear_srvs: [Option<ID3D11ShaderResourceView>; 2] = [None, None];
                let clear_samplers: [Option<ID3D11SamplerState>; 1] = [None];
                let clear_cbs: [Option<ID3D11Buffer>; 1] = [None];
                self.context.CSSetShaderResources(0, Some(&clear_srvs));
                self.context.CSSetSamplers(0, Some(&clear_samplers));
                self.context.CSSetConstantBuffers(0, Some(&clear_cbs));
                self.context.CSSetShader(None, None);
            }
        }

        /// 构造期自检：2³ 强偏色 LUT 渲 8×8 确认 GPU 真改动像素且保持不透明。
        fn self_test(&mut self) -> Result<(), String> {
            let mut lut = Vec::with_capacity(8 * 3);
            for idx in 0..8usize {
                let r = (idx % 2) as f32;
                let g = ((idx / 2) % 2) as f32;
                let b = (idx / 4) as f32;
                lut.extend_from_slice(&[
                    (r * 1.2 + 0.15).clamp(0.0, 1.0),
                    (g * 0.5).clamp(0.0, 1.0),
                    (b * 0.2).clamp(0.0, 1.0),
                ]);
            }
            let mut rgba = vec![0u8; 8 * 8 * 4];
            for i in 0..64usize {
                rgba[i * 4] = ((i * 3) % 256) as u8;
                rgba[i * 4 + 1] = (255 - (i * 2) % 256) as u8;
                rgba[i * 4 + 2] = ((i * 5) % 256) as u8;
                rgba[i * 4 + 3] = 255;
            }
            let mut out = vec![0u8; rgba.len()];
            self.render_with_overlap(
                &rgba,
                8,
                8,
                u64::MAX,
                2,
                &lut,
                [0.0, 0.0, 0.0],
                [1.0, 1.0, 1.0],
                1.0,
                false,
                &mut out,
                || {},
            )?;
            let changed = rgba
                .as_chunks::<4>()
                .0
                .iter()
                .zip(out.as_chunks::<4>().0.iter())
                .filter(|(a, b)| a[0] != b[0] || a[1] != b[1] || a[2] != b[2])
                .count();
            if changed == 0 {
                return Err("D3D11 自检失败：输出与输入完全一致".to_string());
            }
            if out.as_chunks::<4>().0.iter().any(|px| px[3] != 255) {
                return Err("D3D11 自检失败：alpha 通道未保持不透明".to_string());
            }
            self.release_media();
            Ok(())
        }
    }
}

#[cfg(windows)]
pub use win_impl::D3D11LutRenderer;

#[cfg(not(windows))]
pub struct D3D11LutRenderer;

#[cfg(not(windows))]
impl D3D11LutRenderer {
    pub fn new() -> Result<Self, String> {
        Err("D3D11 仅支持 Windows 平台".to_string())
    }
    pub fn adapter_name(&self) -> &str {
        ""
    }
    pub fn feature_level(&self) -> u32 {
        0
    }
    pub fn release_media(&mut self) {}
    #[allow(clippy::too_many_arguments)]
    pub fn render_with_overlap<F: FnOnce()>(
        &mut self,
        _: &[u8],
        _: u32,
        _: u32,
        _: u64,
        _: u32,
        _: &[f32],
        _: [f32; 3],
        _: [f32; 3],
        _: f32,
        _: bool,
        _: &mut [u8],
        _: F,
    ) -> Result<(), String> {
        Err("D3D11 仅支持 Windows 平台".to_string())
    }
}
