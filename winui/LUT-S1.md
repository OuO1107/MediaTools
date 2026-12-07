# 分离 LUT · 第一段

任务：`mediatools-lut-s1-1207`。只增加 WinUI 工具，旧 WPF 宿主与四个既有 Python 脚本不改。

## 页面约定

Operate 模式。继承素材工作台现行 WinUI 导航、系统字体、主题资源与 24/16/8 间距。不引入全局主题、网络服务或视频依赖。

- 先选择并校验 `.cube`，再选择静态参考图片。没有图片也可以导出 LUT。
- 四模式依次为只保留颜色、只保留光影、原 LUT 效果、颜色 + 光影重组。
- 颜色、光影为 0–200%，保守保护为 0–100%；默认 100 / 100 / 0，S-Log 保守默认关闭。
- 参数改变后合并更新预览；原始图片与当前模式并排比较，窄窗口改成上下排列。原始素材不修改。
- 预览以原版 RGB、最长边 900、LANCZOS 和三线性采样处理。不是视频、色彩管理或 HDR 监看器。
- 导出当前模式使用文件保存选择器；导出全部使用目录选择器。同名输出保留，明确报错，不静默覆盖输入或既有文件。
- 选择、处理、错误、取消、未加载和依赖缺失都有文字反馈；键盘与读屏使用原生控件。

## 运行与分发

沿用 `AppPaths.FindScript`、`ToolLocator`、`ExternalProcessRunner.RunStreaming` 与 `PROGRESS:` / `JSON:` 行协议。脚本为 `scripts/lut_split_pipeline.py`，通过 `MediaTools.Services.csproj` 显式分发与链接服务源码。

使用设置里指定的 Python；未指定则沿用现有工具查找。需 Python 3.10+、NumPy 与 Pillow。不在应用里自动下载、安装或修改 Python。依赖缺失时显示解释器位置与安装提示，用户可在设置的外部工具组修正路径。

## 导出编码与收尾结果

2026-12-07 已批准将 `.cube` 导出由 ASCII 改为 UTF-8，仅修正中文模式名的编码失败；TITLE 格式、公式、DOMAIN 与 6 位小数保持不变。

已用真实 CLI 对 `golden/input.cube` 导出四份文件（C100 / L100 / P0，S-Log 关闭），逐值比较金标，TITLE 除外：color / light 最大差 `1e-6`，original / rebuild 最大差 `0`，全部通过。证据：`evidence-mediatools-lut-s1-1207/continuation-1207/real-cli-20261207T121102589065Z/result.json`。

真实 `LutSplitService` → Python 导出四份非空 `.cube` 并返回成功；同名冲突保护、静态预览与取消冒烟通过。12 件批准的基线 WinUI 工程闭包文件原样纳入本分支，不代表已在 Windows 上完成全量构建或原生 UI 验收。

## 验证边界

本段要求四份金标逐值误差不超过 `1e-6`，另验 protect / S-Log / DOMAIN / 预览像素与原版的一致性。C# 与 XAML 做源码、事件绑定及可用 SDK 范围内的静态检查。

Linux VM 不运行 WinUI，也不跑全量构建。文件选择器、图片显示、明暗/高对比主题、缩放与窄窗口的原生结果，由王姐在办公室电脑真构建后验收。原生回归需包含：改动滑杆后立即切页，再返回时自动重建预览；生成预览时切页取消，再返回可恢复。静态检查不等于原生 XAML 编译或实机通过。
