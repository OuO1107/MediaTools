# MediaTools 原生后端契约 v2

2026-12-30（UTC+8），Windows x64，以本文首次提交冻结。沿用 rust/lut-backend 和 rust_lut_backend.dll。v1 长度单位和响应结构不兼容，先验版本。变更须总控停受影响子单，通知全部在跑子单，记录差异及确认后恢复。

## 调用和所有权

三个通用 Cdecl 导出，另有播放模块的同步写帧扩展。size_t 对应 usize 和 nuint，所有长度均为字节数。

    uint32_t mt_backend_abi_version(void);  // 固定 2
    int32_t mt_backend_execute_json(const uint8_t *request, size_t request_len,
        const uint8_t *binary, size_t binary_len,
        int32_t (*cancel)(void *context), void *context,
        uint8_t **response, size_t *response_len);
    void mt_backend_free_buffer(uint8_t *response, size_t response_len);

2026-12-30 服务层扩展。共享版本、信封、既有三个导出的签名不变。增加的播放专用 Cdecl 导出只在通过 player.* 成功建会话后使用。

    int32_t mt_backend_copy_frame(uint64_t session_id, uint8_t *destination, size_t byte_length);

播放模块在 operations/player 内实现导出。宿主用 NativeBackendHost.CopyPlaybackFrame(ulong sessionId, byte[] destination)。非零会话编号由原生端生成，不能复用已失效编号。调用者独占等长的可写数组，宽×高×4 溢出或尺寸不符、空指针及越过 isize 上限均拒绝。传出当前已交付帧的完整 RGBA，成功 0，参数错误 -1，会话不存在或关闭 -2，无有效帧 -3，内部异常 -4。须防止 panic 跨边界，锁定该会话直至复制完成，不存储调用方指针。关闭必须等在途访问结束。跨次调用只保留原生会话自己的资源，不保留外部缓冲和取消上下文。

服务层操作使用 ingest.*、player.*、settings.*、updates.* 命名空间。同步回调语义沿用下文。私有 payload 与结果字段按模块定义，跨模块共享签名由总控登记后再变更。持久化 JSON 原文如含嵌套 PascalCase、未知字段或高精度整数，作为字符串传递，防止因传输层命名策略或数值转换导致来回不一致。会话、提交等已发生副作用的请求由宿主处理取消前后边界，避免末次状态检查丢失已提交的结果。

2026-12-30 18:40 UTC+8，转码服务新增可选进度入口，旧调用和已派发的四个模块均兼容。format.* 沿用 v2 信封，外部编解码器为 FFmpeg、ffprobe。进度对象含 percent、stageText、usedTranscode。进度委托接收同步借用的 UTF-8 JSON，返回值与取消回调一致。宿主必须复制或反序列化后再返回，回调禁止跨边界抛异常。执行结束前必须等待全部回调完成。

    int32_t mt_backend_execute_progress(const uint8_t *request, size_t request_len,
        const uint8_t *binary, size_t binary_len,
        int32_t (*cancel)(void *context), void *context,
        int32_t (*progress)(void *context, const uint8_t *json, size_t length),
        uint8_t **response, size_t *response_len);

C# 使用 NativeBackendHost.ExecuteWithProgress<TRequest,TResponse,TProgress>(operation, payload, report, getCancellationStatus)。Rust 处理器通过 Cancellation::report(&value) 发送可序列化的进度。取消仅到发布前最后一次检查为止，已成功原子提交的任务由结果中的实际成品状态确认。

2026-12-30 19:13 UTC+8，继续沿用上述可选入口。report 类型为 Action<TProgress>，getCancellationStatus 类型为 Func<int>?，默认 null。ingest.copy.file 和 ingest.verify.file 的进度含 bytes、total，单位为字节，复制按已写入量、核验按源与副本的累计读取量报告。使用普通 Execute 时不产生进度回调。Rust 单测可用 Cancellation::default() 表示无回调。模块内业务命名空间继续使用小写 ASCII 点分名，扩展到 format、resolve、sortplan、sortstate、orient、lutcube、photo、parser、common、tools、automation。预留命名空间只约束注册名，已交付项以实际注册表为准。

同步调用。只读 UTF-8 JSON，无 BOM、尾零。可选二进制输入为连续字节，空段传 null,0。非空指针必须有效，长度不超过 isize::MAX。业务明确每段编码、形状、偏移与长度，校验越界、溢出、浮点有限性。小端，允许非对齐。禁止 JSON 传指针。大输出通过调用方拥有的暂存路径传递，响应只带状态与元数据。Rust 不保留输入、回调或上下文，返回前收齐线程和子进程。调用端在 finally 中将非空响应指针和原长度交回本 DLL 释放一次。

