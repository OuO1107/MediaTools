#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaTools.Services.Lut;

/// <summary>
/// D3D11 Compute Shader 版 3D LUT 渲染器。
/// 三条硬规矩（2026-12-09 返工 #6 定死）：
/// 1) 所有<b>返回 HRESULT</b> 的 D3D11 调用（Create*/Map/GetDeviceRemovedReason/设备与工厂枚举）全部经
///    <see cref="Check"/>，任何一步失败立刻抛出带真实 HRESULT 的异常，由 <see cref="GpuLutPreviewEngine"/>
///    无缝回退 CPU-SIMD —— 绝不允许「静默不生效还自报 D3D11-GPU」。
/// 2) Create* 之后逐个判空；void 返回的 Set*/Dispatch/CopyResource/UpdateSubresource 在 COM 里没有
///    HRESULT，其正确性由构造期 <see cref="SelfTest"/> 与渲染后的结果自检兜底（见引擎侧 Validate）。
/// 3) 采样在着色器里手写三线性插值，逐项对齐 <see cref="GpuLutPreviewEngine.Sample"/>，
///    不用硬件 SampleLevel（部分显卡硬件三线性只有 8 位权重，会和 CPU 差出 2 个字节）。
/// vtable 下标已按 Windows SDK d3d11.h 与真机实测双向核对：
/// ID3D11Device 直接继承 IUnknown（CreateBuffer=3 / CreateTexture2D=5 / CreateTexture3D=6 /
/// CreateShaderResourceView=7 / CreateUnorderedAccessView=8 / CreateComputeShader=18 / CreateSamplerState=23 /
/// GetFeatureLevel=37 / GetDeviceRemovedReason=39，均已真机调用核对）；
/// ID3D11DeviceContext 继承 ID3D11DeviceChild（+7 起：Map=14 / Unmap=15 /
/// Dispatch=41 / CopyResource=47 / UpdateSubresource=48 / CSSetShaderResources=67 / CSSetUnorderedAccessViews=68 /
/// CSSetShader=69 / CSSetSamplers=70 / CSSetConstantBuffers=71 / ClearState=110 / Flush=111）。
/// 旧实现唯一的错项是把 110（ClearState）当 Flush 用，且全程丢弃 HRESULT。
/// </summary>
internal sealed unsafe class D3D11LutRenderer : IDisposable
{
    private nint _device, _context, _shader, _sampler, _constants;
    private nint _lutTexture, _lutView, _input, _inputView, _output, _outputView, _staging;
    private CubeLut? _lastLut;
    private Vector3[]? _lutValues;
    private int _lutSize, _width, _height;
    private bool _disposed;

    public string AdapterName { get; private set; } = string.Empty;
    public string FeatureLevel { get; private set; } = string.Empty;

    private const string Shader = """
        Texture2D<float4> Source : register(t0);
        Texture3D<float4> Grid : register(t1);
        RWTexture2D<uint> Target : register(u0);
        cbuffer Parameters : register(b0) { float4 MinimumStrength; float4 InverseSpanSize; float4 OutputOptions; };
        [numthreads(16, 16, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Source.GetDimensions(width, height);
            if (id.x >= width || id.y >= height) return;
            float4 source = Source.Load(int3(id.xy, 0));
            float gridSize = InverseSpanSize.w;
            float3 position = saturate((source.rgb - MinimumStrength.xyz) * InverseSpanSize.xyz);
            float3 coord = position * (gridSize - 1.0);
            float3 baseCoord = floor(coord);
            float3 fraction = coord - baseCoord;
            int3 low = (int3)baseCoord;
            int3 high = min(low + 1, (int3)(gridSize - 1.0));
            float3 c000 = Grid.Load(int4(low.x, low.y, low.z, 0)).rgb;
            float3 c100 = Grid.Load(int4(high.x, low.y, low.z, 0)).rgb;
            float3 c010 = Grid.Load(int4(low.x, high.y, low.z, 0)).rgb;
            float3 c110 = Grid.Load(int4(high.x, high.y, low.z, 0)).rgb;
            float3 c001 = Grid.Load(int4(low.x, low.y, high.z, 0)).rgb;
            float3 c101 = Grid.Load(int4(high.x, low.y, high.z, 0)).rgb;
            float3 c011 = Grid.Load(int4(low.x, high.y, high.z, 0)).rgb;
            float3 c111 = Grid.Load(int4(high.x, high.y, high.z, 0)).rgb;
            float3 octet0 = lerp(c000, c100, fraction.x);
            float3 octet1 = lerp(c010, c110, fraction.x);
            float3 octet2 = lerp(c001, c101, fraction.x);
            float3 octet3 = lerp(c011, c111, fraction.x);
            float3 mapped = saturate(lerp(lerp(octet0, octet1, fraction.y), lerp(octet2, octet3, fraction.y), fraction.z));
            float3 blended = saturate(lerp(source.rgb, mapped, MinimumStrength.w));
            uint alpha = (uint)round(source.a * 255.0);
            if (OutputOptions.x > 0.5)
            {
                // 直接在 GPU 输出预乘 BGRA，省去播放每帧的 CPU 逐像素重排与 LOH 分配。
                uint3 rgb = (uint3)round(blended * source.a * 255.0);
                Target[id.xy] = rgb.b | (rgb.g << 8) | (rgb.r << 16) | (alpha << 24);
            }
            else
            {
                uint3 rgb = (uint3)round(blended * 255.0);
                Target[id.xy] = rgb.r | (rgb.g << 8) | (rgb.b << 16) | (alpha << 24);
            }
        }
        """;

