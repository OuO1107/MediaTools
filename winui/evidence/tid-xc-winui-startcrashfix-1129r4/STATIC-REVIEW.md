# 独立静态复核

- 任务：`tid-xc-winui-startcrashfix-1129r4`
- 留档时间：2026-11-30 02:38 +08:00。
- 范围：相对 `d5fee2724b34ad31b37fdf881bda220e56b4d266` 的 `App.xaml.cs` 未提交差异及必要直接依赖；只读，无构建、无运行、无联网。
- 结论：**无必须修订项。** 这不是 Windows 真机验证。

## 核对结果

1. `HighContrastChanged` 的 add 所抛 `COMException` 会被该调用处的局部 `catch (Exception error)` 接住，不依赖外层 `OnLaunched` 的记录后重抛。
2. 失败分支沿用既有 `ReportRuntimeFailure`，保留 `RuntimeWarning`、调试输出和普通日志。`AppLog` 对普通日志的建目录、开文件、写入及刷新 I/O 失败已有内部隔离，不会因这些普通 I/O 故障从本 catch 再抛出。
3. 仅在 add 正常返回后设置 `_highContrastSubscribed`；关闭时只在该标志为真时 remove，成功 remove 后清位。原有外观回调、排队和应用主题路径保留。
4. StartupTrace 实现及原有调用没有改动。
5. `BossKeyPreferences` 构造器内已有文件和目录不存在的直接 catch，保留默认值，不需修改。
6. 若只保留启动诊断，可把失败分支改成单独调用 `StartupTrace.Failure`，但会丢掉现有运行提示和普通日志，不是等价简化；当前改动已足够集中。

## 边界

- 不将源码控制流审查称为已跑通原症状；没有运行 WinRT 事件订阅。
- 没有解释或修复真机启动日志双落点 `80070005` 拒写。
- 不扩展处理 UISettings 事件、取消订阅失败或其他未被本单证据指向的异常。