execute 返回 0 表示有响应。-1 输出槽无效，-2 请求指针或长度无效，-3 二进制指针或长度无效，-4 响应序列化失败。处理失败、未知操作、版本错误和捕获的 panic 走 JSON 失败信封。异常不得跨 ABI。

### 实时 LUT 的 CPU 路径

2026-12-30 21:06 UTC+8。服务子单已全部交卷。单点采样与批量重采样沿用 v2 同步只读二进制，宿主固定连续三通道数组直到原生调用返回。lutcube.resampler.sample 与 samplenormalized 用小端 f64，lut.preview.sample 用小端 f32，红色索引最快。后者接收 size、domainMin、domainMax、fused，可传 input 返回 RGB，省略 input 时返回相对恒等表的最大偏离。fused 取运行设备上 .NET Vector3.Lerp 的融合乘加支持状态。原有静图算子插值规则独立。

    int32_t mt_backend_render_lut_rgba(uint8_t *pixels, size_t byte_length,
        const float *values, size_t values_byte_length, uint32_t size,
        const float *domain, float strength, uint32_t flags,
        int32_t (*cancel)(void *context), void *context);

CPU 视频预览专用同步 Cdecl 导出。pixels 是调用方独占的 RGBA 工作副本，长度为非零的 4 的倍数。values 为 size³ 个 RGB 三元组，domain 为最小值和最大值共六个 f32。两个只读输入均与输出分离。strength 取 0 到 1，flags 的位 0 选预乘 BGRA 输出、位 1 选融合乘加。0 成功，1 取消，-1 参数错误，-4 内部错误。失败时宿主丢弃工作副本。所有指针及回调只在同步调用内有效。

## 信封和批次

字段区分大小写，camelCase。请求根为对象，apiVersion 是 u32 常数 2，operation 为小写 ASCII 点分名，payload 为业务对象。批次名采用 领域.动作.batch，单项走只有一个元素的同一批次。

    {"apiVersion":2,"operation":"lut.preview.batch","payload":{"cubeSize":2,"domainMin":[0,0,0],"domainMax":[1,1,1],"maxLongEdge":900,"items":[{"index":0,"inputPath":"D:/in/a.png","originalPngPath":"D:/out/.stage/0.png","previewPngPath":"D:/out/.stage/1.png"}]}}

此例二进制为 2³ × RGB × 4 字节的映射表。批次 payload.items 为非空对象数组，index 为从 0 连续递增的输入位置，路径为调用方校验过的绝对路径，公共参数与只读资源仅传一份。空集合由服务直接返回空结果。operation 私有字段和 data 由各模块定义并在交卷注明。目录枚举等非批量操作可用自有对象结构。

响应仅六个字段，apiVersion 同上，success、cancelled、timedOut 是布尔，error 是字符串或 null。批次 payload 是对象或 null。单项成功响应按私有操作的 TResponse 类型读取，通常也是对象。方向兼容入口 sortplan.orientation.inherited 返回字符串，空串表示允许继承。sorter.onnx.softmax 的 maximumBits 是 f32 的 u32 位模式，二进制输入是小端 f32 数组，响应为等长的 u32 位模式数组，以保留公开方法的非有限浮点语义。以下是某批次两项中第二项损坏的例子。

    {"apiVersion":2,"success":false,"cancelled":false,"timedOut":false,"error":"图片解码失败","payload":{"workerThreads":4,"items":[{"index":0,"ok":true,"cancelled":false,"timedOut":false,"error":null,"data":{"width":120,"height":80}},{"index":1,"ok":false,"cancelled":false,"timedOut":false,"error":"图片解码失败","data":null}]}}

- 已受理批次按输入顺序等长返回。workerThreads 是 Rayon 池规模。每项 index 为输入序号，ok 表示暂存计算成功，成功带 data 对象和 null 错误。失败带非空 error 和 null data。整批成功要求每项 ok 且全局检查通过。全局出错保留已完成的 items。无法受理时 payload 为 null，生产服务为每项填入原因。
- 回调可选，可从多线程并发调用。0 继续，1 用户取消，2 超时，3 回调内部异常。其他状态按内部错误报告。取消置 cancelled，超时置 timedOut，二者互斥。普通错误和内部异常两者均为 false。回调抛错由宿主捕获并保留异常信息，优先作为内部错误报告。批次摘要优先报告全局停止原因，否则报告首个失败。循环、等待子进程和提交前均检查取消。

