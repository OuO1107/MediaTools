#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MediaTools.Modules.Lut
{
    public sealed record LutSplitRequest(
        string Action,
        string InputPath,
        string OutputPath = "",
        string Mode = "color",
        int ColorStrength = 100,
        int LightStrength = 100,
        int Protect = 0,
        bool SlogConservative = false,
        string ImagePath = "",
        bool Overwrite = false);

    public sealed class LutSplitResult
    {
        public bool Success { get; init; }
        public bool Cancelled { get; init; }
        public string Message { get; init; } = string.Empty;
        public string Title { get; init; } = string.Empty;
        public int Size { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public IReadOnlyList<string> Outputs { get; init; } = Array.Empty<string>();
        public string Details { get; init; } = string.Empty;
    }

    /// <summary>LUT 本体服务与页面共用的进度事件。</summary>
    public struct LutProgress
    {
        public int Percent;
        public string Message;
    }

    /// <summary>原生 C# LUT 解析、分离、导出和静态预览。</summary>
    public sealed class LutSplitService
    {
        private static readonly string[] Modes = { "color", "light", "original", "rebuild" };

        public LutSplitResult Run(LutSplitRequest request,
            Action<LutProgress>? progress = null, Func<bool>? isCancelled = null)
        {
            var lines = new Queue<string>();
            var timer = Stopwatch.StartNew();
            string? stagingDirectory = null;
            var staged = new List<string>();
            void Log(string line)
            {
                string stamp = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(8)).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
                lines.Enqueue(stamp + " " + (line.Length <= 2048 ? line : line.Substring(0, 2048) + "…"));
                while (lines.Count > 80) lines.Dequeue();
            }
            void Check()
            {
                if (isCancelled?.Invoke() == true) throw new OperationCanceledException("已取消 LUT 处理。");
                if (timer.Elapsed > TimeSpan.FromMinutes(5)) throw new TimeoutException("LUT 处理超过 5 分钟，已停止处理。");
            }
            void Report(int percent, string message)
            {
                Log(message);
                progress?.Invoke(new LutProgress { Percent = percent, Message = message });
            }
            LutSplitResult? result = null;
            try
            {
                ValidateRequest(request);
                if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT")))
                {
                    if (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.InputPath))
                        throw new IOException("隔离模式的 LUT 输入必须位于 TestRoot。");
                    if (request.Action == "preview"
                        && (!global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.ImagePath)
                            || !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.OutputPath)))
                        throw new IOException("隔离模式的预览素材及临时输出必须位于 TestRoot。");
                    if (request.Action == "export"
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(request.OutputPath))
                        throw new IOException("隔离模式的 LUT 导出必须位于 TestRoot。");
                }
                Check();
                string source = InputFile(request.InputPath);
                var sources = new List<string> { source };
                string[] modes = request.Mode == "all" ? Modes : new[] { request.Mode };
                var outputs = new List<string>();
                if (request.Action != "inspect")
                {
                    string output = ExpandPath(request.OutputPath);
                    if (request.Action == "preview")
                    {
                        sources.Add(InputFile(request.ImagePath));
                        outputs.Add(Path.Combine(output, "original.png"));
                        outputs.Add(Path.Combine(output, "preview.png"));
                    }
                    else if (request.Mode == "all")
                    {
                        foreach (string mode in modes)
                            outputs.Add(Path.Combine(output, SuggestedFileName(request.InputPath, mode,
                                request.ColorStrength, request.LightStrength, request.Protect)));
                    }
                    else outputs.Add(output);
                    PreflightOutputs(outputs, sources, request.Overwrite);
                }

                Report(5, "读取 LUT…");
                LutCube cube = LoadCube(source, Check);
                int width = 0;
                int height = 0;
                if (request.Action != "inspect")
                {
                    RgbImage? image = null;
                    RgbImage? preview = null;
                    if (request.Action == "preview")
                    {
                        Report(20, "读取静态参考图片…");
                        image = LoadPreviewImage(sources[1], Check);
                        preview = ApplyLut(image, cube, request, Check);
                        width = image.Width;
                        height = image.Height;
                    }
                    Check();
                    string parent = Path.GetDirectoryName(outputs[0])!;
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(parent))
                        throw new IOException("隔离模式的 LUT 产物目录越出 TestRoot。");
                    Directory.CreateDirectory(parent);
                    stagingDirectory = Path.Combine(parent, ".lut-split-" + Guid.NewGuid().ToString("N"));
                    if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("MEDIATOOLS_TEST_ROOT"))
                        && !global::MediaTools.Core.AppPaths.IsPathWithinTestRoot(stagingDirectory))
                        throw new IOException("隔离模式的 LUT 暂存目录越出 TestRoot。");
                    Directory.CreateDirectory(stagingDirectory);
                    for (int index = 0; index < outputs.Count; index++)
                        staged.Add(Path.Combine(stagingDirectory, index.ToString(CultureInfo.InvariantCulture) + Path.GetExtension(outputs[index])));
                    if (image is not null && preview is not null)
                    {
                        SavePng(staged[0], image, Check);
                        SavePng(staged[1], preview, Check);
                        Report(85, "静态预览已生成");
                    }
                    else
                    {
                        for (int index = 0; index < modes.Length; index++)
                        {
                            SaveCube(cube, staged[index], request with { Mode = modes[index] }, Check);
                            Report(20 + 65 * (index + 1) / modes.Length, "已生成：" + ModeLabel(modes[index]));
                        }
                    }
                    Check();
                    PublishOutputs(staged, outputs, sources, request.Overwrite);
                }
                Report(100, request.Action == "inspect" ? "LUT 检查完成" : request.Action == "preview" ? "静态预览完成" : "LUT 导出完成");
                result = new LutSplitResult
                {
                    Success = true, Title = cube.Title, Size = cube.Size, Outputs = outputs,
                    Width = width, Height = height,
                    Message = request.Action == "inspect" ? "LUT 已加载。" : request.Action == "preview" ? "静态预览已更新。" : "已导出 " + outputs.Count + " 份 LUT。"
                };
            }
            catch (OperationCanceledException error)
            {
                Log(error.Message);
                result = Failure("已取消 LUT 处理。", cancelled: true);
            }
            catch (Exception error)
            {
                Log(error.GetType().Name + "：" + error.Message);
                result = Failure("LUT 处理失败：" + error.Message);
            }
            finally
            {
                foreach (string path in staged)
                {
                    try { File.Delete(path); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { Log("暂存文件未清理：" + path + "；" + error.Message); }
                }
                if (stagingDirectory is not null)
                {
                    try { Directory.Delete(stagingDirectory); }
                    catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
                    { Log("暂存目录未清理：" + stagingDirectory + "；" + error.Message); }
                }
            }
            return new LutSplitResult
            {
                Success = result!.Success, Cancelled = result.Cancelled, Message = result.Message,
                Title = result.Title, Size = result.Size, Outputs = result.Outputs,
                Width = result.Width, Height = result.Height, Details = string.Join(Environment.NewLine, lines)
            };
        }

        private static void ValidateRequest(LutSplitRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (request.Action is not ("inspect" or "export" or "preview")) throw new ArgumentException("未知 LUT 操作。");
            if (request.Mode is not ("color" or "light" or "original" or "rebuild" or "all")) throw new ArgumentException("未知 LUT 模式。");
            if (request.Mode == "all" && request.Action == "preview") throw new ArgumentException("全部模式仅用于导出，预览请选择单一模式。");
            if (request.ColorStrength is < 0 or > 200 || request.LightStrength is < 0 or > 200 || request.Protect is < 0 or > 100)
                throw new ArgumentException("LUT 参数超出范围。");
            if (string.IsNullOrWhiteSpace(request.InputPath)) throw new ArgumentException("请先选择 .cube LUT。");
            if (request.Action != "inspect" && string.IsNullOrWhiteSpace(request.OutputPath)) throw new ArgumentException("请选择输出路径。");
            if (request.Action == "preview" && string.IsNullOrWhiteSpace(request.ImagePath)) throw new ArgumentException("请选择参考图片。");
        }

        private static string ModeLabel(string mode) => mode switch
        {
            "color" => "只保留颜色", "light" => "只保留光影",
            "original" => "原 LUT 效果", "rebuild" => "颜色 + 光影重组",
            _ => throw new ArgumentException("未知 LUT 模式。")
        };

        private readonly record struct Rgb(double Red, double Green, double Blue)
        {
            public double Luma => Red * 0.2126 + Green * 0.7152 + Blue * 0.0722;
            public Rgb Clip() => new Rgb(Math.Clamp(Red, 0, 1), Math.Clamp(Green, 0, 1), Math.Clamp(Blue, 0, 1));
            public static Rgb operator +(Rgb first, Rgb second) => new Rgb(first.Red + second.Red, first.Green + second.Green, first.Blue + second.Blue);
            public static Rgb operator -(Rgb first, Rgb second) => new Rgb(first.Red - second.Red, first.Green - second.Green, first.Blue - second.Blue);
            public static Rgb operator +(Rgb value, double amount) => new Rgb(value.Red + amount, value.Green + amount, value.Blue + amount);
            public static Rgb operator *(Rgb value, double amount) => new Rgb(value.Red * amount, value.Green * amount, value.Blue * amount);
        }

        private sealed class LutCube
        {
            public int Size { get; }
            public string Title { get; }
            public string Metadata { get; }
            private readonly Rgb[] _values;
            private readonly Rgb _minimum;
            private readonly Rgb _maximum;

            public LutCube(int size, Rgb[] values, string title, string metadata, Rgb minimum, Rgb maximum)
            {
                Size = size; _values = values; Title = title; Metadata = metadata;
                _minimum = minimum; _maximum = maximum;
            }

            public Rgb At(int red, int green, int blue) => _values[(blue * Size + green) * Size + red];

            public Rgb Sample(Rgb input)
            {
                static float Coordinate(double value, double minimum, double maximum, int size)
                {
                    float span = (float)maximum - (float)minimum;
                    if (Math.Abs(span) < 0.000001f) span = 1;
                    return Math.Clamp(((float)value - (float)minimum) / span, 0, 1) * (size - 1);
                }
                float red = Coordinate(input.Red, _minimum.Red, _maximum.Red, Size);
                float green = Coordinate(input.Green, _minimum.Green, _maximum.Green, Size);
                float blue = Coordinate(input.Blue, _minimum.Blue, _maximum.Blue, Size);
                int red0 = (int)Math.Floor(red);
                int green0 = (int)Math.Floor(green);
                int blue0 = (int)Math.Floor(blue);
                int red1 = Math.Min(Size - 1, red0 + 1);
                int green1 = Math.Min(Size - 1, green0 + 1);
                int blue1 = Math.Min(Size - 1, blue0 + 1);
                double redWeight = (double)red - red0;
                double greenWeight = (double)green - green0;
                double blueWeight = (double)blue - blue0;
                static Rgb FirstLerp(Rgb first, Rgb second, double weight) => new Rgb(
                    first.Red + (float)(second.Red - first.Red) * weight,
                    first.Green + (float)(second.Green - first.Green) * weight,
                    first.Blue + (float)(second.Blue - first.Blue) * weight);
                Rgb lower0 = FirstLerp(At(red0, green0, blue0), At(red1, green0, blue0), redWeight);
                Rgb lower1 = FirstLerp(At(red0, green1, blue0), At(red1, green1, blue0), redWeight);
                Rgb upper0 = FirstLerp(At(red0, green0, blue1), At(red1, green0, blue1), redWeight);
                Rgb upper1 = FirstLerp(At(red0, green1, blue1), At(red1, green1, blue1), redWeight);
                Rgb lower = lower0 + (lower1 - lower0) * greenWeight;
                Rgb upper = upper0 + (upper1 - upper0) * greenWeight;
                return lower + (upper - lower) * blueWeight;
            }
        }

        private static LutCube LoadCube(string path, Action checkCancelled)
        {
            var values = new List<Rgb>();
            var metadata = new List<string>();
            int size = 0;
            string title = string.Empty;
            Rgb minimum = new Rgb(0, 0, 0);
            Rgb maximum = new Rgb(1, 1, 1);
            int lineNumber = 0;
            foreach (string raw in File.ReadLines(path, new UTF8Encoding(false, false)))
            {
                if ((lineNumber++ & 1023) == 0) checkCancelled();
                string line = raw.Trim();
                if (line.Length == 0) continue;
                if (line.StartsWith('#'))
                {
                    string note = line.TrimStart('#').Trim();
                    if (note.Length > 0) metadata.Add(note);
                    continue;
                }
                if (line.StartsWith("TITLE", StringComparison.OrdinalIgnoreCase))
                {
                    int opening = line.IndexOf('"');
                    int closing = opening < 0 ? -1 : line.IndexOf('"', opening + 1);
                    title = closing >= 0 ? line.Substring(opening + 1, closing - opening - 1) : line.Substring(5).Trim();
                    if (title.Length > 0) metadata.Add(title);
                    continue;
                }
                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (line.StartsWith("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts.Length >= 2) size = int.Parse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture);
                    continue;
                }
                if (line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase) || line.StartsWith("DOMAIN_MAX", StringComparison.OrdinalIgnoreCase))
                {
                    if (parts.Length >= 4)
                    {
                        Rgb domain = new Rgb(ParseNumber(parts[1]), ParseNumber(parts[2]), ParseNumber(parts[3]));
                        if (line.StartsWith("DOMAIN_MIN", StringComparison.OrdinalIgnoreCase)) minimum = domain;
                        else maximum = domain;
                    }
                    continue;
                }
                if (parts.Length >= 3 && TryNumber(parts[0], out float red)
                    && TryNumber(parts[1], out float green) && TryNumber(parts[2], out float blue))
                    values.Add(new Rgb(red, green, blue));
            }
            if (size <= 1 && values.Count > 0) size = (int)Math.Round(Math.Pow(values.Count, 1.0 / 3));
            long required = (long)size * size * size;
            if (size <= 1 || required > values.Count)
                throw new InvalidDataException("不是有效的 3D .cube LUT，缺少 LUT_3D_SIZE 或数据不完整。");
            if (values.Count > required) values.RemoveRange((int)required, values.Count - (int)required);
            checkCancelled();
            return new LutCube(size, values.ToArray(), title, string.Join(" ", metadata), minimum, maximum);
        }

        private static bool TryNumber(string text, out float number)
        {
            if (text.Equals("nan", StringComparison.OrdinalIgnoreCase) || text.Equals("+nan", StringComparison.OrdinalIgnoreCase)
                || text.Equals("-nan", StringComparison.OrdinalIgnoreCase)) { number = float.NaN; return true; }
            if (text.Equals("inf", StringComparison.OrdinalIgnoreCase) || text.Equals("+inf", StringComparison.OrdinalIgnoreCase))
            { number = float.PositiveInfinity; return true; }
            if (text.Equals("-inf", StringComparison.OrdinalIgnoreCase)) { number = float.NegativeInfinity; return true; }
            return float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out number);
        }

        private static float ParseNumber(string text) => TryNumber(text, out float number)
            ? number : throw new FormatException("无法读取 LUT 数值：" + text);

        private static float InputLuma(Rgb input) => (float)input.Red * 0.2126f + (float)input.Green * 0.7152f + (float)input.Blue * 0.0722f;

        private static Rgb Transform(Rgb input, Rgb sampled, LutSplitRequest request)
        {
            sampled = sampled.Clip();
            if (request.Mode == "original") return sampled;
            float inputLuma = InputLuma(input);
            double outputLuma = sampled.Luma;
            double protection = request.Protect / 100.0;
            double colorMix = Math.Clamp(request.ColorStrength / 100.0 * (1 - protection * 0.45), 0, 2);
            if (request.SlogConservative) colorMix = Math.Clamp(colorMix * 0.85, 0, 2);
            double lightMix = Math.Clamp(request.LightStrength / 100.0 * (1 - protection * 0.35), 0, 2);
            if (request.SlogConservative && request.Mode == "rebuild") lightMix = Math.Min(lightMix, 0.35);
            Rgb inputChroma = new Rgb((float)input.Red - inputLuma, (float)input.Green - inputLuma, (float)input.Blue - inputLuma);
            Rgb color = inputChroma + ((sampled + -outputLuma) - inputChroma) * colorMix + inputLuma;
            color += inputLuma - color.Luma;
            if (request.Mode == "color") return color.Clip();
            double targetLuma = inputLuma + (outputLuma - inputLuma) * lightMix;
            if (request.Mode == "light") return (input + (targetLuma - inputLuma)).Clip();
            Rgb rebuilt = color + (targetLuma - inputLuma);
            return (rebuilt + (targetLuma - rebuilt.Luma)).Clip();
        }

        private static Rgb TransformNode(Rgb input, Rgb sampled, LutSplitRequest request)
        {
            float red = Math.Clamp((float)sampled.Red, 0, 1);
            float green = Math.Clamp((float)sampled.Green, 0, 1);
            float blue = Math.Clamp((float)sampled.Blue, 0, 1);
            if (request.Mode == "original") return new Rgb(red, green, blue);
            float inputLuma = InputLuma(input);
            float outputLuma = red * 0.2126f + green * 0.7152f + blue * 0.0722f;
            double protection = request.Protect / 100.0;
            double colorMix = Math.Clamp(request.ColorStrength / 100.0 * (1 - protection * 0.45), 0, 2);
            if (request.SlogConservative) colorMix = Math.Clamp(colorMix * 0.85, 0, 2);
            double lightMix = Math.Clamp(request.LightStrength / 100.0 * (1 - protection * 0.35), 0, 2);
            bool limitRebuildLight = request.SlogConservative && request.Mode == "rebuild" && lightMix > 0.35;
            float inputRed = (float)input.Red;
            float inputGreen = (float)input.Green;
            float inputBlue = (float)input.Blue;
            float chromaRed = inputRed - inputLuma;
            float chromaGreen = inputGreen - inputLuma;
            float chromaBlue = inputBlue - inputLuma;
            double colorRed = inputLuma + (chromaRed + ((red - outputLuma) - chromaRed) * colorMix);
            double colorGreen = inputLuma + (chromaGreen + ((green - outputLuma) - chromaGreen) * colorMix);
            double colorBlue = inputLuma + (chromaBlue + ((blue - outputLuma) - chromaBlue) * colorMix);
            double correction = inputLuma - (colorRed * 0.2126 + colorGreen * 0.7152 + colorBlue * 0.0722);
            colorRed += correction; colorGreen += correction; colorBlue += correction;
            if (request.Mode == "color") return new Rgb(colorRed, colorGreen, colorBlue).Clip();
            float lumaDifference = outputLuma - inputLuma;
            double targetLuma;
            double offset;
            if (limitRebuildLight)
            {
                float limitedTargetLuma = inputLuma + lumaDifference * 0.35f;
                targetLuma = limitedTargetLuma;
                offset = limitedTargetLuma - inputLuma;
            }
            else
            {
                targetLuma = inputLuma + lumaDifference * lightMix;
                offset = targetLuma - inputLuma;
            }
            if (request.Mode == "light") return new Rgb(inputRed + offset, inputGreen + offset, inputBlue + offset).Clip();
            colorRed += offset; colorGreen += offset; colorBlue += offset;
            correction = targetLuma - (colorRed * 0.2126 + colorGreen * 0.7152 + colorBlue * 0.0722);
            return new Rgb(colorRed + correction, colorGreen + correction, colorBlue + correction).Clip();
        }

        private static void SaveCube(LutCube cube, string path, LutSplitRequest request, Action checkCancelled)
        {
            using var writer = new StreamWriter(path, false, new UTF8Encoding(false)) { NewLine = "\n" };
            writer.WriteLine("TITLE \"" + ModeLabel(request.Mode) + " C" + request.ColorStrength.ToString(CultureInfo.InvariantCulture)
                + " L" + request.LightStrength.ToString(CultureInfo.InvariantCulture) + " P" + request.Protect.ToString(CultureInfo.InvariantCulture)
                + " - " + (cube.Title.Length > 0 ? cube.Title : "Separated LUT") + "\"");
            writer.WriteLine("LUT_3D_SIZE " + cube.Size.ToString(CultureInfo.InvariantCulture));
            writer.WriteLine("DOMAIN_MIN 0.000000 0.000000 0.000000");
            writer.WriteLine("DOMAIN_MAX 1.000000 1.000000 1.000000");
            for (int blue = 0; blue < cube.Size; blue++)
            {
                checkCancelled();
                for (int green = 0; green < cube.Size; green++)
                {
                    checkCancelled();
                    for (int red = 0; red < cube.Size; red++)
                    {
                        double denominator = cube.Size - 1;
                        Rgb input = new Rgb((float)(red / denominator), (float)(green / denominator), (float)(blue / denominator));
                        Rgb value = TransformNode(input, cube.At(red, green, blue), request);
                        writer.WriteLine(FormatValue(value.Red) + " " + FormatValue(value.Green) + " " + FormatValue(value.Blue));
                    }
                }
            }
        }

        private static string FormatValue(double value) => double.IsNaN(value) ? "nan" : value.ToString("F6", CultureInfo.InvariantCulture);

        private sealed record RgbImage(int Width, int Height, byte[] Pixels);
        private sealed record FilterWeights(int Start, int[] Coefficients);

        private static RgbImage ApplyLut(RgbImage image, LutCube cube, LutSplitRequest request, Action checkCancelled)
        {
            var output = new byte[image.Pixels.Length];
            for (int row = 0; row < image.Height; row++)
            {
                checkCancelled();
                for (int column = 0; column < image.Width; column++)
                {
                    int offset = (row * image.Width + column) * 3;
                    Rgb input = new Rgb(image.Pixels[offset] / 255f, image.Pixels[offset + 1] / 255f, image.Pixels[offset + 2] / 255f);
                    Rgb transformed = Transform(input, cube.Sample(input), request).Clip();
                    output[offset] = ToByte(transformed.Red);
                    output[offset + 1] = ToByte(transformed.Green);
                    output[offset + 2] = ToByte(transformed.Blue);
                }
            }
            return new RgbImage(image.Width, image.Height, output);
        }

        private static byte ToByte(double value) => double.IsNaN(value) ? (byte)0 : (byte)(value * 255 + 0.5);

        private static RgbImage LoadPreviewImage(string path, Action checkCancelled)
        {
            RgbImage image = WicImages.Decode(path, checkCancelled);
            const int maximum = 900;
            if (image.Width <= maximum && image.Height <= maximum) return image;
            double aspect = image.Width / (double)image.Height;
            int width = maximum;
            int height = maximum;
            if (aspect <= 1)
            {
                double target = maximum * aspect;
                int floor = (int)Math.Floor(target);
                int ceiling = (int)Math.Ceiling(target);
                width = Math.Max(1, Math.Abs(aspect - floor / (double)maximum) <= Math.Abs(aspect - ceiling / (double)maximum) ? floor : ceiling);
            }
            else
            {
                double target = maximum / aspect;
                int floor = (int)Math.Floor(target);
                int ceiling = (int)Math.Ceiling(target);
                double floorError = floor == 0 ? 0 : Math.Abs(aspect - maximum / (double)floor);
                double ceilingError = Math.Abs(aspect - maximum / (double)ceiling);
                height = Math.Max(1, floorError <= ceilingError ? floor : ceiling);
            }
            int horizontalFactor = Math.Max(1, (int)(image.Width / (double)width / 2));
            int verticalFactor = Math.Max(1, (int)(image.Height / (double)height / 2));
            double sourceWidth = image.Width;
            double sourceHeight = image.Height;
            if (horizontalFactor > 1 || verticalFactor > 1)
            {
                image = Reduce(image, horizontalFactor, verticalFactor, checkCancelled);
                sourceWidth /= horizontalFactor;
                sourceHeight /= verticalFactor;
            }
            return ResizeLanczos(image, width, height, sourceWidth, sourceHeight, checkCancelled);
        }

        private static RgbImage Reduce(RgbImage image, int horizontalFactor, int verticalFactor, Action checkCancelled)
        {
            int width = (image.Width + horizontalFactor - 1) / horizontalFactor;
            int height = (image.Height + verticalFactor - 1) / verticalFactor;
            var output = new byte[checked(width * height * 3)];
            for (int row = 0; row < height; row++)
            {
                checkCancelled();
                int sourceTop = row * verticalFactor;
                int rows = Math.Min(verticalFactor, image.Height - sourceTop);
                for (int column = 0; column < width; column++)
                {
                    int sourceLeft = column * horizontalFactor;
                    int columns = Math.Min(horizontalFactor, image.Width - sourceLeft);
                    int area = checked(rows * columns);
                    bool complete = rows == verticalFactor && columns == horizontalFactor;
                    bool shift = complete && ((horizontalFactor == 1 && verticalFactor == 2)
                        || (horizontalFactor == 2 && verticalFactor == 1)
                        || (horizontalFactor == verticalFactor && (horizontalFactor == 2 || horizontalFactor == 4)));
                    uint multiplier = (uint)(4294967296f / (area * 256f));
                    for (int channel = 0; channel < 3; channel++)
                    {
                        uint sum = (uint)(area / 2);
                        for (int sourceRow = sourceTop; sourceRow < sourceTop + rows; sourceRow++)
                        {
                            if ((sourceRow & 63) == 0) checkCancelled();
                            int offset = (sourceRow * image.Width + sourceLeft) * 3 + channel;
                            for (int sourceColumn = 0; sourceColumn < columns; sourceColumn++) sum += image.Pixels[offset + sourceColumn * 3];
                        }
                        output[(row * width + column) * 3 + channel] = (byte)(shift ? sum / (uint)area : unchecked(sum * multiplier) >> 24);
                    }
                }
            }
            return new RgbImage(width, height, output);
        }

        private static RgbImage ResizeLanczos(RgbImage image, int width, int height, double sourceWidth, double sourceHeight, Action checkCancelled)
        {
            if (image.Width != width || sourceWidth != width)
            {
                FilterWeights[] filters = BuildFilters(image.Width, sourceWidth, width);
                var horizontal = new byte[checked(width * image.Height * 3)];
                for (int row = 0; row < image.Height; row++)
                {
                    checkCancelled();
                    for (int column = 0; column < width; column++)
                    {
                        FilterWeights filter = filters[column];
                        for (int channel = 0; channel < 3; channel++)
                        {
                            int sum = 1 << 21;
                            int offset = (row * image.Width + filter.Start) * 3 + channel;
                            for (int index = 0; index < filter.Coefficients.Length; index++)
                                sum += image.Pixels[offset + index * 3] * filter.Coefficients[index];
                            horizontal[(row * width + column) * 3 + channel] = (byte)Math.Clamp(sum >> 22, 0, 255);
                        }
                    }
                }
                image = new RgbImage(width, image.Height, horizontal);
            }
            if (image.Height == height && sourceHeight == height) return image;
            FilterWeights[] verticalFilters = BuildFilters(image.Height, sourceHeight, height);
            var output = new byte[checked(width * height * 3)];
            for (int row = 0; row < height; row++)
            {
                checkCancelled();
                FilterWeights filter = verticalFilters[row];
                for (int column = 0; column < width; column++)
                {
                    for (int channel = 0; channel < 3; channel++)
                    {
                        int sum = 1 << 21;
                        for (int index = 0; index < filter.Coefficients.Length; index++)
                            sum += image.Pixels[((filter.Start + index) * width + column) * 3 + channel] * filter.Coefficients[index];
                        output[(row * width + column) * 3 + channel] = (byte)Math.Clamp(sum >> 22, 0, 255);
                    }
                }
            }
            return new RgbImage(width, height, output);
        }

        private static FilterWeights[] BuildFilters(int inputSize, double extent, int outputSize)
        {
            var filters = new FilterWeights[outputSize];
            double scale = (float)extent / (double)outputSize;
            double filterScale = Math.Max(1, scale);
            double support = 3 * filterScale;
            for (int index = 0; index < outputSize; index++)
            {
                double center = (index + 0.5) * scale;
                int start = Math.Max(0, (int)(center - support + 0.5));
                int end = Math.Min(inputSize, (int)(center + support + 0.5));
                var weights = new double[end - start];
                double total = 0;
                for (int position = 0; position < weights.Length; position++)
                {
                    double coordinate = (position + start - center + 0.5) / filterScale;
                    double weight = coordinate >= -3 && coordinate < 3 ? Sinc(coordinate) * Sinc(coordinate / 3) : 0;
                    weights[position] = weight;
                    total += weight;
                }
                var coefficients = new int[weights.Length];
                for (int position = 0; position < weights.Length; position++)
                {
                    double weight = total == 0 ? weights[position] : weights[position] / total;
                    coefficients[position] = (int)(weight * (1 << 22) + (weight < 0 ? -0.5 : 0.5));
                }
                filters[index] = new FilterWeights(start, coefficients);
            }
            return filters;
        }

        private static double Sinc(double value) => value == 0 ? 1 : Math.Sin(value * Math.PI) / (value * Math.PI);

        private static void SavePng(string path, RgbImage image, Action checkCancelled) => WicImages.EncodePng(path, image, checkCancelled);

        private static class WicImages
        {
            private static readonly Guid FactoryClass = new Guid("cacaf262-9370-4615-a13b-9f5539da4c0a");
            private static readonly Guid PngFormat = new Guid("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
            private static readonly Guid RgbFormat = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90d");
            private static readonly Guid BgrFormat = new Guid("6fddc324-4e03-4bfe-b185-3d77768dc90c");

            public static RgbImage Decode(string path, Action checkCancelled)
            {
                using var apartment = new ComApartment();
                IWicFactory? factory = null;
                IWicDecoder? decoder = null;
                IWicSource? frame = null;
                IWicSource? converted = null;
                try
                {
                    checkCancelled();
                    factory = CreateFactory();
                    factory.CreateDecoderFromFilename(path, IntPtr.Zero, 0x80000000, 0, out decoder);
                    decoder.GetFrame(0, out frame);
                    Guid pixelFormat = RgbFormat;
                    Marshal.ThrowExceptionForHR(WICConvertBitmapSource(ref pixelFormat, frame, out converted));
                    converted.GetSize(out uint nativeWidth, out uint nativeHeight);
                    int width = checked((int)nativeWidth);
                    int height = checked((int)nativeHeight);
                    if (width == 0 || height == 0) throw new InvalidDataException("参考图片尺寸无效。");
                    int stride = checked(width * 3);
                    var pixels = new byte[checked(stride * height)];
                    int rowsPerBlock = Math.Min(height, Math.Max(1, 1048576 / stride));
                    var block = new byte[checked(stride * rowsPerBlock)];
                    for (int row = 0; row < height; row += rowsPerBlock)
                    {
                        checkCancelled();
                        int rows = Math.Min(rowsPerBlock, height - row);
                        var rectangle = new WicRect { Width = width, Height = rows, Top = row };
                        converted.CopyPixels(ref rectangle, (uint)stride, (uint)(stride * rows), block);
                        Buffer.BlockCopy(block, 0, pixels, row * stride, stride * rows);
                    }
                    return new RgbImage(width, height, pixels);
                }
                catch (COMException error)
                {
                    throw new IOException("Windows 图片解码失败，请检查图片或系统格式支持（错误 0x"
                        + error.HResult.ToString("X8", CultureInfo.InvariantCulture) + "）：" + error.Message, error);
                }
                finally
                {
                    if (converted is not null && !ReferenceEquals(converted, frame)) Release(converted);
                    Release(frame); Release(decoder); Release(factory);
                }
            }

            public static void EncodePng(string path, RgbImage image, Action checkCancelled)
            {
                using var apartment = new ComApartment();
                IWicFactory? factory = null;
                IStream? stream = null;
                IWicEncoder? encoder = null;
                IWicFrameEncoder? frame = null;
                IWicPropertyBag2? options = null;
                try
                {
                    checkCancelled();
                    factory = CreateFactory();
                    Marshal.ThrowExceptionForHR(SHCreateStreamOnFileEx(path, 0x1011, 0x80, true, IntPtr.Zero, out stream));
                    Guid format = PngFormat;
                    factory.CreateEncoder(ref format, IntPtr.Zero, out encoder);
                    encoder.Initialize(stream, 2);
                    encoder.CreateNewFrame(out frame, ref options);
                    frame.Initialize(options);
                    frame.SetSize((uint)image.Width, (uint)image.Height);
                    Guid pixelFormat = RgbFormat;
                    frame.SetPixelFormat(ref pixelFormat);
                    if (pixelFormat != RgbFormat && pixelFormat != BgrFormat)
                        throw new InvalidOperationException("Windows PNG 编码器未接受 RGB/BGR 8 位像素格式，实际格式：" + pixelFormat.ToString("D") + "。");
                    int stride = checked(image.Width * 3);
                    byte[] pixels = image.Pixels;
                    if (pixelFormat == BgrFormat)
                    {
                        pixels = new byte[image.Pixels.Length];
                        for (int row = 0; row < image.Height; row++)
                        {
                            checkCancelled();
                            int rowEnd = (row + 1) * stride;
                            for (int offset = row * stride; offset < rowEnd; offset += 3)
                            {
                                pixels[offset] = image.Pixels[offset + 2];
                                pixels[offset + 1] = image.Pixels[offset + 1];
                                pixels[offset + 2] = image.Pixels[offset];
                            }
                        }
                    }
                    checkCancelled();
                    frame.WritePixels((uint)image.Height, (uint)stride, (uint)pixels.Length, pixels);
                    frame.Commit();
                    encoder.Commit();
                    stream.Commit(0);
                    checkCancelled();
                }
                finally
                {
                    Release(options); Release(frame); Release(encoder); Release(stream); Release(factory);
                }
            }

            private static IWicFactory CreateFactory()
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LUT 图片预览需要 Windows 图片编解码平台。");
                return (IWicFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(FactoryClass, true)!)!;
            }
            private static void Release(object? instance)
            {
                if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LUT 图片预览需要 Windows 图片编解码平台。");
                if (instance is not null && Marshal.IsComObject(instance)) Marshal.FinalReleaseComObject(instance);
            }

            private sealed class ComApartment : IDisposable
            {
                private readonly bool _initialized;
                public ComApartment()
                {
                    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("LUT 图片预览需要 Windows 图片编解码平台。");
                    int status = CoInitializeEx(IntPtr.Zero, 0);
                    if (status < 0 && status != unchecked((int)0x80010106)) Marshal.ThrowExceptionForHR(status);
                    _initialized = status >= 0;
                }
                public void Dispose() { if (_initialized) CoUninitialize(); }
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct WicRect { public int Left; public int Top; public int Width; public int Height; }

            [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicFactory
            {
                void CreateDecoderFromFilename([MarshalAs(UnmanagedType.LPWStr)] string filename, IntPtr vendor, uint access, uint metadata, out IWicDecoder decoder);
                void CreateDecoderFromStream(IStream stream, IntPtr vendor, uint metadata, out IWicDecoder decoder);
                void CreateDecoderFromFileHandle(UIntPtr file, IntPtr vendor, uint metadata, out IWicDecoder decoder);
                void CreateComponentInfo(ref Guid component, out IntPtr information);
                void CreateDecoder(ref Guid format, IntPtr vendor, out IWicDecoder decoder);
                void CreateEncoder(ref Guid format, IntPtr vendor, out IWicEncoder encoder);
            }

            [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faf2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicDecoder
            {
                void QueryCapability(IStream stream, out uint capability);
                void Initialize(IStream stream, uint metadata);
                void GetContainerFormat(out Guid format);
                void GetDecoderInfo(out IntPtr information);
                void CopyPalette(IntPtr palette);
                void GetMetadataQueryReader(out IntPtr reader);
                void GetPreview(out IWicSource preview);
                void GetColorContexts(uint count, IntPtr contexts, out uint actual);
                void GetThumbnail(out IWicSource thumbnail);
                void GetFrameCount(out uint count);
                void GetFrame(uint index, out IWicSource frame);
            }

            [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicSource
            {
                void GetSize(out uint width, out uint height);
                void GetPixelFormat(out Guid format);
                void GetResolution(out double horizontal, out double vertical);
                void CopyPalette(IntPtr palette);
                void CopyPixels(ref WicRect rectangle, uint stride, uint size, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
            }

            [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicEncoder
            {
                void Initialize(IStream stream, uint cacheOption);
                void GetContainerFormat(out Guid format);
                void GetEncoderInfo(out IntPtr information);
                void SetColorContexts(uint count, IntPtr contexts);
                void SetPalette(IntPtr palette);
                void SetThumbnail(IWicSource thumbnail);
                void SetPreview(IWicSource preview);
                void CreateNewFrame(out IWicFrameEncoder frame, [In, Out, MarshalAs(UnmanagedType.Interface)] ref IWicPropertyBag2? options);
                void Commit();
            }

            [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicFrameEncoder
            {
                void Initialize([MarshalAs(UnmanagedType.Interface)] IWicPropertyBag2? options);
                void SetSize(uint width, uint height);
                void SetResolution(double horizontal, double vertical);
                void SetPixelFormat(ref Guid format);
                void SetColorContexts(uint count, IntPtr contexts);
                void SetPalette(IntPtr palette);
                void SetThumbnail(IWicSource thumbnail);
                void WritePixels(uint count, uint stride, uint size, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
                void WriteSource(IWicSource source, IntPtr rectangle);
                void Commit();
            }

            [ComImport, Guid("22f55882-280b-11d0-a8a9-00a0c90c2004"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
            private interface IWicPropertyBag2
            {
                void Read(uint count, IntPtr properties, IntPtr errorLog, IntPtr values, IntPtr errors);
                void Write(uint count, IntPtr properties, IntPtr values);
                void CountProperties(out uint count);
                void GetPropertyInfo(uint start, uint count, IntPtr properties, out uint actual);
                void LoadObject([MarshalAs(UnmanagedType.LPWStr)] string name, uint hint, IntPtr instance, IntPtr errorLog);
            }

            [DllImport("ole32.dll")]
            private static extern int CoInitializeEx(IntPtr reserved, uint initialization);
            [DllImport("ole32.dll")]
            private static extern void CoUninitialize();
            [DllImport("windowscodecs.dll", ExactSpelling = true)]
            private static extern int WICConvertBitmapSource(ref Guid format, IWicSource source, out IWicSource converted);
            [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
            private static extern int SHCreateStreamOnFileEx(string path, uint mode, uint attributes,
                [MarshalAs(UnmanagedType.Bool)] bool create, IntPtr template, out IStream stream);
        }

        private static string ExpandPath(string value)
        {
            if (value == "~" || value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal))
                value = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), value.Length == 1 ? string.Empty : value.Substring(2));
            return Path.GetFullPath(value);
        }

        private static string InputFile(string value)
        {
            string path = ExpandPath(value);
            FileAttributes attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.Directory) != 0) throw new ArgumentException("输入不是文件：" + path);
            using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FinalPath(handle);
        }

        private static void PreflightOutputs(IReadOnlyList<string> outputs, IReadOnlyList<string> sources, bool overwrite)
        {
            for (int index = 0; index < outputs.Count; index++)
            {
                string path = outputs[index];
                foreach (string source in sources)
                    if (SameFile(path, source)) throw new ArgumentException("输出不能覆盖输入文件（含符号链接、硬链接）：" + path);
                for (int previous = 0; previous < index; previous++)
                    if (SameFile(path, outputs[previous])) throw new ArgumentException("多个输出指向同一文件：" + path);
                FileAttributes? attributes = ReadAttributes(path);
                if (attributes is not null && !overwrite) throw new IOException("输出已存在；需显式允许覆盖：" + path);
                if (attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                    throw new ArgumentException("不覆盖符号链接输出，请指定普通文件：" + path);
                if (attributes is not null && (attributes.Value & (FileAttributes.Directory | FileAttributes.Device)) != 0)
                    throw new ArgumentException("输出不是普通文件：" + path);
                for (DirectoryInfo? parent = Directory.GetParent(path); parent is not null; parent = parent.Parent)
                {
                    FileAttributes? parentAttributes = ReadAttributes(parent.FullName);
                    if (parentAttributes is not null && !Directory.Exists(parent.FullName))
                        throw new ArgumentException("输出的父路径不是目录：" + parent.FullName);
                }
            }
        }

        private static FileAttributes? ReadAttributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static bool SameFile(string first, string second)
        {
            if (string.Equals(CanonicalPath(first), CanonicalPath(second), StringComparison.OrdinalIgnoreCase)) return true;
            if (!File.Exists(first) || !File.Exists(second)) return false;
            using SafeFileHandle firstHandle = File.OpenHandle(first, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using SafeFileHandle secondHandle = File.OpenHandle(second, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!GetFileInformationByHandle(firstHandle, out FileIdentity firstInfo) || !GetFileInformationByHandle(secondHandle, out FileIdentity secondInfo))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error(), "无法确认文件身份，停止输出预检。");
            return firstInfo.VolumeSerialNumber == secondInfo.VolumeSerialNumber
                && firstInfo.FileIndexHigh == secondInfo.FileIndexHigh && firstInfo.FileIndexLow == secondInfo.FileIndexLow;
        }

        private static string CanonicalPath(string path)
        {
            path = Path.GetFullPath(path);
            if (File.Exists(path))
            {
                using SafeFileHandle handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                return FinalPath(handle);
            }
            string root = Path.GetPathRoot(path)!;
            string current = root;
            foreach (string component in path.Substring(root.Length).Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (component.Length == 0) continue;
                current = Path.Combine(current, component);
                FileAttributes? attributes = ReadAttributes(current);
                if (attributes is not null && (attributes.Value & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo item = (attributes.Value & FileAttributes.Directory) != 0 ? new DirectoryInfo(current) : new FileInfo(current);
                    FileSystemInfo? target = item.ResolveLinkTarget(true);
                    if (target is not null) current = target.FullName;
                }
            }
            return Path.GetFullPath(current);
        }

        private static string FinalPath(SafeFileHandle handle)
        {
            var buffer = new StringBuilder(512);
            uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (length >= buffer.Capacity)
            {
                buffer.EnsureCapacity(checked((int)length + 1));
                if (GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Capacity, 0) == 0)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            }
            string result = buffer.ToString();
            if (result.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase)) return "\\\\" + result.Substring(8);
            return result.StartsWith("\\\\?\\", StringComparison.Ordinal) ? result.Substring(4) : result;
        }

        private static void PublishOutputs(IReadOnlyList<string> staged, IReadOnlyList<string> outputs, IReadOnlyList<string> sources, bool overwrite)
        {
            PreflightOutputs(outputs, sources, overwrite);
            if (overwrite)
            {
                for (int index = 0; index < outputs.Count; index++) File.Move(staged[index], outputs[index], true);
                return;
            }
            var created = new List<string>();
            try
            {
                for (int index = 0; index < outputs.Count; index++)
                {
                    using var target = new FileStream(outputs[index], FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    created.Add(outputs[index]);
                    using var origin = new FileStream(staged[index], FileMode.Open, FileAccess.Read, FileShare.Read);
                    origin.CopyTo(target);
                }
            }
            catch (Exception error)
            {
                var cleanupErrors = new List<Exception> { error };
                foreach (string path in created)
                {
                    try { File.Delete(path); }
                    catch (Exception cleanupError) when (cleanupError is IOException || cleanupError is UnauthorizedAccessException)
                    { cleanupErrors.Add(new IOException("未能回滚本批输出：" + path, cleanupError)); }
                }
                if (cleanupErrors.Count > 1) throw new AggregateException("发布失败，部分输出未能回滚。", cleanupErrors);
                throw;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FileIdentity
        {
            public uint Attributes;
            public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
            public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
            public uint VolumeSerialNumber;
            public uint FileSizeHigh;
            public uint FileSizeLow;
            public uint NumberOfLinks;
            public uint FileIndexHigh;
            public uint FileIndexLow;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileIdentity information);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle handle, StringBuilder path, uint capacity, uint flags);

        public static string QuoteArgument(string value)
        {
            if (value.IndexOfAny(new[] { '\0', '\r', '\n' }) >= 0) throw new ArgumentException("路径含无效控制字符。");
            var quoted = new StringBuilder("\"");
            int slashes = 0;
            foreach (char character in value)
            {
                if (character == '\\') { slashes++; continue; }
                quoted.Append('\\', character == '"' ? slashes * 2 + 1 : slashes);
                quoted.Append(character);
                slashes = 0;
            }
            quoted.Append('\\', slashes * 2).Append('"');
            return quoted.ToString();
        }

        public static string SuggestedFileName(string input, string mode, int color, int light, int protect) =>
            Path.GetFileNameWithoutExtension(input) + "_" + mode
            + "_C" + color.ToString("D3", CultureInfo.InvariantCulture)
            + "_L" + light.ToString("D3", CultureInfo.InvariantCulture)
            + "_P" + protect.ToString("D3", CultureInfo.InvariantCulture) + ".cube";

        private static LutSplitResult Failure(string message, bool cancelled = false) =>
            new LutSplitResult { Message = message, Cancelled = cancelled };
    }
}