    public D3D11LutRenderer()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Direct3D 11 需要 Windows。");
            CreateHardwareDevice();
            CompileShader();
            var sampler = new SamplerDescription
            {
                Filter = 0x15, AddressU = 3, AddressV = 3, AddressW = 3,
                MaxAnisotropy = 1, ComparisonFunction = 1, MaxLod = float.MaxValue
            };
            nint created = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, SamplerDescription*, nint*, int>)Method(_device, 23))(_device, &sampler, &created),
                "CreateSamplerState");
            _sampler = NonNull(created, "CreateSamplerState");
            var buffer = new BufferDescription { ByteWidth = 48, Usage = 0, BindFlags = 4 };
            created = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, BufferDescription*, SubresourceData*, nint*, int>)Method(_device, 3))(_device, &buffer, null, &created),
                "CreateBuffer(常量缓冲)");
            _constants = NonNull(created, "CreateBuffer(常量缓冲)");
        }
        catch { Dispose(); throw; }
    }

    private void CreateHardwareDevice()
    {
        Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
        nint factory = 0;
        Check(CreateDXGIFactory1(ref factoryId, out factory), "CreateDXGIFactory1");
        factory = NonNull(factory, "CreateDXGIFactory1");
        nint selected = 0;
        nuint largestMemory = 0;
        try
        {
            for (uint index = 0; ; index++)
            {
                nint adapter = 0;
                int result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(factory, 12))(factory, index, &adapter);
                if (result < 0)
                {
                    if (result == unchecked((int)0x887A0002)) break; // DXGI_ERROR_NOT_FOUND：枚举结束
                    Check(result, "IDXGIFactory1.EnumAdapters1");
                }
                try
                {
                    AdapterDescription description;
                    Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Method(adapter, 10))(adapter, &description),
                        "IDXGIAdapter1.GetDesc1");
                    if ((description.Flags & 2) == 0 && (selected == 0 || description.DedicatedVideoMemory > largestMemory))
                    {
                        Release(ref selected);
                        selected = adapter;
                        adapter = 0;
                        largestMemory = description.DedicatedVideoMemory;
                        AdapterName = new string(description.Description);
                    }
                }
                finally { Release(ref adapter); }
            }
            if (selected == 0) throw new InvalidOperationException("没有可用的硬件 D3D11 适配器。");
            Check(D3D11CreateDevice(selected, 0, 0, 0, new uint[] { 0xb000 }, 1, 7, out _device, out uint level, out _context),
                "D3D11CreateDevice(Hardware)");
            if (_device == 0 || _context == 0) throw new InvalidOperationException("D3D11CreateDevice 返回空设备或空上下文。");
            FeatureLevel = level switch
            {
                0xb000 => "11.0", 0xb100 => "11.1", 0xc000 => "12.0", 0xc100 => "12.1", _ => $"0x{level:X}"
            };
        }
        finally { Release(ref selected); Release(ref factory); }
    }

    private void CompileShader()
    {
        byte[] source = Encoding.UTF8.GetBytes(Shader);
        nint code = 0, errors = 0;
        try
        {
            int result = D3DCompile(source, (nuint)source.Length, "MediaTools.LutPreview", 0, 0,
                "main", "cs_5_0", 0x8800, 0, out code, out errors);
            if (result < 0)
            {
                string message = errors == 0 ? "无编译器输出" : Marshal.PtrToStringAnsi(
                    ((delegate* unmanaged[Stdcall]<nint, nint>)Method(errors, 3))(errors)) ?? "无编译器输出";
                throw new InvalidOperationException($"LUT 着色器编译失败 (HRESULT=0x{result:X8})：{message}");
            }
            nint bytes = ((delegate* unmanaged[Stdcall]<nint, nint>)Method(code, 3))(code);
            nuint length = ((delegate* unmanaged[Stdcall]<nint, nuint>)Method(code, 4))(code);
            if (bytes == 0 || length == 0) throw new InvalidOperationException("LUT 着色器编译结果为空。");
            nint shader = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)Method(_device, 18))(_device, bytes, length, 0, &shader),
                "CreateComputeShader");
            _shader = NonNull(shader, "CreateComputeShader");
        }
        finally { Release(ref errors); Release(ref code); }
    }

    /// <summary>渲染一帧；任何一步失败都抛异常，绝不留静默失败。</summary>
    public byte[] Render(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength) =>
        Render(rgba, width, height, lut, strength, destination: null, bgraPremultiplied: false);

    public byte[] Render(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength,
        byte[]? destination, bool bgraPremultiplied, Action? beforeMap = null)
    {
        ObjectDisposedException.ThrowIf(_disposed || _device == 0 || _context == 0, this);
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "渲染尺寸必须为正。");
        if (rgba.Length != checked(width * height * 4)) throw new ArgumentException("RGBA 缓冲区尺寸无效。", nameof(rgba));
        if (destination is not null && destination.Length != rgba.Length)
            throw new ArgumentException("输出缓冲区尺寸无效。", nameof(destination));

        // 设备被驱动重置（TDR/拔显卡）后所有调用都会静默失败，必须先查一次真实原因码。
        Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(_device, 39))(_device), "GetDeviceRemovedReason");

        UploadLut(lut);
        EnsureFrame(width, height);
        fixed (byte* pixels = rgba.Span)
            UpdateSubresource(_input, pixels, (uint)(width * 4));

        Vector3 inverse = Vector3.One / (lut.DomainMax - lut.DomainMin);
        float* parameters = stackalloc float[12]
        {
            lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z, strength,
            inverse.X, inverse.Y, inverse.Z, lut.Size,
            bgraPremultiplied ? 1f : 0f, 0f, 0f, 0f
        };
        UpdateSubresource(_constants, parameters, 0);

        nint* views = stackalloc nint[2] { _inputView, _lutView };
        nint sampler = _sampler, constants = _constants, outputView = _outputView;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 67))(_context, 0, 2, views);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(_context, 68))(_context, 0, 1, &outputView, null);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Method(_context, 69))(_context, _shader, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 70))(_context, 0, 1, &sampler);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 71))(_context, 0, 1, &constants);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Method(_context, 41))(_context,
            ((uint)width + 15) / 16, ((uint)height + 15) / 16, 1);
        try
        {
            nint none = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(_context, 68))(_context, 0, 1, &none, null);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Method(_context, 47))(_context, _staging, _output);
            ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, 111))(_context); // Flush
            // GPU 执行着色和暂存拷贝时，当前线程可同步处理只读原图。
            beforeMap?.Invoke();
            MappedSubresource mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)Method(_context, 14))(
                _context, _staging, 0, 1, 0, &mapped), "Map(暂存纹理)");
            try
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int>)Method(_device, 39))(_device), "GetDeviceRemovedReason(回读)");
                if (mapped.Data == 0) throw new InvalidOperationException("Map 返回空指针，D3D11 回读失败。");
                if (mapped.RowPitch < (uint)(width * 4))
                    throw new InvalidOperationException($"Map 行距异常（RowPitch={mapped.RowPitch} < {width * 4}）。");
                byte[] result = destination ?? new byte[rgba.Length];
                if (mapped.RowPitch == (uint)(width * 4))
                {
                    new ReadOnlySpan<byte>((byte*)mapped.Data, rgba.Length).CopyTo(result);
                }
                else
                {
                    int rowBytes = width * 4;
                    for (int row = 0; row < height; row++)
                        new ReadOnlySpan<byte>((byte*)mapped.Data + (nuint)row * mapped.RowPitch, rowBytes)
                            .CopyTo(result.AsSpan(row * rowBytes, rowBytes));
                }
                return result;
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Method(_context, 15))(_context, _staging, 0); }
        }
        finally
        {
            // 解绑，避免下一帧误用上一帧的视图（等价 ClearState，但不抹掉设备状态）。
            nint[] cleared = new nint[2];
            fixed (nint* clear = cleared)
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 67))(_context, 0, 2, clear);
            nint zero = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 70))(_context, 0, 1, &zero);
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 71))(_context, 0, 1, &zero);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Method(_context, 69))(_context, 0, 0, 0);
        }
    }

    /// <summary>构造期自检：用已知强偏色 LUT 渲一张小图，确认像素真的被改动、alpha 保住。失败即抛。</summary>
    public void SelfTest()
    {
        const int size = 2;
        var values = new Vector3[size * size * size];
        for (int index = 0; index < values.Length; index++)
        {
            int red = index % size, green = index / size % size, blue = index / (size * size);
            values[index] = new Vector3(
                Math.Clamp(red * 1.2f + 0.15f, 0, 1),
                Math.Clamp(green * 0.5f, 0, 1),
                Math.Clamp(blue * 0.2f, 0, 1));
        }
        var lut = new CubeLut(size, values, "selftest", Vector3.Zero, Vector3.One);
        const int width = 8, height = 8;
        byte[] rgba = new byte[width * height * 4];
        for (int index = 0; index < width * height; index++)
        {
            rgba[index * 4] = (byte)(index * 3 % 256);
            rgba[index * 4 + 1] = (byte)(255 - index * 2 % 256);
            rgba[index * 4 + 2] = (byte)(index * 5 % 256);
            rgba[index * 4 + 3] = 255;
        }
        byte[] rendered = Render(rgba, width, height, lut, 1f);
        int changed = 0;
        for (int index = 0; index < rgba.Length; index++)
        {
            if (index % 4 == 3) continue;
            if (rendered[index] != rgba[index]) changed++;
        }
        if (changed == 0) throw new InvalidOperationException("D3D11 自检失败：输出与输入逐字节相同，GPU 路径实际未生效。");
        for (int index = 3; index < rendered.Length; index += 4)
            if (rendered[index] != 255) throw new InvalidOperationException("D3D11 自检失败：输出 alpha 未保持不透明。");
    }

    private void UploadLut(CubeLut lut)
    {
        if (_lutTexture != 0 && _lutSize == lut.Size && ReferenceEquals(_lastLut, lut)) return;
        if (_lutTexture != 0 && _lutSize == lut.Size && _lutValues is not null && lut.Values.AsSpan().SequenceEqual(_lutValues))
        {
            _lastLut = lut;
            return;
        }
        Release(ref _lutView);
        Release(ref _lutTexture);
        _lastLut = null;
        _lutValues = null;
        var values = new Vector4[lut.Values.Length];
        for (int index = 0; index < values.Length; index++) values[index] = new Vector4(lut.Values[index], 1);
        var description = new Texture3DDescription
        {
            Width = (uint)lut.Size, Height = (uint)lut.Size, Depth = (uint)lut.Size,
            MipLevels = 1, Format = 2, Usage = 1, BindFlags = 8
        };
        fixed (Vector4* pixels = values)
        {
            var initial = new SubresourceData
            {
                Data = pixels, RowPitch = (uint)lut.Size * 16, SlicePitch = (uint)lut.Size * (uint)lut.Size * 16
            };
            nint texture = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, Texture3DDescription*, SubresourceData*, nint*, int>)Method(_device, 6))(
                _device, &description, &initial, &texture), "CreateTexture3D(LUT)");
            _lutTexture = NonNull(texture, "CreateTexture3D(LUT)");
        }
        _lutView = CreateView(_lutTexture, 7, "CreateShaderResourceView(LUT)");
        _lutValues = (Vector3[])lut.Values.Clone();
        _lutSize = lut.Size;
        _lastLut = lut;
    }

    private void EnsureFrame(int width, int height)
    {
        if (_width == width && _height == height && _input != 0 && _output != 0 && _staging != 0) return;
        ReleaseFrame();
        var description = new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = 28, SampleCount = 1, SampleQuality = 0, Usage = 0, BindFlags = 8
        };
        _input = CreateTexture2D(description, "CreateTexture2D(输入帧)");
        _inputView = CreateView(_input, 7, "CreateShaderResourceView(输入帧)");
        description.Format = 42;
        description.BindFlags = 0x80;
        _output = CreateTexture2D(description, "CreateTexture2D(输出 UAV)");
        _outputView = CreateView(_output, 8, "CreateUnorderedAccessView(输出)");
        description.Usage = 3;
        description.BindFlags = 0;
        description.CpuAccessFlags = 0x20000;
        _staging = CreateTexture2D(description, "CreateTexture2D(回读暂存)");
        _width = width;
        _height = height;
    }

    private nint CreateTexture2D(Texture2DDescription description, string step)
    {
        nint texture = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDescription*, SubresourceData*, nint*, int>)Method(_device, 5))(
            _device, &description, null, &texture), step);
        return NonNull(texture, step);
    }

    private nint CreateView(nint resource, int slot, string step)
    {
        nint view = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Method(_device, slot))(_device, resource, 0, &view), step);
        return NonNull(view, step);
    }

    private void UpdateSubresource(nint resource, void* data, uint rowPitch)
    {
        // 资源非空由构造期 NonNull(...) 与 EnsureFrame 的存在性判断保证，这里不再重复判空。
        ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)Method(_context, 48))(
            _context, resource, 0, 0, data, rowPitch, 0);
    }

    private static nint NonNull(nint value, string step) =>
        value != 0 ? value : throw new InvalidOperationException(step + " 返回空对象。");

    private void ReleaseFrame()
    {
        Release(ref _inputView); Release(ref _outputView);
        Release(ref _input); Release(ref _output); Release(ref _staging);
        _width = _height = 0;
    }

    internal void ReleaseMedia()
    {
        if (_disposed) return;
        ReleaseFrame();
        Release(ref _lutView); Release(ref _lutTexture);
        _lastLut = null;
        _lutValues = null;
        _lutSize = 0;
        if (_device != 0 && _context != 0)
        {
            int removed = ((delegate* unmanaged[Stdcall]<nint, int>)Method(_device, 39))(_device);
            if (removed >= 0)
                ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, 111))(_context);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        ReleaseMedia();
        Release(ref _constants); Release(ref _sampler); Release(ref _shader);
        Release(ref _context); Release(ref _device);
    }

    private static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];

    private static void Check(int result, string step)
    {
        if (result >= 0) return;
        throw new InvalidOperationException($"{step} 失败 (HRESULT=0x{result:X8})：" + Marshal.GetExceptionForHR(result)?.Message);
    }

    private static void Release(ref nint instance)
    {
        nint previous = instance;
        instance = 0;
        if (previous != 0) ((delegate* unmanaged[Stdcall]<nint, uint>)Method(previous, 2))(previous);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Texture2DDescription
    {
        public uint Width, Height, MipLevels, ArraySize, Format, SampleCount, SampleQuality, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Texture3DDescription
    {
        public uint Width, Height, Depth, MipLevels, Format, Usage, BindFlags, CpuAccessFlags, MiscFlags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BufferDescription { public uint ByteWidth, Usage, BindFlags, CpuAccessFlags, MiscFlags, StructureByteStride; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SubresourceData { public void* Data; public uint RowPitch, SlicePitch; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MappedSubresource { public nint Data; public uint RowPitch, DepthPitch; }
    [StructLayout(LayoutKind.Sequential)]
    private struct SamplerDescription
    {
        public uint Filter, AddressU, AddressV, AddressW;
        public float MipLodBias;
        public uint MaxAnisotropy, ComparisonFunction;
        public fixed float BorderColor[4];
        public float MinLod, MaxLod;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct AdapterDescription
    {
        public fixed char Description[128];
        public uint VendorId, DeviceId, SubSysId, Revision;
        public nuint DedicatedVideoMemory, DedicatedSystemMemory, SharedSystemMemory;
        public long AdapterLuid;
        public uint Flags;
    }

    [DllImport("dxgi.dll", ExactSpelling = true)]
    private static extern int CreateDXGIFactory1(ref Guid identifier, out nint factory);
    [DllImport("d3d11.dll", ExactSpelling = true)]
    private static extern int D3D11CreateDevice(nint adapter, uint driverType, nint software, uint flags,
        uint[] featureLevels, uint featureLevelCount, uint sdkVersion, out nint device, out uint featureLevel, out nint context);
    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] source, nuint length, string sourceName, nint defines, nint include,
        string entryPoint, string target, uint flags, uint effectFlags, out nint code, out nint errors);
}
