# 建议采取的具体做法（Action Plan）

> 前置：`docs/REFACTOR-REPORT.md`（22 项缺陷 / 19 项性能点 / 6 个结构问题 / 14 项 UI 不合规）
> 本文只回答一件事：**现在该按什么顺序、做什么、不做什么，以及为什么。**
> 生成时间：2026-10-15 · 基线 HEAD `f6db349`

---

## 0. 一句话推荐

**先装安全网 → 再止血 → 再拆弹 → 最后装修；并明确「现在不做 View 层 MVVM 大迁移」。**

| 批次 | 做什么 | 明确不做什么 |
|---|---|---|
| **第 0 批** 安全网 | 可执行门禁（`.editorconfig` + `Directory.Build.props` + `build.ps1` 全量重建）**✅ 已落地并实测** | — |
| **第 1 批** 止血 | 修 5 个「用户会骂人」的缺陷（B01 / B02 / B03 / B06 / B08） | ❌ **不修 B04 / B05 / B07** —— 这三个需要你先给产品口径（见 §3） |
| **第 2 批** 拆弹 | 删 761 行死代码 · 删 39 行冗余 using · 21 个令牌接线 · 删 22 个死样式 · 修 11 项 P2 | ❌ 不做全仓格式重排（`delegate{}` → lambda 等），会产出千行无语义 diff |
| **第 3 批** 装修 | 拆 `Fluent` / `Win32` / 两个巨型 XAML；新建 `MediaTools.UI`；UI 合规 14 项 | ❌ **不拆 `Light.xaml` / `Dark.xaml`** —— 会破坏「切主题整体替换」机制 |
| **条件触发** | View 层迁 XAML + MVVM（逐页） | ❌ 现在不做 —— 见 §1 理由 4 |

---

## 1. 主要理由

### 理由 1 · 这批缺陷有同一个形状：「服务层做完了，UI 层没接上」

22 项缺陷里有一半不是「写错了」，而是「没接线」：

| 缺陷 | 服务层状态 | UI 层状态 |
|---|---|---|
| B07 取消 | `SorterService.cs:288-297` 轮询 + `process.Kill()` + 返回「已取消。」**完整可用** | 没有取消按钮；`_cancelRequested` 全仓只有 `= false`，从未被置 `true` |
| B04 Review 统计 | `SorterService.RunNative` 确实在累加 `result.Review` | `ScanSummary.ReviewCount` **没有任何赋值点**，统计格恒为 0 |
| B01 工具状态文字 | `RefreshToolStatus()` / `SetToolStatus()` 在勤快地写文字、写 Foreground | `BuildToolRow` 漏了 `grid.Children.Add(statusText)`，写进了一个不在视觉树上的元素 |

**这个形状说明：修好它们不需要任何架构改造。** 反过来，如果先做 MVVM 迁移，这些缺陷会被「重写」而不是「修好」——迁移过程中很容易把「服务层已就绪但 UI 没接」的事实一起丢掉，最后连服务层那半边也被简化掉。

### 理由 2 · 零测试 + 大量「静默失败」的历史，意味着大改无法自证正确

这个仓库历史上出过至少 6 个**编译期无感、运行期静默**的缺陷：

- `int.TryParse("5.3")` 失败 → 进度条恒为 0（`SorterService.cs:313-357` 的注释记录了这次踩坑）
- `DisplayMemberPath` 解析失败 → 列表显示类型名（`WindowItems.cs` 的注释记录了）
- `Grid.SetColumn` 之后忘记 `Children.Add` → 控件不显示（就是现在的 B01）
- `DraftDiscoveryService` 跳过列表缺图片扩展名 → 每跑一次目录多套一层（`SorterService.cs:442-458`）
- `BossKeyService.Save` 全代码库无调用点 → 配置恒不落盘（`App.cs:170-186` 记录了）
- `if (File.Exists(target))` 后大小比较 → 覆盖/跳过语义错

**结论**：这类缺陷在真机上要反复操作才能撞见，靠人工回归不可靠。所以**安全网必须先于重构**，且安全网要覆盖的是「纯逻辑」而不是「UI 流程」——报告 §5.6 列出的 15 个目标（`BuildDestination` / `ScoreWindowMatch` / `TryParseHex` / `PythonProgress` / `Clone` 等）正好都是不需要 UI 就能测的。

### 理由 3 · 真正的高风险不是「文件太大」，而是「读者会做出错误判断」

当前代码规模已经健康（最大 1,172 行，远低于原 god file 的 3,698 行）。真正危险的是这三样：

1. **761 行死代码**，其中 `BossKeyState.EnsureDefaults()` 长得像「配置迁移入口」但**从未被调用**——下次真要做配置迁移的人会以为这里已经处理好了；
2. **6 处注释与实现相反**，例如 `ExternalProcessRunner` 的类注释说「统一……取消（孙子进程会残留）」，实现就是 `process.Kill()`；`WindowRecord.ToString` 的注释说成员是「公有字段」，实际是 auto 属性；
3. **21 个设计令牌 0 引用 + 22 个死样式**，且 C# 硬编码值与令牌**不一致**（`Padding.Page` 定义 `24,8,24,32`，四个 View 都写 `0,0,24,32`）——任何人想改间距，会先花时间判断「到底哪个是生效的」。

