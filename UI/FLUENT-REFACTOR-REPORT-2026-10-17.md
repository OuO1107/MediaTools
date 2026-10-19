# Fluent 重构报告（2026-10-17）

> 批次目标：全仓 UI 对齐 Windows 11 Fluent Design（Mica 层级、圆角卡片、4px 间距、Segoe UI Variable、原生控件、微交互动画、响应式、高 DPI）。
> 契约文档：`docs/FLUENT-REFACTOR-CONTRACT.md`（资源键、架构红线、模块归属的唯一事实来源）。

## 模块化并行执行（6 个子代理，文件边界零重叠）

| 模块 | 范围 | 核心产出 |
|---|---|---|
| M1 材质层 | Light/Dark/HighContrast.xaml | +11 键三份齐一（Flyout/Smoke/ScrollThumb/ControlBottom + Shadow.Flyout）；Mica 回落色对齐 WinUI `#F3F3F3/#202020`；侧栏/内容区叠加层透明度分级（浅白60/30、深黑40/24，附 WCAG 注释） |
| M2 控件层 | Controls/*.xaml ×10 | TextBox/ComboBox 底边框加重（Fluent 特征）；ComboBox 弹层 flyout 化（Flyout.Bg+Shadow.Flyout+Radius.Card）；细滚动条（ScrollThumb + 悬停淡入样式）；ToggleSwitch 滑块 10→12；Segmented 滑入动画；ProgressBar 不确定态改用 RenderTransform 扫描；ListView 行选中 Accent.Badge |
| M3 布局层 | Layout/*.xaml ×12 | 卡片实底+1px 描边+hover 抬升（Motion.Enabled 门控）；导航选中竖条/底色 150ms 淡入；Toast translateX 24→0+淡入 300ms；焦点环统一 2px+Margin=-3；LogView 选中色改 Accent.Badge；新增 InfoBarClose 样式 |
| M4 壳 | MainWindow.cs | 响应式导航折叠（<1080px ↔ 64px 图标栏，标签 150ms 淡入淡出，保留可达性与徽标护栏）；切页淡入+12px 上移 300ms；WM_SETTINGCHANGE → App.ReapplySystemTheme() |
| M5 页面 | Views/*.cs ×4 | 四页页头同构（H1+说明）、间距全令牌化、按钮组 ControlGap、三处固定高度改 MinHeight、新增草稿/绑定列表空态、扫描不确定态进度条、页头星列响应式 |
| M6 应用层 | App.cs / ThemeLoader.cs / tools | `App.ReapplySystemTheme()`（系统主题实时跟随，null 防护+异常兜底）；SetTheme 同步 IsHighContrast；新建 `tools/verify-resource-refs.ps1` 引用校验门禁 |

## 集成修复（跨代理接线处）

- `App.ReapplySystemTheme()` 内 `MainWindow.Instance` 被解析为 `Application.MainWindow` 属性（CS0120）→ 改 `global::MediaTools.App.MainWindow` 全限定。
- BossKeyView/SettingsView 在非构造方法里用了构造函数的局部变量（`space4/gapRow/gapControl`，CS0103）→ 改为方法内就地读令牌，来源仍单一。
- `new Thickness(0, 12)` 2 参构造在 net10.0-windows 参考程序集上 CS7036 → 改等价 4 参 `(0,12,0,12)`（全仓统一 1/4 参写法，已注释）。

## 验证结果

| 门禁 | 结果 |
|---|---|
| `dotnet build --no-incremental`（Release） | **0 错误 0 警告** |
| `tools/verify-theme-keys.ps1` | 通过：Light/Dark 各 83 Key 逐项一致；Tokens 无颜色；无重复键 |
| `tools/verify-resource-refs.ps1`（新增） | 通过：28 字典 278 键；107 动态引用 + 56 静态引用全部有定义 |
| `build.ps1`（官方：编译→Key 校验→单文件发布） | 通过：`dist\素材工作台.exe` + scripts + VERSION/build-report |
| XAML 良构（minidom） | 三份主题 + Controls/Layout 全部通过（子代理阶段） |

## 架构红线保持情况

字典合并顺序（Tokens→主题→Controls→Layout→Icons）未动；无重命名/删除既有 `x:Key`；Storyboard 全字面值无 DynamicResource；阴影仅 hover/展开元素挂 `x:Shared="False"`；动画只动 Opacity/RenderTransform；减少动效经 `Motion.Enabled` DataTrigger + `App.AnimationsEnabled` 双路生效；高 DPI 维持 PerMonitorV2（本批未新增位图资源）。

## 遗留事项（下一批）

1. `Themes/Controls/Button.xaml` 的 `Brush.Dim6`、`ToggleSwitch.xaml` 的 `Brush.KeyOnFg` 仍是字面色（A7 禁删键、契约未提供令牌）——建议下批补令牌接线。
2. `Icons.xaml` 无 `Geo.Icon.ChevronDown`，ComboBox chevron 用模板内几何——可统一补图标键。
3. `MediaTools.Core/Theme/FluentRow.cs` / `FluentCard.cs` 内部仍是字面 Margin/Padding，与视图侧令牌化存在「两套真相」，建议令牌化。
4. Segmented「跨项共享滑动指示块」纯 XAML 无法实现，当前为选中块自滑入近似。
5. 运行时目视回归（浅/深/高对比度 × 100/125/150/200% DPI × <1080px 折叠态）需人工走查。

---

## 附录：启动崩溃修复批次（2026-10-17 晚，3 子代理并行 + 集成）

用户启动报「未预期的错误」。根因两个，均已修复并加固验证链：

| # | 根因 | 修复 |
|---|---|---|
| 1 | `Controls/ComboBox.xaml:104` 用 `StaticResource` 引用**后合并**的 `Controls/Icon.xaml` 的 `Icon` 样式（StaticResource 只向前查找，启动即崩） | `Controls.xaml` 合并顺序把 Icon.xaml 移到首位（文件头注释同步） |
| 2 | `HighContrast.xaml` 35 处把 `{x:Static SystemColors.*}` 写在元素**内容**里（markup extension 只在属性值生效，内容里是字面字符串，取键即崩）——高对比度用户必崩 | 统一改为 `<x:Static x:Key="…" Member="SystemColors.*"/>` |

**新增冒烟测试台** `tools/ui-smoke-test/`（不入 sln）：STA 无窗口加载 Light/Dark/HighContrast 三套主题，实例化并测量 273 个样式元素（含 ComboBox chevron 模板、全部 Geo.Icon 几何×3 外观、Layout 全部具名样式）。运行：`dotnet run -c Release -p:Platform=x64 --project tools/ui-smoke-test`。**三套主题全部 PASS**——今后任何主题/样式改动必须先过它。

**并行审计与审查结论**：169 处 StaticResource 跨文件引用零违规；C# 侧 P0 为零，P1/P2 已全部落地——
- `Padding.Row` 令牌 `"0,12"` 实为 (左,上)=(0,12,0,0)，行底部内边距丢失 → 改 `"0,12,0,12"`（对齐 Fluent.Row）
- `ThemeLoader.SetTheme` 同文件跳过字典重建（防拖动强调色时全树 DynamicResource 重估卡顿）
- `MainWindow` 的 `BossKey.Changed` 处理器加 `Dispatcher.BeginInvoke` 封送（ProcessExit 非 UI 线程路径）
- Toast 减少动效改读 `App.AnimationsEnabled`（删除过期启动快照）；`FadeNavLabels` 改单参 DoubleAnimation 消除断点闪跳
- `ResolveView` 扫描开始即 `UpdateActions()`（转换按钮立即禁用，不再被守卫静默吞点击）

**最终验证**：冒烟 3×91 PASS（0 错误）；verify-theme-keys 通过（83 键一致）；verify-resource-refs 通过（278 键/107 动态引用全解析）；`build.ps1` 完成，`dist\素材工作台.exe` 已更新。

---

## 附录 2：崩溃二次修复（18 日凌晨，3 子代理并行 + 集成）

用户复跑仍崩（同一报错）。实证推翻了「聚合内调序即可修复」的判断：

**真实规则（实证）**：`ControlTemplate` 内的 `StaticResource` 是**延迟解析**，解析上下文是「定义它的子字典被解析时的现场」——聚合字典 Controls.xaml 合并期，子字典互相不可见、Application.Resources 尚未包含本聚合。因此聚合内调序无效，模板内跨文件复用必须**内联属性或 DynamicResource**。

| # | 改动 | 说明 |
|---|---|---|
| 1 | `ComboBox.xaml` chevron 移除 `Style="{StaticResource Icon}"`，全部内联（外观与 Icon 样式等价，注释注明同步约定） | 唯一的真实炸弹 |
| 2 | `Controls.xaml` 头注释改写为真实规则 | 纠正此前错误结论，防止后人再踩 |
| 3 | 冒烟台 `ApplyImplicitStyle` 助手（9 个隐式样式覆盖点） | 修复盲区：脱树元素不应用隐式样式 → 模板从不加载 → 漏报 PASS。负路径自证（dummy 模板缺键）确认 Measure→ApplyTemplate 会当场暴露 |
| 4 | `Table.xaml` 的 `TableCellMuted` 样式前置 | 修正规则复扫出的唯一残留违规（模板内前向引用） |

**修正规则全量复扫**：168 处 StaticResource 逐一分类——模板内延迟引用 8 处（全为同文件更早定义）、字典加载时立即解析 159 处（同文件前向 24 / 跨层 Layout→Controls 1 处合法 / 主题字典内 Color 引用 134 处合法），违规清零。

**最终验证**：升级版冒烟 3×91=273 PASS；verify-resource-refs 通过；`build.ps1`（含 theme-keys 门禁）完成，`dist\素材工作台.exe`（03:55）已更新，可重启验证。

---

## 附录 3：浅色主题层次化（18 日凌晨，3 子代理并行）

用户反馈浅色主题大面积发灰、无层次。根因：Mica 时侧栏（白 60%）与内容区（白 30%）都叠在 #F3F3F3 上，整窗糊成一档灰。Win11 正解是「侧栏裸 Mica + 内容区近实色纸」。

### 具体改动

**T1 · 主题值（Light/Dark/HighContrast）**
| 键 | 浅色 | 深色 | 目的 |
|---|---|---|---|
| `Brush.Bg.NavOverlay` | 白 60% → **白 30%** | 黑 40% → **黑 20%** | 侧栏＝裸 Mica（对齐 WinUI NavigationView） |
| `Brush.Bg.ContentOverlay` | 白 30% → **白 94%** | 黑 24% → **#E62C2C2C（90%）** | 内容「纸」：合成 ≈#FEFEFE / ≈#2B2B2B，灰白（暗亮）分明 |
| `Color.Text.Tertiary` | #8A8A8A → **#767676** | 不变 | 旧值对白纸仅 3.4:1 不达标；新值 4.50:1 |
| Hover/Press/Subtle | 值不变 | 值不变 | 与 WinUI SubtleFillColor 系列逐字节一致，注释补来源 |

**T2 · 主窗口「内容纸」造型（MainWindow.cs）**
- contentHost：左上 8px 圆角（读 `Radius.Card` 令牌）+ 左/上 1px `Brush.Stroke.Divider` 描边（右/下贴窗缘）——Win11 Layer 模式。
- 非 Mica 降级路径重定向：内容区回落 `Brush.Bg.Card`（实底白纸）而非 `Bg.Mica`——不支持 Mica 的机器同样获得灰底白纸层次。
- 不挂 DropShadowEffect（大面积 CPU 位图，红线 A6）；导航折叠逻辑不受影响。

**T3 · 控件状态核查（22 个样式文件）**
- ToggleSwitch：补 `IsMouseOver` 触发器（原模板悬停零反馈），轨道描边加深一档。
- Segmented：槽与选中白卡各补 1px `Brush.Stroke.Card` 描边（白纸底上靠灰度差+弱阴影读不出层级）。
- DropZone：常态虚线加深一档（`Brush.Stroke.Control.Bottom`）。
- Button/TextBox/ComboBox/ListOptionItem/ListView/LogView/InfoBar/Pill/HotkeyKey/Toast/焦点环/动效门控：逐项核查通过。
- 对比度全量计算：浅色 Primary 17.1:1、Secondary 6.7:1、Tertiary（新）4.50:1；深色 14.2/8.4/5.0:1，全部 ≥4.5 达标（注释附计算过程）。

**状态**：编译 0 错误、冒烟 3×91 PASS、theme-keys/resource-refs 门禁通过。~~发布待完成~~ → **已发布**（18 日 04:16 重跑 `build.ps1`，`dist\素材工作台.exe` 已更新）。
