# Win11 Fluent 设计规范符合度复检（独立代码级审计）

> **审计对象**：`D:\HRSoftstore\Install\MediaTools`（C# / .NET 10 / WPF，零第三方 UI 库）
> **审计基准**：**真实的 Windows 11 Fluent 约定（WinUI 3 / Fluent 2）**，而非项目自带的 `UI/DESIGN-SPEC.md`。
> 项目自己的规范同样被当作被检对象 —— 凡是「规范本身与 Win11 不符」的，本文单独标注。
> **审计方式**：纯静态阅读，未编译、未运行。所有结论附 `文件:行号` 与代码片段。
> **快照说明（重要）**：仓库正被多个并行代理同时修改。审计期间 `src/MediaTools.App/MainWindow.cs`、`App.cs`
> 的行号已发生漂移（`MainWindow.cs` 在审计中途出现了一段重复代码块，处于编辑中状态）。
> 因此 **行号仅代表审计快照时点**，请以代码片段为准；若对不上，按方法名/特征串检索。

---

## 1. 结论摘要

| # | 维度 | 结论 | 一句话 |
|---|---|---|---|
| 1 | 焦点视觉 | ⚠️ 部分符合 | 几何（2px + 1px 偏移）对；但颜色全用强调色、鼠标点击也显示；**侧栏导航项与表格行完全没有焦点环** |
| 2 | 控件尺寸与命中区 | ⚠️ 部分符合 | Button/TextBox/ComboBox 32px ✅；Segmented 项仅 24px；侧栏行高实为 32px（注释称 38px） |
| 3 | 圆角 | ⚠️ 部分符合 | 4/8 两档用对；**ComboBox 浮层用 4px（Win11 浮出层 8px）**；`Radius.Layer=12` 非 Win11 档位且零引用 |
| 4 | 文字层级 | ⚠️ 部分符合 | 14/12 ✅；26/15/22/13/11 均非 Win11 type ramp 档位；`Display=22` 与 Win11 `Display=68` 命名冲突 |
| 5 | 描边/填充透明度 | ❌ 不符合 | **hover/press 填充是标准 alpha ✅，但描边是不透明实色**（`#E5E5E5`/`#D1D1D1`/`#3B3B3B`/`#4A4A4A`） |
| 6 | 滚动条 | ❌ 不符合 | 10px 宽、恒定粗细、**无 hover 变粗、无自动淡出**、thumb 用不透明灰 |
| 7 | 动效 | ❌ 不符合 | 时长/缓动/属性 ✅，但**完全没有尊重「减少动效」** |
| 8 | 无障碍 | ❌ 不符合 | `AutomationProperties` 全仓仅 1 处；无 `LiveSetting`/`LabeledBy`；Tab 顺序与视觉相反；无 `AccessKey` |
| 9 | 高对比度 | ❌ 不符合 | **零处理**：无 `SystemParameters.HighContrast`、无 HC 主题字典 |
| 10 | 标题栏 | ⚠️ 部分符合 | 用系统标题栏（本身合规）；但 48px 自定义标题栏「规划未实现」，6 个相关令牌/样式/几何零引用 |
| 11 | 图标 | ⚠️ 部分符合 | 自绘 24×24 描边图标方向对；**有效描边 1.2–1.44px 且随包围盒变化**，比 Win11 的约 1px 略粗且不统一 |
| 12 | 窗口与背板 | ⚠️ 部分符合 | Mica / 圆角 / 深色标题栏的 DWM 调用都正确；**但运行时切主题不刷新 DWM**、不跟随系统主题变化、窄窗不折叠 |
| 13 | 文案与密度 | ✅ 符合 | 动词短语、句子式、无感叹号、术语一致 |

**统计**：完全符合 1 项 / 部分符合 7 项 / 不符合 5 项。

**不符合项按严重度**：🔴 高 3 条、🟡 中 9 条、🟢 低 2 条（详见 §2）。
**部分符合项**：10 条（详见 §3）。

---

## 2. 不符合项清单

### 🔴 F-01 完全没有尊重系统「减少动效」设置

**Win11 约定**：所有动效必须响应 `SystemParameters.ClientAreaAnimation`（对应 Win11「辅助功能 → 视觉效果 → 动画效果」开关）。关闭后应停用位移/缩放/淡入淡出，只保留瞬时状态切换。这是 WinUI 的硬性无障碍要求。

**项目现状**：全仓 **零读取**，只有两处注释承认应该做：

```xml
<!-- Themes/Tokens.xaml:197 -->
<!-- 减少动效：读 SystemParameters.ClientAreaAnimation == false 时，
     把上面四个 Lift 置 0、Duration 置 0，或直接清空 RenderTransform。 -->
```
```xml
<!-- Themes/Controls.xaml:20 -->
7) 减少动效（SystemParameters.ClientAreaAnimation == false）时，
   由代码把所有 RenderTransform 置空、Storyboard 跳过；XAML 侧无法读该设置。
```
检索 `ClientAreaAnimation` 只命中这两条注释；`src/` 下没有任何 `SystemParameters.*` 读取。

**影响**：前庭敏感用户 / 明确关掉系统动画的用户，仍会看到卡片 hover 抬升 -2px、主按钮 -1px、拖放区 -3px、开关滑块位移、Toast 从下方 10px 滑入等全部动效。这是无障碍硬伤，也是 Win11 应用商店审核会关注的项。

**建议**：在 `App.OnStartup`（`ThemeLoader.Attach` 之后）读一次 `SystemParameters.ClientAreaAnimation`，
关闭时把 `Lift.Card/Button/Drop/DropDrag` 四个令牌覆盖为 `0.0`，并置一个全局开关 `Motion.Enabled=false`；
各 View 在挂 Storyboard 前先判断该开关。另订阅 `SystemEvents.UserPreferenceChanged` 重新读取。
注意：`Themes/*.xaml` 里的 Storyboard 用的是字面 `0:0:0.15`（因 WPF 会冻结时间线树，无法 `DynamicResource`，
见 `Controls.xaml:22-27`），所以**不能靠换令牌关掉动画**，必须由代码在创建动画前判断。

---

### 🔴 F-02 侧栏导航项与表格行**没有任何焦点指示**

**Win11 约定**：所有可聚焦元素必须有可见焦点指示（外侧 2px 圆角描边），键盘导航才能用。这是最基础的无障碍要求。

**项目现状**：两处把 `FocusVisualStyle` 置空后**没有补自绘焦点环**。

