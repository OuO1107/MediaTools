# 段 1：设置页用法与接线约定

- 任务：tid-xc-winui-s1-1127；2026-11-27，Asia/Shanghai（+08:00）。
- 施工范围：只写 `winui/`；交付报告按派单另写指定路径。状态板、全局工作日志和成员记忆不在可写范围，由王姐代更新。

## 先定用法

1. 用户通过原来的四页导航进入设置。主题为「系统 / 浅色 / 深色」，选择后立即作用于整个窗口；不需要保存按钮。
2. 整理默认为「快速 / 准确」。短说明为「快速：仅元数据；准确：内容核查。」。分组、并发（1–32）、抽帧（3/5/8/10）和核验后删除均来自旧 `SorterOptions`，不新增业务配置。
3. 原生控件每次有效修改立即保存。切页回来、正常关闭、重新启动后读回。整理页仍是占位，只保存将来的默认值，不触发扫描、搬运或删除。
4. 保存失败：原生 InfoBar 显示失败、控件回退到最后已保存值；加载失败不覆盖原文件，并禁用编辑。没有“未落盘却报已保存”的成功提示。

## 最小接口草图

- `WinUiSettings`：仅 `ThemeMode` 与 `SorterOptions Sorter`；复用既有模型，恢复旧默认值并校验边界。不加载完整旧 `AppSettings`，不迁移旧用户配置。
- `JsonSettingsStore(string directory).Load() / Save(WinUiSettings settings)`：只依赖 BCL 的 JSON 文件存储；同目录临时文件写完并 flush 后原子替换目标文件。异常交给宿主展示，不静默吞掉。
- `SettingsService`：拥有最后一次已保存的快照；保存成功才发布新快照；`CreateSorterOptions()` 返回独立副本，供段 2 使用，设置页不直接调用 sorter。
- `App.Settings` / `App.ApplyTheme()`：唯一会话实例。新本地目录由 `Microsoft.Windows.Storage.ApplicationData.GetForUnpackaged("MediaTools", "MediaTools.WinUI").LocalPath` 提供；用该目录下 `settings.json`，不使用注册表支持的 `LocalSettings`，不调用旧 `AppPaths/SettingsStore/AppLog`。
- 根 `FrameworkElement.RequestedTheme` 用 `Default/Light/Dark`，不在运行中设置只支持启动阶段的 `Application.RequestedTheme`。不改 `MainWindow` 的任何内容。

这里选简单 JSON 文件而非 `LocalSettings`：Windows App SDK 对未打包应用的 `LocalSettings` 映射到注册表，而任务明确禁止写注册表。`LocalPath` 文件存储既保留平台约定，又隔离旧 WPF `%APPDATA%` 路径。不引入新依赖、配置框架或另一套视觉控件。

## 视觉约定

Operate 模式，沿用骨架的系统标题栏与 NavigationView；参考微软 Gallery 设置页的节标题、留白与主题资源，不引入 Gallery 使用的 CommunityToolkit。原生 RadioButtons/ComboBox/NumberBox/ToggleSwitch/InfoBar；表单标签放在控件上方，避免 150% DPI 或窄窗的左右列挤压。页面可垂直滚动，禁止水平滚动；不用固定行高和自绘模板。使用系统字阶、ThemeResource、原生 hover/press/focus/选择动效，不另加进场编排。

## 已读真值与未接边界

旧设置：`src/MediaTools.App/Views/SettingsView.cs`、`src/MediaTools.Core/Settings/AppSettings.cs`。整理消费：`src/MediaTools.Modules/Sorter/SorterService.cs` 和 `src/MediaTools.App/Views/SorterView.cs`，只读。

暂不接强调色/预设/自定义、开机自启、启动最小化到托盘、关闭退托盘、三个外部工具的路径与探测、日志/设置文件打开入口。当前宿主无对应真实能力，不能只存一个开关冒充已生效。其他三页业务选项/路径/窗口状态也不在本段范围。完整清单见交付报告。

## 验证约定

VM：静态 XAML/事件接线/范围与哈希回归；独立无 UI 的持久化自测须直接链接生产 C# 存储代码，以独立写/读进程模拟重启，不用 Python 复刻一份算法冒充验证。

Windows：由王姐按 `BUILD-ON-WINDOWS.md` 的段 1 补充清单，使用 `dotnet msbuild` 构建后真启动，拍浅/深两套和 150% DPI，确认重启与保存失败；导航自动化必须用 UIA `SelectionItemPattern.Select()`，不用 `InvokePattern` 或鼠标输入失败来判断导航坏了。VM 未构建 WinUI，未做 Windows 截图。
