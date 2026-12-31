# 阶段 3 提验报告

工单 MT-GPUI-FRONTEND-20261231
代码验证基准为分支 OuO1107/gpui-frontend-20261231，提交 7321546
记录日期为 2026-12-31

本报告供王姐复核及 Neon 细审，不代表验收结论。阶段 3 的集成自动化与可用真实测试输入已完成本机验证。

## 交付清单

1. 11 页已注册到主工作树，页面实体与导航覆盖由 shell 集成测试核验。PlaceholderPage 已从主程序移除。
2. 阶段 3a 系统与硬页包括分离 LUT、收卡台、素材整理、老板键。系统层包括单实例、托盘菜单、启动隐藏、关闭到托盘和优雅退出。
3. 阶段 3b 批量页包括概览首页、媒体解析、批量水印、时间线转换。设置页账号管理已接通 ParserAccountModal。
4. 三份子单实际合入提交为 sorter 603e856、ingest 922a643、batch a21bbf0。托盘生命周期与首次页面进入修复在 4732774。导航重入修复和账号弹窗集成回归在 1f2b003。
5. 停点后遗留的 8 个在途文件已由 OuO1107 收口提交为 7321546，涉及排序撤销文件身份检查、精确旋转恢复、测试后端契约和真实 DLL 测试。

## 页面状态

| 页面 | 阶段 | 状态 | 本机验证 |
|---|---|---|---|
| HomePage | 3b | 完成 | home_page 3 项通过 |
| AssetParserPage | 3b | 完成 | asset_parser_page 3 项通过，真实 DPAPI 往返通过 |
| SplitLutPage | 3a | 完成 | phase3a_pages 1 项通过，libmpv/D3D11 实测通过 |
| IngestPage | 3a | 完成 | phase3a_pages 1 项通过，真实 DLL 收卡 3 项通过 |
| SorterPage | 3a | 完成 | phase3a_pages 1 项通过，真实 DLL 排序撤销通过 |
| BossKeyPage | 3a | 完成 | 热键录制、外壳快捷键屏蔽和预设集成测试通过 |
| WatermarkPage | 3b | 完成 | watermark_page 3 项通过，真实双槽 PNG 导出通过 |
| TimelinePage | 3b | 完成 | timeline_page 3 项通过，真实明文工程解析和转换通过 |
| FormatConvertPage | 2 | 完成 | template_pages 工作流回归通过 |
| SettingsPage | 2 + 3b 接线 | 完成 | template_pages 5 项通过，账号弹窗开关集成覆盖在内 |
| PhotoLayoutPage | 2 | 完成 | 导入、画布、撤销导出及键盘焦点回归通过 |

阶段 3 八页浅深色共 17 张截图的原始文件与 isolated-verify.json（采集时间 2026-12-31 15:57）已从 desktop/target/p3-review 原样归档到 phase3/，文件列表和机器记录随包保存，归档文件 SHA-256 与来源逐一相同。阶段 1/2 截图也采用既有报告中的外部检查记录。

## CI 结果

命令为 cargo xtask ci，工作目录为 desktop，使用 Git Bash。cargo test --workspace 的 test profile 首次重编译耗时 6 分 19 秒，命令退出码为 0。

| 检查 | 原始结果 |
|---|---|
| fmt | cargo fmt --all -- --check 通过 |
| clippy | cargo clippy --workspace --all-targets -- -D warnings 通过，0 warning |
| Windows check | cargo check --workspace --target x86_64-pc-windows-msvc 通过 |
| workspace tests | 58 passed，0 failed，13 ignored |
| contract | 20 模块、481 操作、172 个类型化操作，0 缺失 |
| rules | 全部架构规则检查通过 |
| xtask ci | 全部通过 |

workspace 测试包原始计数如下。

| 测试包 | 通过 | 失败 | 忽略 |
|---|---:|---:|---:|
| mt-app 单元测试 | 5 | 0 | 1 |
| asset_parser_page | 3 | 0 | 0 |
| home_page | 3 | 0 | 0 |
| phase3a_pages | 4 | 0 | 0 |
| shell | 3 | 0 | 0 |
| template_pages | 5 | 0 | 0 |
| timeline_page | 3 | 0 | 0 |
| watermark_page | 3 | 0 | 0 |
| mt-backend 单元测试与 ABI | 4 | 0 | 0 |
| mt-contract | 4 | 0 | 0 |
| mt-platform | 2 | 0 | 0 |
| mt-services 单元测试 | 6 | 0 | 0 |
| mt-ui 单元及组件测试 | 13 | 0 | 0 |
| 真实 DLL 测试目标 | 0 | 0 | 12 |

