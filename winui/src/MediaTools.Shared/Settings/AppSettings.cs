using System.Runtime.Serialization;

namespace MediaTools.Core.Settings
{
    /// <summary>
    /// 合并后的统一设置。三个模块共用一份 settings.json，
    /// 老板键的窗口记录以原始 JSON 字符串挂在 BossKeyRaw 上（由模块自己序列化），
    /// 这样 Core 不需要反向依赖 Modules。
    /// </summary>
    [DataContract]
    public class AppSettings
    {
        [DataMember] public int SettingsVersion { get; set; }
        [DataMember] public AppearanceOptions Appearance { get; set; }
        [DataMember] public StartupOptions Startup { get; set; }
        [DataMember] public ToolOptions Tools { get; set; }
        [DataMember] public SorterOptions Sorter { get; set; }
        [DataMember] public ResolveOptions Resolve { get; set; }
        [DataMember] public WindowStateSettings WindowState { get; set; }
        [DataMember] public BossKeyGuardOptions BossKeyGuard { get; set; }
        [DataMember] public string BossKeyRaw { get; set; }

        public const int CurrentVersion = 1;

        public AppSettings()
        {
            SettingsVersion = CurrentVersion;
            Appearance = new AppearanceOptions();
            Startup = new StartupOptions();
            Tools = new ToolOptions();
            Sorter = new SorterOptions();
            Resolve = new ResolveOptions();
            WindowState = new WindowStateSettings();
            BossKeyGuard = new BossKeyGuardOptions();
            BossKeyRaw = string.Empty;
        }

        public void EnsureDefaults()
        {
            if (Appearance == null) Appearance = new AppearanceOptions();
            if (Startup == null) Startup = new StartupOptions();
            if (Tools == null) Tools = new ToolOptions();
            if (Sorter == null) Sorter = new SorterOptions();
            if (Sorter.LastManifestPath == null) Sorter.LastManifestPath = string.Empty;
            if (Resolve == null) Resolve = new ResolveOptions();
            if (WindowState == null) WindowState = new WindowStateSettings();
            if (BossKeyGuard == null) BossKeyGuard = new BossKeyGuardOptions();
            if (BossKeyRaw == null) BossKeyRaw = string.Empty;
            if (SettingsVersion < CurrentVersion) SettingsVersion = CurrentVersion;
        }
    }

    /// <summary>
    /// 老板键的三个「退出保护」开关。
    ///
    /// 这三项以前在 BossKeyView 里各建了一个 CheckBox 放进容器就完事 ——
    /// 没有 Click 事件、不读初值、不写任何设置字段，纯装饰（Bug 2）。
    /// 现在它们是真开关：读写本对象、落盘、重启保持。
    ///
    /// 放这里而不是 BossKey 模块内部，是因为 AppSettings 是 Core 的统一设置，
    /// 而 BossKey 模块通过 BossKeyRaw 挂自己的 JSON 串 —— 两者刻意解耦。
    /// </summary>
    [DataContract]
    public class BossKeyGuardOptions
    {
        /// <summary>
        /// 退出时（关窗口 / 托盘退出 / 系统注销 / 进程被杀）自动恢复所有隐藏的窗口。
        /// 默认开：否则一次异常退出就会让用户找不到原来开着的窗口。
        /// </summary>
        [DataMember] public bool RestoreOnExit { get; set; }

        /// <summary>
        /// 隐藏绑定窗口时同时隐藏本程序自己的窗口（含托盘图标）。
        /// 默认关：把「救命工具」自己也藏掉的话，用户按第二次快捷键找不到东西。
        /// </summary>
        [DataMember] public bool HideSelf { get; set; }

        /// <summary>
        /// 隐藏其他程序的托盘图标。
        /// 默认关（DESIGN-SPEC §3.3）：依赖 Explorer 的内部结构，
        /// Win11 24H2 起可能失效，杀软也常误报。主程序已经整体提权，
        /// 所以权限不是问题，稳定性才是。
        /// </summary>
        [DataMember] public bool HideTray { get; set; }

        public BossKeyGuardOptions()
        {
            RestoreOnExit = true;
            HideSelf = false;
            HideTray = false;
        }
    }

