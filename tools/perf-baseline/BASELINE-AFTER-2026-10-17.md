# 性能基线 · 2026-10-17（方案 A 改造后）

采集工具：`tools/perf-baseline`（`dotnet run --project tools/perf-baseline -c Release`）
采集环境：Windows · 32 逻辑核 · .NET 10.0.13 · ffprobe 8.0.1（Gyan full build）· Python 3.13.12
改造内容：方案 A 的 8 项 C# 定向优化（详见 `docs/PERF-IMPL-RESULT.md`）
样本规模：500 个真实 1080p/1s H.264 mp4（由 20 个模板复制）+ 多容器样本（mp4/mov/mkv/avi/webm）
统计口径：中位数（每场景预热 1–2 次，采集 3–20 次）

> **⚠️ 跨轮对比的可比性说明**
> 本文件的绝对值与 `BASELINE-2026-10-15.md` 的绝对值**不能直接逐项对比** ——
> 两次采集相隔两天、机器负载不同，部分纯 CPU 指标的绝对值有 1.5–2× 的正常波动
> （例如 `lookup.ArrayIndexOf.1M` 从 43 ms 涨到 90 ms，这是负载差异，不是退化）。
>
> 因此本文件把结论分成两类：
> - **同轮对照（强证据）**：同一轮采集内两条路径的比值，条件完全一致
> - **跨轮对照（弱证据）**：两轮之间的绝对值差异，只在量级差异 ≥ 10× 时才有意义

## 原始结果（可直接 diff）

```
proc.ffprobe.version.ms=120.407
probe.ffprobe.perfile.ms=125.113
proc.python.version.ms=111.243
startup.ToolLocator.LocateAll.ms=0.946
log.AppLog.write.perline.ms=0.001
log.AppLog.write.5000lines.ms=7.057
lookup.ArrayIndexOf.1M.ms=90.405
lookup.HashSet.1M.ms=11.478
enum.twoPass.10k.ms=21.998
enum.onePass.10k.ms=15.431
settings.Save.ms=1.561
settings.Load.ms=0.057
window.EnumTopLevel.once.ms=1.075
window.EnumTopLevel.x10records.ms=15.988
probe.inprocess.perfile.ms=1.004
probe.ffprobe.perfile.ms=130.055
mem.allocPerInProcessProbe.bytes=5109.120
e2e.Scan.500videos.ms=6.192
e2e.ScanLegacy.500videos.ms=20430.962
```

**可复现性核对**（同一份代码、同一批文件、隔几分钟再跑一次）：

| 指标 | 第一次 | 第二次 | 偏差 |
|---|---|---|---|
| `e2e.Scan.500videos.ms` | 6.192 | 4.847 | −22% |
| `e2e.ScanLegacy.500videos.ms` | 20,430.962 | 22,322.799 | +9% |
| `probe.inprocess.perfile.ms` | 1.004 | 1.15 | +15% |
| `probe.ffprobe.perfile.ms` | 130.055 | 137.39 | +6% |

倍数级结论（3300× / 129×）在两次运行间稳定；绝对值有 10–20% 的正常波动 ——
这也是本文件把「同轮对照」与「跨轮对照」分开的原因。

进程内探测覆盖率与正确性（8 个多容器样本）：

```
clip_1.mp4    1920x1080 rot0  ↔  1920x1080 rot0  一致
clip_10.mp4   1920x1080 rot0  ↔  1920x1080 rot0  一致
clip_11.mp4   1920x1080 rot0  ↔  1920x1080 rot0  一致
clip_12.mp4   1920x1080 rot0  ↔  1920x1080 rot0  一致
sample.mov    1920x1080 rot0  ↔  1920x1080 rot0  一致
sample.mkv    1920x1080 rot0  ↔  1920x1080 rot0  一致
sample.avi    1920x1080 rot0  ↔  1920x1080 rot0  一致
sample.webm   1920x1080 rot0  ↔  1920x1080 rot0  一致
覆盖率 8/8（100%）· 一致率 8/8（100%，门槛 99.5%）
```

## 同轮对照（强证据）

| 指标对 | 快路径 | 慢路径 | 倍数 |
|---|---|---|---|
| **单文件媒体探测** | `probe.inprocess` **1.004 ms** | `probe.ffprobe` **130.055 ms** | **129.5×** |
| **端到端扫描 500 个视频** | `e2e.Scan` **6.192 ms** | `e2e.ScanLegacy` **20,430.962 ms** | **3,299.6×** |
| 扩展名判定 100 万次 | `lookup.HashSet` 11.478 ms | `lookup.ArrayIndexOf` 90.405 ms | **7.9×** |
| 目录枚举 1 万文件 | `enum.onePass` 15.431 ms | `enum.twoPass` 21.998 ms | **1.43×** |

