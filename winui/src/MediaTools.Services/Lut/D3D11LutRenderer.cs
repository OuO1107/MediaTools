#nullable enable
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace MediaTools.Services.Lut;

internal sealed unsafe class D3D11LutRenderer : IDisposable
{
    private nint _device, _context, _shader, _sampler, _constants;
    private nint _lutTexture, _lutView, _input, _inputView, _output, _outputView, _staging;
    private Vector3[]? _lutValues;
    private int _lutSize, _width, _height;
    public string AdapterName { get; private set; } = string.Empty;

    private const string Shader = """
        Texture2D<float4> Source : register(t0);
        Texture3D<float4> Grid : register(t1);
        SamplerState LinearClamp : register(s0);
        RWTexture2D<uint> Target : register(u0);
        cbuffer Parameters : register(b0) { float4 MinimumStrength; float4 InverseSpanSize; };
        [numthreads(16, 16, 1)]
        void main(uint3 id : SV_DispatchThreadID)
        {
            uint width, height;
            Source.GetDimensions(width, height);
            if (id.x >= width || id.y >= height) return;
            float4 source = Source.Load(int3(id.xy, 0));
            float3 position = saturate((source.rgb - MinimumStrength.xyz) * InverseSpanSize.xyz);
            float3 uvw = (position * (InverseSpanSize.w - 1.0) + 0.5) / InverseSpanSize.w;
            float3 mapped = saturate(Grid.SampleLevel(LinearClamp, uvw, 0).rgb);
            uint3 rgb = (uint3)round(saturate(lerp(source.rgb, mapped, MinimumStrength.w)) * 255.0);
            uint alpha = (uint)round(source.a * 255.0);
            Target[id.xy] = rgb.r | (rgb.g << 8) | (rgb.b << 16) | (alpha << 24);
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
            nint created;
            Check(((delegate* unmanaged[Stdcall]<nint, SamplerDescription*, nint*, int>)Method(_device, 23))(_device, &sampler, &created));
            _sampler = created;
            var buffer = new BufferDescription { ByteWidth = 32, BindFlags = 4 };
            Check(((delegate* unmanaged[Stdcall]<nint, BufferDescription*, SubresourceData*, nint*, int>)Method(_device, 3))(_device, &buffer, null, &created));
            _constants = created;
        }
        catch { Dispose(); throw; }
    }

    private void CreateHardwareDevice()
    {
        Guid factoryId = new("770aae78-f26f-4dba-a829-253c83d1b387");
        Check(CreateDXGIFactory1(ref factoryId, out nint factory));
        nint selected = 0;
        nuint largestMemory = 0;
        try
        {
            for (uint index = 0; ; index++)
            {
                nint adapter = 0;
                int result = ((delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)Method(factory, 12))(factory, index, &adapter);
                if (result == unchecked((int)0x887A0002)) break;
                Check(result);
                try
                {
                    AdapterDescription description;
                    Check(((delegate* unmanaged[Stdcall]<nint, AdapterDescription*, int>)Method(adapter, 10))(adapter, &description));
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
            Check(D3D11CreateDevice(selected, 0, 0, 0, new uint[] { 0xb000 }, 1, 7,
                out _device, out _, out _context));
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
                nint message = errors == 0 ? 0 : ((delegate* unmanaged[Stdcall]<nint, nint>)Method(errors, 3))(errors);
                throw new InvalidOperationException("LUT 着色器编译失败：" + Marshal.PtrToStringAnsi(message));
            }
            nint bytes = ((delegate* unmanaged[Stdcall]<nint, nint>)Method(code, 3))(code);
            nuint length = ((delegate* unmanaged[Stdcall]<nint, nuint>)Method(code, 4))(code);
            nint shader;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nuint, nint, nint*, int>)Method(_device, 18))(_device, bytes, length, 0, &shader));
            _shader = shader;
        }
        finally { Release(ref errors); Release(ref code); }
    }

    public byte[] Render(ReadOnlyMemory<byte> rgba, int width, int height, CubeLut lut, float strength)
    {
        ObjectDisposedException.ThrowIf(_device == 0, this);
        UploadLut(lut);
        EnsureFrame(width, height);
        fixed (byte* pixels = rgba.Span)
            Update(_input, pixels, (uint)width * 4);
        Vector3 inverse = Vector3.One / (lut.DomainMax - lut.DomainMin);
        float* parameters = stackalloc float[8]
        {
            lut.DomainMin.X, lut.DomainMin.Y, lut.DomainMin.Z, strength,
            inverse.X, inverse.Y, inverse.Z, lut.Size
        };
        Update(_constants, parameters, 0);
        nint* views = stackalloc nint[2] { _inputView, _lutView };
        nint sampler = _sampler, constants = _constants, outputView = _outputView;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 67))(_context, 0, 2, views);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(_context, 68))(_context, 0, 1, &outputView, null);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, uint, void>)Method(_context, 69))(_context, _shader, 0, 0);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 70))(_context, 0, 1, &sampler);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Method(_context, 71))(_context, 0, 1, &constants);
        try
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Method(_context, 41))(_context, ((uint)width + 15) / 16, ((uint)height + 15) / 16, 1);
            outputView = 0;
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Method(_context, 68))(_context, 0, 1, &outputView, null);
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)Method(_context, 47))(_context, _staging, _output);
            MappedSubresource mapped;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, uint, uint, uint, MappedSubresource*, int>)Method(_context, 14))(_context, _staging, 0, 1, 0, &mapped));
            try
            {
                byte[] result = new byte[rgba.Length];
                for (int row = 0; row < height; row++)
                    new ReadOnlySpan<byte>((byte*)mapped.Data + (nuint)row * mapped.RowPitch, width * 4)
                        .CopyTo(result.AsSpan(row * width * 4, width * 4));
                return result;
            }
            finally { ((delegate* unmanaged[Stdcall]<nint, nint, uint, void>)Method(_context, 15))(_context, _staging, 0); }
        }
        finally
        {
            ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, 110))(_context);
        }
    }

    private void UploadLut(CubeLut lut)
    {
        if (_lutSize == lut.Size && _lutValues is not null && lut.Values.AsSpan().SequenceEqual(_lutValues)) return;
        Release(ref _lutView);
        Release(ref _lutTexture);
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
            nint texture;
            Check(((delegate* unmanaged[Stdcall]<nint, Texture3DDescription*, SubresourceData*, nint*, int>)Method(_device, 6))(_device, &description, &initial, &texture));
            _lutTexture = texture;
        }
        _lutView = CreateView(_lutTexture, 7);
        _lutValues = (Vector3[])lut.Values.Clone();
        _lutSize = lut.Size;
    }

    private void EnsureFrame(int width, int height)
    {
        if (_width == width && _height == height) return;
        ReleaseFrame();
        var description = new Texture2DDescription
        {
            Width = (uint)width, Height = (uint)height, MipLevels = 1, ArraySize = 1,
            Format = 28, SampleCount = 1, BindFlags = 8
        };
        _input = CreateTexture2D(description);
        _inputView = CreateView(_input, 7);
        description.Format = 42;
        description.BindFlags = 0x80;
        _output = CreateTexture2D(description);
        _outputView = CreateView(_output, 8);
        description.Usage = 3;
        description.BindFlags = 0;
        description.CpuAccessFlags = 0x20000;
        _staging = CreateTexture2D(description);
        _width = width;
        _height = height;
    }

    private nint CreateTexture2D(Texture2DDescription description)
    {
        nint texture;
        Check(((delegate* unmanaged[Stdcall]<nint, Texture2DDescription*, SubresourceData*, nint*, int>)Method(_device, 5))(_device, &description, null, &texture));
        return texture;
    }

    private nint CreateView(nint resource, int slot)
    {
        nint view;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)Method(_device, slot))(_device, resource, 0, &view));
        return view;
    }

    private void Update(nint resource, void* data, uint rowPitch)
        => ((delegate* unmanaged[Stdcall]<nint, nint, uint, nint, void*, uint, uint, void>)Method(_context, 48))(_context, resource, 0, 0, data, rowPitch, 0);

    private void ReleaseFrame()
    {
        Release(ref _inputView); Release(ref _outputView);
        Release(ref _input); Release(ref _output); Release(ref _staging);
        _width = _height = 0;
    }

    public void Dispose()
    {
        if (_context != 0) ((delegate* unmanaged[Stdcall]<nint, void>)Method(_context, 110))(_context);
        ReleaseFrame();
        Release(ref _lutView); Release(ref _lutTexture);
        Release(ref _constants); Release(ref _sampler); Release(ref _shader);
        Release(ref _context); Release(ref _device);
        _lutValues = null;
    }

    private static nint Method(nint instance, int slot) => (*(nint**)instance)[slot];
    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);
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