```xml
<!-- Themes/Controls.xaml:1023-1069  ListOptionItem —— 侧栏导航实际使用的样式 -->
<Style x:Key="ListOptionItem" TargetType="{x:Type ListBoxItem}">
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>      <!-- :1024 -->
    ...
    <ControlTemplate TargetType="{x:Type ListBoxItem}">
        <Grid x:Name="Root" Background="Transparent" ...>
            <Border x:Name="Bd" .../>                            <!-- :1040 -->
            <Rectangle x:Name="Bar" .../>                        <!-- 选中竖条 -->
            <ContentPresenter .../>                              <!-- :1049 -->
        </Grid>                                                  <!-- 无 FocusRing 元素 -->
        <ControlTemplate.Triggers>                               <!-- :1053-1065 -->
            <!-- IsMouseOver / IsSelected / IsEnabled —— 无 IsKeyboardFocused -->
```
```xml
<!-- Themes/Controls.xaml:922-952  TableRowItem —— 所有 ListView/表格行 -->
<Style x:Key="TableRowItem" TargetType="{x:Type ListViewItem}">
    <Setter Property="FocusVisualStyle" Value="{x:Null}"/>      <!-- :923 -->
    ...模板内无任何焦点元素...
```

**关键点**：`MainWindow` 的侧栏用的是 `ListOptionItem`（`Fluent.StyleNavItem = "ListOptionItem"`，`Fluent.cs:57`；
`MainWindow.cs:121/141`），**不是** `Layout.xaml:259` 那个带 `FocusRing` 的 `NavItem`（RadioButton，38px）。
所以四个页面的主导航、老板键的绑定窗口列表、时间线草稿列表，键盘 Tab 进去后**完全看不到焦点在哪**。

对比：`Button`（`Controls.xaml:52-55/114-116`）、`ComboBox`（焦点用描边色）、`ToggleSwitch`（`Controls.xaml:587/683`）、
`SegmentItem`（`Controls.xaml:793/811`）都有自绘焦点环，唯独最常用的导航与表格行没有。

**影响**：纯键盘用户（无鼠标）打开应用后，按 Tab 焦点落在侧栏但界面毫无反馈，无法判断当前选中项，基本不可用。

**建议**：给 `ListOptionItem`（`Controls.xaml:1037`）与 `TableRowItem`（`Controls.xaml:933`）的模板各补一个与其它控件同规格的焦点环：

```xml
<Border x:Name="FocusRing" IsHitTestVisible="False" Opacity="0"
        Margin="-3" CornerRadius="{DynamicResource Radius.NavItem}"
        BorderBrush="{DynamicResource Brush.Accent}"
        BorderThickness="{DynamicResource Thickness.Focus}"/>
<!-- Triggers 内新增 -->
<Trigger Property="IsKeyboardFocused" Value="True">
    <Setter TargetName="FocusRing" Property="Opacity" Value="1"/>
</Trigger>
```

---

### 🔴 F-03 完全没有高对比度（High Contrast）支持

**Win11 约定**：Win11 Fluent 有专门的高对比度主题（`SystemColors` / `HighContrast` 资源键），
在「设置 → 辅助功能 → 对比度主题」开启后，系统会替换一整套高对比度画刷。应用应读取
`SystemParameters.HighContrast` / `SystemParameters.HighContrastKey`，或提供高对比度资源字典。

**项目现状**：检索 `HighContrast`、`SystemParameters`、`SystemColors` 在 `src/` 下 **零命中**（`Themes/*.xaml` 亦无）。
更严重的是，项目的全部颜色都是**不透明硬编码**（`Light.xaml` / `Dark.xaml`），
WPF 的默认高对比度回退（系统画刷）会被这些显式画刷**完全覆盖**：

```xml
<!-- Themes/Light.xaml:27-44 -->
<Color x:Key="Color.Text.Primary">#FF1B1B1B</Color>
<Color x:Key="Color.Bg.Card">#FFFFFFFF</Color>
<Color x:Key="Color.Stroke.Card">#FFE5E5E5</Color>
...
```

**影响**：用户开启高对比度主题后，本应用外观**毫无变化**：仍是浅灰底 + 灰描边 + 灰字，
而不是 Win11 的纯黑/纯白 + 亮边框。对低视力用户，本应用成为系统里唯一不跟随对比度主题的窗口。

**建议**：最小改动 —— 在 `App.OnStartup` 检测到 HC 时**卸载自定义主题字典**，让 WPF 回落到系统画刷；
更好的方案是新增 `Themes/HighContrast.xaml`（Key 契约与 Light/Dark 一致，值全部取 `SystemColors.*Key`），
在 `ThemeLoader.SetTheme` 里按 `SystemParameters.HighContrast` 选择字典，并订阅
`SystemEvents.UserPreferenceChanged`（`UserPreferenceCategory.Accessibility`）实时切换。

---

### 🟡 F-04 描边使用**不透明实色**，而非 Win11 的 alpha 叠加色（约定偏差）

**Win11 约定**：WinUI 的描边大量使用**低 alpha 的叠加色**（如 `ControlStrokeColorDefault`、`CardStrokeColorDefault`
量级约 6%–10% 的黑/白，具体数值需以 WinUI 官方文档核对），这样在 Mica / 亚克力背板上才能正确合成，
描边会随背板明暗自然变化。

**项目现状**：描边是**不透明实色**。

```xml
<!-- Themes/Light.xaml:42-44 -->
<Color x:Key="Color.Stroke.Card">#FFE5E5E5</Color>      <!-- 不透明 -->
<Color x:Key="Color.Stroke.Control">#FFD1D1D1</Color>   <!-- 不透明 -->
<Color x:Key="Color.Stroke.Divider">#14000000</Color>   <!-- ✅ 8% 黑，alpha 正确 -->
```
```xml
<!-- Themes/Dark.xaml:34-36 -->
<Color x:Key="Color.Stroke.Card">#FF3B3B3B</Color>      <!-- 不透明 -->
<Color x:Key="Color.Stroke.Control">#FF4A4A4A</Color>   <!-- 不透明 -->
<Color x:Key="Color.Stroke.Divider">#17FFFFFF</Color>   <!-- ✅ 9% 白，alpha 正确 -->
```

**同文件里的填充却是标准 alpha**（见 §5「符合得很好的地方」），说明作者知道 alpha 叠加的写法，只是描边漏了。

