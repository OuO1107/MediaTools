# MediaTools 本机构建版本规则

从 `1.0.1` 起，本工作树中的每次 build/rebuild 必须经 `build_version.py` 执行；每次调用都会先把补丁号加一，保留日志、临时 application manifest 和 `repair-final/build-versions.json` ledger。不通过 helper 直接运行 `dotnet build` 视为不合规。

PowerShell 示例：

```powershell
python tools/perf1216/build_version.py --label "MediaTools Release" --log evidence/mediatools-perf-1216/repair-final/build.log -- dotnet build winui/MediaTools.WinUI.sln -c Release -p:Platform=x64 -m:1 --nologo -v minimal
```

测试流程先用同一 helper 编译测试项目，再用 `dotnet run --no-build --no-restore` 执行，避免隐式第二次构建。收尾的产品 Release build 是该次交付的最终应用版本；完工信须引用该版本。
