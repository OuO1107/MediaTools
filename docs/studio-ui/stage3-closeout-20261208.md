# 阶段 3 收口留档

日期：2026-12-08，最终复验时间 15:30（Asia/Shanghai）。工作分支：`feat/studio-ui-refactor`。

收卡台与素材整理页按 `docs/studio-ui/index.html` 收口。保留现有 SorterService、CardIngestService，未改旧 WPF、主线及其他并行施工页面。

## 改动

- 收卡台绿色保护胶囊改为右侧紧凑布局；目录说明采用 11px 单行省略；后缀占位符完整；开始收卡按钮贴面板底部。
- 素材整理页补全两栏网格、308px 侧栏、自定义圆环模式卡和分段器、轻量高级设置、五分类计数、4px 占比条、2px 进度槽、38px 状态栏。
- Win2D 空态采用 32px 网格和 56px 上传图标块；画布可调用真实目录选择器。分组图形与标签分行，分类颜色与图例一致，完成后清除运行中文案。
- 加入可移除设备监听、项目后缀安全路径、阶段 3 控件与动效，以及独立五桶映射/归一化测试。
- 新增可复用回归入口 `tools/verify_studio_phase3.py`，UI 取证入口 `tools/verify_studio_phase3_ui.py`，按名称定位虚拟屏工具 `tools/studio_virtual_display.py`。

## 真实能力边界

服务当前按扩展名整理，不识别视频横竖方；未识别视频投影到待确认。未实现的旋转功能保持禁用。收卡核验的 Skipped 真实展示，不冒充 SHA-256 通过。五桶形态与占比归一化由独立自测覆盖，不把合成数据塞进生产结果。

真实整理夹具含两个日期目录、四个扩展名样本，仅用于验证真实文件动作与 UI 映射，非有效媒体内容。服务实测识别图片/RAW 3 项、待确认 1 项，横竖方均为 0。计数仅代表识别数量，不代表复制成功数量。

## 验证与证据

构建使用现有命令：`dotnet build winui/MediaTools.WinUI.sln --configuration Debug -p:Platform=x64 --verbosity minimal -m:1`。最终构建实测 0 警告、0 错误，输出存于 `.git/studio-phase3/build-final.log`。

回归入口：`python -X utf8 -B tools/verify_studio_phase3.py`。包括主题键、资源引用、Studio shell 静态检查、undo all、原 C2 验收、BossKeyAutoControllerSelfTest、SorterPageSupportSelfTest、TimelinePageSupportSelfTest、StudioShellSelfTest、UpdateServiceSelfTest、Stage3IngestSelfTest、Win2DProjectionSelfTest。总日志 `.git/studio-phase3/regressions-final.log` 指向对应时间戳目录，最新全量回归目录为 `.git/studio-phase3/regressions-20261208-145749/`，逐项结果在其中 `results.json`，全部退出码为 0。设计检测结果在 `.git/studio-phase3/design-detector.json`。

最终五张截图均位于 `.git/studio-phase3/ui-final/`：

- `dark-1180-ingest.png`
- `light-1180-ingest.png`
- `dark-1180-sorter-empty.png`
- `light-1180-sorter-empty.png`
- `dark-1180-sorter-grouped.png`

取证使用 Cua Driver，显示器按 WMI 友好名称 `VDD by MTT` 动态定位，驱动 `Virtual Display Driver` 对应设备 `ROOT\DISPLAY\0002`，不依赖会变化的 DISPLAY 编号。工作区 `[-2560, 0, 0, 1528]`，150% 缩放；窗口完全位于虚拟屏内。显示器、窗口矩形与操控方式记录在 `ui-final/virtual-display.json`。双主题页面面包屑断言记录在 `matrix-results.json`，人工检查五图的布局与文字。最终矩阵补拍时间为 15:12–15:14，分组复验为 15:27–15:29。分组图为保持真实错误提示可读，采用 1180 DIP 宽、较高窗口截图，尺寸与坐标记录在 `grouped-results.json`。批准的最小化启动与无激活恢复证据在 `launch-placement-final.json`，前台窗口校验未变化，后续操作全部由 Cua Driver 完成，测试实例已用 Cua 关闭。

历史 c2 改写已还原，指定测试杂项仅移入 `.git/studio-phase3/archived-workspace/`，不提交测试产物。

## 已知限制

全局日志目录存在执行身份相关的权限限制：早期及最后一次经协调员批准的 Shell 最小化启动均返回拒绝访问，页面如实显示 CSV 留存错误；未修改全局权限。此前 Cua 启动的实跑能生成报告与完整日志，但最终 Cua 后台启动返回 background_unavailable，故按批准例外启动。最终分组截图保留这一真实错误，不宣称全局日志已完整保存；夹具目录中的服务原始逐文件 CSV 已生成，4 项移动成功。实跑保留服务的异常提示，不改造或伪造成功结果。像素风格以网页为参考，能力文案保留真实服务边界，不能宣称视频方向识别已实现。

提交与推送结果由交卷附带完整提交哈希和远端一致性输出。本阶段不合并主线。不发信、不群播报。
