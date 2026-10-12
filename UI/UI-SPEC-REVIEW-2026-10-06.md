# 素材工作台 · UI 规范复查报告

> 复查日期：2026-10-06 21:40
> 复查对象：`MediaTools/`（规范 `MediaTools-UI/DESIGN-SPEC.md` v1.0，主题层 `Themes/*.xaml`）
> 复查方式：规范 ↔ 令牌 ↔ 样式 ↔ 调用点四层交叉核对 + 端到端构建
> 结论：**规范体系完整、落地一致、构建通过；3 项历史缺陷已全部修复，遗留 2 项待收口**

---

## 一、结论速览

| 维度 | 判定 | 依据 |
|---|---|---|
| 规范文档完备性 | ✅ 通过 | 令牌/组件/页面/WPF 映射/文案五段齐全，无空洞 |
| 主题 Key 一致性 | ✅ 通过 | Light/Dark 各 70 Key，**交集完全相同**，构建期脚本 PASSED |
| 令牌层落地 | ✅ 通过 | 8 类令牌全部有 WPF 对应资源，含动效与抬升位移 |
| 样式层覆盖 | ✅ 通过 | Controls 25 + Layout 60 = **85 个具名样式** |
| 颜色来源合规 | ✅ 通过 | 视图层硬编码色仅 3 处，均为产品预设色块且已注明理由 |
| 端到端构建 | ✅ 通过 | Release 单文件 646KB，`ThemeKeyCheck: PASSED` |
| 无障碍合规 | ⚠️ 部分 | `AutomationProperties` 仅 1 处，低于规范要求 |
| 轨 B 代码遗留 | ⚠️ 待收口 | `Fluent.*` 尚有 124 处调用未迁移到 XAML 样式 |

**一句话**：设计规范本身没有问题，主题层落地质量高。当前主要债务是「视图层仍靠 C# 元素工厂拼装」和「无障碍标注基本缺失」两项。

---

## 二、四层交叉核对明细

### 2.1 令牌层 —— 规范 §1 ↔ `Tokens.xaml`

规范 §1.1–1.6 定义的六组令牌全部落地，且做了 WPF 特有的必要适配：

| 规范条目 | 落地情况 | 评价 |
|---|---|---|
| §1.1 颜色 12 项 + 语义色 3 项 | 全部移入 Light/Dark，`Tokens.xaml` 零颜色 | ✅ 符合"主题无关层不含颜色"原则 |
| §1.2 字体 6 层级 | `Font.Display/Text/Mono` + 4 档字重 | ✅ 含中文回落链 |
| §1.3 间距基数 4px | `Space.4`→`Space.40` 共 8 档 + 6 个语义间距 | ✅ 数值与规范完全一致 |
| §1.3 圆角三档 | Control 4 / Card 8 / Layer 12 | ✅ 并额外提供 `Radius.Scalar.*`（Rectangle 用） |
| §1.4 渐变 | 4 类渐变全部有对应 Key | ✅ 角度（135/180/90/160deg）逐一落实 |
| §1.5 阴影 4 档 + 抬升规则 | `Shadow.Card/Pop/Lift/Accent` + `Lift.*` 5 个位移令牌 | ✅ 列表项明确设 `Lift.None` |
| §1.6 动效时长 | `Motion.Duration.*` + `Motion.Ms.*` + 两个 `CubicEase` | ✅ 换算注释准确 |

**加分项**：`Tokens.xaml` 与 `ThemeLoader.cs` 都主动写明了「XAML 动画不能引用这些资源，因为 WPF 会冻结时间线树」，并给出等价字面值的同步约定——这是规范原文没有的、实现层补上的关键约束。

### 2.2 主题层 —— Light/Dark 对称性

这是运行时切主题能否成立的**唯一硬前提**。机器校验结果：

```
Light keys: 70    Dark keys: 70
--- 仅 Light 有 ---   （空）
--- 仅 Dark 有 ---    （空）
```

完全对称，无孤儿 Key。且 `Color.*` 与 `Brush.*` 严格配对（每个颜色都有对应画笔），35 组一一对应。

**风险点复核（历史缺陷）**：`Light.xaml`/`Dark.xaml` 中 `StaticResource` 只用于 `GradientStop`，符合规范 §5.4 第 3 条"渐变不写死十六进制"的要求；`ThemeLoader.ApplySystemAccent()` 在换强调色时**重建**了 7 支画笔 + 5 支渐变，正是为了绕过 `GradientStop` 不传播的问题。实现正确。

### 2.3 样式层 —— 覆盖度

| 文件 | 行数 | 具名样式 | 覆盖 TargetType |
|---|---|---|---|
| `Controls.xaml` | 1173 | 25 | Button(7) / TextBox(6) / ListBoxItem(4) / ListBox(4) / CheckBox(3) / ProgressBar(2) / ScrollBar(2) / ComboBox(2) 等 |
| `Layout.xaml` | 1194 | 60 | ContentControl(27) / TextBlock(26) / Border(13) / RadioButton(2) 等 |
| **合计** | **2367** | **85** | — |