    [DataContract]
    public class AppearanceOptions
    {
        /// <summary>System / Light / Dark</summary>
        [DataMember] public string ThemeMode { get; set; }
        [DataMember] public bool FollowAccentColor { get; set; }
        /// <summary>不跟随系统时使用的强调色，#RRGGBB</summary>
        [DataMember] public string CustomAccentColor { get; set; }

        public AppearanceOptions()
        {
            ThemeMode = "System";
            FollowAccentColor = true;
            CustomAccentColor = string.Empty;
        }
    }

    [DataContract]
    public class StartupOptions
    {
        [DataMember] public bool StartWithWindows { get; set; }
        [DataMember] public bool StartMinimized { get; set; }
        /// <summary>点关闭按钮时退到托盘而不是退出</summary>
        [DataMember] public bool MinimizeToTrayOnClose { get; set; }

        public StartupOptions()
        {
            StartWithWindows = false;
            StartMinimized = false;
            MinimizeToTrayOnClose = true;
        }
    }

    [DataContract]
    public class ToolOptions
    {
        /// <summary>留空表示自动探测：PATH → 程序目录 tools\ → 常见安装位置</summary>
        [DataMember] public string PythonPath { get; set; }
        [DataMember] public string FfprobePath { get; set; }
        [DataMember] public string FfmpegPath { get; set; }
        [DataMember] public string MpvPath { get; set; }
        [DataMember] public string ParseVideoPath { get; set; }

        public ToolOptions()
        {
            PythonPath = string.Empty;
            FfprobePath = string.Empty;
            FfmpegPath = string.Empty;
            MpvPath = string.Empty;
            ParseVideoPath = string.Empty;
        }
    }

    [DataContract]
    public class SorterOptions
    {
        [DataMember] public string LastRoot { get; set; }
        [DataMember] public string LastManifestPath { get; set; }
        /// <summary>0 = 快速（元数据），1 = 准确（FFmpeg 抽帧 + ONNX，模型不可用时明确提示并原位待确认）</summary>
        [DataMember] public int OrientationMode { get; set; }
        [DataMember] public bool SortByOrientation { get; set; }
        [DataMember] public bool DryRun { get; set; }
        [DataMember] public bool FixWrongRotation { get; set; }
        [DataMember] public string FfprobePath { get; set; } = string.Empty;
        /// <summary>0 = 自动识别日期文件夹，1 = 整个选中目录一组，2 = 按日期分组</summary>
        [DataMember] public int GroupMode { get; set; }
        [DataMember] public int Workers { get; set; }
        [DataMember] public int AccurateSamples { get; set; }
        [DataMember] public string OnnxModelPath { get; set; } = string.Empty;
        [DataMember] public string FfmpegPath { get; set; } = string.Empty;
        [DataMember] public bool EnableDirectMl { get; set; } = true;
        [DataMember] public bool DeleteOriginalsAfterVerify { get; set; }
        [DataMember] public string HorizontalFolderName { get; set; } = "横版素材";
        [DataMember] public string VerticalFolderName { get; set; } = "竖版素材";

        public SorterOptions()
        {
            LastRoot = string.Empty;
            LastManifestPath = string.Empty;
            OrientationMode = 0;
            GroupMode = 0;
            Workers = 32;
            AccurateSamples = 5;
            DeleteOriginalsAfterVerify = false;
            HorizontalFolderName = "横版素材";
            VerticalFolderName = "竖版素材";
        }
    }

    [DataContract]
    public class WindowStateSettings
    {
        [DataMember] public int Left { get; set; }
        [DataMember] public int Top { get; set; }
        [DataMember] public int Width { get; set; }
        [DataMember] public int Height { get; set; }
        [DataMember] public bool Maximized { get; set; }

        public WindowStateSettings()
        {
            Left = int.MinValue;
            Top = int.MinValue;
            Width = 1180;
            Height = 800;
            Maximized = false;
        }
    }

    [DataContract]
    public class ResolveOptions
    {
        [DataMember] public string DraftRoot { get; set; }
        /// <summary>0 = 音频丢帧 59.94 DF，1 = 音频补偿 NDF</summary>
        [DataMember] public int TimecodeMode { get; set; }
        [DataMember] public string OutputDirectory { get; set; }
        [DataMember] public bool OpenOutputAfterConvert { get; set; }

        public ResolveOptions()
        {
            DraftRoot = string.Empty;
            TimecodeMode = 0;
            OutputDirectory = string.Empty;
            OpenOutputAfterConvert = true;
        }
    }
}