**影响**：Mica 可用时（`MainWindow.cs:78-85` 已让背板透出），
卡片与控件的描边是一条**固定灰度**的实线，与背板的动态色偏脱节，在深色壁纸 + 浅色 Mica 或反之时尤其明显 ——
即用户会看到「卡片描边发脏 / 与背板不是一套材质」。同时浅/深主题切换时描边无法自适应背板。

**建议**：把 `Color.Stroke.Card` / `Color.Stroke.Control` 改为 alpha 值（Key 不变，画笔定义不用动）：

```xml
<!-- Light.xaml -->
<Color x:Key="Color.Stroke.Card">#0F000000</Color>      <!-- 约 6% 黑 -->
<Color x:Key="Color.Stroke.Control">#0F000000</Color>
<!-- Dark.xaml -->
<Color x:Key="Color.Stroke.Card">#12FFFFFF</Color>      <!-- 约 7% 白 -->
<Color x:Key="Color.Stroke.Control">#12FFFFFF</Color>
```
注意 `ThemeLoader.ApplySystemAccent` 会用 `Color.Stroke.Card` 混出 hover 描边
（`ThemeLoader.cs:131-134`），改成 alpha 后 `Mix(strokeCard, accent, 0.34)` 的混色语义会变，
需要同步改成「先把 strokeCard 与卡片底色合成，再与 accent 混合」。

---

### 🟡 F-05 运行时切换主题**不会刷新 DWM 标题栏 / 背板**

**Win11 约定**：应用内切换浅/深主题时，标题栏颜色必须同步（Win11 标题栏由 DWM 绘制，`DWMWA_USE_IMMERSIVE_DARK_MODE` 需要重设）。

**项目现状**：`ApplyToWindow` 只在窗口初始化时调用一次。

```csharp
// MainWindow.cs:317-327（快照行号）
private void OnSourceInitialized(object sender, EventArgs e)
{
    _windowHandle = new WindowInteropHelper(this).Handle;
    ...
    ThemeManager.ApplyToWindow(_windowHandle);   // :325 —— 唯一的调用点
    _context.BossKey.RegisterHotkey(_windowHandle);
}
```
```csharp
// ThemeLoader.cs:69-81  切主题只换字典，不碰 DWM
public static void SetTheme(string themeMode)
{
    ...
    res.MergedDictionaries[IndexTheme] = NewDictionary(file);
    AppLog.Info(ModuleName, "主题字典已切换：" + file);
    // ← 没有 ThemeManager.ApplyToWindow(hwnd)
}
```
`ThemeManager.ApplyToWindow` 在 `ThemeManager.cs:117` 定义，检索调用点只有 `MainWindow.cs:325`。

**影响**：设置页把主题从「浅色」切到「深色」，内容区立刻变深，
但**标题栏仍是浅色**（或反之），直到重启应用才对齐。用户会认为「切换没生效 / 应用坏了」。

**建议**：在 `ThemeManager.ThemeChanged` 的回调链里补一次窗口刷新。
最省事的位置是 `ThemeLoader.SetTheme` 之后由 `App` 层调用：

```csharp
// App.cs 的 ThemeChanged 回调
ThemeManager.ThemeChanged += delegate
{
    ThemeLoader.SetTheme(ThemeManager.CurrentMode);
    ThemeLoader.ApplySystemAccent();
    if (MainWindow is Window w && new WindowInteropHelper(w).Handle != IntPtr.Zero)
        ThemeManager.ApplyToWindow(new WindowInteropHelper(w).Handle);   // 新增
};
```

---

### 🟡 F-06 不跟随系统主题 / 强调色的**运行时**变化

**Win11 约定**：Win11 应用应在用户切换系统深色模式、改强调色、开关透明效果时**实时**跟随。

**项目现状**：主题与强调色只在启动时解析一次，且**没有订阅任何系统偏好变更事件**。

```csharp
// App.cs:88-98
ThemeManager.ThemeChanged += delegate { ThemeLoader.SetTheme(...); ThemeLoader.ApplySystemAccent(); };
ThemeManager.Apply(settings.Appearance.ThemeMode, ...);   // :95 —— 启动时一次
```
检索 `SystemEvents`、`UserPreferenceChanged`、`WM_SETTINGCHANGE`（`MainWindow.WndProc` 只处理 `WM_HOTKEY` 与 `WM_DPICHANGED`，`MainWindow.cs:330-350`）—— **全部零命中**。

**影响**：主题设为「跟随系统」时，用户在应用运行期间切系统深浅模式，本应用不变；
在 Windows 设置里改强调色，本应用也不变。用户必须重启应用。

**建议**：订阅 `Microsoft.Win32.SystemEvents.UserPreferenceChanged`（`General` / `Color` / `Accessibility` 分类），
防抖后重新执行 `ThemeManager.Apply(currentMode, follow, custom)`；
另可在 `WndProc` 里处理 `WM_SETTINGCHANGE`（`0x001A`）并检查 `"ImmersiveColorSet"`，这是 Win11 应用的标准做法。

---

### 🟡 F-07 浮出层圆角用 4px（Win11 为 8px）；`Radius.Layer=12` 不是 Win11 档位

**Win11 约定**：控件 4px、**卡片与浮出层（flyout / dropdown / dialog）8px**。Win11 没有 12px 这一档（窗口圆角由 DWM 统一处理）。

**项目现状**：ComboBox 下拉浮层用的是控件圆角：

```xml
<!-- Themes/Controls.xaml:498-504 -->
<Border Margin="0,3,0,0" Padding="2"
        Background="{DynamicResource Brush.Bg.Card}"
        BorderBrush="{DynamicResource Brush.Stroke.Card}"
        BorderThickness="{DynamicResource Thickness.Stroke}"
        CornerRadius="{DynamicResource Radius.Control}"   <!-- :502 = 4px，应为 8px -->
        Effect="{DynamicResource Shadow.Pop}"
        SnapsToDevicePixels="True">
```
而 ComboBoxItem 的 hover/选中块也用 4px（`Controls.xaml:546`），这本身没问题（行内小方块 4px 合理），
但**外层浮层**应是 8px。

同时，令牌层定义了 Win11 不存在的 12px 档，且**零引用**：