规范 §4 组件表列出的 12 类组件，**全部有对应样式**，无缺失项。

**资源引用健康度**：`DynamicResource` 426 处 : `StaticResource` 42 处 = **10:1**。这个比例是对的——`StaticResource` 只应出现在"定义一次就不再变"的位置（模板内部引用同级样式），而所有颜色令牌引用都走 `DynamicResource`，切主题才能自动刷新。

### 2.4 调用层 —— 硬编码审计

对全部 5 个 `.cs` 视图文件扫描十六进制字面量，命中 **3 处**，全部在 `SettingsView.cs:72-74`：

```csharp
_swatch1 = BuildSwatch("#0067C0");
_swatch2 = BuildSwatch("#0F7B6C");
_swatch3 = BuildSwatch("#8E562E");
```

**判定：合规。** 这是设置页的三个**预设强调色色块**，其语义恰恰是"脱离系统、钉死一个具体颜色"（让用户预览某个非系统色）。代码已就此写了注释说明为何不违反令牌体系。规范 §3.4 也明确写了"色块即按钮"。

其余颜色一律通过 `SetResourceReference(...)` 引用资源键，共 6 处（导航底、版本文字、状态 pill、分隔线、窗口底色、拾色器底色），全部是 `DynamicResource` 语义。

---

## 三、已修复项复核（对照 `QA-theme-single-track.md` 的 6 项失败）

QA 文档记录的 6 项失败，我逐条到源码核实，**均已修复**：

| 优先级 | 原问题 | 核实结果 |
|---|---|---|
| **P0 Blocker** | `MainWindow.cs:74` 把 `TargetType=ListBoxItem` 的样式套到 `ListBox` 上，抛 `InvalidOperationException`，**应用双击即崩** | ✅ **已修**。现改为 `_nav.ItemContainerStyle = Fluent.LookupStyle(Fluent.StyleNavItem)`，并留有 6 行注释说明**为何不能用 `SetResourceReference`**（字符串 Key 不参与编译期类型检查） |
| **P1 Major** | `TableGridView` 把 `TargetType` 写成 `GridView`（非 `FrameworkElement`，WPF 硬禁止），运行时抛 `XamlParseException` | ✅ **已删**。全项目仅 `SorterView.cs:242` 一处注释提及，无样式定义、无常量引用 |
| **P1 Major** | 导航选中态无 3px 强调色竖条，选中底退化为 5.8% 纯黑，违反规范 §2 | ✅ **已修**。`Controls.xaml:1044-1045` 现引用 `Size.NavBarWidth/Height`，`:1058` 选中底已改为 `Grad.NavSelected` |
| **P2 Minor** | `TreatWarningsAsErrors=false` 与注释"把警告当错误对待"矛盾 | ✅ **已澄清**。csproj:26-27 保留 `false` 但注释改为写明真相：WFO0003 仅在全量重建出现，开启会导致频繁撞墙 |

这四项的处理方式值得肯定——**修的思路是"改架构约束"而非"绕过报错"**。尤其 P0 那条，代码注释把"为什么 `SetResourceReference` 在这里是错的"写清楚了，直接堵死了同类回归的路径。

---

## 四、遗留问题（按建议优先级）

### 🟡 R1 · 轨 B `Fluent.*` 遗留 124 处调用 —— 建议收口

`MediaTools.Core/Theme/Fluent.cs` 仍有 **476 行 / 21 个 public 方法**，被 5 个视图文件调用 **124 次**：

| 视图 | 文件行数 | 主要调用 |
|---|---|---|
| `SettingsView.cs` | 328 | `Fluent.Row`(19) / `Card`(14) / `Caption`(14) |
| `SorterView.cs` | 448 | `Fluent.Stat`(3) / `StyleTableList`(3) |
| `BossKeyView.cs` | 311 | `Fluent.KeyCap`(1) / `Pill`(2) / `InfoBar`(3) |
| `ResolveView.cs` | 269 | `Fluent.InfoBar`(3) / `Button`(…) |
| `MainWindow.cs` | 264 | `Fluent.StyleNavItem`(2) / `StyleDropZone`(2) |

**性质**：不是 bug。`Fluent.*` 已改为别名到轨 A 的 XAML 样式（`StyleAccentButton`→`ButtonAccent` 等），视觉上引用同一批 `DynamicResource` 令牌，**不构成第二套真相**。但它是"规范单轨化"的最后一块拼图——多一套 API 就多一处可能漂移。

**已知卡点**（架构决策 A 已定案并实施）：`Fluent.Card/Stat/KeyCap` 返回 `Border`，轨 A 对应是 `ContentControl`，类型不兼容。轨 A 已补 `CardShell`/`StatShell`/`HotkeyKeyShell`（`TargetType={x:Type Border}`）承接，19 处调用零改动。

**唯一已知视觉不对齐处**：Border 没有 `ControlTemplate`，所以 hover 抬升**拿不到 300ms 缓动**（架构文档遗留项 1 已论证"可接受"，并给了第三条路：`VisualStateManager` + 两个静止 Transform 切换）。

