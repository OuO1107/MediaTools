#nullable enable
using System;
using MediaTools.Services.Native;

namespace MediaTools.Services.Lut;

/// <summary>Loads only the user-installed libmpv DLL through the Rust player host and never starts mpv.exe.</summary>
public static class MpvRuntimeProbe
{
    private sealed class ProbeRequest
    {
        public string Path { get; set; } = string.Empty;
    }

    private sealed class ProbeResponse
    {
        public bool Ok { get; set; }
        public string Reason { get; set; } = string.Empty;
    }

    public static bool TryLoad(string? path, out string reason)
    {
        reason = string.Empty;
        try
        {
            var response = NativeBackendHost.Execute<ProbeRequest, ProbeResponse>(
                "player.mpv.probe", new ProbeRequest { Path = path ?? string.Empty });
            if (response.Success && response.Payload is not null)
            {
                reason = response.Payload.Reason;
                return response.Payload.Ok;
            }
            reason = response.Error ?? "MPV 加载失败";
            return false;
        }
        catch (Exception error)
        {
            reason = "MPV 加载失败：" + error.Message;
            return false;
        }
    }
}
