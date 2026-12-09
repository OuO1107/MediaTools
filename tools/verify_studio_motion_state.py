"""执行现有生产动效方法的隔离状态自测，不修改系统动画设置。"""
from datetime import datetime
import json
from pathlib import Path
import re
import subprocess

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / '.git/studio-phase6/motion-state-selftest'


def balanced(source, marker):
    start = source.index(marker)
    opening = source.index('{', start)
    depth = 1
    position = opening + 1
    while depth:
        depth += (source[position] == '{') - (source[position] == '}')
        position += 1
    return source[start:position]


def main():
    OUT.mkdir(parents=True, exist_ok=True)
    source = (ROOT / 'winui/src/MediaTools.WinUI/MainWindow.Visuals.cs').read_text(encoding='utf-8-sig')
    press = balanced(source, 'if (ShouldAnimatePress(button))')
    press_class = balanced(source, 'private sealed class PressState')
    methods = '\n'.join(balanced(source, marker) for marker in (
        'internal static void ScaleTo(', 'internal static void Reveal(', 'internal static void Pulse('))
    enabled = re.search(r'internal static bool Enabled =>[^;]+;', source).group()
    # 返工线1 把动画开关收敛到 StudioAccessibility（Win32 SPI 读取）：本隔离自测不复刻 P/Invoke，
    # 只把「系统动画是否允许」这一处接成本测试开关，ScaleTo/Reveal/Pulse 的生产方法体仍逐字提取。
    enabled = re.sub(r'StudioAccessibility\.AnimationsEnabled', 'HarnessAppearance.AnimationsEnabled', enabled)
    harness = r'''
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using Windows.System;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
namespace Windows.System { enum VirtualKey { Space, Enter, A } }
namespace Windows.UI.ViewManagement { class UISettings { internal static bool Allowed=true; public bool AnimationsEnabled=>Allowed; } }
namespace Microsoft.UI.Composition.AnimationDelayBehavior { }
namespace Microsoft.UI.Composition { enum AnimationDelayBehavior { SetInitialValueBeforeDelay } enum AnimationIterationBehavior { Forever } }
namespace Microsoft.UI.Xaml.Input {
    class PointerRoutedEventArgs : EventArgs { }
    delegate void PointerEventHandler(object sender, PointerRoutedEventArgs args);
    class KeyRoutedEventArgs : EventArgs { public VirtualKey Key; }
}
namespace Microsoft.UI.Xaml {
    class UIElement { public static readonly object PointerPressedEvent=new(), PointerReleasedEvent=new(); }
    class FrameworkElement : UIElement {
        public double ActualWidth=100, ActualHeight=40;
        public FakeVisual Visual=new();
    }
    class Button : FrameworkElement {
        public bool IsPressed;
        public event EventHandler? PointerCanceled, PointerCaptureLost, PointerExited;
        public event EventHandler<KeyRoutedEventArgs>? KeyDown, KeyUp;
        private readonly Dictionary<object,PointerEventHandler> handlers=new();
        public void AddHandler(object key, PointerEventHandler handler, bool handled)=>handlers[key]=handler;
        public void Pointer(object key)=>handlers[key](this,new());
        public void Exit()=>PointerExited?.Invoke(this,EventArgs.Empty);
        public void Cancel()=>PointerCanceled?.Invoke(this,EventArgs.Empty);
        public void Lost()=>PointerCaptureLost?.Invoke(this,EventArgs.Empty);
        public void Down(VirtualKey key)=>KeyDown?.Invoke(this,new(){Key=key});
        public void Up(VirtualKey key)=>KeyUp?.Invoke(this,new(){Key=key});
    }
}
class FakeProperties { internal Vector3 Translation; public void InsertVector3(string name,Vector3 value)=>Translation=value; }
class FakeAnimation {
    public TimeSpan Duration, DelayTime;
    public Microsoft.UI.Composition.AnimationDelayBehavior DelayBehavior;
    public Microsoft.UI.Composition.AnimationIterationBehavior IterationBehavior;
}
sealed class FakeVectorAnimation : FakeAnimation { public void InsertKeyFrame(float progress,Vector3 value,object? easing=null) { } }
sealed class FakeScalarAnimation : FakeAnimation { public void InsertKeyFrame(float progress,float value,object? easing=null) { } }
class FakeCompositor {
    public object CreateCubicBezierEasingFunction(Vector2 first,Vector2 second)=>new();
    public FakeVectorAnimation CreateVector3KeyFrameAnimation()=>new();
    public FakeScalarAnimation CreateScalarKeyFrameAnimation()=>new();
}
class FakeVisual {
    public Vector3 Scale=Vector3.One, CenterPoint;
    public float Opacity=1;
    public FakeProperties Properties=new(); public FakeCompositor Compositor=new(); public int Starts;
    public void StopAnimation(string name) { }
    public void StartAnimation(string name,FakeAnimation animation)=>Starts++;
}
static class ElementCompositionPreview {
    public static FakeVisual GetElementVisual(FrameworkElement element)=>element.Visual;
    public static void SetIsTranslationEnabled(FrameworkElement element,bool enabled) { }
}
static class HarnessAppearance { public static bool AnimationsEnabled = true; }
static class Production {
    private static readonly ConditionalWeakTable<Button,PressState> PressStates=new();
    public static readonly List<float> Changes=new();
    private static bool ShouldAnimatePress(Button button)=>true;
    private static void AnimateButtonScale(Button button,float target,int duration)=>Changes.Add(target);
    PRESS_CLASS
    ENABLED
    METHODS
    internal static void WirePress(Button button) { PRESS_BODY }
}
static class Program {
    private static int checks;
    private static void Check(bool value,string name) { if(!value)throw new Exception(name);checks++;Console.WriteLine("PASS "+name); }
    public static void Main() {
        var button=new Button();Production.WirePress(button);
        button.Exit();Check(Production.Changes.Count==0,"D46 hover-exit 零缩放调用");
        button.Pointer(UIElement.PointerPressedEvent);button.Pointer(UIElement.PointerReleasedEvent);
        Check(Production.Changes.Count==2 && Production.Changes[0]==.97f && Production.Changes[1]==1,"真实事件状态按压释放");
        button.Pointer(UIElement.PointerReleasedEvent);button.Exit();Check(Production.Changes.Count==2,"重复释放及移出不回弹");
        button.Pointer(UIElement.PointerPressedEvent);button.Cancel();Check(Production.Changes[^1]==1,"取消恢复终态");
        button.Pointer(UIElement.PointerPressedEvent);button.Lost();Check(Production.Changes[^1]==1,"捕获丢失恢复终态");
        int count=Production.Changes.Count;button.Down(VirtualKey.Space);button.Down(VirtualKey.Space);button.Up(VirtualKey.Space);button.Up(VirtualKey.Space);
        Check(Production.Changes.Count==count+2,"键盘按压释放且去重");
        HarnessAppearance.AnimationsEnabled=false;
        var element=new FrameworkElement();Production.ScaleTo(element,.97f,200);Check(element.Visual.Scale.X==.97f && element.Visual.Starts==0,"系统动画关闭 ScaleTo 立即终态");
        element.Visual.Opacity=0;element.Visual.Properties.Translation=new(0,10,0);Production.Reveal(element,100,450);
        Check(element.Visual.Opacity==1 && element.Visual.Properties.Translation==Vector3.Zero && element.Visual.Starts==0,"系统动画关闭 Reveal 立即终态无延时");
        element.Visual.Opacity=.3f;Production.Pulse(element,true,1000);Check(element.Visual.Opacity==1 && element.Visual.Starts==0,"系统动画关闭 Pulse 停止呼吸并恢复终态");
        HarnessAppearance.AnimationsEnabled=true;Production.ScaleTo(element,1,200);Check(element.Visual.Starts==1,"系统动画启用正常启动动画");
        Console.WriteLine($"PASS {checks}/{checks}");
    }
}
'''.replace('PRESS_CLASS', press_class).replace('ENABLED', enabled).replace('METHODS', methods).replace('PRESS_BODY', press)
    harness = harness.replace('namespace Microsoft.UI.Composition.AnimationDelayBehavior { }\n', '')
    (OUT / 'Program.cs').write_text(harness, encoding='utf-8')
    (OUT / 'SelfTest.csproj').write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0-windows</TargetFramework><Nullable>enable</Nullable></PropertyGroup></Project>', encoding='utf-8')
    result = subprocess.run(['dotnet', 'run', '--project', str(OUT / 'SelfTest.csproj')], capture_output=True,
        creationflags=subprocess.CREATE_NO_WINDOW, encoding='utf-8', errors='replace')
    (OUT / 'output.log').write_text(result.stdout + result.stderr, encoding='utf-8')
    (OUT / 'result.json').write_text(json.dumps({'at': datetime.now().astimezone().isoformat(),
        'exit_code': result.returncode, 'status': 'PASS' if result.returncode == 0 else 'FAIL',
        'method': '提取并编译生产事件处理器与 ScaleTo/Reveal/Pulse 原方法体；假组合器记录状态与调度，不改系统设置',
        'scope': '隔离状态单元测试，不冒充真实物理光标或 Windows 合成器测试'}, ensure_ascii=False, indent=2), encoding='utf-8')
    print(result.stdout + result.stderr)
    return result.returncode


if __name__ == '__main__':
    raise SystemExit(main())
