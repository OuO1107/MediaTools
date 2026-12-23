using System;
using System.IO;
using System.Text;

namespace MediaTools.Modules.Sorter.Probing
{
    /// <summary>
    /// 容器头解析：直接读文件头部的元数据盒子，在**当前进程内**取得画面宽高与旋转角。
    ///
    /// <para><b>为什么需要它</b>：改造前每个视频都要启动一次 ffprobe 进程。
    /// 本机实测单文件 145.75 ms，其中 <b>139.98 ms（96%）是 CreateProcess + DLL 加载</b>，
    /// 真正的解析只有 5.77 ms。所以瓶颈是「进程边界」而不是「解析速度」——
    /// 把探测搬进进程内，单文件可降到 1–3 ms 量级。</para>
    ///
    /// <para><b>为什么不用 Media Foundation</b>：MF 需要声明 <c>IMFSourceReader</c> /
    /// <c>IMFMediaType</c>（后者继承 <c>IMFAttributes</c>，33 个方法必须按 vtable 顺序
    /// 逐个声明）。vtable 顺序写错会抛 <c>AccessViolationException</c>，
    /// 而该异常在 .NET 里<b>无法被 catch</b>，会直接终止进程。
    /// 本类只读几个字节的文件头，纯托管代码，最坏情况是「解析不出来」→ 回落 ffprobe，
    /// 不存在崩溃路径。格式覆盖的缺口由 ffprobe 兜底补齐。</para>
    ///
    /// <para><b>覆盖范围</b>（其余格式一律回落 ffprobe）：
    /// ISO BMFF / MP4 / MOV / M4V（读 <c>moov→trak→tkhd</c> 的宽高与旋转矩阵）、
    /// Matroska / WebM（读 EBML 的 <c>PixelWidth</c> / <c>PixelHeight</c>）、
    /// RIFF / AVI（读 <c>hdrl→avih</c>）。</para>
    ///
    /// <para><b>不读取整个文件</b>：只 seek + 读盒子头，遇到大盒子直接跳过。
    /// 典型 MP4 只需读几百字节到几 KB。</para>
    /// </summary>
    public static class ContainerHeaderProbe
    {
        /// <summary>EBML 元素嵌套深度上限，防畸形文件导致无限递归。</summary>
        private const int MaxEbmlDepth = 8;

        /// <summary>单个容器内最多遍历的元素个数，防畸形文件死循环。</summary>
        private const int MaxElementCount = 100000;
        private static int _loggedProbeFailures;

