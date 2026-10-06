# 素材工作台 功能回归测试报告

- **项目**：MediaTools（素材工作台）
- **版本**：1.0.0 / commit `ffd1da4`
- **测试时间**：2026-10-06 22:03–22:20
- **环境**：.NET SDK 10.0.401 / net10.0-windows (win-x64) / Python 3.13.14

## 结论

**48 项断言全部通过，未发现产品缺陷。** 四层递进验证 + 发布链端到端复现。

| 层 | 验证手段 | 结果 |
|---|---|---|
| 1 构建 | Release 全量重建（`--no-incremental`） | ✅ 0 错误 **0 警告**，16.9s |
| 2 主题契约 | `verify-theme-keys.ps1` | ✅ Tokens 110 / Light 70 / Dark 70 逐项一致 |
| 3 UI 端到端 | 真 `Show()` 主窗口，17 项断言 | ✅ 全过 |
| 4 业务逻辑 | 四模块核心路径，31 项断言 | ✅ 全过 |
| 5 发布链 | `build.ps1` 四步 | ✅ 通过，产物可复现 |

---

## 第 3 层：UI 端到端（17 项）

| 断言 | 实测值 |
|---|---|
| 资源字典挂载 | MergedDictionaries = 4（Tokens→Light→Controls→Layout） |
| 强调色应用 | AccentColor = `#FF4C4A48` |
| 样式常量可解析 | 54 个常量，失败 0 |
| MainWindow 构造 | 未抛异常 |
| **MainWindow 真 Show** | ActualWidth 1180 × Height 800 |
| 导航 ListBox | Items = 3（设置页在页脚，设计如此） |
| 导航竖条存在 | W 2.67px × H 16px |
| 竖条选中可见 | Opacity = 1 |
| 竖条用强调色画刷 | `#FF4C4A48` |
| 四页切换 | sorter / resolve / bosskey / settings 全OK |
| 深浅色往返 | Dark→Light 后字典数仍为 4 |
| 切主题后画刷非空 | `#FF4C4A48` |
| OnClosing 真实退出分支 | ReleaseAll + Save 正常 |

> 关键点：**主窗口是真 `Show()` 出来的**，不是只 `new`。上一轮的 Blocker（双击即崩）正是靠这一层抓到的—— 编译零错误、四个 View 全能构造都抓不到它。

## 第 4 层：业务逻辑（31 项）

**工具探测**：Python 3.13.14 / ffprobe / ffmpeg 三项全部命中（WinGet 路径）；指定无效路径时正确回退到自动探测而非报错；三项缺失影响说明文案均非空。

**素材扫描**：4 视频 + 5 图片正确分流，`readme.txt` / `notes.md` 被排除；二次扫描正确跳过 `横版素材` 等已分类目录（仍是 9 个，不会把自己的产物当输入）；空目录 / 不存在目录 / null 目录三种边界均不崩。

**剪映草稿发现**：正确解析出项目与草稿条目，`JsonPath` 实际存在，`OutputDirectory` 推导正确。

**老板键**：默认值符合设计（RestoreOnExit 开、HideSelf/HideTray 关）；枚举到 34 个顶层窗口；无效快照返回 false 而非抛异常；无绑定时 `ReleaseAll` 安全（启动清理会调它）。

**设置持久化**：主题 / 强调色 / 整理选项 / 老板键四组全部往返一致。

**主题强调色**：自定义色生效（`#FF8E562E` 正是传入值）；深色下自动提亮；非法 hex 不抛异常并回落到系统色。

## 历史 Bug 回归：4 项全部确认已修

| Bug | 状态 | 证据 |
|---|---|---|
| 自定义强调色不生效 | ✅ 已修 | `ThemeManager.Apply(mode, follow, custom)` 三参贯通 |
| 老板键三个退出保护开关是装饰 | ✅ 已修 | 已接 Click + 初值绑定 + 写回 Settings |
| 拖放区硬编码 `#D1D1D1` | ✅ 已修 | 已套 `DropZone` / `DropZoneDragOver` 样式 |
| `RefreshToolStatus` 死字段 | ✅ 已修 | 现填「已就绪 / 缺失·缺了会降级 / 未探测」 |

硬编码色全项目仅 4 处（设置页 3 个预设色块 + 1 处回落色），全部合规。

## 发布链

`build.ps1` 四步全通，产物 `dist\素材工作台.exe` 0.62 MB 单文件 + 3 个 Python 脚本。
SHA256 `F4832166...` 与上次构建**完全一致** → 构建可复现。仓库工作区无改动。

---

## 一个需要知道的测试环境坑（非产品缺陷）

冒烟首轮跑出 **退出码 127 + NullReferenceException**，堆栈指向 `MainWindow.cs:257`。这是**测试环境假阳性**：

- 该行在「最小化到托盘」分支调`App.Instance.ShowTrayHint()`，而 `App.Instance` 由 `App.OnStartup` 首行赋值。真实进程唯一路径是 `new App().Run()`，必然触发 `OnStartup`，`Instance` 不可能为 null。
- 且 `ShowTrayHint` 首行是 `if (_trayHintShown || _tray == null) return;`，双重保护。
- 裸测工程自建 `Application` 绕过了那条路径，才导致必崩。

**正确测法**：把 `MinimizeToTrayOnClose = false`，改测真实退出分支——已验证通过。

> 沿用上一轮的教训：`Application.Shutdown()` **也会**触发 `OnClosing`，所以「不调 `Close()`」躲不掉它，必须切分支或补 `App.Instance`。

## 遗留建议（不阻塞使用）

1. **`build.ps1` 需 `powershell -File` 调用** —— 带 UTF-8 BOM，Git Bash 直跑会报 syntax error。纯开发体验问题。
2. **产物依赖 .NET 10 Desktop Runtime** —— 非 SelfContained，目标机器需预装运行时。若要分发到无 SDK 的机器，需改 `SelfContained=true`（体积会涨到约 150 MB）。
3. **`AutomationProperties.Name` 全项目仅 1 处** —— 无障碍规范未达标，根治位置在 `Fluent.Button(text,...)` 工厂内部强制设置。

## 未覆盖范围

本轮为「构建 + 自动化冒烟」深度，以下需真实素材与手动操作，未执行：
- 素材整理**实际执行**（真实视频抽帧、准确模式 Python+OpenCV 路径）
- 剪映→达芬奇**实际转换**（需真实剪映草稿）
- 老板键**真实热键响应**（注册全局热键并隐藏窗口）
- 托盘图标交互、自启项注册

需要的话我可以搭一套真实素材的端到端实测。
