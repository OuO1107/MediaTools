# parse-video 本地解析引擎

上游项目：[wujunwei928/parse-video](https://github.com/wujunwei928/parse-video)（MIT License）。

- 基线提交：`00e8e11`（嵌入版本 `0.0.2-00e8e11`）
- 目标文件：`winui/src/MediaTools.WinUI/Assets/Tools/parse-video.exe`
- 运行落点：构建与发布时复制到应用目录 `tools\parse-video.exe`，也可在「设置 → 外部工具」中单独下载、更新或手动指定目录。
- 校验清单见同目录 `SHA256SUMS.txt`；可执行文件本身不进 Git 仓库。

如需本地从上游源码重新编译，可运行仓库根目录脚本：

```powershell
./tools/build_parse_video.ps1
```