**这三样必须先清掉**，否则后面每一次重构都在错误前提上做决策。

### 理由 4 · 为什么现在**不**做 View 层 MVVM 大迁移

报告里把 MVVM 迁移列为「长期收益最高」，但**不是现在做**：

- 它是唯一一个「改坏了编译期看不出来」的批次。4 个 View 合计 1,601 行 C# 布局代码，迁移过程中样式 Key 拼错、绑定路径写错、事件漏挂，全都只在运行期暴露；
- 4 个页面里只有 **Sorter** 和 **BossKey** 在持续变动（Resolve 只改了 1 次，Settings 基本稳定）。把稳定的页面迁到 XAML，收益是「以后好改」，但那些页面以后不太改；
- 迁移的正确时机是**需求已经稳定之后**：Sorter 页在 B04/B05/B07 修完、UI 合规项改完之后，它的需求就定下来了——那时候迁它，验收标准明确（行为不变 + 4 项缺陷不复发），而不是「边迁边改需求」。

**触发条件**（满足任一条即启动迁移）：Sorter 或 BossKey 页在同一个季度内第三次因为布局/交互需求而改动；或需要新增第 5 个页面。

### 理由 5 · 门禁不是仪式，它现在就能干活

第 0 批落地后**实测**（不是估计）：

| 指标 | 落地前 | 落地后 |
|---|---|---|
| 构建结论 | 0 错误 **0 警告**（增量，**假绿**） | 0 错误 **60 警告**（全量，真绿） |
| 冗余 using 定位 | 靠人工通读 237 行 | **IDE0005 自动点名 39 处**（含精确行号） |
| 死成员定位 | 靠引用计数脚本 | **IDE0051 / IDE0052 自动点名 6 处** |
| P/Invoke 封送问题 | 未发现 | **CA2101 自动点名 6 处**（报告里没有的新发现） |
| 主题 Key 校验 | 通过 72 : 72 | 不变 |
| `dist` 产物 | 665,720 字节 | **不变**（665,720 字节） |

其中「假绿」是一个**报告里没写、门禁自动抓到的操作性问题**：`build.ps1` 此前没有传 `--no-incremental`，而 `MediaTools.App.csproj` 的注释却写着「查警告请用全量重建（build.ps1 走的就是全量）」——注释与实现不符。热树下增量构建会整段跳过 CSC，于是汇报「0 个警告」。已修正。

---

## 2. 实施步骤

### 第 0 批 · 安全网 ✅ 已完成（待你确认提交）

**已落地文件**

| 文件 | 状态 | 内容 |
|---|---|---|
| `.editorconfig` | 新增 | 命名/格式/大括号/空行/一行一语句约定；降噪 25 条分析器规则，**保留 5 条高信噪比规则为 warning** |
| `Directory.Build.props` | 新增 | 把三个 csproj 重复的 10 项 PropertyGroup 上提到一处；启用 `EnableNETAnalyzers` + `AnalysisMode=Recommended` + `EnforceCodeStyleInBuild` + `GenerateDocumentationFile`（后者是 IDE0005 生效的前提） |
| `build.ps1` | 改 2 处 | ① `dotnet build` 加 `--no-incremental`（让警告门禁真实生效）② publish 加 `-p:GenerateDocumentationFile=false`（避免 XML 文档文件进入 `dist/`） |

**验收（已实测通过）**

```powershell
pwsh -File .\build.ps1
# → [1/4] 编译（Release）…            （全量，60 个警告）
# → [2/4] 主题 Key 校验通过：Light 与 Dark 各 72 个 Key，逐项一致
# → [3/4] 发布单文件到 dist\
# → [4/4] 生成产物清单…
# → 构建完成。dist 内仍只有 素材工作台.exe + VERSION.txt + build-report.txt
```

**门禁保留的 5 条规则，以及它们各自盯什么**

| 规则 | 盯什么 | 当前命中 | 对应报告条目 |
|---|---|---|---|
| `IDE0005` | 未使用的 using | **39 处** | N2（237 行冗余 using） |
| `IDE0051` | 未使用的私有成员 | 3 处 | B12 |
| `IDE0052` | 只写不读的私有字段 | 3 处 | B12 |
| `IDE0059` | 不必要的赋值 | 3 处 | 新增 |
| `CA2101` | P/Invoke 字符串封送未指定 | 6 处 | 新增 |

**门禁自动抓到、报告里没有的 4 项新发现**

