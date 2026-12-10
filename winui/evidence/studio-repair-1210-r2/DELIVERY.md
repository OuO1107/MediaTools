# Studio 净机修复第 2 轮 · 交付/交接（2026-12-10）

- 任务：`studio-repair-1210-r2`（短名 `Studio修C`）
- 分支：`feat/studio-ui-refactor`；功能提交 `27f5053`，已推 origin；未合主线、未删分支。
- 当前状态：阻塞 C **未修复**；按主人 2026-12-10 拍板，本线从 group/deepseek 切到
  **group/gpt**，本会话交接给新会话续工。详细交接见 `HANDOVER.md`。

## 一、结论

- MTQA 五轮对照全部空白（内容区非白 **2.72%**）：Mica/SystemBackdrop、噪点层、Acrylic、
  自定义标题栏、首显 cloak、动效/投影、托盘均已排除。
- 当前 `131055` 包移除了剩余的 `ThemeShadow` + `BrushTransition`；开发 VM 正常（**63.99%**），
  **MTQA 尚未复验**。
- 开发 VM 已装 MTQA 同批 2026-12 补丁（KB5135566/KB5135565/KB5137299），但 `dwmcore.dll`
  仍是 **9278**，MTQA 是 **9949**；更新后用 1024×720 默认窗口仍正常（64.0–64.01%），
  **开发侧复现不出空白**。

## 二、五轮 MTQA 实测

| 轮 | 包 | 改动 | MTQA 内容区非白 | 结论 |
| --- | --- | --- | --- | --- |
| 1 | 101707 | 去 Mica/SystemBackdrop | 2.72% | 排除 |
| 2 | 105836 | 去噪点层 12 瓦片 | 2.72%，图 sha256 相同 | 排除 |
| 3 | 112427 | Acrylic→实色 + 窗口状态 | 2.72%；visible=True/cloaked=0 | 排除 |
| 4 | 114623 | safe-mode 四变体（titlebar/cloak/motion/全关） | 四个全 2.72% | 排除 |
| 5 | 131055 | 去 ThemeShadow/BrushTransition | 未验；开发 VM 63.99% | 待王姐 MTQA |

## 三、两台 VM 差异（详见 HANDOVER.md）

- `dwmcore.dll`：开发 9278 vs MTQA **9949**（dcomp/d3d11/dxgi 均 9818）。
- 透明效果：开发 0 vs MTQA 1。
- WAR：开发 1.6/1.8(8000.731.1532.0)/2.5.1/2.7.2；MTQA 1.7/1.8(8000.994.2142.0)/2.5.1/2.7.2。
- 硬件：2 vCPU/4 GB vs 4 vCPU/8 GB。
- 应用设置：开发有 `settings.json`（测试生成），MTQA 没有；开发已删 settings 做默认窗口测试，仍正常。
- HotFix：开发本轮补了 KB5135566/KB5135565/KB5137299，MTQA 同批；dwmcore 仍未对齐 9949。

## 四、本轮包与验证

- 包：`dist/studio-clean-20261210-131055`，**772 文件 / 574,631,776 B**；
  `safe-mode.ini` 无开关（只留注释）；旧包 074446/101707/105836/112427/114623 均保留。
- 构建：Release Rebuild **0 警告 0 错误**（`build-r2-decorators-off.log`）；
  出包门禁全过（`package-r2-decorators-off.log`）。
- 开发 VM：`Studio.CompositionDecorators.disabled` + `first-frame`，内容区 **63.99%**；
  证据 `vm/guest-evidence/run-131055/`。
- 更新后 VM：`run-112427-postupdate` 64.01%、`run-131055` 63.99%，均正常；本地复现失败。

## 五、交接下一步

1. 新会话用 **group/gpt**，先让王姐复验 `131055`。
2. 若 131055 正常：ThemeShadow / BrushTransition 是触发点，分开做最终单变量并保留修复。
3. 若仍空白：做应用壳层 XAML 二分（最小 Grid/TextBlock → SplitView/Frame/主题字典/样式），
   同时确认 MTQA 的 `dwmcore 9949` 来源；不要直接替换系统 DLL，不要未经确认降级 SDK。
4. 全程不碰 MTQA/base 快照、不合主线、不删分支、不覆盖旧包。

完整数据、证据路径、脚本和约束见 `HANDOVER.md`。

## 六、发信

- 本单 R2 交接信：已发，`letters/20261210T051642Z-zcode-home-Studio-C.txt`（HTTP 200）。
