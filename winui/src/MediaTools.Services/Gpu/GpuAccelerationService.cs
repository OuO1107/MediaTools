#nullable enable
using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Management;
using MediaTools.Modules.Sorter;

namespace MediaTools.Services.Gpu;

public sealed record GpuAccelerationStatus(string AdapterName, bool DirectMlAvailable, bool D3D11Available,
    bool Win2DAvailable, bool Enabled, string OnnxModelPath, string Message);

public sealed class GpuAccelerationService
{
    public bool EnableGpuAcceleration { get; set; } = true;
    public string OnnxModelPath { get; set; } = string.Empty;
    public Action<string>? Log { get; set; }

    private sealed record NativeGpuPolicy(
        [property: System.Text.Json.Serialization.JsonPropertyName("adapterName")] string AdapterName,
        [property: System.Text.Json.Serialization.JsonPropertyName("directMlAvailable")] bool DirectMlAvailable,
        [property: System.Text.Json.Serialization.JsonPropertyName("d3d11Available")] bool D3D11Available,
        [property: System.Text.Json.Serialization.JsonPropertyName("win2dAvailable")] bool Win2dAvailable,
        [property: System.Text.Json.Serialization.JsonPropertyName("enabled")] bool Enabled,
        [property: System.Text.Json.Serialization.JsonPropertyName("onnxModelPath")] string OnnxModelPath,
        [property: System.Text.Json.Serialization.JsonPropertyName("message")] string Message,
        [property: System.Text.Json.Serialization.JsonPropertyName("logs")] string[] Logs);

    public GpuAccelerationStatus Probe()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            ProbeWindowsAdapter();
        }
        catch (Exception error) { Log?.Invoke("显卡名称探测失败，继续使用 CPU：" + error.Message); }

        // 运行库/DXGI 探测属于系统绑定，策略与日志判定统一交给 Rust。
        bool frameworkFound = false;
        string selectedAdapter = "CPU";
        string unexpectedError = string.Empty;
        if (EnableGpuAcceleration)
        {
            try
            {
                frameworkFound = OnnxOrientationClassifier.TryFindFrameworkRuntimeFile(out _);
                if (frameworkFound)
                    (_, selectedAdapter) = OnnxOrientationClassifier.SelectBestDirectMlAdapter();
            }
            catch (Exception error) { unexpectedError = error.Message; }
        }
        IntPtr d3dLibrary = IntPtr.Zero;
        bool d3d = OperatingSystem.IsWindows() && NativeLibrary.TryLoad("d3d11.dll", out d3dLibrary);
        if (d3d) NativeLibrary.Free(d3dLibrary);
        IntPtr canvasLibrary = IntPtr.Zero;
        bool win2d = OperatingSystem.IsWindows() && NativeLibrary.TryLoad("Microsoft.Graphics.Canvas.dll", out canvasLibrary);
        if (win2d) NativeLibrary.Free(canvasLibrary);
        NativeGpuPolicy policy = OrientNative.Call<NativeGpuPolicy>("orient.gpu.policy", new
        {
            enabled = EnableGpuAcceleration,
            isWindows = OperatingSystem.IsWindows(),
            adapterName = _adapterName,
            frameworkFound,
            selectedAdapter = selectedAdapter ?? string.Empty,
            unexpectedError,
            d3dLoaded = d3d,
            win2dLoaded = win2d,
            onnxModelPath = OnnxModelPath ?? string.Empty
        });
        foreach (string line in policy.Logs) Log?.Invoke(line);
        return new GpuAccelerationStatus(policy.AdapterName, policy.DirectMlAvailable, policy.D3D11Available,
            policy.Win2dAvailable, policy.Enabled, policy.OnnxModelPath, policy.Message);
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
