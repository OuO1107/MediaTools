# UI 打磨 + 新功能调研（2026-11-27）

> 性质：调研方案，非实施记录。本轮未改任何产品代码（工作区在 fix/admin-drag-1127 分支，保持干净）。
> 待主人从每部分挑选项后再排实施。
> 结论先行：A 部分推荐「令牌改尺寸 + 共享指示块真滑动」；B 部分推荐「不引控件库，原生动画加 6 处」；C 部分推荐 5 个候选功能，主人挑。

---

## 〇、现状盘点（调研依据）

### 两个分段开关在哪儿

| 位置 | 选项 | 代码 |
|---|---|---|
| 素材整理页 · 识别模式 | 快速模式 / 准确模式 | `src/MediaTools.App/Views/SorterView.cs:163` |
| 设置页 · 外观主题 | 跟随系统 / 浅色 / 深色 | `src/MediaTools.App/Views/SettingsView.cs:61` |

两者共用同一套样式：`src/MediaTools.App/Themes/Controls/Segmented.xaml`（`Segmented` = ListBox 样式 + `SegmentItem` = ListBoxItem 样式），尺寸来自令牌 `Tokens.xaml`：

- `Size.SegmentedHeight` = 32，`Padding.SegmentedItem` = 14,7，字号 `FontSize.Small` = 13
- 单项实际宽度 ≈ 14×2 + 文字宽。四个字（"快速模式"）13px ≈ 52px，单项约 80px，加上槽内边距 2，整条约 168px

### 现有动画机制（比预想的多，别重复建设）

- **令牌**：`Motion.Duration.Fast`(150ms) / `Motion.Duration.Normal`(300ms)、`Motion.Ease.Fast/Normal`（CubicEase）、`Motion.Enabled` 全局守卫（系统"减少动效"时全部跳过，契约 A11）
- **红线 A8**：只许动画 Opacity 和 RenderTransform（Translate/Scale），禁 Width/Height/Margin —— 下面所有方案都遵守
- **已有点位**（7 处，XAML Storyboard + C# BeginAnimation）：
  1. 页面切换：300ms 淡入 + 上浮 12px（`MainWindow.cs:911` PlayPageEnterAnimation）
  2. Toast 淡入淡出（`MainWindow.cs:428`）
  3. 按钮悬停/按下（`Controls/Button.xaml`）
  4. ToggleSwitch 滑块平移 20px + 拉伸（`Controls/ToggleSwitch.xaml`）
  5. 卡片悬停抬升（`Layout/Card.xaml`，MultiDataTrigger + Motion.Enabled 守卫）
  6. 拖放区拖入抬升（`Layout/DropZone.xaml`）
  7. 导航项悬停/按下/选中淡入（`Layout/NavItem.xaml`，竖条 Bar 是 Opacity 淡入，**不是滑动**）

### 分段开关"字挤"的真正原因

`SegmentItem` 选中块文案是 13px 小字 + 14px 水平内边距，两项塞进 160px 宽的槽里，视觉密度高。主人要的"大一点"= 高度、内边距、字号三处一起抬。

---

## 一（A）、分段开关改造方案

### 改动 1：文案精简（零风险，2 行）

| 位置 | 现文案 | 改为 |
|---|---|---|
| `SorterView.cs:163` | `快速模式 / 准确模式` | `快速 / 准确` |
| `SettingsView.cs:61` | `跟随系统 / 浅色 / 深色` | `系统 / 浅色 / 深色` |

无障碍名不变（`AutomationProperties.Name` 仍是"识别模式"/"主题"，读屏不受影响）。

### 改动 2：尺寸放大（改令牌，一处生效两处）

`Tokens.xaml` 三个令牌联动改（两处开关共用，不用分别改）：

| 令牌 | 现值 | 建议值 | 说明 |
|---|---|---|---|
| `Size.SegmentedHeight` | 32 | **36** | 高一档，命中区更舒服 |
| `Padding.SegmentedItem` | 14,7 | **18,7** | 水平内边距抬 4，字与字不贴边 |
| （SegmentItem 的 FontSize） | FontSize.Small(13) | **FontSize.Body(14)** | 直接在 Segmented.xaml 里换资源引用 |

