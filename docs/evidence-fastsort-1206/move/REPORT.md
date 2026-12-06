# 极速整理：移动版交卷

2026-12-06，Asia/Shanghai；任务 tid-xc-fastsort-1206。

**200倍通过。办公室新准备的独立618文件夹具，完整整理254.62ms（0.25462秒）；原版1151370.1221ms，实测提速4521.91549倍。**

分支 `Dylan-1107/fastsort-1206`；生产提交 `e93fed0d43067130cd70b698055cd05a907c4a24`，已正常推送既有origin。未合并主线。

## 正式结果

| 版本 | 完整Run耗时 | 对最终版的倍数 |
|---|---:|---:|
| 原WinUI，d345166，w32 | 1151370.1221ms（19分11.37秒） | 4521.91549倍 |
| 办公室原WPF，w32 | 1074327.7438ms（17分54.33秒） | 4219.33762倍 |
| 上轮复制版，b7d31ed，w32 | 449324.09ms（7分29.32秒） | 1764.68498倍 |
| 本轮最终顺序移动版，仍传Workers32 | **254.62ms** | 1 |

200倍门槛为5756.8506105ms，最终实测低于门槛。文件动作194.0ms，结果/报告46.7ms，余下为扫描、建目录等；所有阶段均包含在完整Run计时内。

原始证据：`office-results/measurements/move-final-all618-w32/timing.json`；计算与输入对照：`measurement-summary.json`，可重跑 `Summarize-Move.ps1`。旧版原始计时仍保存在上一级 `office-results/measurements/`，没有用参考File.Copy小程序冒充旧版。

## 输入、条件与最终归属

- 实测主机LLWBGEAOOTCLROJ（ssh office），D盘机械盘；原素材目录只读。
- 固定618个物理文件，共21,969,559,816字节。其中媒体480（270照片/RAW、210视频物理文件），其余138为XML及旧记录/锁。原输入含已有分类副本，不能称618张独立照片。
- 最终夹具由原始固定清单重新完整复制准备，独立目录 `D:\muse\MediaTools-fastsort-1206\measurements\move-final-all618-w32`，未复用恢复后的调优夹具。与基线逐项比较来源路径及声明长度，全部一致，不回读媒体做内容校验。
- GroupMode1、OrientationMode0、Workers32、DeleteOriginalsAfterVerify=false，与原正式对照相同。新版移动实现顺序提交文件动作，Workers不再用于移动并发。
- 准备不计时，未清系统缓存，不能称冷盘成绩；直接调用真实SorterService.Run，计时含扫描、移动、记录、CSV，不含UI启动。单次完整实测，不能据此承诺所有设备均有同一倍数。
- 结果：480次rename，跨卷复制0，失败0，源路径媒体剩余0，最终媒体480，原位附件138，额外原素材目录0，临时件0，残留副本0。媒体没有多留一份。
- 进程读数据0字节，写476706字节（结果记录和报告等），没有复制21GB媒体内容。
- 新位置记录480条Archive动作、480个唯一目标。这里沿用只读位置协议的Archive类型表示源路径转到最终路径；每项唯一归属为分类目标，旧Copied字段只作为兼容完成位。

旧版“分类副本＋原件归置”最终保留两份；本轮按主人授权改变为最终一份。因此这里如实比较的是获准语义变化后的完整任务耗时。

## 做了什么

- 同卷直接调用无复制、无覆盖标志的MoveFileExW；只有系统错误17（不同设备）才进入复制临时件、无覆盖发布、删源流程。权限、占用等错误直接逐项报告。
- 跨卷删源失败会撤回本轮新建目标；撤回若也失败，报告保留副本及源/目标两处路径，不假报完成。失败继续写逐文件结果与CSV。
- 不再额外生成原素材副本。收卡从卡到电脑的CopyOneAsync完全未改。
- 按后缀的无探测、无方向、无SHA/长度/内容核查继续保持；新批不撤销，旧批历史撤销代码及旧清单格式未改。
- 本轮只改三个已授权生产文件：SorterService.cs、SortManifestSession.cs、IngestBatchProcessor.cs（后者仅注释）。相对d345166的累计生产修改仍恰好落在派单五文件内。范围证据：`source-scope.json`。

## 调优经过

首轮独立夹具w32重命名10187.9137ms（约113倍），没有冒称达标。将这套完整夹具逐项逆向rename恢复后，w1为241.3095ms，w4为4188.0481ms；少并发明显更快，故去掉移动动作的Parallel.For，改为顺序提交。恢复夹具为热目录调优数据，不拿来充当正式验收。最终另备完整独立夹具得到254.62ms。

所有数据包括未达标首轮及恢复过程均保留：`measurement-summary.csv`、`office-results/measurements/move-initial-w32/`、`move-restored-w1/`、`move-restored-w4/`、`move-restores.json`。首轮对应程序集另留在办公室 `move-initial-assemblies/`。

## 构建与实际验证

- 使用项目原命令：`dotnet build winui\MediaTools.WinUI.sln -c Debug -p:Platform=x64 --nologo -v:minimal`，未改构建配置。
- 本机最终构建：**0警告0错误，9.75秒**，`build-local-final.txt`。
- 办公室最终构建：**0警告0错误，19.68秒**，`office-final-build.txt`；五份生产源码hash全部相同，见 `office-results/move-final-source-comparison.json`。
- 真实服务8组46项断言通过：`validation-final-result.json`。覆盖只按后缀、同卷文件ID不变、唯一归属、白名单、冲突/占用/缺失/取消、收卡原件不动、自动/手动位置投影与重开、附件原位、新批无撤销、历史复制及复制加归置两种撤销。
- 跨设备7项检查通过：`cross-device-final.json`。使用项目内本地路径→SMB共享，真实得到错误17并走CopyDelete；验证成功删源、同名不覆盖、只读源删不掉时撤回、占用报错、无临时残留。不是两块物理磁盘的吞吐测试，未修改共享配置。
- 本机最终真实WinUI窗口PID37804，标题“素材工作台”，响应正常，服务程序集与最终本机构建一致，留运行；证据 `ui-final-state.json`。本轮无界面布局修改；618批次由真实服务调用计时。

验证工具在仓库根分析器设置下链接既有WinUI文件，会报既有CA/IDE警告；原始日志保留，没有关闭分析器或改配置掩盖。上面0/0指用户要求的真实WinUI解决方案构建。

调试期间C#验证宿主访问SMB被拒，改用已有权限的PowerShell7宿主调用同一个真实方法后完成7项检查，没有扩大共享权限。一次历史撤销小夹具未通过（当时断言没有输出具体撤销原因，不能确定该次根因；失败结果保留在validation-second-result.json）。原基线另有清单File.Replace失败记录，见上层HANDOFF；本轮未改历史实现，最终两种历史撤销均实跑通过。更新办公室时曾碰到准备工具DLL被占用，读回确认五源码完整、工具未损后直接验证hash并重建；没有盲重跑或覆盖计时。

## 边界与交付

新结果只在收尾写一次，不是逐动作事务或撤销日志。进程/系统在动作中被强杀时，不能自动补出尚未落盘的位置记录；文件以实际目录为准。旧整理页授权范围外的横竖/准确/旧删除选项文案仍在，新移动服务不执行这些旧策略。

办公室最终构建产物在 `D:\muse\MediaTools-fastsort-1206\move\winui\src\MediaTools.WinUI\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\`。没有擅自替换其他安装目录或合并主线。

R2完工信在报告落盘、提交推送后发送；本轮回执见 `letter-final-receipt.txt`，实时状态见 `status.json`。上轮失败信及旧报告保留作为历史。

还没合并
