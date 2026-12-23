#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;

namespace MediaTools.Services.SceneSplit;

/// <summary>单帧光照不变结构特征（用于防爆闪、防激光、防烟雾、防快速推拉镜头切点检测）。</summary>
public sealed class SceneFrameFeature
{
    public double TimestampSeconds { get; }
    public float MeanLuma { get; }
    public float StdLuma { get; }
    public float HighClipRatio { get; }
    public float ChannelClipRatio { get; }
    public float LowClipRatio { get; }

    public int GridX { get; }
    public int GridY { get; }
    public int BlockWidth { get; }
    public int BlockHeight { get; }
    public float[] NormalizedBlocks { get; }
    public bool[] BlockFlat { get; }

    public int HogCellsX { get; }
    public int HogCellsY { get; }
    public float[] HogBins { get; }
    public bool[] HogCellFlat { get; }

    public int CoarseW { get; }
    public int CoarseH { get; }
    public float[] CoarseNorm { get; }
    public bool CoarseFlat { get; }

    public float[] ChromaHist { get; }
    public bool HasChroma { get; }

    internal SceneFrameFeature(
        double timestampSeconds,
        float meanLuma,
        float stdLuma,
        float highClipRatio,
        float channelClipRatio,
        float lowClipRatio,
        int gridX,
        int gridY,
        int blockWidth,
        int blockHeight,
        float[] normalizedBlocks,
        bool[] blockFlat,
        int hogCellsX,
        int hogCellsY,
        float[] hogBins,
        bool[] hogCellFlat,
        int coarseW,
        int coarseH,
        float[] coarseNorm,
        bool coarseFlat,
        float[] chromaHist,
        bool hasChroma)
    {
        TimestampSeconds = timestampSeconds;
        MeanLuma = meanLuma;
        StdLuma = stdLuma;
        HighClipRatio = highClipRatio;
        ChannelClipRatio = channelClipRatio;
        LowClipRatio = lowClipRatio;
        GridX = gridX;
        GridY = gridY;
        BlockWidth = blockWidth;
        BlockHeight = blockHeight;
        NormalizedBlocks = normalizedBlocks;
        BlockFlat = blockFlat;
        HogCellsX = hogCellsX;
        HogCellsY = hogCellsY;
        HogBins = hogBins;
        HogCellFlat = hogCellFlat;
        CoarseW = coarseW;
        CoarseH = coarseH;
        CoarseNorm = coarseNorm;
        CoarseFlat = coarseFlat;
        ChromaHist = chromaHist;
        HasChroma = hasChroma;
    }
}

public sealed record SceneCutDetectorPreset(
    double BaseThreshold,
    double MinProminence,
    double AdaptiveRatio,
    double HardCutOverride,
    double BridgeRejectThreshold,
    double DissolvePairThreshold);

public sealed record SceneCutAnalysisSummary(
    IReadOnlyList<double> CutTimestamps,
    IReadOnlyList<SceneSegment> Segments,
    int RawCandidateCuts,
    int SuppressedFlashCuts);

/// <summary>
/// 防爆闪镜头切点分析引擎（纯内存，无外部进程依赖）：
/// 1. 感知对数亮度 log(0.5*L709 + 0.5*MaxRGB + 8) 消除乘性爆闪亮度倍增与纯色 LED 灯光切换失真；
/// 2. 块级零均值归一化相关性（75% 截尾均值）+ 无符号梯度方向直方图 HOG（75% 截尾均值）抑制局部激光束与对比度反转；
/// 3. 粗尺度 11 姿态（9 平移 + 2 缩放）匹配吸收手持晃动、甩镜与快速推拉；
/// 4. 色彩仅作为结构门控后的辅助权重，高亮度跳变时强制归零；
/// 5. 瞬态白闪/黑场桥接 + &lt;0.145s 短脉冲回弹剔除，把“闪白未切”压为 0 切、“闪白转场”压为 1 切，同时保留全部 &gt;=0.15s 真切镜头。
/// </summary>
public static class SceneCutAnalysisEngine
{
    public const int HogOrientationBins = 8;
    public const int ChromaBins = 16;

    /// <summary>根据源视频宽高选择对称分析网格，横屏 64x36、竖屏 36x64、方屏 48x48。</summary>
    public static (int Width, int Height, int GridX, int GridY, int HogX, int HogY, int CoarseW, int CoarseH)
        ResolveAnalysisGeometry(int sourceWidth, int sourceHeight)
    {
        if (sourceHeight > sourceWidth * 1.15)
            return (36, 64, 6, 8, 3, 4, 9, 16);
        if (sourceWidth > sourceHeight * 1.15)
            return (64, 36, 8, 6, 4, 3, 16, 9);
        return (48, 48, 6, 6, 4, 4, 12, 12);
    }