### 分配量（为什么「快」必须同时是「分配轻」）

```
mem.allocPerInProcessProbe.bytes = 5109.120   （5,109 字节 / 次探测）
```

单次进程内探测分配约 **5 KB** 托管内存。这个数字重要，因为**快路径若分配重，
1 万文件仍会产生可观 GC 压力，把省下的时间又赔回去**。
5 KB × 10,000 文件 = 约 51 MB 的瞬时分配，对 .NET 的 GC 而言很轻。

作为对照：旧路径每文件要创建 `Process` + `ProcessStartInfo` + 两个 `StringBuilder`
（收 stdout/stderr）+ 若干中间字符串，分配量高出一个量级，且真正的代价是内核态进程创建。

> **本轮没有测到的指标（如实说明）**
> 原目标指标表里列过 `mem.Idle.mb` / `mem.Scanning.mb`。**这两个数字本工具测不了** ——
> 它是控制台程序，不是 WPF 应用，测出来的只是它自己的内存，与「页面常驻对应用内存的影响」
> 无关。方案 A 的 A7 把 4 个页面改成常驻（`Collapsed` 不参与布局渲染，但实例与数据一直在），
> 这项风险目前只有定性判断，**没有数字**。
>
> 要拿到数字只能在真实应用里测（例如启动后读一次 `Process.PrivateMemorySize64`，
> 扫描 1 万素材时再读一次）。建议在真机冒烟测试时顺手采集。

**端到端那一行是本轮改造的结论性证据**：同一批 500 个文件、同一并发度（32）、同一轮采集，
改造前 20.43 秒，改造后 6.19 毫秒。

为什么倍数（3300×）远大于单文件倍数（129×）？因为**旧路径的进程创建无法有效并行**：
500 × 125 ms = 62.5 秒串行，理论上 32 并发应降到 1.95 秒，实测却是 20.43 秒 ——
有效并行度只有约 3×。`CreateProcess` 在 Windows 上会争抢内核对象与句柄表锁，
32 个线程同时起进程时互相排队。所以旧路径不但单次慢，**还吃不满多核**。
消除进程边界同时解决了这两个问题。

## 跨轮对照（弱证据，仅在量级差异 ≥10× 时采信）

| 指标 | 2026-10-15（改造前） | 2026-10-17（改造后） | 倍数 |
|---|---|---|---|
| `startup.ToolLocator.LocateAll` | 274.584 ms | **0.946 ms** | **290×** |
| `log.AppLog.write.5000lines` | 1,507.306 ms | **7.057 ms** | **214×** |
| `log.AppLog.write.perline` | 0.273 ms | **0.001 ms** | 273× |
| `settings.Save` | 29.622 ms | **1.561 ms** | **19.0×** |
| `window.EnumTopLevel.x10records` | 292.660 ms | 15.988 ms | 18.3× ⚠️ |
| `window.EnumTopLevel.once` | 35.817 ms | 1.075 ms | 33.3× ⚠️ |
| `probe.ffprobe.perfile`（兜底路径，未改） | 145.748 ms | 125.113–130.055 ms | 1.1–1.2×（负载差异） |
| `lookup.ArrayIndexOf.1M`（未改） | 43.269 ms | 90.405 ms | 0.5×（负载差异） |
| `enum.twoPass.10k`（未改） | 16.911 ms | 21.998 ms | 0.8×（负载差异） |

⚠️ **窗口枚举这两项要打折看**：两轮枚举到的顶层窗口数不同（13 个 → 6 个），
所以绝对值不完全可比。**确定性的收益是结构性的**：`RebindByRule` 从「每条记录枚举一次」
改成「整体枚举一次」，记录数 N 时是 **N× → 1×**；N=10 时确定性收益就是 **10×**，
与窗口数无关。剩余差异来自当次窗口数较少与缓存状态。

最后三行是**未改动**的指标，它们的波动幅度（0.5×–1.2×）正好标定了本轮采集的噪声水平 ——
这也是为什么上表只采信 ≥10× 的跨轮差异。

## 使用方式

```powershell
# 默认（20 个模板视频，含多容器正确性对照）
dotnet run --project tools\perf-baseline -c Release

# 大样本端到端（推荐用于验收）
dotnet run --project tools\perf-baseline -c Release -- --videos <真实素材目录>
```

建议同一台机器、同一电源模式下对比，并在两次采集之间保持 ffprobe / Python 版本不变。