数学自洽：14px 字号行高 ≈ 19 + 上下 7×2 + 描边 1×2 = 36，与高度令牌吻合。改完单项宽 ≈ 18×2 + 4字×14 ≈ 92px，"快速/准确"两字 28px 宽，整条反而比现在紧凑但字更大更透气。

> 契约注意：`Tokens.xaml` 注释写明 32 = 14 行高 + 7×2 + 2 边框，改值时同步更新注释；`Size.HitMin`(32) 不动，36 > 32 仍满足最小命中区。

### 改动 3：选中块"真的滑过去"（核心，推荐方案）

**现状为什么是"跳变"**：现在每个 ListBoxItem 模板里各有一枚私有 SelLayer，选中时"自左滑入 12px + 淡入"，取消时"退左淡出"——两块各自动画，不是同一块从旧位置滑到新位置（XAML 注释自己承认了这个取舍）。

**推荐做法：共享指示块 + 附加属性驱动（码侧behavior，约 150 行）**

结构：
1. `Segmented.xaml` 的 ListBox 模板里，在 ItemsPresenter 之上叠一层独立 Canvas（`IsHitTestVisible=False`），放**一枚**共享 SelLayer（白卡 + 描边 + 阴影，视觉规格与现在完全一致）
2. Item 模板里删掉私有 SelLayer 及其两个 Storyboard（hover 层保留）；`IsSelected` 只剩改前景色
3. 新建附加属性类 `MediaTools.Core.Theme.SegmentedIndicator`（或放 App 层）：
   - `SegmentedIndicator.Enable="true"` 挂在 ListBox 上（`Fluent.SegmentedListBox` 工厂里统一挂，调用方零改动）
   - 监听 `SelectedIndexChanged` + `Loaded` + `SizeChanged` + `LayoutUpdated`（首帧）
   - 选中变化时：用 `ItemContainerGenerator.ContainerFromIndex(i)` 拿新/旧两个 ListBoxItem，`item.TranslatePoint(new Point(0,0), list)` 算出目标 X 和宽度，把共享块的 `TranslateTransform.X` 与 `Width` 从旧值动画到新值
   - 动画：**200ms CubicEase EaseOut**（满足契约 §4"≤200ms"），可加 `BackEase(Amplitude=0.15)` 一点点过冲 → 活泼但不夸张
4. 首次加载 / 窗口 resize / DPI 变化 / 主题切换：直接定位不播动画（只有用户主动切换才播）

为什么安全：
- ListBox 不虚拟化（StackPanel + 滚动 Disabled），`ContainerFromIndex` 必拿得到容器
- 指示块画在 ListBox 模板层，主题字典整体替换（MergedDictionaries[1]）不影响——样式引用走 DynamicResource，与现有约定一致
- `Motion.Enabled=false` 时跳过动画直接定位（沿用 Card.xaml 的 MultiDataTrigger 思路，码侧读 `App.AnimationsEnabled` 即可，`PlayPageEnterAnimation` 已有先例）

**备选（不推荐，列作对比）**：
- 纯 XAML 加大滑入行程（12→24px）：还是两块各自动画，治标不治本，主人要的"滑过去"不成立
- 自定义 Control 继承 Selector 重写模板：最正统但改动最大（新类型 + 新模板 + 交互重写），一个 150 行附加属性能解决的事不值

### 工作量与验证

- 文案 + 令牌：半小时；共享指示块：半天到一天（含首帧定位、resize、减动效三种边界）
- 验证：真机跑起来截图——两处开关各截默认/切换中/切完三帧；`Motion.Enabled=false`（系统设置里开"减少动效"）验证直接定位；缩放 200% 验证不破版
- 本轮未做代码原型（工作区要保持干净）；建议实施时第一步就做这个开关，改动面小、可独立验证

---

## 二（B）、全局动效方案

### 控件库 vs 原生动画

