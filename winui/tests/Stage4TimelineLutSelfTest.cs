#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using MediaTools.Modules.Lut;
using MediaTools.Services.Resolve;
using MediaTools.WinUI.Pages;

internal static class Stage4TimelineLutSelfTest
{
    private static int _checks;
    private static void Check(bool value,string label) { if (!value) throw new InvalidOperationException("FAIL "+label); _checks++; Console.WriteLine("PASS "+label); }
    public static int Main(string[] args)
    {
        if (args.Length is not (3 or 4)) throw new ArgumentException("参数：项目目录、隔离证据目录、FFmpeg");
        string root=Path.GetFullPath(args[0]), evidence=Path.GetFullPath(args[1]);
        if ((!evidence.StartsWith(root+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) && !evidence.StartsWith(root+"-archive"+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase)) || Directory.Exists(evidence)) throw new ArgumentException("证据目录必须是本项目或其外部归档目录内的新目录");
        Directory.CreateDirectory(evidence);
        Check(Stage4Interaction.Percent(52,852,52)==0,"时间线起点映射");
        Check(Stage4Interaction.Percent(452,852,52)==50,"时间线中心映射");
        Check(Stage4Interaction.Percent(852,852,52)==100,"时间线终点映射");
        Check(Stage4Interaction.Percent(-50,852,52)==0 && Stage4Interaction.Percent(999,852,52)==100,"时间线越界截断");
        Check(Stage4Interaction.Percent(20,20,52)==0 && Stage4Interaction.Percent(double.NaN,500)==0,"窄画板与非法位置");
        using var json=JsonDocument.Parse("{\"duration\":10000000,\"fps\":25,\"canvas_config\":{\"width\":1920,\"height\":1080},\"materials\":{\"videos\":[{\"id\":\"v\",\"path\":\"real.mp4\"}],\"audios\":[{\"id\":\"a\",\"name\":\"真实音频\",\"waveform\":[0.1,0.4,1]}],\"transitions\":[{\"id\":\"fx\"}]},\"tracks\":[{\"type\":\"video\",\"segments\":[{\"material_id\":\"v\",\"target_timerange\":{\"start\":2000000,\"duration\":3000000},\"speed\":2,\"extra_material_refs\":[\"fx\"]}]},{\"type\":\"video\",\"segments\":[{\"material_id\":\"v\",\"target_timerange\":{\"start\":0,\"duration\":1000000}}]},{\"type\":\"text\",\"segments\":[{\"target_timerange\":{\"start\":0,\"duration\":1000000}}]},{\"type\":\"audio\",\"segments\":[{\"material_id\":\"a\",\"target_timerange\":{\"start\":0,\"duration\":1000000}}]},{\"type\":\"audio\",\"segments\":[{\"material_id\":\"a\",\"target_timerange\":{\"start\":0,\"duration\":1000000}}]}]}");
        var timeline=Stage4Timeline.Parse(json.RootElement);
        Check(timeline.Duration==10 && timeline.Fps==25 && timeline.Resolution=="1920×1080","真实草稿五项元数据");
        Check(timeline.Clips.Select(clip=>clip.Lane).Order().SequenceEqual(new[]{"T1","V2","V1","A1","A2"}.Order()),"真实五轨布局");
        Check(timeline.Clips[0].Start==2 && timeline.Clips[0].Duration==3,"微秒片段映射");
        Check(timeline.Flags.Any(flag=>flag.Label=="转场" && flag.Start==2) && timeline.Flags.Any(flag=>flag.Label=="变速 2x"),"真实黄旗位置与标签");
        Check(timeline.Flags.Any(flag=>flag.Label=="文字样式"),"字幕不支持样式提示");
        Check(timeline.Clips[3].Waveform.SequenceEqual(new[]{.1,.4,1}),"草稿真实波形无随机样本");
        Check(Stage4Timeline.Read(Path.Combine(evidence,"missing.json")).Error.Length>0,"缺失草稿不伪造数据");
        using var malformed=JsonDocument.Parse("null"); Check(Stage4Timeline.Parse(malformed.RootElement).Error.Length>0,"非法草稿结构安全返回");
        var compare=new Stage4CompareState(); compare.Enter();
        Check(compare.Split==50 && compare.VisibleMode=="wipe","LUT初始分屏50%");
        compare.Move(0); Check(compare.Split==5,"LUT分屏左边界"); compare.Move(100); Check(compare.Split==95,"LUT分屏右边界");
        compare.Center(); Check(compare.Split==50,"双击归中50%"); compare.Hold(true); Check(compare.VisibleMode=="original","按住反斜杠原图"); compare.Hold(false); Check(compare.VisibleMode=="wipe","松开恢复分屏");
        compare.Select("result"); compare.Hold(true); compare.Hold(false); Check(compare.VisibleMode=="result","松开恢复纯结果");
        compare.Hold(true); compare.Leave(); Check(!compare.Active && !compare.OriginalHeld,"离页清理按键状态"); compare.Enter(); Check(compare.VisibleMode=="result","返回保留比较模式");
        Check(Stage4Interaction.Wheel(100,120,false,200)==101,"滚轮加1%"); Check(Stage4Interaction.Wheel(100,-120,true,200)==90,"Shift滚轮减10%");
        Check(Stage4Interaction.Wheel(200,120,true,200)==200 && Stage4Interaction.Wheel(0,-120,true,100)==0,"参数轮调边界");
        Check(Stage4Interaction.Scrub(100,15,200)==115 && Stage4Interaction.Scrub(0,-100,100)==0,"数值横向Scrub与边界");
        Check(Stage4Interaction.TryValue("123%",200,out double number) && number==123,"精确内联输入"); Check(!Stage4Interaction.TryValue("NaN",200,out _) && !Stage4Interaction.TryValue("错误",200,out _),"拒绝非法参数");
        Check(Stage4Interaction.TryValue("300",200,out number) && number==200,"内联输入限幅");
        Check(Stage4Interaction.FramePosition(1000,1,50,10000)==1020,"真实50fps步进"); Check(Stage4Interaction.FramePosition(1000,10,25,10000)==1400,"Shift10帧步进"); Check(Stage4Interaction.FramePosition(0,-10,25,10000)==0 && Stage4Interaction.FramePosition(9999,1,25,10000)==9960,"视频头尾截断");
        foreach (var (fps, expected) in new[] { (59.94, 2002), (29.97, 4004), (23.976, 5005), (25.0, 4800) })
        {
            long position = 0;
            for (int i = 0; i < 120; i++) position = Stage4Interaction.FramePosition(position, 1, fps, 12000);
            Check(position == expected && position == Stage4Interaction.FramePosition(0, 120, fps, 12000), $"{fps} 逐帧与跳帧一致，{position} ms");
            for (int i = 0; i < 120; i++) position = Stage4Interaction.FramePosition(position, -1, fps, 12000);
            Check(position == 0, $"{fps} 后退 120 帧回到起点");
        }
        StaticChecks(root);
        ExportChecks(evidence);
        WaveformCheck(evidence,args[^1]);
        Console.WriteLine($"Stage4TimelineLutSelfTest: {_checks} checks PASS at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}"); return 0;
    }
    private static void StaticChecks(string root)
    {
        string pages=Path.Combine(root,"winui/src/MediaTools.WinUI/Pages");
        string lut=File.ReadAllText(Path.Combine(pages,"LutSplitPage.xaml.cs")), studio=File.ReadAllText(Path.Combine(pages,"LutSplitPage.Studio.cs"));
        Check(lut.Contains("LeaveStudioPage();") && studio.Contains("Unloaded += OnStudioUnloaded") && studio.Contains("_operation?.Cancel(); InvalidatePreview(); CloseVideo();"),"导航与Unloaded停止播放取消预览接线");
        Check(lut.Contains("_active && !source.IsCancellationRequested") && lut.Contains("referenceVersion == _referenceVersion"),"在途预览迟到结果隔离");
        Check(lut.Contains("QueuePreview();") && studio.Contains("OriginalImage.Source=null; ResultImage.Source=null"),"返回重排与离页释放图像");
        Check(studio.Contains("InputFocused()") && studio.Contains("TextBox or NumberBox or PasswordBox"),"输入焦点屏蔽快捷键");
        Check(studio.Contains("width<=1080") && studio.Contains("width<=760"),"LUT页内断点");
        Check(lut.Contains("LutVideoPreview.ProbeAsync") && lut.Contains("_videoFps") && !lut.Contains("const long VideoStepMilliseconds"),"视频探测使用 FFmpeg 实际帧率并接线");
        string support=File.ReadAllText(Path.Combine(pages,"TimelinePage.Studio.cs"));
        Check(support.Contains("CanvasControl") && support.Contains("CanvasDashStyle.Dash")
            && support.Contains("_timeline.Flags") && support.Contains("clip.Waveform")
            && support.Contains("ReadColor(\"StudioAccentBrush\")") && support.Contains("OnTimelineMoved"),"Win2D轨道、波形、黄旗、强调色与拖拽接线");
        Check(support.Contains("Milliseconds(350)") && support.Contains("AnimationsEnabled"),"350ms完成卡与系统动画偏好");
        XNamespace x="http://schemas.microsoft.com/winfx/2006/xaml";
        var tokens=XDocument.Load(Path.Combine(root,"winui/src/MediaTools.WinUI/Themes/StudioTokens.xaml")).Descendants().Attributes(x+"Key").Select(attr=>attr.Value).ToHashSet();
        foreach (string name in new[]{"TimelinePage.xaml","LutSplitPage.xaml"})
        {
            string text=File.ReadAllText(Path.Combine(pages,name)); XDocument.Parse(text);
            Check(Regex.Matches(text,@"\{(?:ThemeResource|StaticResource)\s+(Studio\w+)").All(match=>tokens.Contains(match.Groups[1].Value)),name+"无悬空Token");
            Check(!Regex.IsMatch(text,@"(?i)(?:Accent[^=]*|Fill|Background)\s*=\s*\""#(?:0078D4|D96B27|FF8C00)"),name+"无固定强调色");
            if(name=="LutSplitPage.xaml")
                Check(!text.Contains("<Expander") && text.Contains("LutSwitcherFlyout"),"LUT 目录快切保持 Flyout 浮层语义，不套 Expander");
        }
        string timelineXaml=File.ReadAllText(Path.Combine(pages,"TimelinePage.xaml"));
        Check(timelineXaml.Contains("<Expander x:Name=\"TimelineDetailSection\"")
            && timelineXaml.Contains("<Expander x:Name=\"AdvancedExpander\" Header=\"输出目录与日志设置\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"TimelineAdvancedToggle\">")
            && timelineXaml.Contains("<Expander x:Name=\"DetailsExpander\" Header=\"查看诊断日志\" Style=\"{StaticResource StudioExpanderStyle}\" AutomationProperties.AutomationId=\"TimelineDetailsToggle\">")
            && timelineXaml.Contains("AutomationProperties.AutomationId=\"TimelineDetailToggleButton\"")
            && timelineXaml.Contains("AutomationProperties.AutomationId=\"TimelineDetailsToggle\"")
            && !timelineXaml.Contains("OnToggleAdvanced")
            && !timelineXaml.Contains("OnToggleDetails")
            && !timelineXaml.Contains("OnToggleDetailPanel"),
            "TimelinePage 折叠区块统一标准 Expander 并保留原 AutomationId");
        Check(!new LutSplitRequest("export","input.cube","output.cube").Overwrite,"服务参数不启用覆盖");
    }
    private static void ExportChecks(string evidence)
    {
        string input=Path.Combine(evidence,"中文原始.cube");
        var lines=new StringBuilder("TITLE \"中文原始\"\nLUT_3D_SIZE 2\nDOMAIN_MIN 0 0 0\nDOMAIN_MAX 1 1 1\n");
        for(int blue=0;blue<2;blue++) for(int green=0;green<2;green++) for(int red=0;red<2;red++) lines.AppendLine($"{red} {green} {blue}");
        File.WriteAllText(input,lines.ToString(),new UTF8Encoding(false)); byte[] original=SHA256.HashData(File.ReadAllBytes(input));
        var cubeDomain = MediaTools.Services.Lut.CubeLut.Load(input);
        Check(cubeDomain.DomainMin == System.Numerics.Vector3.Zero && cubeDomain.DomainMax == System.Numerics.Vector3.One,"LUT域元信息取统一解析结果不虚构");
        var request=new LutSplitRequest("export",input,Path.Combine(evidence,"exports"),"all");
        var service=new LutSplitService();
        var result=service.Run(request);
        Check(result.Success && result.Outputs.Count==4 && result.Outputs.All(File.Exists),"原生 C# 批量导出 4 份：" + result.Message);
        foreach(string path in result.Outputs)
        {
            byte[] bytes=File.ReadAllBytes(path); string text=new UTF8Encoding(false,true).GetString(bytes);
            Check(!bytes.Take(3).SequenceEqual(new byte[]{239,187,191}) && text.Contains("中文原始"),"UTF-8无BOM中文TITLE "+Path.GetFileName(path));
            Check(text.Contains("DOMAIN_MIN 0.000000 0.000000 0.000000") && text.Contains("DOMAIN_MAX 1.000000 1.000000 1.000000"),"DOMAIN六位小数 "+Path.GetFileName(path));
            Check(text.Split('\n').Select(line=>line.TrimEnd('\r')).Where(line=>Regex.IsMatch(line,@"^\d")).All(line=>Regex.IsMatch(line,@"^\d\.\d{6} \d\.\d{6} \d\.\d{6}$")),"全部采样六位小数 "+Path.GetFileName(path));
        }
        string orig=result.Outputs.Single(path=>path.Contains("_original_"));
        var samples=File.ReadAllLines(orig).Where(line=>Regex.IsMatch(line,@"^\d")).Select(line=>line.Split(' ').Select(value=>double.Parse(value,CultureInfo.InvariantCulture)).ToArray()).ToArray();
        double error=0;for(int index=0;index<8;index++){error=Math.Max(error,Math.Abs(samples[index][0]-(index%2)));error=Math.Max(error,Math.Abs(samples[index][1]-(index/2%2)));error=Math.Max(error,Math.Abs(samples[index][2]-(index/4)));}
        Check(error<=1e-6,"原LUT identity夹具导出误差≤1e-6");
        var hashes=result.Outputs.Select(path=>SHA256.HashData(File.ReadAllBytes(path))).ToArray();
        var second=service.Run(request);
        Check(!second.Success && second.Message.Contains("输出已存在"),"真实同名冲突明确拒绝");
        Check(result.Outputs.Select((path,index)=>SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(hashes[index])).All(value=>value),"冲突后4份文件原字节不变");
        Check(SHA256.HashData(File.ReadAllBytes(input)).SequenceEqual(original),"LUT源文件只读不变");
        using (File.Open(result.Outputs[1], FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var blocked = service.Run(request with { Overwrite = true });
            Check(!blocked.Success && blocked.Outputs.Count == 0, "占用时拒绝报告完成或部分成功");
            Check(result.Outputs.Select((path,index)=>SHA256.HashData(File.ReadAllBytes(path)).SequenceEqual(hashes[index])).All(value=>value),"第二件被锁时四件哈希不变");
        }
    }
    private static void WaveformCheck(string evidence,string ffmpeg)
    {
        string wave=Path.Combine(evidence,"real-tone.wav");using(var writer=new BinaryWriter(File.Create(wave)))
        { int bytes=16000;writer.Write(Encoding.ASCII.GetBytes("RIFF"));writer.Write(bytes+36);writer.Write(Encoding.ASCII.GetBytes("WAVEfmt "));writer.Write(16);writer.Write((short)1);writer.Write((short)1);writer.Write(8000);writer.Write(16000);writer.Write((short)2);writer.Write((short)16);writer.Write(Encoding.ASCII.GetBytes("data"));writer.Write(bytes);for(int index=0;index<8000;index++)writer.Write((short)(Math.Sin(index*2*Math.PI*440/8000)*16384)); }
        var clip=new Stage4Clip("A1",0,1,"tone",Array.Empty<double>(),wave);
        var peaks=Stage4Waveform.ReadAsync(ffmpeg,clip,CancellationToken.None).GetAwaiter().GetResult();
        Check(peaks.Count==256 && peaks.All(peak=>peak>.45 && peak<=.5),"真实FFmpeg PCM峰值波形");
        using var cancelled=new CancellationTokenSource();cancelled.Cancel();var none=Stage4Waveform.ReadAsync(ffmpeg,clip,cancelled.Token).GetAwaiter().GetResult();Check(none.Count==0,"真实波形读取取消安全返回");
    }
}
