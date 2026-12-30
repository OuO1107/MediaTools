#nullable enable
using System;
using MediaTools.Modules.Sorter;

namespace MediaTools.Services.Gpu;

/// <summary>
/// 判断视频是否适合交给 D3D11 硬件解码。只认主流硬解普遍支持的 4:2:0 规格；
/// 10bit H.264、4:2:2/4:4:4、ProRes 等专业编码与无法识别的容器一律走软件解码。
/// 样本描述与配置盒规则由 Rust <c>orient.hardware_decode.supported</c> 判定。
/// </summary>
internal static class HardwareDecodeSupport
{
    private sealed record SupportedResponse(bool Supported);

    internal static bool IsSupported(string path)
    {
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(path)) return false;
        try
        {
            return OrientNative.Call<SupportedResponse>("orient.hardware_decode.supported",
                new { path, isWindows = true }).Supported;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