    /// <summary>长视频抽帧加速策略：确保 0.15s 片段至少有 2~4 个采样帧，同时大幅降低长片计算量。</summary>
    public static double ResolveAnalysisFps(double sourceFps, double durationSeconds)
    {
        double safeFps = sourceFps > 1.0 && sourceFps <= 240.0 ? sourceFps : 30.0;
        double cap = durationSeconds switch
        {
            <= 120.0 => 30.0,
            <= 600.0 => 20.0,
            _ => 15.0
        };
        return Math.Min(safeFps, cap);
    }

    public static SceneCutDetectorPreset GetPreset(SceneSplitSensitivity sensitivity) => sensitivity switch
    {
        SceneSplitSensitivity.Dull => new SceneCutDetectorPreset(
            BaseThreshold: 0.43,
            MinProminence: 0.19,
            AdaptiveRatio: 2.10,
            HardCutOverride: 0.56,
            BridgeRejectThreshold: 0.29,
            DissolvePairThreshold: 0.48),
        SceneSplitSensitivity.Sharp => new SceneCutDetectorPreset(
            BaseThreshold: 0.25,
            MinProminence: 0.09,
            AdaptiveRatio: 1.45,
            HardCutOverride: 0.40,
            BridgeRejectThreshold: 0.19,
            DissolvePairThreshold: 0.34),
        _ => new SceneCutDetectorPreset(
            BaseThreshold: 0.33,
            MinProminence: 0.13,
            AdaptiveRatio: 1.72,
            HardCutOverride: 0.48,
            BridgeRejectThreshold: 0.24,
            DissolvePairThreshold: 0.41)
    };