```xml
<!-- Themes/Tokens.xaml:92-103 -->
<CornerRadius x:Key="Radius.Control">4</CornerRadius>
<CornerRadius x:Key="Radius.Card">8</CornerRadius>
<CornerRadius x:Key="Radius.Layer">12</CornerRadius>          <!-- 零引用，且非 Win11 档位 -->
```
`Radius.Layer` / `Radius.Scalar.Layer` 在 `Themes/` 与 `src/` 中除定义外无任何引用。
另外 `Radius.SegmentedInner=3`（`Tokens.xaml:101`）也是零引用 —— `SegmentItem` 里硬编码了 `CornerRadius="3"`（`Controls.xaml:787/789/791`）。

**影响**：下拉菜单圆角比 Win11 系统下拉（如设置页的下拉）明显更方，并排看会「不像系统控件」。
12px 令牌是死令牌，误导后续维护者以为存在三层圆角体系。

**建议**：`Controls.xaml:502` 改为 `CornerRadius="{DynamicResource Radius.Card}"`；
`Radius.Layer` / `Radius.Scalar.Layer` 要么删除，要么在注释里明确「本档位不用于浮出层，仅备用」；
`SegmentItem` 的 `CornerRadius="3"` 改为引用 `Radius.SegmentedInner`（消除硬编码）。

---

### 🟡 F-08 滚动条无 hover 变粗、无自动淡出、thumb 为不透明灰

**Win11 约定**：Win11 滚动条是**覆盖式（overlay）细胶囊**：静止时视觉宽度约 2px、hover 时变粗到约 6px、拖动时更粗；
内容不滚动时自动淡出；thumb 颜色是低 alpha 的灰（`ScrollBarThumbFill` 量级），随背板合成。

**项目现状**：

```xml
<!-- Themes/Controls.xaml:1116-1136  ScrollBarThumb -->
<ControlTemplate TargetType="{x:Type Thumb}">
    <Border x:Name="Bd" Margin="3,2" CornerRadius="3"
            Background="{DynamicResource Brush.Text.Tertiary}" Opacity="0.5"/>   <!-- :1122-1123 -->
    <ControlTemplate.Triggers>
        <Trigger Property="IsMouseOver" Value="True">
            <Setter TargetName="Bd" Property="Opacity" Value="0.85"/>            <!-- 只改透明度 -->
        </Trigger>
        <Trigger Property="IsDragging" Value="True">
            <Setter TargetName="Bd" Property="Opacity" Value="1"/>
            <Setter TargetName="Bd" Property="Background" Value="{DynamicResource Brush.Text.Secondary}"/>
        </Trigger>
    </ControlTemplate.Triggers>
```
```xml
<!-- Themes/Controls.xaml:1138-1142  ScrollBar -->
<Style TargetType="{x:Type ScrollBar}">
    <Setter Property="Width" Value="10"/>       <!-- :1141 -->
    <Setter Property="MinWidth" Value="10"/>
```

逐条对照：
- **宽度**：轨道 10px，thumb 因 `Margin="3,2"` 可见宽 = 10 − 6 = **4px 恒定**。Win11 静止约 2px，项目偏粗。
- **hover 变粗**：**无**。只把 `Opacity` 从 0.5 提到 0.85（`Controls.xaml:1126`），宽度不变。Win11 会同时加粗。
- **自动淡出**：**无**。没有任何 `Opacity` 进出动画 / 空闲计时器；不滚动时 thumb 仍以 0.5 透明度常驻。
- **颜色**：`Brush.Text.Tertiary`（`Light.xaml:29` = `#FF8A8A8A`）是**不透明实色**，与 §F-04 同源问题。
- **无箭头按钮** ✅（`ScrollBarLineButton` 是空模板，`Controls.xaml:1103-1114`），这点符合 Win11。

**影响**：表格与日志区的滚动条始终是一条 4px 灰色实条，悬停时只「变亮不变粗」，在 Mica 背景上显得突兀且不跟随主题材质。

**建议**（最小改动）：thumb 常态宽 4px，hover 时用 **`ScaleTransform.ScaleX` 1 → 1.5**（不要动画 `Width`，会触发重新布局，
与 `Controls.xaml` 自己「只动画 Opacity 与 Transform」的约定冲突）+ `Opacity` 0.5 → 1，时长 150ms；
自动淡出用 `ScrollViewer.ScrollChanged` + `DispatcherTimer`（约 1–2s 无滚动后把 `ScrollBar.Opacity` 动画到 0）。
颜色改为低 alpha 灰（同 F-04）。

---

### 🟡 F-09 自定义标题栏「规划了但未实现」，且令牌尺寸本身与 Win11 不符

**Win11 约定**：Win11 应用（设置、文件资源管理器）用 48px 自定义标题栏：Mica 延伸到标题栏、左侧品牌图标、右侧 caption 按钮（约 46×32）。

**项目现状**：相关令牌 / 样式 / 几何**全部零引用**。

| 资产 | 定义位置 | 引用情况 |
|---|---|---|
| `Size.TitleBarHeight = 48` | `Tokens.xaml:118` | **零引用** |
| `Size.IconButtonWidth = 44` / `Height = 40` | `Tokens.xaml:134-135` | 仅被 `ButtonIcon` 引用 |
| `Style x:Key="ButtonIcon"` | `Controls.xaml:267-275` | **零引用**（除 `ButtonClose` BasedOn） |
| `Style x:Key="ButtonClose"` | `Controls.xaml:278-285` | **零引用** |
| `Radius.Mark = 5` | `Tokens.xaml:103` | **零引用** |
| `Geo.Icon.Brand` | `Icons.xaml:54-55` | **零引用** |

`MainWindow` 没有设置 `WindowStyle` / `WindowChrome` / `WindowChrome.ResizeBorderThickness`（检索 `WindowStyle|WindowChrome` 零命中），
即使用**系统默认标题栏**。原型 `UI/prototype.html:197-207` 明确画了 48px 标题栏 + 品牌方块 + 主题切换按钮 + 三个 caption 按钮。

**影响**：
1. 用户看不到原型里的品牌 mark 与「切换浅色/深色」按钮（该功能只能在设置页里找）。
2. **令牌值本身也与 Win11 不符**：`44×40` ≠ Win11 caption 按钮约 `46×32`（需以 WinUI `TitleBar` 文档核对）。即使将来接线，也会偏大偏高。

**建议**：二选一并明确记录决策：
- **方案 A（推荐，工作量小）**：既然用了系统标题栏，就**删除**这批未使用的标题栏资产（`Size.TitleBarHeight`、`ButtonIcon`、`ButtonClose`、`Radius.Mark`、`Geo.Icon.Brand`），
  把「切换主题」按钮放进设置页（已经在那儿了），避免「死代码误导」。
