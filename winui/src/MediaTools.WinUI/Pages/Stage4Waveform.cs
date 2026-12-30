#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Native;
using MediaTools.Services.Resolve;

namespace MediaTools.WinUI.Pages;

internal static class Stage4Waveform
{
    private sealed record Waveform(double[] Peaks);

    internal static Task<IReadOnlyList<double>> ReadAsync(string ffmpeg, Stage4Clip clip, CancellationToken token)
        => Task.Run<IReadOnlyList<double>>(() =>
        {
            var response = NativeBackendHost.Execute<object, Waveform>("common.waveform.read", new
            {
                ffmpeg,
                source = clip.SourcePath,
                start = clip.SourceStart.ToString("0.000", CultureInfo.InvariantCulture),
                duration = clip.Duration.ToString("0.000", CultureInfo.InvariantCulture),
                samples = Math.Max(1, (long)(clip.Duration * 8000))
            }, getCancellationStatus: () => token.IsCancellationRequested ? 1 : 0);
            return response.Success && response.Payload is { } waveform ? waveform.Peaks : Array.Empty<double>();
        });
}