| | 现成控件库（HandyControl / MaterialDesignInXaml） | WPF 原生动画（现状延伸） |
|---|---|---|
| 动效质量 | 自家风格完整（MD 涟漪/浮动标签，HC 圆角卡通），开箱即玩 | 要自己写，但已有一套高质量基建 |
| 与现有主题的冲突 | **大**：两库都自带全套颜色/圆角/阴影/字体资源，与 Tokens.xaml 令牌体系正面冲突——要么全盘接管（推翻 2026-10-19 Win11 Fluent 重构成果），要么深度裁剪（工程量比自写还大） | 无冲突，令牌体系就是为这个建的 |
| 与 .NET 10 兼容 | 需验证两库对新 .NET 的跟进情况（历史上有滞后） | 零风险 |
| 体积 | self-contained 72MB 单文件再涨 | 不变 |
| 隐式样式打架风险 | 有（库的隐式样式可能覆盖现有控件） | 无 |
| 减少动效守卫 | 库自己一套，未必守 `Motion.Enabled` | 现有守卫直接复用 |

**推荐：不引库，继续原生动画。** 理由一句话：项目动效基建（令牌 + 守卫 + A8 红线 + 7 处已有点位）已经建好且质量高，主人要的是"点睛"不是"换骨架"；引库 = 用一整套外来主题顶掉自己调好的 Win11 Fluent，得不偿失。

唯一留个口子：将来若要做复杂矢量庆祝动效（彩带、对勾描画），再评估 Lottie 类方案（WPF 侧是 LottieSharp），本轮不需要。

### 动效基调

**活泼好玩不过头 = 快（150–300ms）、有弹性（少量 BackEase 过冲）、位移小（≤12px）、只在关键时刻给大动作（完成/失败）。**

全部走 `Motion.Enabled` 守卫；全部遵守 A8 红线（只动 Opacity/RenderTransform）。

### 动效清单（★ = 活泼度，1 克制 ~ 3 最活泼）

**已有、无需重做**：页面切换淡入上浮、Toast、按钮悬停、开关滑块、卡片抬升、拖放区抬升、标题栏字符。

**建议新增 6 条**（宁少而精，第 6 条是"活泼"担当）：

| # | 动效 | 做法 | 活泼度 | 改哪儿 |
|---|---|---|---|---|
| 1 | 分段开关共享指示块滑动 | 见 A 部分改动 3，BackEase 小过冲 | ★★ | Segmented.xaml + 新附加属性 |
| 2 | 导航选中指示条滑动 | NavItem 的竖条 Bar 从"每项各一条淡入"改成"一条从旧项滑到新项"——机制与 #1 同源（算偏移动画 X），选中观感从"闪现"变"流动" | ★★ | NavItem.xaml + MainWindow.Navigate 同步点 |
| 3 | 按钮按下回弹 | 按下 Scale→0.97，松开 BackEase 弹回 1（150ms） | ★★ | Controls/Button.xaml 触发器 |
| 4 | 切页方向感 | 现有 300ms 淡入上浮改为：向右切页新页从右侧 12px 滑入、向左从左——按导航页序号差判断方向，位移方向换了、时长不变 | ★ | MainWindow.PlayPageEnterAnimation |
| 5 | 数字滚动 | 进度百分比、三张统计卡（已扫描/需确认/分组）的数字从旧值插值滚到新值（300ms），配"跳动中"的光标感 | ★ | SorterView 数字更新处（一个小 NumberRoller 辅助类） |
| 6 | 完成反馈（大动作，只在结果时刻） | 整理成功：三张统计卡数字滚动到位 + 扫描结果卡描边闪一次强调色（Opacity 0→1→0，300ms）；失败：InfoBar 左右抖 2 次（X ±4px）。平时绝不出现，不腻 | ★★★ | SorterView 完成/失败分支 |

**明确不做**（防堆砌）：背景视差、光标跟随、循环动画（进度条除外）、任何 >300ms 的动画、hover 图标放大、音效。

### 实施节奏（每步独立可验收）

1. **半天**：改动 1+2（文案、尺寸）+ #3 按钮回弹 —— 立竿见影
2. **一天**：#1 共享指示块 + #2 导航滑动（同一套机制写两遍）
3. **一天**：#4 方向感 + #5 数字滚动 + #6 完成反馈
4. 每步录屏/截图验收（规则 18），最后整体过一遍"减少动效"开关

---

## 三（C）、候选新功能