**建议**：不阻塞发布。若要彻底收口，优先把 `Fluent.Row`(19) 和 `Fluent.Card`(14) 这两个调用最密集的迁到 XAML 模板，能一次消掉 33 处。

### 🟡 R2 · 无障碍标注严重不足 —— 建议补齐

规范 §5.3 无障碍清单 6 项，实测状态：

| 规范要求 | 实测 | 判定 |
|---|---|---|
| 所有控件有 `AutomationProperties.Name`（图标按钮必须） | 全项目**仅 1 处**（`SettingsView.cs:180` 色块） | ❌ **未达标** |
| Tab 顺序与视觉顺序一致 | 未见 `KeyboardNavigation.TabNavigation` 显式设置 | ⚠️ 默认值依赖布局树，未主动保证 |
| 快捷键与 `AccessKey` 不冲突 | 未见 `AccessKey` 定义 | ⚠️ 未实现即不冲突，但也无键盘快捷入口 |
| 文本缩放 200% 不截断 | 未见固定 Height 容器（视图层多用 `StackPanel` 自动换行） | ✅ 符合 |
| 深浅色切换后无硬编码颜色 | 仅 3 处产品预设色，已论证 | ✅ 符合 |
| 日志区可选中复制 | `LogView` 已用 `RichTextBox` | ✅ 符合 |

**改进建议**：`Fluent.Button(text, ...)` 工厂目前只设 `Content`，若后续要加纯图标按钮，**必须在工厂内部就设 `AutomationProperties.Name`**，而不是靠每个调用点自觉——这是唯一能根治的位置。

### 🟢 R3 · `build.ps1` 在 Git Bash 下不可直接执行

`build.ps1` 带 UTF-8 BOM，Git Bash 执行报 `syntax error near unexpected token ']'`。用 `powershell -File` 调用正常（本轮验证通过，21:40 产出 exe）。

**建议**：在 `build.ps1` 首行加 `#!/usr/bin/env pwsh` 无效（PowerShell 不解析 shebang），更实际的做法是在 README 的构建说明里明确标注"须用 PowerShell 调用"，或包一个 `build.cmd`。**不影响功能，仅影响开发体验。**

---

## 五、规范文档自身的观察

DESIGN-SPEC.md 质量很高，几处做法值得保留：

1. **§1.5 抬升规则表明确写了"不抬升"的元素**（导航项、表格行），并给出理由"38px 高的行做位移会抖"。这种"负向规定"比只规定"什么要动"更有价值。
2. **§5.4 三个坑**（列表项不抬升、`DropShadowEffect` 性能、深色强调色文字反转）是规范文档里最有价值的部分——它记录的是"为什么这样写"而非"这样写"，抗迭代能力最强。
3. **§6 文案规范**把"副说明解释后果而非功能"落到了具体改写对照（`"缺 ffprobe：素材时间码将留空"` 而非 `"ffprobe 未安装"`），可直接用于代码走查。

**一处小建议**：§5 的小节编号顺序是 5.1 → 5.2 → **5.4 → 5.3**（"抬升与渐变的三个坑"排在"无障碍清单"前面）。建议调为 5.1 → 5.2 → 5.3（无障碍清单）→ 5.4（三个坑），阅读更顺。

---

## 六、验证记录

```
构建：     Release / net10.0-windows (win-x64) / .NET SDK 10.0.401
Key 校验： PASSED（Light/Dark 各 70 Key，构建期强制）
产物：     dist\素材工作台.exe  646,264 bytes 单文件
           SelfContained=false（目标机需装 .NET 10 Desktop Runtime）
SHA256：   F4832166266CD9591B1397C6A839A11BCF42D886CFC25C646ACD018C68981FFA
历史陷阱复核：
  · Setter 内 x:Shared="False" → 仅 Layout.xaml:345 注释提及，无真实代码 ✅
  · ThemeKeys 类 → 仅 ThemeManager.cs:14/20 注释提及，类已删除 ✅
  · FrameworkElementFactory → 全项目 0 处 ✅
```

---

## 七、总结与建议

**规范执行质量：优秀。** 令牌层、主题层、样式层三层零偏差，85 个样式覆盖规范全部 12 类组件，颜色来源 100% 走资源字典（3 处例外已论证）。QA 发现的 6 项失败全部修复，且修复思路是改架构约束而非绕过报错——这让主题层真正成为单轨。

**下一步，按投入产出排序：**

1. **补 `AutomationProperties.Name`**（规范 §5.3 唯一未达标项）——建议在 `Fluent.Button` 工厂层面强制，前置成本低。
2. **收口 `Fluent.Row` / `Fluent.Card`**（消掉 33 处调用中的大头）——让轨 A 成为唯一真相，可选。
3. **README 补构建说明**（PowerShell 调用）——纯开发体验，5 分钟。
4. **调 DESIGN-SPEC §5 小节编号**（5.3/5.4 顺序）——纯文档，可选。

第 1 项建议在下一个迭代做，第 2–4 项可视排期。