- **方案 B（对齐原型）**：`WindowChrome` + 48px 自定义标题栏，并把 `Size.IconButtonWidth/Height` 修正为 `46/32`，
  caption 按钮 hover 用 `Brush.Bg.Hover`、关闭按钮 hover 用系统危险色（`Controls.xaml:281` 已用 `Brush.Danger`，方向对）。

---

### 🟡 F-10 无障碍：`AutomationProperties` 全仓仅 1 处，无 LiveSetting / LabeledBy

**Win11 约定**：所有可交互元素必须有可访问名称；纯图标控件必须有 `Name`；
动态内容（进度、日志、Toast）应有 `LiveSetting`；表单控件应与标签建立 `LabeledBy` 关联。

**项目现状**：全仓检索 `AutomationProperties` 只有 **1 处真实使用** + 1 处注释：

```csharp
// Views/SettingsView.cs:180
System.Windows.Automation.AutomationProperties.SetName(swatch, "强调色 " + hex);
```
```xml
<!-- Themes/Tokens.xaml:205（注释，备忘） -->
4) 所有图标按钮必须写 AutomationProperties.Name。
```

缺失清单（可交互但无名称）：
- **拖放区**（`SorterView.cs:197-245`，`ContentControl` + `MouseLeftButtonUp`）—— 读屏软件读不到「可点击选择目录」。
- **侧栏四个导航项**（`MainWindow.BuildNavItem`，`MainWindow.cs:280-306`）—— 内容是多层 `Grid`，自动化名称来源不稳定。
- **设置页的开关**（`SettingsView.cs:58/91/99/106` 等 `CheckBox`）—— 没有 `LabeledBy` 指向同行的 `Row` 标题，读屏只会读「开关」。
- **日志区 / 进度条 / Toast** —— 无 `LiveSetting`（`Polite`/`Assertive`），进度与 Toast 不会被播报。
- **`ItemType` / `LandmarkType`** —— 零使用。

**影响**：Narrator 用户无法得知拖放区可操作、无法知道开关是「开机自启」还是「关闭窗口时退到托盘」、
长任务完成与进度变化没有任何语音反馈。项目自己的无障碍清单（`UI/DESIGN-SPEC.md:222`）第一条就是这个，仍未落地。

**建议**：
```csharp
// 拖放区
AutomationProperties.SetName(drop, "选择或拖入素材文件夹");
AutomationProperties.SetHelpText(drop, "点击选择目录，或把文件夹拖到这里");
// 设置页每个开关（Fluent.Row 里）
AutomationProperties.SetLabeledBy(checkbox, titleTextBlock);
// 进度与 Toast
AutomationProperties.SetLiveSetting(_progressText, AutomationLiveSetting.Polite);
AutomationProperties.SetLiveSetting(toast, AutomationLiveSetting.Polite);
```

---

### 🟡 F-11 Tab 顺序与视觉顺序相反；全仓无 `TabIndex`

**Win11 约定**：Tab 顺序应与视觉阅读顺序一致（内容区优先，导航其次，或至少符合视觉流）。

**项目现状**：侧栏先于内容区加入视觉树，且**没有任何 `KeyboardNavigation.TabIndex`**（检索零命中）。

```csharp
// MainWindow.cs 构造函数（快照）
navBorder.Child = navHost;
Grid.SetColumn(navBorder, 0);
shell.Children.Add(navBorder);        // 侧栏先加入 → Tab 顺序靠前
...
_contentHost = new Border();
Grid.SetColumn(_contentHost, 1);
shell.Children.Add(_contentHost);     // 内容区后加入 → Tab 顺序靠后
```
项目自己的规范要求是「页头操作 → 主内容 → 侧栏」（`UI/DESIGN-SPEC.md:223`）。

**影响**：用户按 Tab 时焦点先进侧栏（4 个导航项 + 设置），要走完全部导航才能到页面内容，与视觉布局相反。

**建议**：给侧栏容器与内容区显式设 Tab 顺序，或把 `_contentHost` 先加入：
```csharp
KeyboardNavigation.SetTabIndex(navBorder, 1);
KeyboardNavigation.SetTabIndex(_contentHost, 0);
```
（注意 `ListBox` 内部默认 `TabNavigation=Once`，侧栏整体只占一个 Tab 停靠点，这本身是 Win11 期望的行为。）

---

### 🟡 F-12 无任何 `AccessKey`（助记符）

**Win11 约定**：桌面应用应为常用命令提供助记符（Alt + 字母），并在控件上以带下划线的字母提示。

**项目现状**：全仓 `AccessKey` / `AccessText` 零命中。模板里 `RecognizesAccessKey="True"` 已就位
（`Controls.xaml:59/152/799/898`、`Layout.xaml:299`），说明基础设施有，但**没有任何按钮的 Content 用 `_` 前缀**：

```csharp
// SorterView.cs:66-71
_scanButton = Fluent.Button("扫描", false, false, false);        // 应为 "_扫描"
Button previewButton = Fluent.Button("预览", false, false, false);
_runButton = Fluent.Button("开始整理", true, false, false);
```

**影响**：重度键盘用户无法用 Alt 组合快速触达「扫描 / 开始整理」等高频操作；与全局老板键热键配合时也没有窗口内助记符可用。

**建议**：至少给每页主操作加助记符（`Fluent.Button("_开始整理", ...)`），并确保不与全局热键冲突。

---

### 🟢 F-13 托盘菜单 / 目录选择 / 托盘气泡使用传统 Win32 外观，非 Fluent

**Win11 约定**：托盘右键菜单应是 Fluent 风格浮出层（圆角 8、Mica/Acrylic 材质、Win11 菜单项间距）；文件/目录选择用现代 `IFileDialog`。

**项目现状**：
```csharp
// App.cs（快照 ~311 行）
System.Windows.Forms.ContextMenuStrip menu = new System.Windows.Forms.ContextMenuStrip();
menu.Items.Add("显示素材工作台", null, ...);
...
_tray.ContextMenuStrip = menu;                      // WinForms 菜单 = Windows 7 时代观感
_tray.ShowBalloonTip(3000, ...);                    // 传统气泡，非 Win11 Toast
```
```csharp
// SorterView.cs:387 / ResolveView.cs:163
using (System.Windows.Forms.FolderBrowserDialog dialog = new System.Windows.Forms.FolderBrowserDialog())
```
（对比：`SettingsView.cs:228` 用的是 `Microsoft.Win32.OpenFileDialog`，那是 Vista+ 的现代对话框 ✅。）

