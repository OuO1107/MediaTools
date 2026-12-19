# 收卡大文件并行补位基准摘要

- 编译：Release，worktree 内 `BugBatchABackendSelfTest.exe benchmark-ingest`
- 模式：`writethrough`（除非注明 cached）为更接近真实落盘的写穿+随机数据基准；源为 worktree 内 256MiB/32MiB 随机数据
- 说明：本机无可用 CFexpress/SD 母卡夹具，以下为同机源 C（NVMe）→ 目标盘的隔离基准，不等于真卡读卡器验收

## 1/2/4 路对比（8 × 256MiB，共 2 GiB，4MiB 块，writethrough）

| 目标盘 | 路数 | 耗时 ms | 吞吐 MiB/s | 文件间间隙% | maxConcurrent |
| --- | ---: | ---: | ---: | ---: | ---: |
| D: WDC WD40EZAZ HDD | 1 | 14993.6 | 136.59 | 0.11 | 1 |
| D: WDC WD40EZAZ HDD | 2 | 16619.5 | 123.23 | 0.00 | 2 |
| D: WDC WD40EZAZ HDD | 4 | 16880.9 | 121.32 | 0.00 | 4 |
| F: WDC WD80EFAX HDD | 1 | — | 121.62 | 0.09 | 1 |
| F: WDC WD80EFAX HDD | 2 | — | 118.77 | 0.00 | 2 |
| F: WDC WD80EFAX HDD | 4 | — | 102.19 | 0.00 | 4 |
| C: Samsung 970 EVO NVMe | 1 | 5518.1 | 371.14 | 0.51 | 1 |
| C: Samsung 970 EVO NVMe | 2 | — | 433.83 | 0.12 | 2 |
| C: Samsung 970 EVO NVMe | 4 | 3539.4 | 578.63 | 0.01 | 4 |

原始文件：`ingest-bench/bugbatch-a-wt-{d,f,c}-p{1,2,4}-4.json`

## 16MiB 块对比（8 × 256MiB，writethrough）

- D HDD：p1 132.66 / p2 121.47 / p4 120.31 MiB/s → 16MiB 块不如 4MiB 块
- C SSD：p2 728.73、p4 664.23、p4 二次 418.99 MiB/s → 写穿/缓存波动大

原始文件：`ingest-bench/bugbatch-a-wt-*-p*-16*.json`

## 多文件场景（64 × 32MiB，共 2 GiB，4MiB 块，writethrough）

| 目标盘 | 路数 | 耗时 ms | 吞吐 MiB/s | 间隙% |
| --- | ---: | ---: | ---: | ---: |
| D HDD | 1 | 14874 | 137.69 | 1.07 |
| D HDD | 2 | 16884 | 121.30 | 0.26 |
| D HDD | 4 | 17039 | 120.19 | 0.00 |
| C SSD | 1 | 2761 | 741.82 | 9.20 |
| C SSD | 2 | 1797 | 1139.45 | 0.40 |
| C SSD | 4 | 5882 | 348.16 | 0.11 |

原始文件：`ingest-bench/bugbatch-a-many-{d,c}-p{1,2,4}.json`

> 说明：SSD 写穿模式下 p4 结果波动很大（8×256MiB 为 578.63，多文件拍卖为 348.16；缓存模式 p4 多次为 1328–1459 MiB/s，也有 3237–3482 MiB/s 的缓存吞吐）。因此 SSD 结论按 8×256MiB 与缓存回写综合取 4 路；机械盘在两组测试中一致为 1 路最优。本机实测与“2/4 路”预设不同，按“实测选优”执行：HDD 自动 1 路、SSD 自动 4 路、未知盘保守 2 路；显式 1..8 路仍可配置并已被自测覆盖。

## 实现口径

- 小文件（<2MiB，无同名冲突）继续 4 路并发；
- 大文件（>=2MiB，无同名冲突）走动态补位队列：一路完成自动领下一项，`LargeFileParallelism=0` 自动：HDD=1 / SSD=4 / 未知=2，显式 1..8 生效（上限 8）；
- 有同名冲突的项继续顺序执行，保持“先到成功、后者冲突”的确定性；
- 取消、拔卡/换卡中止、暂存文件清理逻辑沿用并已覆盖自测；
- 块大小实测支持 4MiB 默认（机械盘 16MiB 更慢，SSD 写穿波动大）。
