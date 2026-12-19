# 批单 B 隔离桌面验收

本目录的脚本只在当前 worktree 内创建 obj/bugbatch-b-fixtures 临时数据，并通过 CreateDesktopW 把进程放到命名桌面。脚本禁止 SwitchDesktop，不触碰主人当前输入桌面。

verify_native_pickers.py 的真实选择器验证在 UIA 能读到应用窗口时执行，native-picker-uia.ps1 只对本次启动进程的窗口调用系统控件。资源管理器拖放需要独立输入桌面和物理输入，本脚本不会把模拟文件选择记作资源管理器拖放。

本轮实测记录

- `build-final.log` 是 Release x64 最终构建，0 个警告、0 个错误，退出码 0，产物版本 1.0.65。
- `preflight.json` 记录当前工具进程在 session 0，命名桌面能创建，但系统选择器没有出现。`ui-capture-report.json` 的四个页面主题捕获同样在 `App.MainWindow.begin` 前卡住。
- 因此资源管理器的物理拖放、系统选择器确认和四张实屏截图没有被伪造为通过，代码侧的可见失败提示、窗口句柄绑定与自适应布局通过构建和静态检查。