**影响**：右键托盘图标弹出的菜单是方角、无材质、Win7 观感的菜单；选目录时弹出的也是旧式对话框。这是 Win11 用户最容易察觉的「不像系统应用」的地方之一。

**建议**：目录选择改用 `Microsoft.Win32.OpenFileDialog` + `FOS_PICKFOLDERS`（或 .NET 8+ 的 `OpenFolderDialog`）；
托盘菜单若要严格 Fluent，需要自绘 WPF 菜单（`ContextMenu` 样式化）或接受现状并记录为已知取舍（WinForms 托盘图标本身也是历史遗留）。

---

### 🟢 F-14 ComboBox 模板里的 `FocusRing` 是死元素

**Win11 约定**：可聚焦控件应有可见焦点指示。

**项目现状**：ComboBox 的 ToggleButton 模板里画了 `FocusRing`，但**没有任何触发器把它点亮**：

```xml
<!-- Themes/Controls.xaml:444-447 -->
<Border x:Name="FocusRing" IsHitTestVisible="False" Opacity="0"
        Margin="-3" CornerRadius="7"
        BorderBrush="{DynamicResource Brush.Accent}"
        BorderThickness="{DynamicResource Thickness.Focus}"/>
...
<ControlTemplate.Triggers>                      <!-- :456-469 -->
    <Trigger Property="IsMouseOver" Value="True"> ... </Trigger>
    <Trigger Property="IsPressed" Value="True"> ... </Trigger>
    <Trigger Property="IsEnabled" Value="False"> ... </Trigger>
    <!-- 没有 IsKeyboardFocused / IsKeyboardFocusWithin → FocusRing 永远 Opacity=0 -->
</ControlTemplate.Triggers>
```
ComboBox 实际只在 `IsKeyboardFocusWithin` 时把 `PART_Toggle.BorderBrush` 换成强调色（`Controls.xaml:522-524`），
即「整圈描边变蓝」而非焦点环。

**影响**：ComboBox 的焦点指示与其它控件（圆角外描边）不一致，且模板里 3 行是永远不会生效的死代码。

**建议**：要么补触发器点亮 `FocusRing` 并与其它控件统一，要么删掉这个死元素（保持「描边染强调色」这一种焦点表达）。

---

## 3. 部分符合项

| # | 条目 | 差在哪 | 证据 |
|---|---|---|---|
| P-01 | **焦点环颜色与触发语义** | 几何对（2px + 1px 偏移 ✅），但①颜色一律用 `Brush.Accent`，Win11 默认焦点描边取**文本主色**（`FocusStrokeColorOuter`），只有文本输入类控件才用强调色；②用 `IsKeyboardFocused` 而非 `:focus-visible` 语义，**鼠标点击也会点亮焦点环** | `Controls.xaml:52-55/114-116`、`Layout.xaml:292-295/315-317`；`Controls.xaml:18-19` 注释自认「WPF 没有 :focus-visible，鼠标点击也会显示」 |
| P-02 | **字号偏离 Win11 type ramp** | Win11 档位是 Caption 12 / Body 14 / Body Strong 14 / Subtitle 20 / Title 28 / Title Large 40 / Display 68。项目 H1=26（应 28）、H2=15（非档位）、Display=22（**与 Win11 Display=68 同名不同义**）、Small=13、Pill=11 都不在 ramp 内 | `Tokens.xaml:40-48` |
| P-03 | **Segmented 项偏矮** | `SegmentItem` `MinHeight=24`（`Controls.xaml:776`）+ 槽内边距 2（`:830`）≈ 28px；Win11 等价控件（SelectorBar）与标准控件高度是 **32px**（紧凑模式 24px） | `Controls.xaml:770-776/824-830` |
| P-04 | **侧栏行高实为 32px，不是 38px** | 侧栏用 `ListOptionItem`（`MinHeight=32`，`Controls.xaml:1027`），而注释与原型都写 38px；`NavItem`（38px，`Layout.xaml:259-265`）零引用。Win11 NavigationView 项约 36px | `MainWindow.cs:112`（注释称 38px） vs `Controls.xaml:1027` |
| P-05 | **卡片底色不透明，遮住 Mica** | `Color.Bg.Card` 是 `#FFFFFFFF` / `#FF2B2B2B`（不透明）。WinUI 卡片背景（`CardBackgroundFillColorDefault`）约 70% 白，能透出背板材质（需以官方文档核对） | `Light.xaml:34`、`Dark.xaml:26` |
| P-06 | **图标描边偏粗且不统一** | 几何 24×24 视口 + `StrokeThickness=1.6` + `Stretch=Uniform` 缩放到 18px ⇒ 有效描边 1.6×(18/包围盒) ≈ **1.2–1.44px**，且**随图标包围盒不同而不同**（作者注释也承认 BossKey 是 0.9 倍）。Win11 图标描边约 1px 且视觉粗细统一 | `Controls.xaml:1187-1200`、`Icons.xaml:10-16` |
| P-07 | **TextBox 聚焦用 1px 整圈描边，而非 2px 下划线** | 聚焦时把整圈 `Bd.BorderBrush` 与 1px `Bottom` 都染强调色，线宽不变。Win11 文本框聚焦是**底部 2px 强调下划线**（侧边不变） | `Controls.xaml:326-329/339-342` |
| P-08 | **行高策略不一致** | 只有 `Text.PageTitle` / `Text.CardTitle` / `Text.StatValue` 设了 `LineStackingStrategy=BlockLineHeight`；`Text.PageDesc` / `Text.CardSub` / `Text.RowDesc` / `Text.FieldDesc` 设了 `LineHeight` 但未设策略（默认 `MaxHeight`，`LineHeight` 只作下限，行距不精确） | `Layout.xaml:566-567/582-583/623` vs `:574/596/611/659` |
| P-09 | **不确定态进度动画改的是画刷属性** | `IsIndeterminate` 时动画 `GradientStop.Offset`（`Controls.xaml:744-749`）。它不触发重新布局，但与项目自己「只动画 Opacity 与 Transform」的约定字面不符；且两个 View 从未设 `IsIndeterminate=true` | `Controls.xaml:736-756`；`SorterView.cs:155-159`、`ResolveView.cs:134-138` |
| P-10 | **大量令牌零引用（单一来源失效）** | 除已有审计指出的 `Lift.*` / `Size.HitMinDense` 外，还有：`Radius.Layer`、`Radius.Scalar.Card/Pill/Switch`、`Radius.SegmentedInner`、`Size.NavItemHeight`、`Motion.Duration.*`、`Motion.Ease.*`、`Motion.Ms.*`、`Size.TitleBarHeight`、`Radius.Mark` 等，全部只有定义 | `Tokens.xaml:97/101/107-111/117/172-195` |