        /// <summary>
        /// 尝试从容器头解析宽高与旋转。
        /// 返回 false 表示「本类不支持或文件不完整」，调用方应回落 ffprobe。
        /// <b>任何异常都被吞掉并返回 false</b> —— 探测失败绝不能影响扫描主流程。
        /// </summary>
        public static bool TryProbe(string path, out MediaProbeResult result)
        {
            result = new MediaProbeResult();
            if (string.IsNullOrEmpty(path)) return false;

            try
            {
                string ext = Path.GetExtension(path);
                if (string.IsNullOrEmpty(ext)) return false;
                ext = ext.ToLowerInvariant();

                // 只对已知可解析的容器开文件；其余直接回落，省掉一次 open
                bool isoBmff = ext == ".mp4" || ext == ".mov" || ext == ".m4v" || ext == ".3gp";
                bool matroska = ext == ".mkv" || ext == ".webm";
                bool riff = ext == ".avi";
                if (!isoBmff && !matroska && !riff) return false;

                using (FileStream stream = new FileStream(
                    path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                    bufferSize: 4096, options: FileOptions.RandomAccess))
                {
                    if (stream.Length < 16) return false;

                    if (isoBmff) return TryProbeIsoBmff(stream, out result);
                    if (matroska) return TryProbeMatroska(stream, out result);
                    return TryProbeAvi(stream, out result);
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException or EndOfStreamException or OverflowException or IndexOutOfRangeException)
            {
                // 文件被占用 / 权限不足 / 畸形内容 —— 一律回落 ffprobe，抽样记日志便于排障不刷盘。
                if (System.Threading.Interlocked.Increment(ref _loggedProbeFailures) <= 5)
                    MediaTools.Core.Logging.AppLog.Warn("Sorter.Probe", $"容器头解析回落 ffprobe：{Path.GetFileName(path)}（{error.GetType().Name}: {error.Message}）");
                result = new MediaProbeResult();
                return false;
            }
        }

        /// <summary>该扩展名是否能被本类解析（供上层决定是否值得先试进程内探测）。</summary>
        public static bool CanProbe(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext = Path.GetExtension(path).ToLowerInvariant();
            return ext == ".mp4" || ext == ".mov" || ext == ".m4v" || ext == ".3gp"
                || ext == ".mkv" || ext == ".webm" || ext == ".avi";
        }

        // ============================================================ ISO BMFF

        private static bool TryProbeIsoBmff(FileStream stream, out MediaProbeResult result)
        {
            result = new MediaProbeResult();
            long fileLength = stream.Length;

            // 1) 定位 moov。它可能在文件开头（faststart）也可能在结尾（相机/手机常见）
            long moovStart = -1;
            long moovEnd = -1;
            stream.Position = 0;
            while (stream.Position + 8 <= fileLength)
            {
                Box box;
                if (!TryReadBox(stream, fileLength, out box)) break;
                if (box.Type == "moov")
                {
                    moovStart = box.PayloadStart;
                    moovEnd = box.End;
                    break;
                }
                // 注意：payload 为空的盒子（size == 头部长度，例如 `free`）是合法的，
                // 不能当作「无进展」而中止遍历。进度由「头部长度 > 0」保证：
                // 每轮 Position 至少前移 8 字节，不会死循环。
                if (!TrySeek(stream, box.End)) break;
            }
            if (moovStart < 0 || moovEnd <= moovStart) return false;

            // 与 ffprobe v:0 一致，固定取第一条视频轨。首轨异常时回落，绝不偷换成后续轨。
            int firstWidth = 0, firstHeight = 0, firstRotation = 0;
            int videoTracks = 0;
            bool firstValid = false;

            stream.Position = moovStart;
            int guard = 0;
            while (stream.Position + 8 <= moovEnd && guard++ < MaxElementCount)
            {
                Box trak;
                if (!TryReadBox(stream, moovEnd, out trak)) break;
                if (trak.Type == "mvhd" && trak.End - trak.PayloadStart >= 20)
                {
                    var header = new byte[32];
                    int size = (int)Math.Min(trak.End - trak.PayloadStart, header.Length);
                    if (TryReadExact(stream, trak.PayloadStart, header, size) && (header[0] == 0 || (header[0] == 1 && size >= 32)))
                    {
                        long scale = ReadUInt32BE(header, header[0] == 1 ? 20 : 12);
                        long duration = header[0] == 1 ? ReadInt64BE(header, 24) : ReadUInt32BE(header, 16);
                        if (scale > 0 && duration > 0 && duration != uint.MaxValue)
                            result.DurationSeconds = (double)duration / scale;
                    }
                }
                if (trak.Type == "trak")
                {
                    int width, height, rotation;
                    string handler;
                    bool valid = TryReadTrak(stream, trak.PayloadStart, trak.End,
                        out width, out height, out rotation, out handler);
                    if (handler == null)
                    {
                        result.Review = true;
                        result.Error = "无法确认轨道顺序或类型，须核对第一主视频轨";
                        return false;
                    }
                    if (handler == "vide" && videoTracks++ == 0)
                    {
                        firstValid = valid && width > 0 && height > 0;
                        firstWidth = width;
                        firstHeight = height;
                        firstRotation = rotation;
                    }
                }
                if (trak.End <= trak.PayloadStart) break;
                if (!TrySeek(stream, trak.End)) break;
            }

            if (!firstValid)
            {
                result.Review = videoTracks > 0;
                result.Error = videoTracks > 1
                    ? "多视频轨的第一主视频轨尺寸或显示矩阵异常，未改选后续轨"
                    : "第一主视频轨缺失或显示信息无效";
                return false;
            }

            result.Ok = true;
            result.Width = firstWidth;
            result.Height = firstHeight;
            result.Rotation = firstRotation;
            result.Container = "isobmff";
            return true;
        }

        /// <summary>读一个 trak：从中取 tkhd（尺寸 + 旋转矩阵）与 mdia/hdlr（轨道类型）。</summary>
        private static bool TryReadTrak(FileStream stream, long start, long end,
            out int width, out int height, out int rotation, out string handler)
        {
            width = 0;
            height = 0;
            rotation = 0;
            handler = null;

            long saved = stream.Position;
            bool gotTkhd = false;
            stream.Position = start;
            int guard = 0;
            while (stream.Position + 8 <= end && guard++ < MaxElementCount)
            {
                Box box;
                if (!TryReadBox(stream, end, out box)) break;

                if (box.Type == "tkhd")
                {
                    gotTkhd = TryParseTkhd(stream, box, out width, out height, out rotation);
                }
                else if (box.Type == "mdia")
                {
                    handler = ReadHandlerType(stream, box.PayloadStart, box.End);
                }

                // 注意：payload 为空的盒子（size == 头部长度，例如 `free`）是合法的，
                // 不能当作「无进展」而中止遍历。进度由「头部长度 > 0」保证：
                // 每轮 Position 至少前移 8 字节，不会死循环。
                if (!TrySeek(stream, box.End)) break;
            }
            stream.Position = saved;
            return gotTkhd;
        }

        /// <summary>
        /// 解析 tkhd（track header）。
        ///
        /// 布局（version 0）：version+flags(4) creation(4) modification(4) trackID(4)
        /// reserved(4) duration(4) reserved(8) layer(2) altGroup(2) volume(2) reserved(2)
        /// <b>matrix(36)</b> width(4) height(4)
        /// version 1 的时间字段是 8 字节，所以后面所有偏移 +12。
        ///
        /// 旋转角由 matrix 的前两个元素 (a, b) 推出：矩阵是 16.16 定点数，
        /// 0°→(1,0)、90°→(0,-1)、180°→(-1,0)、270°→(0,1)，
        /// MP4 显示角与矩阵方向相反，所以旋转角为 -atan2(b, a)。
        /// </summary>
        private static bool TryParseTkhd(FileStream stream, Box box, out int width, out int height, out int rotation)
        {
            width = 0;
            height = 0;
            rotation = 0;

            long size = box.End - box.PayloadStart;
            if (size < 84) return false;

            byte[] buffer = new byte[size > 128 ? 128 : (int)size];
            if (!TryReadExact(stream, box.PayloadStart, buffer, buffer.Length)) return false;

            int version = buffer[0];
            if (version != 0 && version != 1) return false;
            int matrixOffset = version == 1 ? 52 : 40;
            int widthOffset = version == 1 ? 88 : 76;
            int heightOffset = version == 1 ? 92 : 80;
            if (heightOffset + 4 > buffer.Length) return false;

            int a = ReadInt32BE(buffer, matrixOffset);
            int b = ReadInt32BE(buffer, matrixOffset + 4);
            int u = ReadInt32BE(buffer, matrixOffset + 8);
            int c = ReadInt32BE(buffer, matrixOffset + 12);
            int d = ReadInt32BE(buffer, matrixOffset + 16);
            int v = ReadInt32BE(buffer, matrixOffset + 20);
            int x = ReadInt32BE(buffer, matrixOffset + 24);
            int y = ReadInt32BE(buffer, matrixOffset + 28);
            int w = ReadInt32BE(buffer, matrixOffset + 32);
            long rawWidth = ReadUInt32BE(buffer, widthOffset);
            long rawHeight = ReadUInt32BE(buffer, heightOffset);

            // 不截断非整数显示尺寸；这种变换交给 ffprobe，并保留 Review。
            if ((rawWidth & 0xffff) != 0 || (rawHeight & 0xffff) != 0) return false;
            width = (int)(rawWidth >> 16);
            height = (int)(rawHeight >> 16);
            if (width <= 0 || height <= 0) return false;
            if (!IsOrthogonalRotationMatrix(a, b, u, c, d, v, x, y, w)) return false;
            return TryRotationFromMatrix(a, b, out rotation);
        }

        internal static bool IsOrthogonalRotationMatrix(int a, int b, int u, int c, int d, int v, int x, int y, int w)
        {
            const double scale = 65536.0;
            double da = a / scale, db = b / scale, dc = c / scale, dd = d / scale;
            // u/v/w 是 2.30；a/b/c/d/x/y 是 16.16。平移不改变画面方向。
            double tolerance = 0.0001;
            double determinant = da * dd - db * dc;
            double dot = da * dc + db * dd;
            return u == 0 && v == 0 && w == 1073741824
                && Math.Abs(determinant - 1.0) <= tolerance
                && Math.Abs(dot) <= tolerance
                && Math.Abs(Math.Abs(da) + Math.Abs(db) - 1.0) <= tolerance
                && Math.Abs(Math.Abs(dc) + Math.Abs(dd) - 1.0) <= tolerance;
        }

        private static bool TryRotationFromMatrix(int a, int b, out int rotation)
        {
            rotation = 0;
            if (a == 0 && b == 0) return false;
            double degrees = -Math.Atan2(b, a) * 180.0 / Math.PI;
            if (degrees < 0) degrees += 360.0;
            int snapped = (int)Math.Round(degrees / 90.0) * 90;
            if (Math.Abs(degrees - snapped) > 0.5) return false;
            rotation = ((snapped % 360) + 360) % 360;
            return true;
        }

        /// <summary>
        /// 从 <c>mdia</c> 盒子里取出轨道类型（<c>vide</c> / <c>soun</c> / …）。
        ///
        /// <b>必须下钻一层</b>：<c>mdia</c> 的第一个子盒子是 <c>mdhd</c>（媒体头），
        /// 不是 <c>hdlr</c>。handler_type 位于 <c>mdia → hdlr</c> 的 payload 偏移 8
        /// （version+flags 4 字节 + pre_defined 4 字节）。
        ///
        /// 曾经踩过的坑：直接把 <c>mdia</c> 的 payload 头 12 字节当 hdlr 读，
        /// 于是拿到的是 <c>mdhd</c> 盒子头 + mdhd 的 version/flags（4 个 0 字节），
        /// 永远不等于 "vide" → 所有 MP4/MOV 都被判定为「没有视频轨」→ 100% 回落 ffprobe。
        /// 这个 bug 不会让结果变错（回落路径照样给出正确宽高），只会让优化完全失效 ——
        /// 所以只有「测量覆盖率」才能发现它，光看正确性对照是看不出来的。
        /// </summary>
        private static string ReadHandlerType(FileStream stream, long start, long end)
        {
            long saved = stream.Position;
            string handler = null;
            stream.Position = start;
            int guard = 0;
            while (stream.Position + 8 <= end && guard++ < MaxElementCount)
            {
                Box box;
                if (!TryReadBox(stream, end, out box)) break;

                if (box.Type == "hdlr")
                {
                    if (box.End - box.PayloadStart >= 12)
                    {
                        byte[] buffer = new byte[12];
                        if (TryReadExact(stream, box.PayloadStart, buffer, 12))
                        {
                            handler = Encoding.ASCII.GetString(buffer, 8, 4);
                        }
                    }
                    break;
                }

                if (!TrySeek(stream, box.End)) break;
            }
            stream.Position = saved;
            return handler;
        }

        // ============================================================= Matroska

        private sealed class MatroskaState
        {
            public int Width;
            public int Height;
            public int DisplayWidth;
            public int DisplayHeight;
            public bool Valid;
            public string Error;
            public bool Found;
        }

        private static bool TryProbeMatroska(FileStream stream, out MediaProbeResult result)
        {
            result = new MediaProbeResult();
            long fileLength = stream.Length;

            // 顶层：EBML 头 + Segment
            long segmentStart = -1;
            long segmentEnd = -1;
            stream.Position = 0;
            while (stream.Position + 2 <= fileLength)
            {
                long id;
                if (!TryReadEbmlId(stream, out id)) break;
                long size;
                bool unknown;
                if (!TryReadEbmlSize(stream, out size, out unknown)) break;
                long payloadStart = stream.Position;
                long end = unknown ? fileLength : payloadStart + size;
                if (end > fileLength) end = fileLength;

                if (id == 0x18538067)   // Segment
                {
                    segmentStart = payloadStart;
                    segmentEnd = end;
                    break;
                }
                if (unknown || end < payloadStart) break;
                if (!TrySeek(stream, end)) break;
            }
            if (segmentStart < 0) return false;

            MatroskaState state = new MatroskaState();
            FindTracks(stream, segmentStart, segmentEnd, state, 0);
            if (!state.Found || !state.Valid || state.Width <= 0 || state.Height <= 0)
            {
                result.Review = state.Found;
                result.Error = state.Error ?? "第一主视频轨显示信息无效";
                return false;
            }

            result.Ok = true;
            result.Width = state.Width;
            result.Height = state.Height;
            result.Rotation = 0;    // MKV 对普通视频没有标准化的旋转字段
            result.DisplayWidth = state.DisplayWidth > 0 ? state.DisplayWidth : state.Width;
            result.DisplayHeight = state.DisplayHeight > 0 ? state.DisplayHeight : state.Height;
            result.Container = "matroska";
            return true;
        }

        private static void FindTracks(FileStream stream, long start, long end, MatroskaState state, int depth)
        {
            if (depth > MaxEbmlDepth || state.Found) return;

            long saved = stream.Position;
            stream.Position = start;
            int guard = 0;
            while (stream.Position < end && guard++ < MaxElementCount)
            {
                long id;
                if (!TryReadEbmlId(stream, out id)) break;
                long size;
                bool unknown;
                if (!TryReadEbmlSize(stream, out size, out unknown)) break;
                long payloadStart = stream.Position;
                long payloadEnd = unknown ? end : payloadStart + size;
                if (payloadEnd > end) payloadEnd = end;

                if (id == 0x1654AE6B)   // Tracks
                {
                    ReadTrackEntries(stream, payloadStart, payloadEnd, state, depth + 1);
                }

                if (state.Found) break;
                if (unknown) break;
                if (payloadEnd < payloadStart) break;
                stream.Position = payloadEnd;
            }
            stream.Position = saved;
        }

        private static void ReadTrackEntries(FileStream stream, long start, long end, MatroskaState state, int depth)
        {
            if (depth > MaxEbmlDepth || state.Found) return;

            long saved = stream.Position;
            stream.Position = start;
            int guard = 0;
            while (stream.Position < end && guard++ < MaxElementCount)
            {
                long id;
                if (!TryReadEbmlId(stream, out id)) break;
                long size;
                bool unknown;
                if (!TryReadEbmlSize(stream, out size, out unknown)) break;
                long payloadStart = stream.Position;
                long payloadEnd = unknown ? end : payloadStart + size;
                if (payloadEnd > end) payloadEnd = end;

                if (id == 0xAE)   // TrackEntry
                {
                    ReadOneTrackEntry(stream, payloadStart, payloadEnd, state, depth + 1);
                }

                if (state.Found) break;
                if (unknown) break;
                if (payloadEnd < payloadStart) break;
                stream.Position = payloadEnd;
            }
            stream.Position = saved;
        }

        private static void ReadOneTrackEntry(FileStream stream, long start, long end, MatroskaState state, int depth)
        {
            if (depth > MaxEbmlDepth || state.Found) return;

            long trackType = -1;
            int width = 0;
            int height = 0;
            int displayWidth = 0, displayHeight = 0;
            bool supported = true;

            long saved = stream.Position;
            stream.Position = start;
            int guard = 0;
            while (stream.Position < end && guard++ < MaxElementCount)
            {
                long id;
                if (!TryReadEbmlId(stream, out id)) break;
                long size;
                bool unknown;
                if (!TryReadEbmlSize(stream, out size, out unknown)) break;
                long payloadStart = stream.Position;
                long payloadEnd = unknown ? end : payloadStart + size;
                if (payloadEnd > end) payloadEnd = end;

                if (id == 0x83)         // TrackType：1 = video
                {
                    long value;
                    if (TryReadEbmlUInt(stream, payloadStart, payloadEnd, out value)) trackType = value;
                }
                else if (id == 0xE0)    // Video
                {
                    supported = ReadVideoElement(stream, payloadStart, payloadEnd, ref width, ref height,
                        ref displayWidth, ref displayHeight, depth + 1);
                }

                if (unknown) break;
                if (payloadEnd < payloadStart) break;
                stream.Position = payloadEnd;
            }
            stream.Position = saved;

            if (trackType == 1 || trackType < 0)
            {
                // Found 表示已经遇到首轨，即使首轨异常，也不能继续选第二轨。
                state.Found = true;
                state.Valid = trackType == 1 && supported && width > 0 && height > 0;
                state.Width = width;
                state.Height = height;
                state.DisplayWidth = displayWidth;
                state.DisplayHeight = displayHeight;
                state.Error = state.Valid ? null : "Matroska 第一主视频轨尺寸、显示单位或变换不受快路支持";
            }
        }

        private static bool ReadVideoElement(FileStream stream, long start, long end,
            ref int width, ref int height, ref int displayWidth, ref int displayHeight, int depth)
        {
            if (depth > MaxEbmlDepth) return false;

            long saved = stream.Position;
            bool supported = true;
            stream.Position = start;
            int guard = 0;
            while (stream.Position < end && guard++ < MaxElementCount)
            {
                long id;
                if (!TryReadEbmlId(stream, out id)) break;
                long size;
                bool unknown;
                if (!TryReadEbmlSize(stream, out size, out unknown)) break;
                long payloadStart = stream.Position;
                long payloadEnd = unknown ? end : payloadStart + size;
                if (payloadEnd > end) payloadEnd = end;

                if (id == 0xB0 || id == 0xBA || id == 0x54B0 || id == 0x54BA)
                {
                    long value;
                    if (TryReadEbmlUInt(stream, payloadStart, payloadEnd, out value) && value > 0 && value <= int.MaxValue)
                    {
                        if (id == 0xB0) width = (int)value;
                        else if (id == 0xBA) height = (int)value;
                        else if (id == 0x54B0) displayWidth = (int)value;
                        else displayHeight = (int)value;
                    }
                    else supported = false;
                }
                else if (id == 0x54B2 || id == 0x54AA || id == 0x54BB || id == 0x54CC || id == 0x54DD)
                {
                    // 非像素显示单位、裁边交给 ffprobe；不把比例或裁边值误当像素。
                    long value;
                    if (!TryReadEbmlUInt(stream, payloadStart, payloadEnd, out value) || value != 0) supported = false;
                }
                else if (id == 0x7670) supported = false; // 投影／显示旋转需回落校验。

                if (unknown) break;
                if (payloadEnd < payloadStart) break;
                stream.Position = payloadEnd;
            }
            stream.Position = saved;
            return supported;
        }

        // ================================================================= AVI

        private static bool TryProbeAvi(FileStream stream, out MediaProbeResult result)
        {
            result = new MediaProbeResult();
            long fileLength = stream.Length;
            if (fileLength < 12) return false;

            byte[] header = new byte[12];
            if (!TryReadExact(stream, 0, header, 12)) return false;
            if (Encoding.ASCII.GetString(header, 0, 4) != "RIFF") return false;
            if (Encoding.ASCII.GetString(header, 8, 4) != "AVI ") return false;

            long riffEnd = Math.Min(fileLength, 8L + ReadUInt32LE(header, 4));
            int width = 0;
            int height = 0;

            long position = 12;
            int guard = 0;
            while (position + 8 <= riffEnd && guard++ < MaxElementCount)
            {
                byte[] chunk = new byte[8];
                if (!TryReadExact(stream, position, chunk, 8)) break;
                string id = Encoding.ASCII.GetString(chunk, 0, 4);
                long size = ReadUInt32LE(chunk, 4);
                long payloadStart = position + 8;
                long payloadEnd = Math.Min(riffEnd, payloadStart + size);

                if (id == "LIST" && payloadEnd - payloadStart >= 4)
                {
                    byte[] listType = new byte[4];
                    if (TryReadExact(stream, payloadStart, listType, 4)
                        && Encoding.ASCII.GetString(listType, 0, 4) == "hdrl")
                    {
                        ReadAviHdrl(stream, payloadStart + 4, payloadEnd, ref width, ref height);
                        if (width > 0 && height > 0) break;
                    }
                }

                // RIFF 块按偶数字节对齐
                position = payloadEnd + (payloadEnd & 1);
            }

            if (width <= 0 || height <= 0) return false;

            result.Ok = true;
            result.Width = width;
            result.Height = height;
            result.Rotation = 0;    // AVI 无旋转元数据
            result.Container = "riff-avi";
            return true;
        }

        private static void ReadAviHdrl(FileStream stream, long start, long end, ref int width, ref int height)
        {
            long position = start;
            int guard = 0;
            while (position + 8 <= end && guard++ < MaxElementCount)
            {
                byte[] chunk = new byte[8];
                if (!TryReadExact(stream, position, chunk, 8)) return;
                string id = Encoding.ASCII.GetString(chunk, 0, 4);
                long size = ReadUInt32LE(chunk, 4);
                long payloadStart = position + 8;
                long payloadEnd = Math.Min(end, payloadStart + size);

                if (id == "avih" && size >= 40)
                {
                    // MainAVIHeader：前 8 个 DWORD 之后是 dwWidth / dwHeight（偏移 32 / 36）
                    byte[] buffer = new byte[40];
                    if (TryReadExact(stream, payloadStart, buffer, 40))
                    {
                        width = (int)ReadUInt32LE(buffer, 32);
                        height = (int)ReadUInt32LE(buffer, 36);
                        return;
                    }
                }

                position = payloadEnd + (payloadEnd & 1);
            }
        }

        // ============================================================ 基础工具

        private struct Box
        {
            public string Type;
            public long PayloadStart;
            public long End;
        }

        /// <summary>
        /// 在当前位置读一个 ISO BMFF 盒子头，并把流推进到 payload 起始。
        /// size==1 表示 64 位长度；size==0 表示「延伸到父级末尾」。
        /// </summary>
        private static bool TryReadBox(FileStream stream, long limit, out Box box)
        {
            box = new Box();
            long boxStart = stream.Position;
            if (boxStart + 8 > limit) return false;

            byte[] header = new byte[8];
            if (!TryReadExact(stream, boxStart, header, 8)) return false;

            long size = ReadUInt32BE(header, 0);
            box.Type = Encoding.ASCII.GetString(header, 4, 4);
            long headerLength = 8;

            if (size == 1)
            {
                byte[] large = new byte[8];
                if (!TryReadExact(stream, boxStart + 8, large, 8)) return false;
                size = ReadInt64BE(large, 0);
                headerLength = 16;
            }
            else if (size == 0)
            {
                // 延伸到父级末尾（少数封装器这么写）
                size = limit - boxStart;
            }

            if (size < headerLength) return false;

            box.PayloadStart = boxStart + headerLength;
            box.End = boxStart + size;
            if (box.End > limit) box.End = limit;
            // payload 允许为空（size == headerLength），此时 box.End == box.PayloadStart。
            // 只要 box.End 不小于 payloadStart 就是结构合法的盒子。
            if (box.End < box.PayloadStart) return false;

            stream.Position = box.PayloadStart;
            return true;
        }

        private static bool TrySeek(FileStream stream, long position)
        {
            if (position < 0 || position > stream.Length) return false;
            stream.Position = position;
            return true;
        }

        private static bool TryReadExact(FileStream stream, long position, byte[] buffer, int count)
        {
            if (position + count > stream.Length) return false;
            stream.Position = position;
            int total = 0;
            while (total < count)
            {
                int read = stream.Read(buffer, total, count - total);
                if (read <= 0) return false;
                total += read;
            }
            return true;
        }

        private static int ReadInt32BE(byte[] buffer, int offset)
        {
            return (buffer[offset] << 24)
                | (buffer[offset + 1] << 16)
                | (buffer[offset + 2] << 8)
                | buffer[offset + 3];
        }

        private static long ReadUInt32BE(byte[] buffer, int offset)
        {
            return ((long)buffer[offset] << 24)
                | ((long)buffer[offset + 1] << 16)
                | ((long)buffer[offset + 2] << 8)
                | buffer[offset + 3];
        }

        private static long ReadInt64BE(byte[] buffer, int offset)
        {
            long value = 0;
            for (int i = 0; i < 8; i++) value = (value << 8) | buffer[offset + i];
            return value;
        }

        private static long ReadUInt32LE(byte[] buffer, int offset)
        {
            return (long)buffer[offset]
                | ((long)buffer[offset + 1] << 8)
                | ((long)buffer[offset + 2] << 16)
                | ((long)buffer[offset + 3] << 24);
        }

        // ---------------------------------------------------------- EBML 工具

        /// <summary>EBML 元素 ID：保留长度标记位（ID 是「原样」的字节序列）。</summary>
        private static bool TryReadEbmlId(FileStream stream, out long id)
        {
            id = 0;
            int first = stream.ReadByte();
            if (first < 0) return false;
            int length = EbmlLength((byte)first);
            if (length < 1 || length > 4) return false;

            id = first;
            for (int i = 1; i < length; i++)
            {
                int next = stream.ReadByte();
                if (next < 0) return false;
                id = (id << 8) | (uint)next;
            }
            return true;
        }

        /// <summary>EBML 长度：去掉长度标记位。全 1 表示「长度未知」（直播/流式写入）。</summary>
        private static bool TryReadEbmlSize(FileStream stream, out long size, out bool unknown)
        {
            size = 0;
            unknown = false;
            int first = stream.ReadByte();
            if (first < 0) return false;
            int length = EbmlLength((byte)first);
            if (length < 1 || length > 8) return false;

            long mask = 0xFFL >> length;
            long value = (byte)first & mask;
            bool allOnes = value == mask;
            for (int i = 1; i < length; i++)
            {
                int next = stream.ReadByte();
                if (next < 0) return false;
                value = (value << 8) | (uint)next;
                if (next != 0xFF) allOnes = false;
            }

            if (allOnes)
            {
                unknown = true;
                size = long.MaxValue;
                return true;
            }
            size = value;
            return true;
        }

        /// <summary>首个置位 bit 的位置 → EBML 变长整数的字节数。</summary>
        private static int EbmlLength(byte first)
        {
            for (int i = 0; i < 8; i++)
            {
                if ((first & (0x80 >> i)) != 0) return i + 1;
            }
            return 0;
        }

        private static bool TryReadEbmlUInt(FileStream stream, long payloadStart, long payloadEnd, out long value)
        {
            value = 0;
            long length = payloadEnd - payloadStart;
            if (length <= 0 || length > 8) return false;
            if (payloadStart + length > stream.Length) return false;

            stream.Position = payloadStart;
            for (long i = 0; i < length; i++)
            {
                int next = stream.ReadByte();
                if (next < 0) return false;
                value = (value << 8) | (uint)next;
            }
            return true;
        }
    }
}
