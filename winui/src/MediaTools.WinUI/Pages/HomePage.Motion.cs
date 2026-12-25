#nullable enable
using System;
using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace MediaTools.WinUI.Pages;

/// <summary>
/// 首页九张功能卡片的持续循环 GPU Composition 悬浮动效：
/// 鼠标放上去按各自模块语义一直循环动，移开或离页立即停动画并阻尼归位；九张卡各自独立设计、绝不重样。
/// </summary>
public sealed partial class HomePage
{
    private readonly bool[] _cardLoopActive = new bool[9];
    private readonly int[] _cardLoopGeneration = new int[9];

    private void StopAllCardLoops(bool animate)
    {
        StopSorterLoop(animate);
        StopIngestLoop(animate);
        StopPhotoLayoutLoop(animate);
        StopLutLoop(animate);
        StopDraftLoop(animate);
        StopWatermarkLoop(animate);
        StopConvertLoop(animate);
        StopParserLoop(animate);
        StopBossLoop(animate);
    }

    private static Visual PrepareVisual(FrameworkElement element, float? pivotX = null, float? pivotY = null)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(element, true);
        Visual visual = ElementCompositionPreview.GetElementVisual(element);
        float w = !double.IsNaN(element.Width) && element.Width > 0 ? (float)element.Width : (float)element.ActualWidth;
        float h = !double.IsNaN(element.Height) && element.Height > 0 ? (float)element.Height : (float)element.ActualHeight;
        visual.CenterPoint = new Vector3(pivotX ?? (w / 2f), pivotY ?? (h / 2f), 0f);
        return visual;
    }

    private static CubicBezierEasingFunction SmoothEase(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.42f, 0f), new Vector2(0.58f, 1f));

    private static CubicBezierEasingFunction CrispEase(Compositor compositor)
        => compositor.CreateCubicBezierEasingFunction(new Vector2(0.22f, 1f), new Vector2(0.36f, 1f));

    private static void LoopTranslation(
        FrameworkElement element,
        int durationMs,
        (float Progress, Vector3 Value, bool Linear)[] keyframes,
        int delayMs = 0)
    {
        Visual visual = PrepareVisual(element);
        Compositor c = visual.Compositor;
        var anim = c.CreateVector3KeyFrameAnimation();
        var smooth = SmoothEase(c);
        var linear = c.CreateLinearEasingFunction();
        foreach (var kf in keyframes)
            anim.InsertKeyFrame(kf.Progress, kf.Value, kf.Linear ? linear : smooth);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        visual.StartAnimation("Translation", anim);
    }

    private static void LoopScale(
        FrameworkElement element,
        int durationMs,
        (float Progress, Vector3 Value, bool Linear)[] keyframes,
        float? pivotX = null,
        float? pivotY = null,
        int delayMs = 0)
    {
        Visual visual = PrepareVisual(element, pivotX, pivotY);
        Compositor c = visual.Compositor;
        var anim = c.CreateVector3KeyFrameAnimation();
        var smooth = SmoothEase(c);
        var linear = c.CreateLinearEasingFunction();
        foreach (var kf in keyframes)
            anim.InsertKeyFrame(kf.Progress, kf.Value, kf.Linear ? linear : smooth);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        visual.StartAnimation("Scale", anim);
    }

    private static void LoopRotation(
        FrameworkElement element,
        int durationMs,
        (float Progress, float Degrees, bool Crisp)[] keyframes)
    {
        Visual visual = PrepareVisual(element);
        Compositor c = visual.Compositor;
        var anim = c.CreateScalarKeyFrameAnimation();
        var linear = c.CreateLinearEasingFunction();
        var crisp = CrispEase(c);
        foreach (var kf in keyframes)
            anim.InsertKeyFrame(kf.Progress, kf.Degrees, kf.Crisp ? crisp : linear);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        visual.StartAnimation("RotationAngleInDegrees", anim);
    }

    private static void LoopOpacity(
        FrameworkElement element,
        int durationMs,
        (float Progress, float Value)[] keyframes,
        int delayMs = 0)
    {
        Visual visual = PrepareVisual(element);
        Compositor c = visual.Compositor;
        var anim = c.CreateScalarKeyFrameAnimation();
        var smooth = SmoothEase(c);
        foreach (var kf in keyframes)
            anim.InsertKeyFrame(kf.Progress, kf.Value, smooth);
        anim.Duration = TimeSpan.FromMilliseconds(durationMs);
        anim.IterationBehavior = AnimationIterationBehavior.Forever;
        if (delayMs > 0)
        {
            anim.DelayTime = TimeSpan.FromMilliseconds(delayMs);
            anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
        }
        visual.StartAnimation("Opacity", anim);
    }

    private void ResetElement(
        int cardIndex,
        FrameworkElement element,
        bool animate,
        float restOpacity = 1f,
        bool resetRotation = false,
        float? pivotX = null,
        float? pivotY = null)
    {
        Visual visual = PrepareVisual(element, pivotX, pivotY);
        visual.StopAnimation("Translation");
        visual.StopAnimation("Scale");
        visual.StopAnimation("Opacity");
        if (resetRotation) visual.StopAnimation("RotationAngleInDegrees");

        if (!animate || !StudioMotion.Enabled)
        {
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = restOpacity;
            if (resetRotation) visual.RotationAngleInDegrees = 0f;
            return;
        }

        int generation = _cardLoopGeneration[cardIndex];
        Compositor c = visual.Compositor;
        var ease = CrispEase(c);
        var duration = TimeSpan.FromMilliseconds(185);

        var transAnim = c.CreateVector3KeyFrameAnimation();
        transAnim.InsertKeyFrame(1f, Vector3.Zero, ease);
        transAnim.Duration = duration;

        var scaleAnim = c.CreateVector3KeyFrameAnimation();
        scaleAnim.InsertKeyFrame(1f, Vector3.One, ease);
        scaleAnim.Duration = duration;

        var opAnim = c.CreateScalarKeyFrameAnimation();
        opAnim.InsertKeyFrame(1f, restOpacity, ease);
        opAnim.Duration = TimeSpan.FromMilliseconds(170);

        var batch = c.CreateScopedBatch(CompositionBatchTypes.Animation);
        visual.StartAnimation("Translation", transAnim);
        visual.StartAnimation("Scale", scaleAnim);
        visual.StartAnimation("Opacity", opAnim);
        if (resetRotation)
        {
            float current = visual.RotationAngleInDegrees % 360f;
            if (current < 0f) current += 360f;
            float target = current > 180f ? 360f : 0f;
            var rotAnim = c.CreateScalarKeyFrameAnimation();
            rotAnim.InsertKeyFrame(0f, current);
            rotAnim.InsertKeyFrame(1f, target, ease);
            rotAnim.Duration = TimeSpan.FromMilliseconds(220);
            visual.StartAnimation("RotationAngleInDegrees", rotAnim);
        }
        batch.End();
        batch.Completed += (_, _) =>
        {
            if (_cardLoopGeneration[cardIndex] != generation || _cardLoopActive[cardIndex]) return;
            visual.Properties.InsertVector3("Translation", Vector3.Zero);
            visual.Scale = Vector3.One;
            visual.Opacity = restOpacity;
            if (resetRotation) visual.RotationAngleInDegrees = 0f;
        };
    }

    // ── 1. 素材整理：光学准星四段步进旋转 + 样本脉冲送入 + 16:9 横卡 / 9:16 竖卡反相分拣 ──
    private void AnimateSorterDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[0] || !StudioMotion.Enabled) return;
            _cardLoopActive[0] = true;

            LoopRotation(SorterReticle, 2400, new[]
            {
                (0.00f, 0f, false),
                (0.25f, 90f, true),
                (0.50f, 180f, true),
                (0.75f, 270f, true),
                (1.00f, 360f, true)
            });
            LoopScale(SorterReticle, 1200, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.08f, 1.08f, 1f), false),
                (1.00f, Vector3.One, false)
            });
            LoopTranslation(SorterFlowDot, 1600, new[]
            {
                (0.00f, Vector3.Zero, true),
                (0.65f, new Vector3(24f, 0f, 0f), false),
                (1.00f, new Vector3(24f, 0f, 0f), true)
            });
            LoopOpacity(SorterFlowDot, 1600, new[]
            {
                (0.00f, 0f),
                (0.14f, 1f),
                (0.55f, 1f),
                (0.70f, 0f),
                (1.00f, 0f)
            });
            LoopTranslation(SorterLandscapeCard, 1800, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.28f, new Vector3(5.5f, -2.5f, 0f), false),
                (0.56f, Vector3.Zero, false),
                (1.00f, Vector3.Zero, false)
            });
            LoopTranslation(SorterPortraitCard, 1800, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.45f, Vector3.Zero, false),
                (0.74f, new Vector3(4.5f, 3f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
        }
        else
        {
            StopSorterLoop(animate: true);
        }
    }

    private void StopSorterLoop(bool animate)
    {
        _cardLoopActive[0] = false;
        _cardLoopGeneration[0]++;
        ResetElement(0, SorterReticle, animate, resetRotation: true);
        ResetElement(0, SorterFlowDot, animate, restOpacity: 0f);
        ResetElement(0, SorterLandscapeCard, animate);
        ResetElement(0, SorterPortraitCard, animate);
    }

    // ── 2. 收卡台：双通道传送带连续流式传输 + SSD 写入指示灯节拍闪烁 ──
    private void AnimateIngestDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[1] || !StudioMotion.Enabled) return;
            _cardLoopActive[1] = true;

            LoopTranslation(IngestCardVisual, 1500, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.50f, new Vector3(2.5f, 0f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            // 上路大文件双包交替传送带（从卡缘 x=68 连续滑向 SSD 入口 x=138）
            LoopTranslation(IngestBulkPacket, 1350, new[]
            {
                (0.00f, new Vector3(-8f, 0f, 0f), true),
                (1.00f, new Vector3(60f, 0f, 0f), true)
            });
            LoopOpacity(IngestBulkPacket, 1350, new[]
            {
                (0.00f, 0f),
                (0.14f, 1f),
                (0.82f, 1f),
                (1.00f, 0f)
            });
            LoopTranslation(IngestSmallPacket, 1350, new[]
            {
                (0.00f, new Vector3(-40f, 0f, 0f), true),
                (1.00f, new Vector3(26f, 0f, 0f), true)
            }, delayMs: 675);
            LoopOpacity(IngestSmallPacket, 1350, new[]
            {
                (0.00f, 0f),
                (0.14f, 1f),
                (0.82f, 1f),
                (1.00f, 0f)
            }, delayMs: 675);
            // 下路小文件四路并发快流
            LoopTranslation(IngestMiniLane, 1050, new[]
            {
                (0.00f, new Vector3(-8f, 0f, 0f), true),
                (1.00f, new Vector3(22f, 0f, 0f), true)
            });
            LoopOpacity(IngestMiniLane, 1050, new[]
            {
                (0.00f, 0.2f),
                (0.18f, 1f),
                (0.78f, 1f),
                (1.00f, 0.2f)
            });
            // SSD 写入指示灯高频呼吸闪烁
            LoopOpacity(IngestSsdLed, 620, new[]
            {
                (0.00f, 1f),
                (0.32f, 0.22f),
                (0.55f, 1f),
                (0.80f, 0.35f),
                (1.00f, 1f)
            });
        }
        else
        {
            StopIngestLoop(animate: true);
        }
    }

    private void StopIngestLoop(bool animate)
    {
        _cardLoopActive[1] = false;
        _cardLoopGeneration[1]++;
        ResetElement(1, IngestCardVisual, animate);
        ResetElement(1, IngestBulkPacket, animate);
        ResetElement(1, IngestSmallPacket, animate);
        ResetElement(1, IngestMiniLane, animate);
        ResetElement(1, IngestSsdLed, animate);
    }

    // ── 3. 照片拼版：左侧散片扇形推入 + 右侧四格顺次磁吸波浪落位 ──
    private void AnimatePhotoLayoutDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[2] || !StudioMotion.Enabled) return;
            _cardLoopActive[2] = true;

            LoopRotation(PhotoStackBack, 2000, new[]
            {
                (0.00f, 0f, true),
                (0.50f, -4.5f, true),
                (1.00f, 0f, true)
            });
            LoopTranslation(PhotoStackMid, 2000, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.50f, new Vector3(3.5f, -1f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            LoopTranslation(PhotoStackFront, 2000, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.45f, new Vector3(6.5f, -1.8f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            LoopTranslation(PhotoLayoutArrowGuide, 1200, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.50f, new Vector3(3.5f, 0f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            // 四格拼版按 1 → 2 → 3 → 4 顺次磁吸微弹
            LoopScale(PhotoLayoutHeroCell, 2000, new[]
            {
                (0.00f, Vector3.One, false),
                (0.14f, new Vector3(1.06f, 1.06f, 1f), false),
                (0.32f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(PhotoLayoutTopRightCell, 2000, new[]
            {
                (0.00f, Vector3.One, false),
                (0.22f, Vector3.One, false),
                (0.36f, new Vector3(1.07f, 1.07f, 1f), false),
                (0.54f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(PhotoLayoutBottomLeftCell, 2000, new[]
            {
                (0.00f, Vector3.One, false),
                (0.44f, Vector3.One, false),
                (0.58f, new Vector3(1.10f, 1.10f, 1f), false),
                (0.76f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(PhotoLayoutBottomRightCell, 2000, new[]
            {
                (0.00f, Vector3.One, false),
                (0.66f, Vector3.One, false),
                (0.80f, new Vector3(1.10f, 1.10f, 1f), false),
                (0.98f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
        }
        else
        {
            StopPhotoLayoutLoop(animate: true);
        }
    }

    private void StopPhotoLayoutLoop(bool animate)
    {
        _cardLoopActive[2] = false;
        _cardLoopGeneration[2]++;
        ResetElement(2, PhotoStackBack, animate, resetRotation: true);
        ResetElement(2, PhotoStackMid, animate);
        ResetElement(2, PhotoStackFront, animate);
        ResetElement(2, PhotoLayoutArrowGuide, animate);
        ResetElement(2, PhotoLayoutHeroCell, animate);
        ResetElement(2, PhotoLayoutTopRightCell, animate);
        ResetElement(2, PhotoLayoutBottomLeftCell, animate);
        ResetElement(2, PhotoLayoutBottomRightCell, animate);
    }

    // ── 4. 分离 LUT：3D 立方体悬浮呼吸 + 色彩矢量圆周巡航 + S-Log3 影调斜线滑行 + 双电平条独立波动 ──
    private void AnimateLutDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[3] || !StudioMotion.Enabled) return;
            _cardLoopActive[3] = true;

            LoopTranslation(LutCubeVisual, 2400, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.30f, new Vector3(0f, -3.2f, 0f), false),
                (0.75f, new Vector3(0f, 2.2f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            // 矢量示波器色相点圆周绕行
            LoopTranslation(LutColorSignal, 1900, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.25f, new Vector3(2.8f, 3.8f, 0f), false),
                (0.50f, new Vector3(-2.6f, 6.2f, 0f), false),
                (0.75f, new Vector3(-5.8f, 2.2f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            LoopScale(LutColorSignal, 1900, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.26f, 1.26f, 1f), false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(LutColorBar, 1900, new[]
            {
                (0.00f, Vector3.One, false),
                (0.32f, new Vector3(1.32f, 1f, 1f), false),
                (0.68f, new Vector3(0.76f, 1f, 1f), false),
                (1.00f, Vector3.One, false)
            }, pivotX: 0f, pivotY: 1.75f);
            // S-Log3 影调点沿 S 曲线斜向滑移
            LoopTranslation(LutLightSignal, 2200, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.28f, new Vector3(6.2f, -5.8f, 0f), false),
                (0.54f, Vector3.Zero, false),
                (0.80f, new Vector3(-5.6f, 6.0f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            LoopScale(LutLightSignal, 2200, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.26f, 1.26f, 1f), false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(LutLightBar, 2200, new[]
            {
                (0.00f, Vector3.One, false),
                (0.35f, new Vector3(1.42f, 1f, 1f), false),
                (0.72f, new Vector3(0.72f, 1f, 1f), false),
                (1.00f, Vector3.One, false)
            }, pivotX: 0f, pivotY: 1.75f);
        }
        else
        {
            StopLutLoop(animate: true);
        }
    }

    private void StopLutLoop(bool animate)
    {
        _cardLoopActive[3] = false;
        _cardLoopGeneration[3]++;
        ResetElement(3, LutCubeVisual, animate);
        ResetElement(3, LutColorSignal, animate);
        ResetElement(3, LutColorBar, animate, pivotX: 0f, pivotY: 1.75f);
        ResetElement(3, LutLightSignal, animate);
        ResetElement(3, LutLightBar, animate, pivotX: 0f, pivotY: 1.75f);
    }

    // ── 5. 时间线转换：播放头 25fps 匀速扫轨与快速回卷 + V2/V1 片段过头亮起 + XML 导出脉冲 ──
    private void AnimateDraftDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[4] || !StudioMotion.Enabled) return;
            _cardLoopActive[4] = true;

            LoopTranslation(DraftPlayheadVisual, 2400, new[]
            {
                (0.00f, new Vector3(-30f, 0f, 0f), true),
                (0.82f, new Vector3(64f, 0f, 0f), true),
                (0.95f, new Vector3(-30f, 0f, 0f), false),
                (1.00f, new Vector3(-30f, 0f, 0f), true)
            });
            LoopOpacity(DraftClipV2Accent, 2400, new[]
            {
                (0.00f, 0.65f),
                (0.18f, 1f),
                (0.40f, 0.65f),
                (1.00f, 0.65f)
            });
            LoopOpacity(DraftClipV1Accent, 2400, new[]
            {
                (0.00f, 0.65f),
                (0.52f, 0.65f),
                (0.70f, 1f),
                (0.88f, 0.65f),
                (1.00f, 0.65f)
            });
            LoopScale(DraftXmlBadge, 2400, new[]
            {
                (0.00f, Vector3.One, false),
                (0.76f, Vector3.One, false),
                (0.86f, new Vector3(1.12f, 1.12f, 1f), false),
                (0.98f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
        }
        else
        {
            StopDraftLoop(animate: true);
        }
    }

    private void StopDraftLoop(bool animate)
    {
        _cardLoopActive[4] = false;
        _cardLoopGeneration[4]++;
        ResetElement(4, DraftPlayheadVisual, animate);
        ResetElement(4, DraftClipV2Accent, animate);
        ResetElement(4, DraftClipV1Accent, animate);
        ResetElement(4, DraftXmlBadge, animate);
    }

    // ── 6. 批量水印：印章抬起压印落位循环 + 十字准线同步闪亮 + 批量相片队列缓推 ──
    private void AnimateWatermarkDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[5] || !StudioMotion.Enabled) return;
            _cardLoopActive[5] = true;

            // 实体角标印章：抬起瞄准 -> 干脆压下微压扁 -> 清晰落稳
            LoopTranslation(WatermarkStamp, 1700, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.26f, new Vector3(-2.5f, -5.5f, 0f), false),
                (0.44f, new Vector3(0f, 0.8f, 0f), false),
                (0.56f, Vector3.Zero, false),
                (1.00f, Vector3.Zero, false)
            });
            LoopScale(WatermarkStamp, 1700, new[]
            {
                (0.00f, Vector3.One, false),
                (0.26f, new Vector3(1.22f, 1.22f, 1f), false),
                (0.44f, new Vector3(1.08f, 0.86f, 1f), false),
                (0.56f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            // 定位十字准线在落印瞬间点亮
            LoopOpacity(WatermarkGuideLines, 1700, new[]
            {
                (0.00f, 0.35f),
                (0.36f, 0.35f),
                (0.46f, 1f),
                (0.72f, 1f),
                (0.92f, 0.35f),
                (1.00f, 0.35f)
            });
            // 后景批量相片虚影与横版角标反相轻推
            LoopTranslation(WatermarkBatchGhost, 1700, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.50f, new Vector3(-4f, -2.5f, 0f), false),
                (1.00f, Vector3.Zero, false)
            });
            LoopScale(WatermarkLandscapeStamp, 1700, new[]
            {
                (0.00f, Vector3.One, false),
                (0.65f, Vector3.One, false),
                (0.80f, new Vector3(1.16f, 1.16f, 1f), false),
                (0.96f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
        }
        else
        {
            StopWatermarkLoop(animate: true);
        }
    }

    private void StopWatermarkLoop(bool animate)
    {
        _cardLoopActive[5] = false;
        _cardLoopGeneration[5]++;
        ResetElement(5, WatermarkStamp, animate);
        ResetElement(5, WatermarkGuideLines, animate);
        ResetElement(5, WatermarkBatchGhost, animate);
        ResetElement(5, WatermarkLandscapeStamp, animate);
    }

    // ── 7. 格式转换：核心虚线环 360° 永动旋转 + 双向穿梭箭头 + 六路独立 Hi-Fi 无损频谱柱律动 ──
    private void AnimateConvertDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[6] || !StudioMotion.Enabled) return;
            _cardLoopActive[6] = true;

            LoopRotation(ConvertHubRing, 2600, new[]
            {
                (0.00f, 0f, false),
                (1.00f, 360f, false)
            });
            LoopTranslation(ConvertHubArrowTop, 1200, new[]
            {
                (0.00f, new Vector3(-1.8f, 0f, 0f), false),
                (0.50f, new Vector3(2.8f, 0f, 0f), false),
                (1.00f, new Vector3(-1.8f, 0f, 0f), false)
            });
            LoopTranslation(ConvertHubArrowBottom, 1200, new[]
            {
                (0.00f, new Vector3(1.8f, 0f, 0f), false),
                (0.50f, new Vector3(-2.8f, 0f, 0f), false),
                (1.00f, new Vector3(1.8f, 0f, 0f), false)
            });
            // 六路独立频率/振幅的 Hi-Fi 音频均衡器柱体
            LoopScale(ConvertEqBar1, 760, new[]
            {
                (0.00f, new Vector3(1f, 0.70f, 1f), false),
                (0.45f, new Vector3(1f, 1.48f, 1f), false),
                (1.00f, new Vector3(1f, 0.70f, 1f), false)
            });
            LoopScale(ConvertEqBar2, 920, new[]
            {
                (0.00f, new Vector3(1f, 1.15f, 1f), false),
                (0.38f, new Vector3(1f, 0.52f, 1f), false),
                (0.75f, new Vector3(1f, 1.28f, 1f), false),
                (1.00f, new Vector3(1f, 1.15f, 1f), false)
            });
            LoopScale(ConvertEqBar3, 840, new[]
            {
                (0.00f, new Vector3(1f, 0.62f, 1f), false),
                (0.52f, new Vector3(1f, 1.18f, 1f), false),
                (1.00f, new Vector3(1f, 0.62f, 1f), false)
            });
            LoopScale(ConvertEqBar4, 1040, new[]
            {
                (0.00f, new Vector3(1f, 0.80f, 1f), false),
                (0.35f, new Vector3(1f, 1.52f, 1f), false),
                (0.72f, new Vector3(1f, 0.60f, 1f), false),
                (1.00f, new Vector3(1f, 0.80f, 1f), false)
            });
            LoopScale(ConvertEqBar5, 880, new[]
            {
                (0.00f, new Vector3(1f, 1.12f, 1f), false),
                (0.48f, new Vector3(1f, 0.48f, 1f), false),
                (1.00f, new Vector3(1f, 1.12f, 1f), false)
            });
            LoopScale(ConvertEqBar6, 700, new[]
            {
                (0.00f, new Vector3(1f, 0.85f, 1f), false),
                (0.50f, new Vector3(1f, 1.75f, 1f), false),
                (1.00f, new Vector3(1f, 0.85f, 1f), false)
            });
            LoopScale(ConvertDoneBadge, 1600, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.13f, 1.13f, 1f), false),
                (1.00f, Vector3.One, false)
            });
        }
        else
        {
            StopConvertLoop(animate: true);
        }
    }

    private void StopConvertLoop(bool animate)
    {
        _cardLoopActive[6] = false;
        _cardLoopGeneration[6]++;
        ResetElement(6, ConvertHubRing, animate, resetRotation: true);
        ResetElement(6, ConvertHubArrowTop, animate);
        ResetElement(6, ConvertHubArrowBottom, animate);
        ResetElement(6, ConvertEqBar1, animate);
        ResetElement(6, ConvertEqBar2, animate);
        ResetElement(6, ConvertEqBar3, animate);
        ResetElement(6, ConvertEqBar4, animate);
        ResetElement(6, ConvertEqBar5, animate);
        ResetElement(6, ConvertEqBar6, animate);
        ResetElement(6, ConvertDoneBadge, animate);
    }

    // ── 8. 媒体解析：链接栏光束横扫解析 + 4K 清晰度锁定脉冲 + 圆形下载箭矢循环下落 ──
    private void AnimateParserDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[7] || !StudioMotion.Enabled) return;
            _cardLoopActive[7] = true;

            // URL 胶囊扫描光束从左扫到右
            LoopTranslation(ParserScanBeam, 1650, new[]
            {
                (0.00f, Vector3.Zero, true),
                (0.62f, new Vector3(56f, 0f, 0f), false),
                (1.00f, new Vector3(56f, 0f, 0f), true)
            });
            LoopOpacity(ParserScanBeam, 1650, new[]
            {
                (0.00f, 0f),
                (0.14f, 0.85f),
                (0.52f, 0.85f),
                (0.66f, 0f),
                (1.00f, 0f)
            });
            // 扫描完成后 4K 标签与预览播放键依次点亮
            LoopScale(ParserQuality4K, 1650, new[]
            {
                (0.00f, Vector3.One, false),
                (0.52f, Vector3.One, false),
                (0.68f, new Vector3(1.12f, 1.12f, 1f), false),
                (0.86f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            LoopScale(ParserPlayTriangle, 1650, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.14f, 1.14f, 1f), false),
                (1.00f, Vector3.One, false)
            });
            // 下载圆徽内箭矢循环下落 + 外圈轻呼吸
            LoopScale(ParserDownloadBadge, 1100, new[]
            {
                (0.00f, Vector3.One, false),
                (0.50f, new Vector3(1.06f, 1.06f, 1f), false),
                (1.00f, Vector3.One, false)
            });
            LoopTranslation(ParserDownloadArrow, 1100, new[]
            {
                (0.00f, new Vector3(0f, -5.5f, 0f), true),
                (0.76f, new Vector3(0f, 5.5f, 0f), false),
                (1.00f, new Vector3(0f, 5.5f, 0f), true)
            });
            LoopOpacity(ParserDownloadArrow, 1100, new[]
            {
                (0.00f, 0f),
                (0.22f, 1f),
                (0.64f, 1f),
                (0.84f, 0f),
                (1.00f, 0f)
            });
        }
        else
        {
            StopParserLoop(animate: true);
        }
    }

    private void StopParserLoop(bool animate)
    {
        _cardLoopActive[7] = false;
        _cardLoopGeneration[7]++;
        ResetElement(7, ParserScanBeam, animate, restOpacity: 0f);
        ResetElement(7, ParserQuality4K, animate);
        ResetElement(7, ParserPlayTriangle, animate);
        ResetElement(7, ParserDownloadBadge, animate);
        ResetElement(7, ParserDownloadArrow, animate);
    }

    // ── 9. 老板键：机械键帽按压回弹 -> 触发脉冲沿线直击显示器 -> 目标窗口瞬间隐身再现身循环 ──
    private void AnimateBossDecor(bool over)
    {
        if (over)
        {
            if (_cardLoopActive[8] || !StudioMotion.Enabled) return;
            _cardLoopActive[8] = true;

            // 机械热键按下再弹起
            LoopTranslation(BossAccentKeycap, 2200, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.10f, Vector3.Zero, false),
                (0.18f, new Vector3(0f, 2.8f, 0f), false),
                (0.30f, Vector3.Zero, false),
                (1.00f, Vector3.Zero, false)
            });
            LoopScale(BossAccentKeycap, 2200, new[]
            {
                (0.00f, Vector3.One, false),
                (0.10f, Vector3.One, false),
                (0.18f, new Vector3(0.93f, 0.90f, 1f), false),
                (0.30f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            // 脉冲点从键座沿虚线直传到显示器
            LoopTranslation(BossSignalPulse, 2200, new[]
            {
                (0.00f, Vector3.Zero, true),
                (0.18f, Vector3.Zero, true),
                (0.36f, new Vector3(18f, 0f, 0f), false),
                (1.00f, new Vector3(18f, 0f, 0f), true)
            });
            LoopOpacity(BossSignalPulse, 2200, new[]
            {
                (0.00f, 0f),
                (0.18f, 0f),
                (0.22f, 1f),
                (0.34f, 1f),
                (0.40f, 0f),
                (1.00f, 0f)
            });
            // 收到脉冲瞬间目标窗口透明收缩隐身，停顿后再恢复现身
            LoopOpacity(BossStealthVisual, 2200, new[]
            {
                (0.00f, 1f),
                (0.32f, 1f),
                (0.44f, 0.16f),
                (0.76f, 0.16f),
                (0.90f, 1f),
                (1.00f, 1f)
            });
            LoopScale(BossStealthVisual, 2200, new[]
            {
                (0.00f, Vector3.One, false),
                (0.32f, Vector3.One, false),
                (0.44f, new Vector3(0.92f, 0.92f, 1f), false),
                (0.76f, new Vector3(0.92f, 0.92f, 1f), false),
                (0.90f, Vector3.One, false),
                (1.00f, Vector3.One, false)
            });
            LoopTranslation(BossStealthVisual, 2200, new[]
            {
                (0.00f, Vector3.Zero, false),
                (0.32f, Vector3.Zero, false),
                (0.44f, new Vector3(0f, -3.5f, 0f), false),
                (0.76f, new Vector3(0f, -3.5f, 0f), false),
                (0.90f, Vector3.Zero, false),
                (1.00f, Vector3.Zero, false)
            });
        }
        else
        {
            StopBossLoop(animate: true);
        }
    }

    private void StopBossLoop(bool animate)
    {
        _cardLoopActive[8] = false;
        _cardLoopGeneration[8]++;
        ResetElement(8, BossAccentKeycap, animate);
        ResetElement(8, BossSignalPulse, animate, restOpacity: 0f);
        ResetElement(8, BossStealthVisual, animate);
    }

    internal (int AttachedTiles, int StartedLoops, int StoppedLoops) VerifyAllCardLoopsForTest()
    {
        int attached = 0;
        foreach (var tile in AllTiles)
            if (StudioMotion.IsHomeTileMotionAttached(tile)) attached++;

        Action<bool>[] animators =
        {
            AnimateSorterDecor, AnimateIngestDecor, AnimatePhotoLayoutDecor,
            AnimateLutDecor, AnimateDraftDecor, AnimateWatermarkDecor,
            AnimateConvertDecor, AnimateParserDecor, AnimateBossDecor
        };

        for (int i = 0; i < animators.Length; i++) animators[i](true);
        int started = 0;
        for (int i = 0; i < _cardLoopActive.Length; i++)
            if (_cardLoopActive[i]) started++;

        StopAllCardLoops(animate: false);
        int stopped = 0;
        for (int i = 0; i < _cardLoopActive.Length; i++)
            if (!_cardLoopActive[i]) stopped++;

        return (attached, started, stopped);
    }
}