13 个 ignored 是需要外部输入或硬件的测试项。真实 DLL、收卡、排序、水印、时间线和 libmpv 项已按下节分别执行，其中阶段 3 7 项真实 DLL 服务测试与独立 libmpv 测试均通过。mt-app 单元测试中的 libmpv 用例在全量 CI 中显示 ignored，已单独执行。

## 真实自测结果

真实 DLL 服务回归命令如下。输入素材来自 D:/muse/perf-test-lib，所有可写数据位于 desktop/target/phase3-real-tests 或系统临时目录。

MT_BACKEND_DLL='D:/muse/MediaTools-gpui-skeleton/backend/rust_lut_backend.dll' MEDIATOOLS_TEST_ROOT='F:/muse/orca-workspaces/MediaTools-debug/gpui-frontend/desktop/target/phase3-real-tests' cargo test -p mt-services --test real_ingest --test real_batch_pages --test real_sorter -- --ignored --nocapture

原始结果为 real_batch_pages 3 passed、real_ingest 3 passed、real_sorter 1 passed，合计 7 passed、0 failed。

| 用例 | 原始结果摘要 |
|---|---|
| real_parser_dpapi_roundtrip | 保存密文、重建服务回读成功，测试凭据未以明文出现在文件中 |
| real_watermark_two_slots_export_png | 横图与竖图各导出 1 张 PNG，尺寸分别为 1920×1080 和 1080×1920，中心像素命中对应水印槽 |
| real_timeline_discover_parse_and_convert_plain_draft | 105 clips，15000000 us，进度到 100%，生成 3 份 XML |
| real_destination_persists_root_only | 一次性目的地和根目录持久化通过 |
| real_conflict_cancel_and_failed_scan | 冲突保护、取消和失败扫描通过 |
| real_copy_verify_restore_and_repair | 拷贝、校验、损坏副本恢复与二次校验通过，源和目标 SHA256 一致 |
| real_sorter_roundtrip | Extension 与 OrientationFast 各整理 3 项并撤销恢复，OrientationAccurate 6 帧核验、修正 1 项、保留 1 项人工复核并恢复 2 项 |

分离 LUT 视频播放单独执行，使用真实 rust_lut_backend.dll、libmpv、fhd60s.mkv、warm-grade.cube 与 D3D11 GPU。

MT_BACKEND_DLL='D:/muse/MediaTools-gpui-skeleton/backend/rust_lut_backend.dll' MT_MPV_DLL='C:/Users/Administrator/AppData/Local/MediaTools/Dependencies/mpv/2026-12-21-af4a2cd749/libmpv-2.dll' MT_TEST_VIDEO='D:/muse/gpui-gate-probe/fhd60s.mkv' MT_TEST_CUBE='D:/muse/perf-test-lib/_perf/warm-grade.cube' cargo test -p mt-app --lib real_mpv_lut_render_images_play_pause_seek_and_stop -- --ignored --nocapture

原始输出摘要为 D3D11-GPU 1600×900，seq 1..121，收到 120 帧，位置 0..2000 ms，播放耗时 2.019 秒。暂停后定位到 5000 ms，停止状态成立，1 passed、0 failed。

winui-coexist 隔离启动控制器原始日志（采集时间 2026-12-31 16:14）已从 desktop/target/results/winui-coexist-e009ac0606 归档到 phase3/winui-coexist/。controller.jsonl 为 881 字节，app.log 为 0 字节，归档 SHA-256 与来源相同。本轮未重新运行该测试。

## 遗留与未验

### 硬门禁

- 真实双物理显示器之间的跨屏拖动、不同 DPI 切换及显示器插拔未验证。当前环境为单物理屏，按阶段 0/1/2 既有报告仍是正式切换前硬门禁。

### 外围未验与证据边界

- Win11 Snap Layout 悬停层和 Narrator/NVDA 实机朗读未验证，当前测试机为 Windows 10 Pro 19045。
- 主屏物理音画同步、主观播放观感和 BossKeyAgent.exe 的真实提权守护流程未在本轮启动验证。页面自动化、调用链复核及 D3D11 帧链路测试已通过。
- 8 页 17 张截图与 winui-coexist 控制器原始日志现已归档到 docs/gpui-frontend-20261231/phase3/，来源在当时均位于 desktop/target 忽略目录。
- 真实联网解析账号登录、工具下载和加密音乐样例还原属于阶段 4 预览包联调范围，本轮只验证本地 DPAPI 往返和离线业务路径。

本轮自动化和可执行真实测试未发现新的代码级硬伤。上述未验项与证据路径交由王姐和 Neon 独立复核后确定是否影响阶段 3 放行。

## 提验请求

请王姐按阶段 3 清单复核提交和未验边界，并由 Neon 做独立细审。阶段是否通过以两方复核结论为准。