    public static SceneFrameFeature ExtractFeature(
        ReadOnlySpan<byte> rgb24,
        int width,
        int height,
        double timestampSeconds)
    {
        int pixelCount = width * height;
        if (rgb24.Length < pixelCount * 3)
            throw new ArgumentException($"RGB24 帧缓冲不足：需要 {pixelCount * 3} 字节，实际 {rgb24.Length} 字节。", nameof(rgb24));

        var (_, _, gridX, gridY, hogX, hogY, coarseW, coarseH) = ResolveGeometryForFrame(width, height);

        float[] logL = new float[pixelCount];
        double lumaSum = 0.0;
        double lumaSqSum = 0.0;
        int highClip = 0;
        int channelClip = 0;
        int lowClip = 0;

        float[] chromaHist = new float[ChromaBins];
        int chromaCount = 0;

        for (int i = 0, p = 0; i < pixelCount; i++, p += 3)
        {
            byte r = rgb24[p];
            byte g = rgb24[p + 1];
            byte b = rgb24[p + 2];

            float l709 = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            float maxRgb = MathF.Max(r, MathF.Max(g, b));
            float minRgb = MathF.Min(r, MathF.Min(g, b));

            // 混合亮度：在纯蓝/纯红酒吧 LED 灯光下仍保持强空间对比，不因通道权重塌陷。
            float blended = 0.55f * l709 + 0.45f * maxRgb;
            logL[i] = MathF.Log(blended + 8.0f);

            lumaSum += l709;
            lumaSqSum += l709 * l709;
            if (l709 >= 240.0f) highClip++;
            if (maxRgb >= 245.0f) channelClip++;
            if (maxRgb <= 16.0f) lowClip++;

            if (l709 >= 18.0f && l709 <= 238.0f && (maxRgb - minRgb) >= 14.0f)
            {
                float denom = r + g + b + 16.0f;
                float rg = (r - g) / denom;          // 约 [-0.9, 0.9]
                float by = (2.0f * b - r - g) / (2.0f * denom); // 约 [-0.9, 0.9]
                int bx = Math.Clamp((int)((rg + 0.75f) / 1.5f * 4.0f), 0, 3);
                int byIdx = Math.Clamp((int)((by + 0.75f) / 1.5f * 4.0f), 0, 3);
                chromaHist[byIdx * 4 + bx] += 1.0f;
                chromaCount++;
            }
        }

        float meanLuma = (float)(lumaSum / pixelCount);
        float variance = MathF.Max(0.0f, (float)(lumaSqSum / pixelCount) - meanLuma * meanLuma);
        float stdLuma = MathF.Sqrt(variance);

        bool hasChroma = chromaCount >= Math.Max(24, pixelCount / 20);
        if (hasChroma)
        {
            float inv = 1.0f / chromaCount;
            for (int i = 0; i < ChromaBins; i++) chromaHist[i] *= inv;
        }

        // 1. 块级局部归一化对数亮度（抵抗全局/局部亮度爆闪 + 烟雾低对比）
        int blockW = width / gridX;
        int blockH = height / gridY;
        int blockPixels = blockW * blockH;
        int totalBlocks = gridX * gridY;
        float[] normBlocks = new float[totalBlocks * blockPixels];
        bool[] blockFlat = new bool[totalBlocks];

        for (int by = 0; by < gridY; by++)
        {
            for (int bx = 0; bx < gridX; bx++)
            {
                int bIndex = by * gridX + bx;
                int dstBase = bIndex * blockPixels;
                double sum = 0.0;
                double sqSum = 0.0;
                int k = 0;
                for (int y = by * blockH; y < (by + 1) * blockH; y++)
                {
                    int row = y * width;
                    for (int x = bx * blockW; x < (bx + 1) * blockW; x++)
                    {
                        float v = logL[row + x];
                        normBlocks[dstBase + k++] = v;
                        sum += v;
                        sqSum += v * v;
                    }
                }

                float mean = (float)(sum / blockPixels);
                float varB = MathF.Max(0.0f, (float)(sqSum / blockPixels) - mean * mean);
                float std = MathF.Sqrt(varB);
                if (std < 0.065f)
                {
                    blockFlat[bIndex] = true;
                    Array.Clear(normBlocks, dstBase, blockPixels);
                }
                else
                {
                    float invStd = 1.0f / std;
                    for (int j = 0; j < blockPixels; j++)
                        normBlocks[dstBase + j] = (normBlocks[dstBase + j] - mean) * invStd;
                }
            }
        }

        // 2. 无符号对数梯度方向直方图（HOG，[0, pi) 抵抗彩光对比反转与轻微推拉抖动）
        int totalHogCells = hogX * hogY;
        float[] hogBins = new float[totalHogCells * HogOrientationBins];
        bool[] hogCellFlat = new bool[totalHogCells];
        float cellW = (float)width / hogX;
        float cellH = (float)height / hogY;
        const float InvPiTimesBins = HogOrientationBins / MathF.PI;

        for (int y = 1; y < height - 1; y++)
        {
            int cy = Math.Min(hogY - 1, (int)(y / cellH));
            int rowUp = (y - 1) * width;
            int rowMid = y * width;
            int rowDown = (y + 1) * width;

            for (int x = 1; x < width - 1; x++)
            {
                float gx = -logL[rowUp + x - 1] + logL[rowUp + x + 1]
                           - 2.0f * logL[rowMid + x - 1] + 2.0f * logL[rowMid + x + 1]
                           - logL[rowDown + x - 1] + logL[rowDown + x + 1];
                float gy = -logL[rowUp + x - 1] - 2.0f * logL[rowUp + x] - logL[rowUp + x + 1]
                           + logL[rowDown + x - 1] + 2.0f * logL[rowDown + x] + logL[rowDown + x + 1];

                float mag = MathF.Sqrt(gx * gx + gy * gy);
                if (mag < 0.08f) continue;

                float angle = MathF.Atan2(gy, gx);
                if (angle < 0.0f) angle += MathF.PI;
                if (angle >= MathF.PI) angle -= MathF.PI;

                float binPos = angle * InvPiTimesBins;
                int b0 = (int)MathF.Floor(binPos) % HogOrientationBins;
                int b1 = (b0 + 1) % HogOrientationBins;
                float frac = binPos - MathF.Floor(binPos);

                int cx = Math.Min(hogX - 1, (int)(x / cellW));
                int cellBase = (cy * hogX + cx) * HogOrientationBins;
                hogBins[cellBase + b0] += mag * (1.0f - frac);
                hogBins[cellBase + b1] += mag * frac;
            }
        }

        for (int c = 0; c < totalHogCells; c++)
        {
            int cellBase = c * HogOrientationBins;
            float normSq = 0.0f;
            for (int b = 0; b < HogOrientationBins; b++)
                normSq += hogBins[cellBase + b] * hogBins[cellBase + b];
            float norm = MathF.Sqrt(normSq);
            if (norm < 1.2f)
            {
                hogCellFlat[c] = true;
                Array.Clear(hogBins, cellBase, HogOrientationBins);
            }
            else
            {
                float inv = 1.0f / norm;
                for (int b = 0; b < HogOrientationBins; b++)
                    hogBins[cellBase + b] *= inv;
            }
        }

        // 3. 粗尺度网格（16x9 / 9x16 / 12x12）供平移与缩放容忍对齐
        int coarseCount = coarseW * coarseH;
        float[] coarseNorm = new float[coarseCount];
        int cwStep = Math.Max(1, width / coarseW);
        int chStep = Math.Max(1, height / coarseH);
        double cSum = 0.0;
        double cSqSum = 0.0;

        for (int cy = 0; cy < coarseH; cy++)
        {
            int y0 = cy * height / coarseH;
            int y1 = Math.Max(y0 + 1, (cy + 1) * height / coarseH);
            for (int cx = 0; cx < coarseW; cx++)
            {
                int x0 = cx * width / coarseW;
                int x1 = Math.Max(x0 + 1, (cx + 1) * width / coarseW);
                double acc = 0.0;
                int cnt = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * width;
                    for (int x = x0; x < x1; x++)
                    {
                        acc += logL[row + x];
                        cnt++;
                    }
                }
                float val = (float)(acc / Math.Max(1, cnt));
                coarseNorm[cy * coarseW + cx] = val;
                cSum += val;
                cSqSum += val * val;
            }
        }

