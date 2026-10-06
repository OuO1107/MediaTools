using System;
using MediaTools.Core.Settings;
using MediaTools.Modules.BossKey;
using MediaTools.Modules.Resolve;
using MediaTools.Modules.Sorter;

namespace MediaTools.App
{
    /// <summary>
    /// 页面之间共享的运行时上下文。模块只通过它拿服务与设置，
    /// 不直接引用 MainWindow，避免旧仓库里"业务逻辑长在窗口上"的问题。
    /// </summary>
    public class AppContext
    {
        public AppSettings Settings { get; set; }
        public SorterService Sorter { get; set; }
        public DraftDiscoveryService DraftDiscovery { get; set; }
        public ResolveConversionService Resolve { get; set; }
        public BossKeyService BossKey { get; set; }

        /// <summary>统一的保存入口，页面改完设置后调用。</summary>
        public Action Save { get; set; }

        /// <summary>状态栏 / 提示条文字。</summary>
        public Action<string> Notify { get; set; }

        /// <summary>重新探测外部工具（设置页改完路径后调用）。</summary>
        public Action RefreshTools { get; set; }

        public Core.Platform.ToolStatus Python { get; set; }
        public Core.Platform.ToolStatus Ffprobe { get; set; }
        public Core.Platform.ToolStatus Ffmpeg { get; set; }

        public AppContext()
        {
            Settings = new AppSettings();
        }
    }
}