结合工具定位（摄影师素材按横竖屏/格式整理 + 剪映草稿转达芬奇 + 老板键）与现有代码结构（`Modules/Sorter` 1626 行识别管线含元数据缓存、`Modules/Resolve` 草稿扫描+转换、`Core/Settings`）。**挑了 5 个，宁少而准。**

### C1. 整理前"预演"（Dry-run）—— 最推荐

- **问题**：现在"扫描"只出表，点整理直接搬文件。摄影师最怕的就是搬错还删了原件（"整理后删除原位置素材"开关存在，风险真实）。缺一个"只看不动手"的确认步骤。
- **怎么加**：`SorterService` 整理管线里 copy 阶段前加 `dryRun` 开关——照常算分组、生成目标路径清单和 CSV 报告，只是不落盘；`SorterView` 整理按钮旁加一个 ghost 按钮"预演"，结果表照常填充并标记"预演"。UI/服务各动一处。
- **工作量**：约 1 天。
- **为什么值**：安全网型功能，与现有"需人工确认"行互补；实现路径短。

### C2. 一键撤销上次整理

- **问题**：批次移动 + 可选删原件，分错了回滚全靠手工。
- **怎么加**：`SorterService` 复制/移动循环里落一份 manifest（源→目标 JSON，放批次文件夹内）；结果页加"撤销上次整理"按钮，读最近的 manifest 反向移动。与 C1 共享"预演先确认"的心智。
- **工作量**：约 2 天（manifest 落盘 + 反向执行 + 边界：目标已被挪动/重名）。
- **为什么值**：主人自己用，胆子可以更大（敢开删原件）。

### C3. 重复素材检测

- **问题**：相机双卡槽备份、多次导出，同一素材多份占盘；现在完全不管。
- **怎么加**：快速档用 (文件大小, mtime) 指纹（`MediaFile` 模型已有 `source_length`/`source_mtime_ns`，缓存表现成）；准确档可选追加首帧 hash。结果表加"重复"标记列，CSV 报告加一列。动 `SorterService` 扫描层 + 结果表列定义。
- **工作量**：2–3 天。
- **为什么值**：对摄影师是真痛点；数据基础已具备。

### C4. 结果表悬停缩略图

- **问题**：确认"这一条是哪个镜头"现在只能凭文件名。
- **怎么加**：准确模式抽帧管线本来就产首帧图，扫描时把缩略图路径（或内存位图）随 `MediaFile` 带出；结果表行 hover 时在固定位置浮一张小图（复用 Overlay 层）。快速模式不抽帧则无图，显示占位。
- **工作量**：2–3 天（含性能：懒加载、缓存上限）。
- **风险**：大目录内存压力——只缓存当前 hover 行 + LRU 50 张。

### C5. 剪映草稿转换体验小补（批量 + 转完直达）

- **问题**：`Resolve` 页现在是单选草稿转换；转完要自己找输出目录。
- **怎么加**：`DraftDiscoveryService` 已返回项目→草稿树，转换列表支持多选 + 转换队列；`ConvertResult` 成功后结果区加"打开输出目录"按钮（`Process.Start(explorer, path)`）。动 `ResolveView` + `ResolveConversionService` 队列化。
- **工作量**：1 天内。
- **为什么值**：顺手级改进，配 C1/C2 之外给 Resolve 页也添点新意。

### 落选说明（免得主人以为是漏了）

- 目标目录命名模板化（`{date}_{orientation}` 之类）：有用但主人当前批次命名已固定习惯，先不做
- 周报/素材统计页：数据都在 CSV 里，做起来不难，但主人自己用未必常看，先不做
- 接入云盘/网盘备份：超出本工具边界

---

## 四、待主人拍板的三件事

1. **A 部分**：方案照单全收，还是尺寸/缓动再调？（可先只做文案+尺寸，指示块滑动单独一步）
2. **B 部分**：6 条动效挑哪些？（我的建议：全要，共 2.5 天；嫌多先砍 #4 方向感）
3. **C 部分**：5 个候选挑哪几个进下一轮？（我的建议：C1 预演 + C2 撤销优先，安全网先行）

---
*调研人：ZCode · 2026-11-27 · 基于 fix/admin-drag-1127 @ 8c00e3a，未改产品代码*