---

## 4. 与已有审计文档的差异

### 4.1 已有审计未覆盖、本次新增的发现

| 新增编号 | 内容 | 为什么之前没发现 |
|---|---|---|
| **F-04** | 描边用不透明实色（`#E5E5E5`/`#D1D1D1`） | 已有审计（`DESIGN-SPEC-COMPLIANCE-AUDIT.md` §2.1）把这两个值判为 ✅ —— 因为它只拿**项目自己的 DESIGN-SPEC** 做基准，而项目规范本身就写的是不透明值。**这是「项目规范本身与 Win11 真实约定不符」的典型。** |
| **F-05** | 运行时切主题不刷新 DWM 标题栏 | 已有审计只核对了「启动时设了 `DWMWA_USE_IMMERSIVE_DARK_MODE=20`」✅，未追踪「切主题后有没有重设」。 |
| **F-06** | 不跟随系统主题/强调色的运行时变化 | 已有审计未涉及系统事件订阅。 |
| **F-03** | 高对比度完全未处理 | 已有审计的 §5.3 清单里没有 HC 这一项。 |
| **F-02** | 侧栏导航项与表格行**完全没有**焦点环 | 已有审计 D-23 只说「鼠标点击也显示焦点环」，方向是「显示得太多」；实际最常用控件是**完全不显示**。 |
| **F-07** | ComboBox 浮层圆角 4px；`Radius.Layer=12` 非 Win11 档位 | 已有审计把「圆角三档 4/8/12」整体判为 ✅。 |
| **F-08** | 滚动条无 hover 变粗、无自动淡出、thumb 不透明 | 已有审计完全没有滚动条维度。 |
| **F-09** | 标题栏资产零引用 + 尺寸 44×40 与 Win11 的 46×32 不符 | 已有审计未审计标题栏。 |
| **F-10** | `LabeledBy` / `LiveSetting` 缺失（已有审计只统计了 `Name`） | 已有审计只数了 `AutomationProperties.Name` 的处数。 |
| **F-13** | WinForms 托盘菜单 / `FolderBrowserDialog` / 气泡提示非 Fluent | 已有审计未涉及。 |
| **F-14** | ComboBox `FocusRing` 死元素 | 新发现。 |
| **P-02/P-03/P-04/P-05/P-06/P-07/P-08** | type ramp 命名冲突、Segmented 偏矮、侧栏实为 32px、卡片不透明遮 Mica、图标描边不统一、TextBox 聚焦形态、行高策略不一致 | 均为已有审计未覆盖的 Win11 视角。 |

### 4.2 「项目规范本身与 Win11 真实约定不符」清单

这一节的结论**不是实现没照做，而是规范写错了**，即使 100% 照做也不符合 Win11：

| 规范条目 | 规范原文 | 与 Win11 的真实差异 |
|---|---|---|
| `UI/DESIGN-SPEC.md:32-33` §1.1 | `--stroke-card: #E5E5E5` / `--stroke-control: #D1D1D1`（不透明） | Win11 描边是低 alpha 叠加色（约 6%–10% 黑/白），才能在 Mica 上正确合成。**不透明值写进规范 = 规范错误** |
| `UI/DESIGN-SPEC.md:60` §1.3 | 「圆角三档：控件 4px、卡片 8px、**层 12px**（窗口、对话框、侧栏容器）」 | Win11 没有 12px 档：浮出层/对话框是 8px，窗口圆角由 DWM 统一处理。**「层 12px」是规范虚构的档位**（好在实现里 `Radius.Layer` 零引用，未造成实际观感偏差） |
| `UI/DESIGN-SPEC.md:48-49` §1.2 | H1 = 26px、H2 = 15px | 均不在 Win11 type ramp（Title 28 / Subtitle 20 / Body 14）。偏差不大，但属自造档位 |
| `UI/DESIGN-SPEC.md:169` §4 | Switch「关闭时滑块 10px」 | WinUI ToggleSwitch 滑块是固定尺寸的圆点（约 12px），**关闭态缩小到 10px 是项目自创**。实现照做了（`Controls.xaml:599-612` 用 `ScaleTransform 0.8333`）。建议以 WinUI 官方 ToggleSwitch 模板核对后统一 |
| `UI/DESIGN-SPEC.md:96-99` §1.6 | 只写了「150ms 加速 / 300ms 减速」两种曲线 | Win11 的入场用减速（decelerate）、退场用加速（accelerate），**同一交互的进/出用不同曲线**。项目在 hover 进出都用了同一条 `EaseInOut`（`Controls.xaml:64-91`），方向对但不是 Win11 的进/出配对 |
| `UI/DESIGN-SPEC.md:78-80` §1.5 | 定义了**常驻**的 `--shadow-card` | 与项目自己 §5.4 坑 2「不要常驻」自相矛盾（已有审计已指出）。Win11 卡片的默认阴影也比这里更轻 |

### 4.3 已有审计中我**不重复**的项（确认成立，此处仅登记编号）

以下问题确实存在，但已有审计（`docs/DESIGN-SPEC-COMPLIANCE-AUDIT.md`）已充分覆盖，本文不重复展开：
`AutomationProperties.Name` 仅 1 处（D-10）、Tab 顺序（D-11）、`AccessKey` 缺失（D-12）、200% 缩放的固定高度（D-13）、
减少动效（D-08）、`Lift.*` 零引用（D-29）、`DropShadowEffect` 常驻（D-14）、Toast 3.2s 且无淡出（D-09）、
InfoBar 用文字符号代替矢量图标（D-21）、`HotkeyKey` 未用等宽字体（D-22）、焦点用 `IsKeyboardFocused`（D-23）、
Pill 透明度、阴影不透明度、页面内容缺失（D-01~D-07、D-15~D-17）等。

---

## 5. 符合得很好的地方（这些不要动）