        float cMean = (float)(cSum / coarseCount);
        float cVar = MathF.Max(0.0f, (float)(cSqSum / coarseCount) - cMean * cMean);
        float cStd = MathF.Sqrt(cVar);
        bool coarseFlat = cStd < 0.055f;
        if (coarseFlat)
        {
            Array.Clear(coarseNorm, 0, coarseCount);
        }
        else
        {
            float inv = 1.0f / cStd;
            for (int i = 0; i < coarseCount; i++)
                coarseNorm[i] = (coarseNorm[i] - cMean) * inv;
        }

        return new SceneFrameFeature(
            timestampSeconds: timestampSeconds,
            meanLuma: meanLuma,
            stdLuma: stdLuma,
            highClipRatio: (float)highClip / pixelCount,
            channelClipRatio: (float)channelClip / pixelCount,
            lowClipRatio: (float)lowClip / pixelCount,
            gridX: gridX,
            gridY: gridY,
            blockWidth: blockW,
            blockHeight: blockH,
            normalizedBlocks: normBlocks,
            blockFlat: blockFlat,
            hogCellsX: hogX,
            hogCellsY: hogY,
            hogBins: hogBins,
            hogCellFlat: hogCellFlat,
            coarseW: coarseW,
            coarseH: coarseH,
            coarseNorm: coarseNorm,
            coarseFlat: coarseFlat,
            chromaHist: chromaHist,
            hasChroma: hasChroma);
    }

    public static double ComputePairDistance(SceneFrameFeature a, SceneFrameFeature b)
    {
        double dBlock = ComputeTrimmedBlockDistance(a, b);
        double dHog = ComputeTrimmedHogDistance(a, b);
        double dShift = ComputeMotionTolerantCoarseDistance(a, b);

        double dStruct = 0.42 * dBlock + 0.33 * dHog + 0.25 * dShift;

        // 结构门控 + 亮度跳变门控：爆闪/彩灯切换时绝不让颜色跳变误触发切点。
        double lumaDiff = Math.Abs(a.MeanLuma - b.MeanLuma);
        if (lumaDiff > 30.0 || dStruct < 0.16 || !a.HasChroma || !b.HasChroma)
            return dStruct;

        double l1 = 0.0;
        for (int i = 0; i < ChromaBins; i++)
            l1 += Math.Abs(a.ChromaHist[i] - b.ChromaHist[i]);
        double dChroma = Math.Clamp(0.5 * l1, 0.0, 1.0);

        const double colorWeight = 0.14;
        return dStruct * (1.0 - colorWeight) + dChroma * colorWeight;
    }

    public static SceneCutAnalysisSummary AnalyzeTimeline(
        IReadOnlyList<SceneFrameFeature> frames,
        double videoDurationSeconds,
        double sourceFps,
        SceneSplitSensitivity sensitivity)
    {
        double safeDuration = Math.Max(0.0, videoDurationSeconds);
        if (frames.Count < 3 || safeDuration < SceneSplitNaming.MinSegmentSeconds * 2.0)
        {
            return new SceneCutAnalysisSummary(
                Array.Empty<double>(),
                SceneSegmentEditor.BuildSegmentsFromCuts(safeDuration, Array.Empty<double>()),
                RawCandidateCuts: 0,
                SuppressedFlashCuts: 0);
        }

        SceneCutDetectorPreset preset = GetPreset(sensitivity);
        bool[] degraded = ClassifyTransientFlashOrBlackoutFrames(frames);

        // 1. 构建有效（非瞬态白闪/黑场）帧序列，天然跨过爆闪桥接前后画面。
        var cleanIndices = new List<int>(frames.Count);
        for (int i = 0; i < frames.Count; i++)
        {
            if (!degraded[i]) cleanIndices.Add(i);
        }

        if (cleanIndices.Count < 3)
        {
            return new SceneCutAnalysisSummary(
                Array.Empty<double>(),
                SceneSegmentEditor.BuildSegmentsFromCuts(safeDuration, Array.Empty<double>()),
                RawCandidateCuts: 0,
                SuppressedFlashCuts: 0);
        }

        int n = cleanIndices.Count;
        double[] scores = new double[n];
        bool[] bridgedFlash = new bool[n];
        int bridgedTotal = 0;

        for (int i = 1; i < n; i++)
        {
            int prevIdx = cleanIndices[i - 1];
            int currIdx = cleanIndices[i];
            scores[i] = ComputePairDistance(frames[prevIdx], frames[currIdx]);
            if (currIdx - prevIdx > 1)
            {
                bridgedFlash[i] = true;
                bridgedTotal++;
            }
        }

        // 2. 处理 1 帧运动模糊 / 极短 2 帧叠化切点（分摊到相邻两步导致单步偏低）
        double[] effectiveScores = (double[])scores.Clone();
        for (int i = 1; i < n - 1; i++)
        {
            if (scores[i] >= 0.16 && scores[i + 1] >= 0.16 && scores[i] < preset.BaseThreshold && scores[i + 1] < preset.BaseThreshold)
            {
                double prevQuiet = i > 1 ? scores[i - 1] : 0.0;
                double nextQuiet = i + 2 < n ? scores[i + 2] : 0.0;
                if (prevQuiet < 0.22 && nextQuiet < 0.22)
                {
                    double skipDist = ComputePairDistance(frames[cleanIndices[i - 1]], frames[cleanIndices[i + 1]]);
                    if (skipDist >= preset.DissolvePairThreshold)
                    {
                        int peakIdx = scores[i] >= scores[i + 1] ? i : i + 1;
                        effectiveScores[peakIdx] = Math.Max(effectiveScores[peakIdx], skipDist * 0.92);
                    }
                }
            }
        }

        // 3. 计算抗连续短切干扰的局部自适应基线（排除窗口内最高 2 个峰值后取中位数）
        double[] baselines = new double[n];
        var windowValues = new List<double>(12);
        for (int i = 1; i < n; i++)
        {
            windowValues.Clear();
            int start = Math.Max(1, i - 6);
            int end = Math.Min(n - 1, i + 6);
            for (int j = start; j <= end; j++)
            {
                if (j == i) continue;
                windowValues.Add(effectiveScores[j]);
            }

            if (windowValues.Count == 0)
            {
                baselines[i] = 0.05;
                continue;
            }

            windowValues.Sort();
            int keep = windowValues.Count > 4 ? windowValues.Count - 2 : windowValues.Count;
            baselines[i] = windowValues[keep / 2];
        }

        // 4. 筛选候选切点
        var candidates = new List<(int CleanPos, double Score, double Timestamp)>();
        int suppressedFlashes = 0;

        for (int i = 1; i < n; i++)
        {
            double s = effectiveScores[i];
            double baseVal = baselines[i];
            double prom = s - baseVal;
            double ratio = s / Math.Max(baseVal, 0.06);

            bool passStandard = s >= preset.BaseThreshold && prom >= preset.MinProminence && ratio >= preset.AdaptiveRatio;
            bool passHardOverride = s >= preset.HardCutOverride && prom >= preset.MinProminence * 0.72;

            if (passStandard || passHardOverride)
            {
                candidates.Add((i, s, frames[cleanIndices[i]].TimestampSeconds));
            }
            else if (bridgedFlash[i])
            {
                // 跨过爆闪/黑场后前后结构一致，确认拦截一次爆闪误切
                suppressedFlashes++;
            }
        }

        int rawCandidates = candidates.Count + suppressedFlashes;

        // 5. 短脉冲爆闪二次核验（< 0.135s 内若回到切前原镜头则剔除；>= 0.15s 真切镜头绝不误删）
        var verified = new List<(int CleanPos, double Score, double Timestamp)>(candidates.Count);
        const double ShortPulseWindowSeconds = 0.135;

        foreach (var cand in candidates)
        {
            int pos = cand.CleanPos;
            double t = cand.Timestamp;
            SceneFrameFeature preAnchor = frames[cleanIndices[pos - 1]];
            bool isFlashBounce = false;

            // 前向核验：t 之后不到 0.135s 内是否立刻恢复到 preAnchor
            for (int j = pos + 1; j < n; j++)
            {
                double dt = frames[cleanIndices[j]].TimestampSeconds - t;
                if (dt >= ShortPulseWindowSeconds) break;
                double backDist = ComputePairDistance(preAnchor, frames[cleanIndices[j]]);
                if (backDist <= preset.BridgeRejectThreshold)
                {
                    isFlashBounce = true;
                    break;
                }
            }

            // 后向核验：t 本身是否是 1~3 帧爆闪脉冲结束回归原镜头的下降沿
            if (!isFlashBounce)
            {
                SceneFrameFeature currFrame = frames[cleanIndices[pos]];
                for (int j = pos - 2; j >= 0; j--)
                {
                    double dt = t - frames[cleanIndices[j]].TimestampSeconds;
                    if (dt >= ShortPulseWindowSeconds) break;
                    double backDist = ComputePairDistance(frames[cleanIndices[j]], currFrame);
                    if (backDist <= preset.BridgeRejectThreshold)
                    {
                        isFlashBounce = true;
                        break;
                    }
                }
            }

            if (isFlashBounce)
            {
                suppressedFlashes++;
                continue;
            }

            verified.Add(cand);
        }

        // 6. 按峰值强弱执行 0.15s 最小间隔非极大值抑制（计入半帧采样量化容差，确保 0.15s 真实镜头绝不因抽帧量化漏掉）
        double avgStep = frames.Count > 1
            ? Math.Max(1.0 / 240.0, (frames[^1].TimestampSeconds - frames[0].TimestampSeconds) / (frames.Count - 1))
            : 1.0 / 30.0;
        double effectiveMinGap = Math.Max(0.115, SceneSplitNaming.MinSegmentSeconds - 0.5 * avgStep);

        verified.Sort((x, y) => y.Score.CompareTo(x.Score));
        var accepted = new List<double>(verified.Count);

        foreach (var cand in verified)
        {
            double t = cand.Timestamp;
            if (t < effectiveMinGap || safeDuration - t < effectiveMinGap)
                continue;

            bool tooClose = false;
            for (int k = 0; k < accepted.Count; k++)
            {
                if (Math.Abs(accepted[k] - t) < effectiveMinGap)
                {
                    tooClose = true;
                    break;
                }
            }

            if (!tooClose)
                accepted.Add(t);
        }

        accepted.Sort();

        // 7. 对齐到源视频帧边界（保持所有分段不低于最小间隔）
        double safeFps = sourceFps > 1.0 && sourceFps <= 240.0 ? sourceFps : 30.0;
        var snapped = new List<double>(accepted.Count);
        double prevBound = 0.0;

        for (int i = 0; i < accepted.Count; i++)
        {
            double s = Math.Round(accepted[i] * safeFps) / safeFps;
            if (s - prevBound < effectiveMinGap)
                s = accepted[i];
            if (safeDuration - s < effectiveMinGap)
                continue;
            if (s - prevBound >= effectiveMinGap - 1e-6)
            {
                snapped.Add(s);
                prevBound = s;
            }
        }

        IReadOnlyList<SceneSegment> segments = SceneSegmentEditor.BuildSegmentsFromCuts(safeDuration, snapped);
        return new SceneCutAnalysisSummary(
            CutTimestamps: snapped,
            Segments: segments,
            RawCandidateCuts: rawCandidates,
            SuppressedFlashCuts: Math.Max(suppressedFlashes, bridgedTotal > 0 && snapped.Count == 0 ? bridgedTotal : suppressedFlashes));
    }

    private static (int Width, int Height, int GridX, int GridY, int HogX, int HogY, int CoarseW, int CoarseH)
        ResolveGeometryForFrame(int width, int height)
    {
        if (width == 64 && height == 36) return (64, 36, 8, 6, 4, 3, 16, 9);
        if (width == 36 && height == 64) return (36, 64, 6, 8, 3, 4, 9, 16);
        if (width == 48 && height == 48) return (48, 48, 6, 6, 4, 4, 12, 12);

        int gx = Math.Max(4, Math.Min(8, width / 8));
        int gy = Math.Max(4, Math.Min(8, height / 6));
        int hx = Math.Max(2, Math.Min(4, width / 12));
        int hy = Math.Max(2, Math.Min(4, height / 12));
        int cw = Math.Max(8, Math.Min(16, width / 4));
        int ch = Math.Max(8, Math.Min(16, height / 4));
        return (width, height, gx, gy, hx, hy, cw, ch);
    }

    private static bool[] ClassifyTransientFlashOrBlackoutFrames(IReadOnlyList<SceneFrameFeature> frames)
    {
        int n = frames.Count;
        bool[] rawFlag = new bool[n];
        var lumaBuf = new float[25];

        for (int i = 0; i < n; i++)
        {
            int start = Math.Max(0, i - 12);
            int end = Math.Min(n - 1, i + 12);
            int cnt = 0;
            for (int j = start; j <= end; j++)
                lumaBuf[cnt++] = frames[j].MeanLuma;
            Array.Sort(lumaBuf, 0, cnt);
            float localMedian = lumaBuf[cnt / 2];

            SceneFrameFeature f = frames[i];
            bool whiteout = f.HighClipRatio >= 0.42f;
            bool colorChannelBlowout = f.ChannelClipRatio >= 0.58f && f.StdLuma < 20.0f;
            bool blackout = f.LowClipRatio >= 0.88f && f.StdLuma < 10.0f;
            bool suddenWashout = (f.MeanLuma - localMedian > 48.0f) && (f.HighClipRatio >= 0.18f || f.StdLuma < 20.0f);

            rawFlag[i] = whiteout || colorChannelBlowout || blackout || suddenWashout;
        }

        // 只将持续 <= 0.40s 的连续异常段视为瞬态爆闪/黑闪；更长的黑场或过曝镜头视为真实画面。
        const double MaxTransientFlashSeconds = 0.40;
        bool[] result = new bool[n];
        int idx = 0;
        while (idx < n)
        {
            if (!rawFlag[idx]) { idx++; continue; }
            int runEnd = idx;
            while (runEnd + 1 < n && rawFlag[runEnd + 1]) runEnd++;

            double startT = idx > 0 ? frames[idx - 1].TimestampSeconds : frames[idx].TimestampSeconds;
            double endT = runEnd + 1 < n ? frames[runEnd + 1].TimestampSeconds : frames[runEnd].TimestampSeconds;
            double runDuration = endT - startT;

            if (runDuration <= MaxTransientFlashSeconds && idx > 0 && runEnd < n - 1)
            {
                for (int k = idx; k <= runEnd; k++) result[k] = true;
            }
            idx = runEnd + 1;
        }

        return result;
    }

    private static double ComputeTrimmedBlockDistance(SceneFrameFeature a, SceneFrameFeature b)
    {
        int totalBlocks = a.GridX * a.GridY;
        int blockPixels = a.BlockWidth * a.BlockHeight;
        double[] dists = new double[totalBlocks];

        for (int blk = 0; blk < totalBlocks; blk++)
        {
            bool flatA = a.BlockFlat[blk];
            bool flatB = b.BlockFlat[blk];
            if (flatA && flatB)
            {
                dists[blk] = 0.0;
                continue;
            }
            if (flatA || flatB)
            {
                dists[blk] = 0.60;
                continue;
            }

            int offset = blk * blockPixels;
            double dot = 0.0;
            for (int j = 0; j < blockPixels; j++)
                dot += a.NormalizedBlocks[offset + j] * b.NormalizedBlocks[offset + j];
            double corr = Math.Clamp(dot / blockPixels, -1.0, 1.0);
            dists[blk] = (1.0 - corr) * 0.5;
        }

        // 75% 截尾均值：剔除受激光束/局部强光斑污染的 25% 块。
        Array.Sort(dists);
        int keep = Math.Max(1, (int)Math.Ceiling(totalBlocks * 0.75));
        double sum = 0.0;
        for (int i = 0; i < keep; i++) sum += dists[i];
        return sum / keep;
    }

    private static double ComputeTrimmedHogDistance(SceneFrameFeature a, SceneFrameFeature b)
    {
        int totalCells = a.HogCellsX * a.HogCellsY;
        double[] dists = new double[totalCells];

        for (int c = 0; c < totalCells; c++)
        {
            bool flatA = a.HogCellFlat[c];
            bool flatB = b.HogCellFlat[c];
            if (flatA && flatB)
            {
                dists[c] = 0.0;
                continue;
            }
            if (flatA || flatB)
            {
                dists[c] = 0.60;
                continue;
            }

            int offset = c * HogOrientationBins;
            double dot = 0.0;
            for (int k = 0; k < HogOrientationBins; k++)
                dot += a.HogBins[offset + k] * b.HogBins[offset + k];
            dists[c] = 1.0 - Math.Clamp(dot, 0.0, 1.0);
        }

        Array.Sort(dists);
        int keep = Math.Max(1, (int)Math.Ceiling(totalCells * 0.75));
        double sum = 0.0;
        for (int i = 0; i < keep; i++) sum += dists[i];
        return sum / keep;
    }

    private static double ComputeMotionTolerantCoarseDistance(SceneFrameFeature a, SceneFrameFeature b)
    {
        if (a.CoarseFlat && b.CoarseFlat) return 0.0;
        if (a.CoarseFlat || b.CoarseFlat) return 0.65;

        int w = a.CoarseW;
        int h = a.CoarseH;
        double bestCorr = -1.0;

        // 9 个平移假设（抗甩镜 / 手持晃动）
        for (int dy = -1; dy <= 1; dy++)
        {
            for (int dx = -1; dx <= 1; dx++)
            {
                double dot = 0.0;
                double normA = 0.0;
                double normB = 0.0;
                int yStart = Math.Max(0, -dy);
                int yEnd = Math.Min(h, h - dy);
                int xStart = Math.Max(0, -dx);
                int xEnd = Math.Min(w, w - dx);

                for (int y = yStart; y < yEnd; y++)
                {
                    int rowA = y * w;
                    int rowB = (y + dy) * w + dx;
                    for (int x = xStart; x < xEnd; x++)
                    {
                        double va = a.CoarseNorm[rowA + x];
                        double vb = b.CoarseNorm[rowB + x];
                        dot += va * vb;
                        normA += va * va;
                        normB += vb * vb;
                    }
                }

                if (normA > 1e-6 && normB > 1e-6)
                {
                    double corr = dot / Math.Sqrt(normA * normB);
                    if (corr > bestCorr) bestCorr = corr;
                }
            }
        }

        // 2 个中心缩放假设（0.90x 推镜 / 1.11x 拉镜，吸收快速推拉变焦）
        ReadOnlySpan<float> scales = stackalloc float[] { 0.90f, 1.11f };
        float cx = (w - 1) * 0.5f;
        float cy = (h - 1) * 0.5f;

        for (int sIdx = 0; sIdx < scales.Length; sIdx++)
        {
            float scale = scales[sIdx];
            double dot = 0.0;
            double normA = 0.0;
            double normB = 0.0;

            for (int y = 0; y < h; y++)
            {
                float sy = (y - cy) * scale + cy;
                if (sy < 0.0f || sy > h - 1.001f) continue;
                int y0 = (int)sy;
                float fy = sy - y0;
                int rowA = y * w;
                int rowB0 = y0 * w;
                int rowB1 = (y0 + 1) * w;

                for (int x = 0; x < w; x++)
                {
                    float sx = (x - cx) * scale + cx;
                    if (sx < 0.0f || sx > w - 1.001f) continue;
                    int x0 = (int)sx;
                    float fx = sx - x0;

                    float v00 = b.CoarseNorm[rowB0 + x0];
                    float v10 = b.CoarseNorm[rowB0 + x0 + 1];
                    float v01 = b.CoarseNorm[rowB1 + x0];
                    float v11 = b.CoarseNorm[rowB1 + x0 + 1];
                    float vb = (v00 * (1.0f - fx) + v10 * fx) * (1.0f - fy)
                             + (v01 * (1.0f - fx) + v11 * fx) * fy;

                    double va = a.CoarseNorm[rowA + x];
                    dot += va * vb;
                    normA += va * va;
                    normB += vb * vb;
                }
            }

            if (normA > 1e-6 && normB > 1e-6)
            {
                double corr = dot / Math.Sqrt(normA * normB);
                if (corr > bestCorr) bestCorr = corr;
            }
        }

        return (1.0 - Math.Clamp(bestCorr, -1.0, 1.0)) * 0.5;
    }
}