1. `Views/ResolveView.cs:26` —— `_projects` **只写不读**：`OnRescan` 里 `_projects = projects;` 赋值后，全文件再没有任何读取点（列表用的是本地变量 `flat`）。这个字段可以直接删。
2. `BossKey/Interop/Win32.cs:324` —— `Guid internalId;` 是多余的前置声明，`Guid.TryParse(title..., out internalId)` 里 `out` 已经完成赋值。
3. `BossKey/Services/TrayIconManager.cs:154, 301` —— 两个 `out IntPtr` 变量（`restoreResult` / `read`）声明后从未使用，应改成 `out _`。
4. `BossKey/Interop/Win32.cs:131,134,143,152` + `TrayIconManager.cs:57,66` + `KeyboardHookManager.cs:249` —— **6 处 `CA2101`**：`[DllImport]` 的字符串参数未指定 `CharSet`/`MarshalAs`。这类问题在 32/64 位混用或非中文系统上会变成真实故障（乱码、参数截断），属于**应该在拆弹批次一并处理**的项。

**建议的提交方式（3 个独立 commit，便于单独回滚）**

```
chore(build): 加 .editorconfig 与 Directory.Build.props，建立编译期风格门禁
fix(build): build.ps1 补 --no-incremental，让警告门禁真实生效
fix(build): publish 关闭 GenerateDocumentationFile，保持 dist 产物清单不变
```

---

### 第 1 批 · 止血（建议 1 天）

**目标**：消灭 5 个「用户会骂人」的缺陷，全部是**小改动、零架构风险**。

#### ① B01 · 设置页工具状态文字（3 行改动）

```csharp
// src/MediaTools.App/Views/SettingsView.cs · BuildToolRow（约 250-273 行）
 Grid grid = new Grid();
 grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
 grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
 grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
+grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
 Grid.SetColumn(text, 0);
 grid.Children.Add(text);

 Border pill = status == null || !status.Found
     ? Fluent.Pill("缺失", "warn")
     : Fluent.Pill("已就绪", "ok");
 pill.Margin = new Thickness(12, 0, 8, 0);
 Grid.SetColumn(pill, 1);
 grid.Children.Add(pill);

 if (statusText != null)
 {
     statusText.Margin = new Thickness(0, 0, 12, 0);
     statusText.VerticalAlignment = VerticalAlignment.Center;
-    Grid.SetColumn(statusText, 1);
+    Grid.SetColumn(statusText, 2);
+    grid.Children.Add(statusText);      // ← 缺的就是这一行
 }

-Grid.SetColumn(pick, 2);
+Grid.SetColumn(pick, 3);
 grid.Children.Add(pick);
```

> **注意**：这是纯增量改动，但**必须目视验证**——因为缺的就是「加进视觉树」这一步，改完之前任何代码审查都看不出来。

#### ② B02 · 非法强调色启动崩溃（2 处改动）

```csharp
// src/MediaTools.App/Views/SettingsView.cs · BuildSwatch
+using System.Windows.Media;                    // 文件头补
+using MediaTools.Core.Logging;                 // 文件头补

 private Button BuildSwatch(string hex)
 {
     Button swatch = new Button();
     Fluent.Style(swatch, "ButtonSwatch");
     swatch.Margin = new Thickness(0, 0, 8, 0);
-    swatch.Background = ThemeManager.FromHex(hex);     // 解析失败会抛 FormatException
-    swatch.BorderBrush = ThemeManager.FromHex(hex);
+    // 色值来自可被手工编辑的 settings.json，必须容错 —— 抛异常会让整个应用起不来
+    // （SettingsView 在 MainWindow 构造期创建，此时 DispatcherUnhandledException 还没订阅）。
+    Color color;
+    if (!ThemeManager.TryParseHex(hex, out color))
+    {
+        color = ThemeManager.AccentColor;
+        AppLog.Warn("Settings", "强调色格式非法（" + hex + "），色块已回落到当前强调色。");
+    }
+    swatch.Background = new SolidColorBrush(color);
+    swatch.BorderBrush = new SolidColorBrush(color);
     System.Windows.Automation.AutomationProperties.SetName(swatch, "强调色 " + hex);
     ...
 }
```

```csharp
// src/MediaTools.App/App.cs · OnStartup —— 把异常兜底订阅提前到窗口创建之前
 protected override void OnStartup(StartupEventArgs e)
 {
     base.OnStartup(e);
     Instance = this;
+
+    // 必须在创建任何窗口之前订阅：MainWindow 的构造过程会创建 4 个 View，
+    // 其中 SettingsView 会读用户可编辑的 settings.json —— 一旦那里抛异常，
+    // 现在这个位置还兜得住（原位置在 MainWindow 创建之后，兜不住，直接闪退）。
+    DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs args2)
+    {
+        AppLog.Error("App", "未处理的 UI 异常。", args2.Exception);
+        args2.Handled = true;
+        System.Windows.MessageBox.Show(
+            "发生未预期的错误，详情已写入日志目录：\n" + AppPaths.LogFolder,
+            "素材工作台", MessageBoxButton.OK, MessageBoxImage.Error);
+    };
 
     string[] args = Environment.GetCommandLineArgs();
     ...
-    DispatcherUnhandledException += delegate(object sender, DispatcherUnhandledExceptionEventArgs args2)
-    { ... };                              // ← 删除这里的旧订阅
 }
```

#### ③ B03 · 标题累积污染（1 个新属性 + 2 行改动）

