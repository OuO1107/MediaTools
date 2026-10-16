using System;
using System.Windows;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：轨 A 资源查找与套用 —— 按 Key 从 Application.Resources 取样式 / 模板，
    // 套到控件上，并做挂载自检。原则：样式缺失抛异常，取不到的键由调用方决定回落。

    public static partial class Fluent
    {
        /// <summary>
        /// 系统是否启用了高对比度。高对比度下必须换用 Themes/HighContrast.xaml，
        /// 因为 Light/Dark 里的不透明硬编码色会完全覆盖 WPF 的系统高对比度回退。
        ///
        /// <b>交接点（留给编排者，本批不改 ThemeLoader.cs）</b>：
        ///   ThemeLoader.Attach 需要改为 —— 若 <see cref="HighContrastEnabled"/> 为 true，
        ///   索引 1 挂 Themes/HighContrast.xaml 而不是 Light|Dark.xaml；
        ///   ThemeLoader.SetTheme 也要相应处理：高对比度优先于深浅色，
        ///   即高对比度生效期间 SetTheme 不应把索引 1 换成 Light/Dark。
        ///   ThemeLoader.ApplySystemAccent 同理要跳过 —— 它会往索引 1 写强调色令牌，
        ///   而 HighContrast.xaml 的强调色必须保持系统高亮色，不能被系统强调色覆盖。
        ///
        /// 本属性只做只读探测，不写任何资源；XAML 侧读不到 SystemParameters
        /// （它是 CLR 静态属性，不是依赖属性），所以探测只能由 C# 提供。
        /// </summary>
        public static bool HighContrastEnabled
        {
            get { return SystemParameters.HighContrast; }
        }

        /// <summary>
        /// 兼容性入口 —— 保留只为兼容调用方，现在只做自检。轨 A 已经提供了全部隐式样式
        /// （Button / TextBox / CheckBox / ComboBox / ProgressBar / ScrollBar）与具名样式，
        /// 本方法不再写任何资源 —— 原因见架构约定 13：往 Application.Resources 的本地字典
        /// 写隐式样式会完全盖住 MergedDictionaries，把 XAML 那套变成白做。
        ///
        /// useXamlLayer 保留是为了不改变调用方的语义：调用方（App.OnStartup）传 true
        /// 表示「Themes/*.xaml 已经挂上」。这里做一次自检 —— 万一调用顺序错了
        /// （没先Attach 就 EnsureStyles），这里能立刻发现，而不是等到页面白板一片。
        /// </summary>
        public static void EnsureStyles(bool useXamlLayer = false)
        {
            if (!useXamlLayer)
            {
                // 旧签名允许调用方要求「不挂 XAML 层」。本轮起轨 A 是唯一来源，
                // 没有 XAML 层就没有样式可言，所以这里不再回落到 C# 重建。
                return;
            }

            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || resources.MergedDictionaries.Count == 0)
            {
                throw new InvalidOperationException(
                    "EnsureStyles(true) 必须在 ThemeLoader.Attach() 之后调用：轨 A 的样式字典尚未挂载。");
            }
        }

        /// <summary>按 Key 取轨 A 的具名样式；取不到返回 null（由调用方决定回落）。</summary>
        public static Style LookupStyle(string key)
        {
            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || key == null) return null;
            return resources[key] as Style;
        }

        /// <summary>按 Key 取轨 A 的 DataTemplate（表格单元格模板等）；取不到返回 null。</summary>
        public static DataTemplate LookupDataTemplate(string key)
        {
            ResourceDictionary resources = Application.Current == null ? null : Application.Current.Resources;
            if (resources == null || key == null) return null;
            return resources[key] as DataTemplate;
        }

        /// <summary>从 Application 资源里按 Key 取对象，取不到返回 null（不抛）。</summary>
        private static object LookupResource(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            ResourceDictionary resources = Application.Current != null
                ? Application.Current.Resources
                : null;
            return resources != null ? resources[key] : null;
        }

        /// <summary>套用轨 A 具名样式。样式缺失时抛异常而不是静默返回无样式控件 ——
        /// 视觉走样比启动崩溃更难排查。</summary>
        private static void ApplyStyle(FrameworkElement element, string key)
        {
            Style style = LookupStyle(key);
            if (style == null)
            {
                throw new InvalidOperationException(
                    "轨 A 样式缺失：" + key + "。请确认 ThemeLoader.Attach() 已执行，"
                    + "且 Themes/Layout.xaml / Controls.xaml 里有这个 x:Key。");
            }
            element.Style = style;
        }
    }
}