| 项 | 证据 | 说明 |
|---|---|---|
| **Mica 背板实现正确** | `ThemeManager.cs:40-54`（`Build >= 22621` 校验）、`:117-134`（`DWMWA_SYSTEMBACKDROP_TYPE=38` → 值 2 = `DWMSBT_MAINWINDOW`）；`MainWindow.cs:78-85`（支持时窗口背景 `Transparent`，否则回落不透明色） | 判定条件、属性号、值、回落路径全对；且明确拒绝 `AllowsTransparency=true`（`MainWindow.cs:76-77`）—— 这正是 Mica 最容易被写错的点 |
| **窗口圆角 + 深色标题栏的 DWM 调用** | `ThemeManager.cs:31-33`（20 / 33 / 38）、`:121-122`（`USE_IMMERSIVE_DARK_MODE`、`WINDOW_CORNER_PREFERENCE`=2=ROUND） | 属性号与取值都对（唯一问题是 F-05：切主题后没重设） |
| **hover / press / selected 填充 + 分隔线都是标准 alpha** | `Light.xaml:36-38/44`（`#09000000` 3.5% / `#06000000` 2.35% / `#0F000000` 5.9% / `#14000000`）、`Dark.xaml:28-30/36` | 与 WinUI `SubtleFillColorSecondary`(≈3.7%) / `SubtleFillColorTertiary`(≈2.4%) / `DividerStrokeColorDefault` **数值几乎逐位吻合**。这是全项目最「Fluent」的一块 |
| **只动画 Opacity / RenderTransform，不动 Width/Height/Margin** | `Controls.xaml:62-112`（Opacity）、`:162-186`（TranslateTransform.Y）；`Layout.xaml:59-86`（TranslateTransform.Y）；全文检索无 `Width`/`Height`/`Margin` 的 `DoubleAnimation` | 完全符合 Win11 的性能约定，避免了布局抖动 |
| **动效时长 150ms / 300ms** | `Tokens.xaml:172-174`；XAML 内为等价字面值（`0:0:0.15` / `0:0:0.3`） | 与 Win11 的两档时长一致；字面值而非 `DynamicResource` 的原因是 WPF 会冻结时间线树（`Controls.xaml:22-27` 有详尽说明），属**正确的技术妥协** |
| **日志区可键盘聚焦 + 可选中复制** | `Layout.xaml:1072-1073`（`LogView`: `IsReadOnly=True` + `IsTabStop=True`）、`:1113-1114`（`LogBox` 同）、`:1143-1145`（聚焦描边强调色） | 满足「IsReadOnly 但可选中复制」的 Win11 无障碍要求 |
| **命中区 ≥ 32px** | `Controls.xaml:230`（Button `MinHeight=32`）、`:307`（TextBox）、`:403`（ComboBox）、`:535`（ComboBoxItem） | 桌面标准命中区达标 |
| **卡片 / 浮层圆角 8、控件圆角 4** | `Tokens.xaml:95-96`；`Layout.xaml:45/109/132`（Card 8）、`:1002`（Toast 8） | 两档用对（例外是 F-07 的 ComboBox 浮层） |
| **ToggleSwitch 40×20** | `Tokens.xaml:125-126`；`Controls.xaml:580-581/592-593` | 轨道尺寸与 Win11 一致 |
| **焦点环几何：2px + 1px 偏移** | `Tokens.xaml:158-159`（`Stroke.Focus=2` / `FocusOffset=1`）、`Controls.xaml:53`（`Margin="-3"` = 1 偏移 + 2 线宽） | 几何规格正确（问题只在颜色与触发语义，见 P-01） |
| **数字等宽 + tabular-nums** | `Layout.xaml:622/638/793`（`Typography.NumeralAlignment="Tabular"`）、`Text.Mono`/`TableCellNum` 用 `Font.Mono` | 进度百分比与表格数字不会跳动 |
| **中文回落链合理** | `Tokens.xaml:26-28`（`Segoe UI Variable Display/Text → Segoe UI → Microsoft YaHei UI`）、`MainWindow.cs:87` | Win11 中文环境用 `Microsoft YaHei UI` 兜底 CJK 是正确做法 |
| **文案：动词短语 + 句子式 + 无感叹号** | `SorterView.cs:66-71`（扫描/预览/开始整理）、`BossKeyView.cs:50-53`（隐藏绑定窗口/恢复本次隐藏）、`ResolveView.cs:51-54`（重新扫描/转换所选时间线） | 抽查四个页面，无全大写、无感叹号、术语一致（"老板键"、"强调色"、"跟随系统"） |
| **`DynamicResource` 全覆盖，无视图层硬编码色** | 四个 View 中颜色一律 `SetResourceReference`；唯一 `Color.FromRgb` 在 `ThemeLoader.cs:116`（是 `--accent-fg` 的计算值，非样式色） | 主题可运行时整体替换的前提成立 |
| **强调色派生不写死十六进制** | `ThemeLoader.cs:106-186`（全部重建画笔对象，含渐变） | 与 Win11「跟随系统强调色」的要求一致 |

---

## 6. 建议的优先修复顺序

1. **F-02（导航/表格行焦点环）** —— 半小时工作量，直接决定键盘可用性，性价比最高。
2. **F-01（减少动效）** —— 无障碍硬要求，改动集中在 `App.cs` 一处 + 各 View 的判断。
3. **F-05（切主题刷新 DWM 标题栏）** —— 三行代码，修复一个用户必现的观感 bug。
4. **F-04（描边改 alpha）** —— 一行色值改动，但需同步 `ThemeLoader` 的混色逻辑；这是与 Win11 材质一致性的根本。
5. **F-07（浮层圆角 8）** —— 一行改动，立竿见影的「像系统控件」提升。
6. **F-08（滚动条 hover 变粗 + 淡出）** —— 观感提升明显，实现量中等。
7. **F-03 / F-06 / F-10 / F-11 / F-12（HC / 系统跟随 / 无障碍）** —— 需要成体系地做一轮。
8. **F-09 / F-13 / F-14（标题栏决策 / 传统对话框 / 死元素）** —— 先做「删死代码或明确取舍」的决策，再动手。
9. **回写规范**：把 §4.2 表里 6 条「规范本身与 Win11 不符」的条目更新进 `UI/DESIGN-SPEC.md`，
   尤其是**描边必须用 alpha** 与**删除 12px 圆角档位**这两条，否则后续实现会继续照着错的规范做。