```csharp
// src/MediaTools.Modules/Resolve/ResolveModels.cs · DraftEntry
 public DateTime Modified { get; set; }
+
+/// <summary>
+/// 列表显示用标题。子时间线加缩进前缀。
+/// 在展示层派生而不是改写 <see cref="Title"/>：Title 是数据，
+/// 每次扫描都会复用同一批实例，原地加前缀会越加越长（B03）。
+/// </summary>
+public string DisplayTitle
+{
+    get { return IsSubTimeline ? "  └ " + Title : Title; }
+}
```

```csharp
// src/MediaTools.App/Views/ResolveView.cs · OnRescan
     foreach (ProjectEntry project in projects)
     {
         foreach (DraftEntry draft in project.Drafts)
         {
-            if (draft.IsSubTimeline) draft.Title = "  └ " + draft.Title;   // 污染数据
             flat.Add(draft);
         }
     }
     _drafts.ItemsSource = flat;
-    _drafts.DisplayMemberPath = "Title";
+    _drafts.DisplayMemberPath = "DisplayTitle";
```

#### ④ B06 · 后台异常导致界面永久卡死（2 个文件各加 try/finally）

```csharp
// src/MediaTools.App/Views/SorterView.cs · OnPreview —— OnRun / ResolveView.OnRescan /
// ResolveView.OnConvert 三处同样处理
 Task.Factory.StartNew(delegate
 {
-    ScanSummary summary = _context.Sorter.Scan(root, options, ffprobe, null);
-    Dispatcher.BeginInvoke(new Action(delegate { ...UI 更新 + SetBusy(false)... }));
+    try
+    {
+        ScanSummary summary = _context.Sorter.Scan(root, options, ffprobe, null);
+        Dispatcher.BeginInvoke(new Action(delegate { ...UI 更新... }));
+    }
+    catch (Exception ex)
+    {
+        // 未观察的 Task 异常不会冒泡到 DispatcherUnhandledException，
+        // 不在这里兜住的话：按钮永久灰掉 + 日志里一个字都没有（B06）。
+        AppLog.Error("Sorter", "扫描失败。", ex);
+        Dispatcher.BeginInvoke(new Action(delegate
+        {
+            AppendLog("扫描失败：" + ex.Message);
+            _progressText.Text = "扫描失败";
+        }));
+    }
+    finally
+    {
+        // 必须在 finally：成功、失败、取消三条路径都要恢复 UI
+        Dispatcher.BeginInvoke(new Action(delegate { SetBusy(false); }));
+    }
 });
```

#### ⑤ B08 · 录制中切页导致所有按键被吞（1 个事件订阅）

```csharp
// src/MediaTools.App/Views/BossKeyView.cs · 构造函数末尾
 service.Changed += delegate { Dispatcher.BeginInvoke(new Action(RefreshState)); };
+
+// 录制中若用户直接点侧栏切页，OnRecord 不会被再次调用，
+// 挂在 MainWindow.PreviewKeyDown 上的捕获处理器（第一行就是 e.Handled = true）
+// 会永久生效 —— 表现为所有按键被吞，连 Tab / Enter 都失效（B08）。
+Unloaded += delegate { StopRecording(); };
+
 RenderKeys();
 RefreshBound();
 RefreshState();
```

```csharp
+/// <summary>结束录制并解除键盘捕获。切页 / 卸载 / Esc 三条路径共用。</summary>
+private void StopRecording()
+{
+    if (!_recording) return;
+    _recording = false;
+    _recordButton.Content = "录制快捷键";
+    _recordHint.Text = "点击后按下新组合键，Esc 取消";
+    MainWindow.Instance.PreviewKeyDown -= OnCaptureKey;
+}
```

**第 1 批验收标准（DoD）**

| # | 验收动作 | 期望 |
|---|---|---|
| 1 | 打开设置页 → 外部工具三行 | 每行右侧显示「已就绪 · <版本>」或「缺失 · 缺了会降级」，pill 与文字不重叠 |
| 2 | 手工把 `%APPDATA%\MediaTools\settings.json` 的 `CustomAccentColor` 改成 `"red"` → 启动 | 正常启动；日志有一条 `WARN [Settings] 强调色格式非法` |
| 3 | 时间线转换页连点「重新扫描」5 次 | 子时间线标题始终只有一个 `└` 前缀 |
| 4 | 临时在 `SorterService.Scan` 开头 `throw new Exception("test")` → 点扫描 | 日志有 ERROR；按钮恢复可点；进度文案显示「扫描失败」（不是永久卡死） |
| 5 | 老板键页点「录制快捷键」→ 直接点侧栏切到设置 → 按 Tab / Enter | 按键行为正常（未被吞） |
| 6 | `pwsh -File .\build.ps1` | 0 错误；警告数不增加 |

---

### 第 2 批 · 拆弹（建议 3 天）

**目标**：把「读者会做出错误判断」的三类东西清掉，同时修完 11 项 P2。

