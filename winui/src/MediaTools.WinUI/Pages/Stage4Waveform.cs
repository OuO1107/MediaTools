#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MediaTools.Services.Resolve;

namespace MediaTools.WinUI.Pages;

internal static class Stage4Waveform
{
    internal static async Task<IReadOnlyList<double>> ReadAsync(string ffmpeg, Stage4Clip clip, CancellationToken token)
    {
        if (!File.Exists(ffmpeg) || !File.Exists(clip.SourcePath)) return Array.Empty<double>();
        var start=new ProcessStartInfo(ffmpeg) { UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach (string argument in new[] { "-hide_banner","-loglevel","error","-nostdin","-ss",clip.SourceStart.ToString("0.000",CultureInfo.InvariantCulture),"-i",clip.SourcePath,"-t",clip.Duration.ToString("0.000",CultureInfo.InvariantCulture),"-vn","-ac","1","-ar","8000","-f","s16le","pipe:1" }) start.ArgumentList.Add(argument);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var process=new Process { StartInfo=start };
        bool started=false;
        try
        {
            if (!process.Start()) return Array.Empty<double>();
            started=true;
            var errors=process.StandardError.ReadToEndAsync(timeout.Token);
            var peaks=new double[256];
            long expected=Math.Max(1,(long)(clip.Duration*8000));
            long sampleIndex=0;
            byte? pending=null;
            var buffer=new byte[8192];
            while (true)
            {
                int count=await process.StandardOutput.BaseStream.ReadAsync(buffer,timeout.Token).ConfigureAwait(false);
                if (count==0) break;
                for (int index=0; index<count; index++)
                {
                    if (pending is null) { pending=buffer[index]; continue; }
                    short sample=(short)(pending.Value | buffer[index]<<8); pending=null;
                    int bucket=(int)Math.Min(255,sampleIndex*256/expected);
                    peaks[bucket]=Math.Max(peaks[bucket],Math.Abs(sample/32768.0)); sampleIndex++;
                }
            }
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); await errors.ConfigureAwait(false);
            return process.ExitCode==0 && sampleIndex>0 ? peaks : Array.Empty<double>();
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or System.ComponentModel.Win32Exception)
        { return Array.Empty<double>(); }
        finally
        {
            if (started && !process.HasExited)
            {
                try { process.Kill(entireProcessTree:true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception or TimeoutException) { }
            }
        }
    }
}
