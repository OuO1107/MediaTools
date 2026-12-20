# 干净窗口独立复核

验证日期：2026-12-20（Asia/Shanghai）

复核范围为当前 refactor/module-split-165 工作树。Review、构建、自测与 Session 1 验证在独立上下文执行；构建与 1.0.65 产品文件身份核过一致。

## 构建和拼版模块自测

Release x64 命令如下。

    dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal

2026-12-20 14:31:45 至 14:32:10，退出码 0，0 warning、0 error。DLL 与 apphost 均为 FileVersion 1.0.65.0、ProductVersion 1.0.65+888489d67c7cd1bd184c93856304620d4ea20905。DLL SHA256 3B3367F9838C4C3C577A89C300C5EF114A057251F796A82C5BEB5232241256FC，与主构建日志一致。apphost 是另一文件，因此 SHA256 为 59512C56DE2760BAAEC55D8441F6BDF1D90D63E24021E8D06BF0A3503581EE8D。

独立模块测试命令如下。

    dotnet run --project winui/tests/PhotoLayoutModuleSelfTest.csproj -c Release -- evidence/module-split/clean-window/module-selftest-fixture

退出码 0，30 PASS，0 FAIL。覆盖四种布局边界计算、活动组、照片顺序和撤销/重做、状态读写、外部 workspace tile 拒绝、PNG 超限转 JPG、导出回滚以及真正等待异步异常的故障边界。测试日志见 module-selftest-20261220-independent.log。

## Session 1 故障隔离

实际命令如下。

    python evidence/module-split/verify-desktop.py --exe winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe --out evidence/module-split/clean-window/fault-20261220-1436-independent

命令于 14:37:55 开始，14:38:00 完成，退出码 0。worker PID 55068 位于 Session 1，应用 PID 30760 位于 Session 1 的独立命名桌面，应用退出码 0。fault-result.txt 为 PASS_PHOTO_LAYOUT_FAULT。提示截图与导航首页截图均为 1748×1188，内容不同；应用日志中出现 PHOTO_LAYOUT_FAULT_PROBE。launcher.json、日志和两张截图都保存在该输出目录。

## Session 1 四模式回放

实际命令如下。

    python evidence/module-split/verify-desktop.py --replay-four-modes --exe winui/src/MediaTools.WinUI/bin/x64/Release/net10.0-windows10.0.26100.0/win-x64/MediaTools.WinUI.exe --out evidence/module-split/clean-window/replay-20261220-1440-independent --timeout 360

命令于 14:39:35 开始，14:39:56 完成，退出码 0。worker PID 18684 位于 Session 1，应用 PID 37856 位于 Session 1 的独立命名桌面，应用退出码 0。verify.log 以 PASS_PHOTOLAYOUT_UI 结束。

横拼导出两张（1200×84、1200×619），竖拼两张（1200×7514、1200×5749），网格两张（1200×1200、1200×1200），等高行两张（1200×805、1200×2633）。原有桌面 verifier 对八张 JPG 的逐格色样与成品尺寸均逐张通过。应用日志的 Explorer suppression marker 为 1，Explorer 启动记录为 0，FATAL 为 0。导出目录内恰有 拼版01.jpg 至 拼版08.jpg。主屏没有 Explorer 副作用。

## 静态边界与全量自测状态

[static-review.md](static-review.md) 为单独 code review 记录。新照片拼版 Services 模块对 WinUI Page、XAML 控件和 PhotoLayoutPage 的 grep 结果为 0；Services、Windows、WinUI 引用方向符合项目依赖。三个 tile 修改接口现在拒绝其他 workspace 的 tile 并在修改前返回 false，单测覆盖拒绝路径。

全量测试入口先后经过脚本修正。早期 RunId 1–6 暴露了目录、相对路径、退出码、隔离根层级和工具硬链接问题，原始日志均保留。最终 RunId module-split-final-20261220-7 使用短隔离根、真实工具副本和 FAIL 行优先分类，13 个 tracked 项目串行运行。11 项 PASS，LutSplitRework 的既有源码断言 FAIL；WatermarkWic、BugBatch 和无正式 runner 的 standalone .cs 按范围跳过。StudioOverhaul 94 项 PASS。完整命令、逐项退出和计数见 evidence/module-split/full-selftest-final-command.log 与 evidence/module-split/.runs/module-split-final-20261220-7/summary.txt。测试入口全绿条件未达到，报告保留该失败与跳过项。

基线对原样 IngestVerify 代码的隔离运行包含 257 assertions、7 个失败用例，主人点名的两项也在该失败集内。基线摘要和 raw logs 见上一级 baseline-888489d.md 与 .baseline-quick。

真实鼠标在整理页和拼版页的拖入/换序、忙时拖入提示、Ctrl 滚轮缩放仍未真机验证。代码未触碰这四项输入逻辑，也未将桌面坐标回放等同于真机拖放。
