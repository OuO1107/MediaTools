// 只保留 System：本文件仅定义 WindowSnapshot 与 MediaPauseResult，
// 用到的 IntPtr / string / int / bool 全部来自 System 命名空间。
// 改造前这里是约 30 行从类文件整块复制来的 using（其中 20+ 行未使用）。
using System;

namespace MediaTools.Modules.BossKey
{
    /// <summary>
    /// 某个顶层窗口的快照。
    ///
    /// <b>成员必须是属性，不能用字段</b>（历史 bug）：
    /// 原本这七项都是 <c>public string Title;</c> 这样的<b>公有字段</b>，
    /// 而 WPF 的绑定引擎（ListBox 的 DisplayMemberPath、ItemTemplate 里的
    /// <c>{Binding Title}</c>）<b>只走属性反射，不读字段</b> ——
    /// 路径解析失败会静默回退到 <c>ToString()</c>，于是绑定列表里每一行
    /// 显示的都是 "MediaTools.Modules.BossKey.WindowSnapshot"，
    /// 浅色主题下与卡片底色几乎同色，看起来就是「一条灰带，什么都没有」。
    ///
    /// 改成 auto 属性后行为不变（赋值点、读取点完全兼容），
    /// 但 WPF 绑定能正常解析。加 ToString() 只是兜底，
    /// 防止还有别处漏了绑定时不至于又变成一行类型名。
    /// </summary>
    public class WindowSnapshot
    {
        public IntPtr Hwnd { get; set; }
        public string Title { get; set; }
        public string ProcessName { get; set; }
        public int ProcessId { get; set; }
        public string ProcessPath { get; set; }
        public string ClassName { get; set; }
        public string Status { get; set; }

        /// <summary>兜底显示文本。正常路径下 WPF 走属性绑定，不会用到这里。</summary>
        public override string ToString()
        {
            return string.IsNullOrEmpty(Title) ? "(无标题)" : Title;
        }
    }

    public class MediaPauseResult
    {
        public bool Success;
        public int Targets;

        public void AddAttempt(bool sent)
        {
            Targets++;
            Success = Success || sent;
        }

        public void Add(MediaPauseResult other)
        {
            if (other == null)
            {
                return;
            }
            Targets += other.Targets;
            Success = Success || other.Success;
        }
    }

}
