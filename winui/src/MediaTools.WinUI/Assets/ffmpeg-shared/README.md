# FFmpeg 进程内运行库

使用 FFmpeg 官方下载页推荐的 Gyan Windows x64 开源 shared 构建，版本固定为 **8.0.1**。不是从第三方闭源应用提取的 DLL。

- FFmpeg 官方入口：https://ffmpeg.org/download.html#build-windows
- 构建站：https://www.gyan.dev/ffmpeg/builds/
- 固定发布包：https://github.com/GyanD/codexffmpeg/releases/download/8.0.1/ffmpeg-8.0.1-full_build-shared.zip
- 下载包实测 SHA-256：`e4a40b46e3a3f3e5f2ed28352bd1fd6c733ae3808a8743682ef7f0d4e20c7d51`
- 文件校验值见同目录 `SHA256SUMS.txt`，是本次下载文件的实测值，非上游签名。

将发布包 `bin` 内的七个 DLL 放在本目录。构建应用或 `Arch8NewArchitectureSelfTest.csproj` 时，会复制到输出目录的 `ffmpeg-shared` 子目录；DLL 仅在本地保存，不提交 Git。

两个 FFmpeg.AutoGen 包均精确固定为 `8.0.0`，对应 avcodec/avformat 62、avutil 60、swscale 9。9.0.1.1 实际要求 63/61/10，不能混用，否则可能造成原生结构布局错误。运行库缺失时抽帧明确失败，不启动外部 ffmpeg/ffprobe。普通视频默认不应用 S-Log LUT；调用 `Extract(..., applySlog: true)` 才启用。

该 full shared 构建遵循发布包内的 GPL 许可及第三方依赖许可；重新分发时应随上游许可与对应源码提供方式一起交付。源码和构建信息见上述 Gyan 发布页及包内文档。