| 步骤 | 动作 | 依据 | 验证方式 |
|---|---|---|---|
| 2.1 | 按 IDE0005 点名的 **39 处**逐个删除未使用 using（9 个 BossKey 文件为主） | 门禁输出 | 构建警告从 60 降到 ~21 |
| 2.2 | 删除 `WindowItems.cs`（231 行整文件死）与 `KeyboardHookManager.cs`（253 行整文件死） | 报告 B12，全仓引用计数 0 | 构建通过；`grep` 确认无引用 |
| 2.3 | 删除 `Win32.cs` 的 7 个死方法 + `TrayIconManager.RestoreIcons` / `GetTrayToolbarCount` + `AudioSessionManager.HasActiveAudio` + `ThemeLoader.Frozen` / `IndexIcons` + `MainWindow._dpiScaleX/_dpiScaleY` + `ResolveView._projects` | 报告 B12 + 门禁 IDE0051/0052 | 警告再降；引用计数复核 |
| 2.4 | **单独决策** `BossKeyState.EnsureDefaults()`：要么接到 `BossKeyService.Load` 里（让版本迁移真的生效），要么删掉并在 `BossKeyState` 上写明「无迁移逻辑」 | 报告 B12 特别提醒 | 若接线，补单测：旧版 JSON 能迁移到 v5 |
| 2.5 | **单独决策** `TrayIconManager.RestoreIcons`：它对应 `BossKeyGuardOptions.HideTray` 开关，但整条链路没接线。要么接到 `BossKeyService.HideBoundWindows`（`HideTray == true` 时调），要么删掉并从 UI 移除该开关 | 报告 UI 侧 `HideTray` 默认关 | 若接线，需真机验证 Win11 24H2 行为 |
| 2.6 | 修 11 项 P2：B13 `KillTree` 用 `Kill(entireProcessTree: true)` · B14 `File.Replace` 原子替换 · B15 `File.Move` 隔离 + 只留 3 份 · B16 `TopDirectoryOnly` + 缓存 · B17 改用 `ExternalProcessRunner` · B18 传真实 `IsElevated` · B19 改 `enum` · B20 抽 `WindowMatchPolicy` · B21 统一 `WM_*` 常量 · B23 toast 定时器 · B24 设置快照 · B25 `OnRescan` 并发保护 · B26 `RaiseChanged` 移出锁 · B27 `build.log` 编码 | 报告 §维度二 | 逐项；B19/B20/B14 补单测 |
| 2.7 | 处理 6 处 `CA2101`：给 `[DllImport]` 补 `CharSet`/`MarshalAs` | 门禁输出 | 构建警告归零；老板键绑定/隐藏真机回归 |
| 2.8 | 令牌接线（21 个）：`Lift.*` 接进 `CardShell`/`StatShell` 触发器 · `MainWindow` 的 `248` 改 `Size.NavWidth` · `ShowToast` 的 `3200` 改 `Motion.Ms.ToastHold` · 4 个 View 的 `Padding` 改 `Padding.Page` · `ListOptionItem` 改用 `Padding.NavItem` + `Size.NavItemHeight`（令牌值同步改为实际值 `12,6` / `32`） | 报告 N5 | 逐页目视深浅色；`Padding.Page` 定义值改为 `0,0,24,32` 与现状对齐（或统一改回 `24,8,24,32`，**二选一，不要两套都留**） |
| 2.9 | 删 22 个死样式；**但先确认** `Card`/`NavItem`/`HotkeyKey`/`Row`/`LogView` 这些 ContentControl 版是否要作为「未来 XAML 化的样式来源」保留 | 报告 N5 | 若保留，移到 `Themes/_Planned/` 并在 README 标注「未接线」 |
| 2.10 | 同步 9 处文档漂移；关闭 `UI/QA-theme-single-track.md` 里已修复的 m1 | 报告 §6.3 | README / DESIGN-SPEC 逐条核对 |

**第 2 批验收标准**

- 构建警告从 60 降到 **0**（或仅剩已记录的、有意的例外）；
- `Modules` 行数从 4,670 降到 ~3,900；
- `grep` 全仓确认删除的符号无残留引用；
- 老板键隐藏/恢复、绑定/重绑、静音恢复三项真机回归通过。

---

### 第 3 批 · 装修（建议 6–8 天）

按「依赖关系」排序，**每步独立提交**：

