#nullable enable
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Management;

namespace MediaTools.Services.Gpu;

public sealed record GpuAccelerationStatus(string AdapterName, bool DirectMlAvailable, bool D3D11Available,
    bool Win2DAvailable, bool Enabled, string OnnxModelPath, string Message);

public sealed class GpuAccelerationService
{
    public bool EnableGpuAcceleration { get; set; } = true;
    public string OnnxModelPath { get; set; } = string.Empty;
    public Action<string>? Log { get; set; }

    public GpuAccelerationStatus Probe()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            ProbeWindowsAdapter();
        }
        catch (Exception error) { Log?.Invoke("显卡名称探测失败，继续使用 CPU：" + error.Message); }

        bool dml = false;
        if (EnableGpuAcceleration)
        {
            try
            {
                // 轻量版先尝试绑定 Windows 应用框架内的 onnxruntime.dll，避免探针误报 DML=False；
                // 并按最大显存选择硬件 DXGI 适配器（避免命中虚拟显示器 0 号槽）。
                if (!OnnxOrientationClassifier.TryFindFrameworkRuntimeFile(out _))
                    throw new InvalidOperationException("未找到 ONNX 推理运行库。");
                var (_, adapterName) = OnnxOrientationClassifier.SelectBestDirectMlAdapter();
                if (string.Equals(adapterName, "CPU", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidOperationException("未检测到支持 DirectML 的硬件适配器。");
                dml = true;
            }
            catch (Exception error) { Log?.Invoke("DirectML 不可用，继续使用 CPU：" + error.Message); }
        }
        IntPtr d3dLibrary = IntPtr.Zero;
        bool d3d = OperatingSystem.IsWindows() && NativeLibrary.TryLoad("d3d11.dll", out d3dLibrary);
        if (d3d) NativeLibrary.Free(d3dLibrary);
        IntPtr canvasLibrary = IntPtr.Zero;
        bool win2d = OperatingSystem.IsWindows() && NativeLibrary.TryLoad("Microsoft.Graphics.Canvas.dll", out canvasLibrary);
        if (win2d) NativeLibrary.Free(canvasLibrary);
        return new GpuAccelerationStatus(_adapterName, dml, d3d, win2d, EnableGpuAcceleration,
            OnnxModelPath, dml ? "DirectML 可用" : "CPU 回退可用");
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private void ProbeWindowsAdapter()
    {
            using var search = new ManagementObjectSearcher("SELECT Name FROM Win32_VideoController");
            string adapter = string.Join("; ", search.Get().Cast<ManagementObject>()
                .Select(item => item["Name"]?.ToString()).Where(name => !string.IsNullOrWhiteSpace(name))!);
            if (!string.IsNullOrWhiteSpace(adapter)) _adapterName = adapter;
    }

    private string _adapterName = "未检测到独立显卡";
}