## 模块接口

C# 公共入口位于 MediaTools.Services.Native，类型由总控提供。公共属性自动转换为 camelCase。传输层、ABI 版本、无效响应异常直接抛出，业务失败返回信封。服务检查 Success、数量、顺序和各项状态。

    public static NativeResponse<TResponse> NativeBackendHost.Execute<TRequest,TResponse>(
        string operation, TRequest payload, byte[]? binaryData = null,
        Func<int>? getCancellationStatus = null) where TResponse : class
    public sealed record NativeResponse<T>(uint ApiVersion, bool Success, bool Cancelled,
        bool TimedOut, string? Error, T? Payload) where T : class
    public sealed record NativeBatch<T>(int WorkerThreads, NativeItem<T>[] Items) where T : class
    public sealed record NativeItem<T>(int Index, bool Ok, bool Cancelled, bool TimedOut,
        string? Error, T? Data) where T : class

批次可调用 NativeBackendHost.Execute<object, NativeBatch<MyData>>(name, new { items }, null, callback)。MyData 为模块记录类型。禁止静默回退。

Rust 在 rust/lut-backend/src/operations/<模块>/mod.rs 注册。父级模块表由总控接线，各模块只维护自己的常量表，名字必须唯一。处理器按值接收 payload，用 serde_json::from_value 解析，错误显式转为 ProcessingError::Failure(String)。

    use crate::{Cancellation, Handler, ProcessingError, batch_response};
    use serde_json::Value;
    pub(crate) const OPERATIONS: &[(&str, Handler)] = &[("domain.action.batch", execute)];
    fn execute(payload: Value, binary: &[u8], cancel: &Cancellation)
        -> Result<Value, ProcessingError>
    // 每项返回 Ok(serde_json::json!({ ... })) 或 Err，按输入顺序 collect，再调用
    batch_response(results: Vec<Result<Value, ProcessingError>>, cancel: &Cancellation)
        -> Result<Value, ProcessingError>

batch_response 生成标准批次 payload，宿主汇总状态。全局未受理才直接返回 Err。ProcessingError 变体为 Cancelled、TimedOut、Failure(String)，支持 String 转入。cancel.check() 返回 Result<(), ProcessingError>。本地视频两路复用 crate::media::run_tool(program: &str, args: &[String], timeout: std::time::Duration, cancel: &Cancellation) -> Result<std::process::Output, ProcessingError>，由总控实现隐藏窗口、并发排空两管、超时取消并回收进程，调用方校验工具和输入来源、构造参数并检查退出码与帧完整性。

- lut 注册 lut.preview.batch。cubeSize 为 2..256，domainMin/Max 为三个 f32，maxLongEdge 为 1..900。二进制为 cubeSize³ 个 RGB 三元组，红色索引最快。data 含 width、height、originalBytes、previewBytes 和 decodeResizeMs、originalEncodeMs、lutApplyMs、previewEncodeMs、elapsedMs。
- sorter 负责 sorter.* 和扫描探测、ONNX 输入帧及编排。thumb 负责 media.* 和 thumbnail.*，包括通用本地视频探测/抽帧与缩略图。两路共用既有 InProcessMediaProbe、FastKeyframeExtractor 的公开契约及上述 Rust 工具入口。image 负责 watermark.*、layout.*、image.*。resolve 负责明文草稿发现、缓存、时间线转换和 XML 输出。

## 发布和回滚

服务先检查隔离根、输入身份、重复目标、覆盖规则、重解析点及工具路径。每次请求建立唯一同卷私有暂存目录。Rust 只接收暂存输出，业务源文件只读。临时帧也受同一生命周期约束。成功时确认输出完整并重新检查取消和目标状态，采用同卷原子改名。明确允许覆盖时先保留可还原旧件，互斥占名失败不得误删外部文件。优先整目录一次发布，多个既有目录采用逐文件原子改名加失败逆序回滚。LUT 整批全成或全部撤回，既有独立任务允许单项提交，已完整提交的项目保留。对外公布的成功结果须已发布，撤回时区分计算成功与未发布，未提交项目不返回成品路径。失败、取消或超时在 finally/RAII 清理自有暂存，遇外部换件或恢复失败保留冲突证据并报告路径，禁止越权清理。