```
3.1  抽 MediaTools.Modules/Shared/PythonProgress.cs
     └ 消除 SorterService.ParseProgressLine 与 ResolveConversionService.ParseProgress
       两份拷贝（且两者错误处理还不一致：一个 catch 里 log，一个静默吞）
     └ 顺带改 System.Text.Json（报告 P17）

3.2  拆分 A：Fluent.cs（588 行）→ StyleKeys + FluentText/Card/Button/Icon/Pill/InfoBar/Toast
     └ 同时把 Fluent.Stat 的「位置索引契约」换成 StatCard 类型
       （当前 SorterView.cs:97-99 依赖 ((StackPanel)card.Child).Children[1]，
        任何一方改结构就静默失败）

3.3  拆分 B：Win32.cs（1,172 行）→ 7 个文件
     └ 先抽 WindowMatchPolicy（把 80/45/25/20/10 权重与 45/25 阈值单点化，报告 B20）
     └ NativeMethods.cs 只放 [DllImport]，成为「碰了哪些 Windows API」的可审计清单

3.4  拆分 C：Controls.xaml / Layout.xaml → 18 个文件
     └ Controls.xaml / Layout.xaml 变成「聚合入口」，ThemeLoader.Attach 挂载列表不变
     └ ★ 绝对不拆 Light.xaml / Dark.xaml（切主题依赖单文件整体替换，
        verify-theme-keys.ps1 也依赖这个假设）
     └ 顺带删掉第 2.9 步确认的死样式

3.5  新建 MediaTools.UI 工程，把 Fluent / Themes / ThemeLoader / WindowStateService
     从 Core 剥离；抽 INotificationHost / INavigationHost 去掉 MainWindow.Instance 反向依赖
     └ 这一步之后 Core 可以加单元测试而不用拉起 WPF

3.6  View 全部 Lazy 化 + 切页改 Visibility（S4 / P11）
     └ 启动工作量降 75%，切页从 50–150ms 降到 <5ms

3.7  UI 合规 14 项（报告 §6.2）
     └ 其中自定义标题栏建议做：Size.TitleBarHeight / Geo.Icon.Brand /
        ButtonIcon / ButtonClose 这套令牌与样式已就绪，Win11 观感提升明显
```

**第 3 批的风险控制**：3.2 / 3.3 / 3.4 都是「纯搬移」，验收标准统一为**「构建产物字节数不变 + 60 项联调清单全过」**——字节数不变是比「目视正常」强得多的证据（BAML 与 IL 的差异会直接反映在体积上）。

---

### 条件触发批 · View 层迁 XAML + MVVM

**触发条件**（满足任一条）：Sorter 或 BossKey 页在同一季度内第三次因布局/交互需求改动；或需要新增第 5 个页面。

**推进顺序**：Sorter（缺陷最集中，迁完顺带验完 B04/B05/B07）→ Resolve → BossKey（含拆出 `WindowPickerDialog` 与 `HotkeyRecorder`）→ Settings。

**验收标准**：行为不变 + 4 个已修缺陷不复发 + 单文件职责数从 6 降到 2 以内 + 支持热重载。

---

## 3. 需要你先决策的 5 个问题

这 5 项我**没有**替你决定，因为它们改的是产品行为而不是代码质量。

| # | 问题 | 选项 | 我的建议 | 影响面 |
|---|---|---|---|---|
| 1 | **「取消」功能做不做？** | A. 做：加取消按钮（约 20 行）<br>B. 不做：删掉服务层的取消链路（约 30 行） | **A**。服务层已完整（`SorterService.cs:288-297` / `ResolveConversionService.cs:97-106`），只差一个按钮；1 万素材扫描要 5–20 分钟，没有取消是硬伤 | 4 个文件 |
| 2 | **「需人工确认」的判定口径是什么？** | A. 视频探测失败 / 宽高为 0 / 分类 Unknown<br>B. 加上「图片后缀不在已知表」<br>C. 该统计格干脆去掉 | **A**。报告 B04 的根因就是这个口径从未被定义过，所以 `ReviewCount` 一直没人赋值。定下来才能填 | `SorterService.Scan` + 1 个单测 |
| 3 | **「扫描」与「预览」怎么分？** | A. 扫描 = 只读统计；预览 = dry-run 输出 CSV 但不复制<br>B. 删掉「预览」<br>C. 删掉「扫描」 | **B**（先删，减少误点）。真正的 dry-run 需求等用户提出来再做——DESIGN-SPEC 只写了「扫描/预览为次要按钮」，没说清差异 | 1 个文件 |
| 4 | **`Padding.Page` 到底该是多少？** | A. `24,8,24,32`（令牌现值）→ 改 4 个 View<br>B. `0,0,24,32`（代码现值）→ 改令牌 | **B**。4 个 View 的 `ScrollViewer.Padding = 0,0,24,32` 是实际在用的值，而 `Fluent.Spacer(16)` 已经承担了顶部留白；改代码会破坏现有视觉 | 令牌 1 行 + 4 个 View |
| 5 | **`HideTray`（隐藏其他程序托盘图标）保留吗？** | A. 保留并接线 `TrayIconManager.RestoreIcons`<br>B. 保留但标注「实验性，可能失效」<br>C. 从 UI 移除并删代码 | **B**。DESIGN-SPEC §3.3 已写明「依赖 Explorer 内部结构，Win11 24H2 起可能失效」，默认关闭。接线成本低（1 处调用），保留能力但把风险写在副说明里——这也是 DESIGN-SPEC 的原意 | 2 个文件 |

---

## 4. 风险与权衡

### 4.1 逐项风险

| # | 风险 | 触发场景 | 缓解措施 | 权衡（放弃了什么） |
|---|---|---|---|---|
| R1 | **第 0 批的门禁会引入新警告噪声，掩盖真问题** | `AnalysisMode=Recommended` 默认规则集对本项目的 Win32 互操作代码会误报 | 已实测：从 380 条降到 **60 条**，并逐条确认可定位到具体缺陷；25 条噪声规则显式 `silent`。后续每批把警告数当门禁，不允许上升 | 放弃了一部分「更严格的分析」（如 `AnalysisMode=All`），换构建输出可读 |
| R2 | **`--no-incremental` 让本地构建变慢** | 每次 `build.ps1` 从 ~1s 变 ~5s | 只有 `build.ps1`（发布用）加了这个开关；日常开发用 `dotnet build` 仍是增量 | 放弃日常构建的一点速度，换「警告门禁真实有效」 |
| R3 | **`GenerateDocumentationFile=true` 会让 publish 多出 XML 文件** | 产物清单变化，用户困惑 | 已在 `build.ps1` 的 publish 步骤加 `-p:GenerateDocumentationFile=false`；**已实测 dist 内仍只有 exe + 2 个 txt，字节数不变** | — |
| R4 | **删死代码可能删掉「计划要用」的能力** | `KeyboardHookManager`（250 行）与 `WindowItems.cs`（231 行）当前 0 引用，但可能是某次设计里预留的 | 分两类：**0 引用且无对应功能开关的**（`WindowItems` / `KeyboardHookManager`）直接删，git 历史里随时可取回；**有对应功能开关的**（`RestoreIcons` ↔ `HideTray`、`EnsureDefaults` ↔ 配置迁移）先做决策（§3 问题 5、第 2.4/2.5 步） | 放弃了「万一以后要用」的保险，换「读者不再被误导」 |
| R5 | **删冗余 using 会产生 9 个文件的大 diff，掩盖真实改动** | IDE0005 点名 39 处，集中在 9 个 BossKey 文件 | **单独一个 commit，不与其他改动混在一起**；commit message 写明「纯删除，无语义变更」 | — |
| R6 | **令牌接线会改变视觉** | `ListOptionItem` 从硬编码 `Padding="12,6"` / `MinHeight="32"` 改为令牌，而令牌现值是 `12,0` / `38` | **先改令牌值使其等于当前实际值**（`12,6` / `32`），再改样式引用令牌——这样视觉零变化；或明确接受「导航项从 32px 变 38px」（更符合 DESIGN-SPEC §2） | 二选一：视觉零变化但令牌值与设计规范不符；或视觉对齐规范但要重新目视全部页面 |
| R7 | **拆分 XAML 时误拆 `Light.xaml` / `Dark.xaml`** | 拆 Controls/Layout 时「顺手」把主题字典也拆了 | 在 `Themes/` 下加 `README.md` 说明「Light/Dark 禁止拆」；`verify-theme-keys.ps1` 的 Light/Dark 逐项比对会在拆分后立刻失败——**这本身就是护栏** | — |
| R8 | **`MediaTools.UI` 剥离工程会引发命名空间大迁移** | 4 个 View + MainWindow + ThemeLoader 全部要改 `using` | 只做「搬文件 + 改命名空间」，不改任何逻辑；验收标准用「IL 体积 + 60 项联调清单」；放在第 3 批（前面已有测试与门禁兜底） | 放弃了「一次到位」的整洁，换可回滚性 |
| R9 | **无测试时修 P2 缺陷可能引入新缺陷** | B13 `KillTree` 改 `Kill(entireProcessTree)`、B19 改 enum、B20 抽 `WindowMatchPolicy` 都是行为相关改动 | 这三项**必须**先补单测（报告 §5.6 已列出测试点）；B19 的 enum 改造会带来编译期全量检查，本身是安全网 | 放弃了「快速修完」，换正确性 |
| R10 | **第 0 批的门禁落地后立刻显示 60 条警告，团队可能想「先关掉」** | 警告看起来像新增的债务 | 明确沟通：这 60 条**一直都在**，只是以前增量构建看不见（假绿）。**它们不是门禁制造的，是门禁发现的** | — |
| R11 | **`ResolveView._projects` 之类的新发现可能被误删** | 门禁 IDE0052 点名 3 个只写不读的字段 | 逐个人工确认：`_dpiScaleX/Y`（确实无用，删）· `_projects`（确实无用，删）· 若某个字段是「为将来预留」，加注释说明并 `silent` 该处 | — |
| R12 | **第 3 批的 XAML 拆分收益不确定** | WPF `ResourceDictionary` 的懒加载收益依赖首次访问时机 | 收益有两条是确定的：**单文件可读性**（1,226 → ~200 行）与**并行编辑冲突减少**；懒加载收益作为加分项，不作为验收依据 | 放弃了「用性能收益证明这次拆分值得」，换「可读性收益」 |

### 4.2 三个关键权衡

**权衡 A · 顺序上「先止血后拆弹」还是「先拆弹后止血」**

推荐**先止血**。理由：止血的 5 项全部是 3–10 行的局部改动，不依赖任何前置清理；而拆弹（删 761 行死代码）虽然也是低风险，但会移动大量代码行号，导致止血的补丁在 review 时对不上。反过来先止血，拆弹时那些修好的代码就是「已知正确」的锚点。

**权衡 B · 门禁严格度：warning 还是 error**

推荐**warning**，且**不设 `TreatWarningsAsErrors`**。理由：三个 csproj 的注释已经明确写了这个决定及其理由（WFO0003 只在全量重建时出现，设成 error 会让人频繁撞到「明明刚编译过却突然报错」）。真正的门禁放在 `build.ps1` 里——**编译 0 错误 + 主题 Key 校验 + 单元测试 + 警告数不上升**，四项一起看。

**权衡 C · MVVM 迁移：现在做还是等**

推荐**等**（见理由 4）。核心判断：**迁移的价值与页面的变更频率成正比**。当前 4 个页面里只有 2 个在变，而它们马上要因为 B04/B05/B07 的修复再变一次。等这次变更落地、需求稳定后再迁，验收标准才明确。现在迁 = 在需求还在动的时候重写 1,601 行布局代码。

---

## 5. 明确不建议做的事

| 不建议 | 原因 |
|---|---|
| ❌ 全仓格式重排（`delegate{}` → lambda、`"a"+b` → `$"a{b}"`、批量补大括号） | 约 60 处 `delegate{}` + 300 处单行 `if`。会产生数千行**无语义** diff，掩盖真实改动，且 `git blame` 全部失效。这些写法功能完全正确，属于「风格偏好」不是「缺陷」。若要做，放在所有功能性改动完成之后，单独一个 commit。 |
| ❌ 拆 `Light.xaml` / `Dark.xaml` | 「切主题只替换 `MergedDictionaries[1]`」的机制依赖它们是单文件；`verify-theme-keys.ps1` 的 Light/Dark 逐项比对也依赖这个假设。拆了会同时破坏两个保障。 |
| ❌ 一次性打开 `<Nullable>enable</Nullable>` | 存量代码大量用 `null` 表示缺省（`ToolStatus.Path`、`BossKeyState.BoundWindows`）。一次打开会产出上千条警告，淹没真问题。应逐文件在文件头加 `#nullable enable`，从 `MediaTools.Core` 开始。 |
| ❌ 引入第三方 UI 库或 ORM（MahApps / MaterialDesign / EF Core） | 当前零 NuGet 依赖是**有意为之**（README 明确写了），且 `themes/*.xaml` 是自建的完整设计系统，已经覆盖 Win11 Fluent 的绝大部分要求。引入外部库会让「单轨化」的成果重新变成多套真相。 |
| ❌ 为「减少文件数」而保留超长文件 | 拆分的目标是**职责边界清晰**，不是行数达标。`NativeMethods.cs` 300 行全放 `[DllImport]` 是合理的；把 `Win32` 的匹配逻辑硬塞回同一个文件反而是倒退。 |
| ❌ 在 `Core` 里保留 `Fluent.cs`（因为它「已经被引用惯了」） | `Core` 引用 WPF+WinForms 是当前最实质的架构问题：它让 `Core` 无法被测试工程干净引用，也是第 3 批测试工程迟迟不能只依赖 `Core` 的原因。 |
| ❌ 跳过测试工程直接做第 3 批 | 第 3 批（尤其 3.2/3.3）动的是 `Win32` 匹配逻辑与 `Fluent` 工厂，而这两处**恰好是报告里缺陷最集中、也最没有测试覆盖的地方**（B20 阈值散落、B12 死方法、`Stat` 位置契约）。没有测试就动它们，等于把「已知风险」变成「未知风险」。 |

---

## 6. 验收标准汇总

| 批次 | 一句话验收 | 量化指标 |
|---|---|---|
| 第 0 批 | 门禁真实生效且不改变产物 | 全量构建 0 错误 / 60 警告（可定位）· dist 665,720 字节不变 · 主题 Key 72:72 |
| 第 1 批 | 5 个缺陷的验收动作全过 | §2 第 1 批的 6 条 DoD · 警告数不上升 |
| 第 2 批 | 读者不再被误导 | 构建警告 **60 → 0** · Modules 4,670 → ~3,900 行 · 9 处文档漂移清零 · 3 项真机回归通过 |
| 第 3 批 | 结构清晰且行为零变化 | 超 400 行文件 10 → 0 · `Core` 去掉 WPF/WinForms 引用 · dist 字节数不变 · 60 项联调清单全过 |
| 条件触发批 | 需求稳定后再迁 | 行为不变 + 已修缺陷不复发 + 单文件职责 ≤2 + 支持热重载 |

---

## 附：本批次实际改动的文件清单

| 文件 | 类型 | 说明 |
|---|---|---|
| `.editorconfig` | 新增 | 代码风格与格式约定；25 条规则降噪，5 条高信噪比规则保留为 warning |
| `Directory.Build.props` | 新增 | 上提三个 csproj 重复的 10 项属性；启用分析器、代码风格门禁、XML 文档生成（IDE0005 的前提） |
| `build.ps1` | 修改 2 处 | ① `dotnet build` 加 `--no-incremental` ② publish 加 `-p:GenerateDocumentationFile=false` |

**未改动任何源码文件**（`.cs` / `.xaml`）——第 1 批的补丁已在上文 §2 给出，等你确认产品口径（§3 的 5 个问题）后即可应用。
