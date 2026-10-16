using System;
using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    /// <summary>
    /// 轨 A（Themes/*.xaml）的薄适配层。<b>本类不再定义任何样式</b>。
    ///
    /// 改造前这里有 595 行，用 FrameworkElementFactory 在 C# 里把卡片 / 按钮 /
    /// 开关 / 输入框 / 列表的样式重建了一遍，与 Themes/*.xaml 构成两套并行的真相。
    /// 现在样式只有 XAML 一个来源，本类只做三件事：
    ///   1. 把 C# 构造出来的元素挂上轨 A 的具名样式（按 Key 查 Application.Resources）；
    ///   2. 组合布局（标题 + 内容 的卡片骨架、图标 + 文案 + 按钮 的提示条）；
    ///   3. 供四个 View 复用的文本 / 按钮 / 分隔线等小构件。
    ///
    /// 所有颜色与尺寸都来自 {DynamicResource} 令牌，切主题自动刷新，本类不含色值。
    ///
    /// 本类已拆为 partial 分部，让控件工厂 / 常量表 / 资源查找各自独立演化，
    /// 调用点 Fluent.XXX 零改动：
    ///   StyleKeys.cs       样式 Key 常量表（按类别分区）
    ///   FluentResources.cs 资源查找与挂载自检（EnsureStyles / Lookup* / ApplyStyle）
    ///   FluentText.cs      文本构件        FluentCard.cs   卡片 / 统计块 / 间隔条
    ///   FluentRow.cs       设置行 / 提示条 FluentButton.cs 按钮 / 分段控件
    ///   FluentPill.cs      徽标 / 键帽     FluentIcon.cs   矢量图标
    ///   FluentToast.cs     轻提示          FluentTokens.cs 令牌读取
    /// </summary>
    public static partial class Fluent
    {
        // ---------------------------------------------------------------- 尺寸常量
        // 这三个常量是轨 A 圆角三档的镜像，仅供调用方做非样式用途的几何计算
        // （例如按圆角推算裁剪区域）。样式本身一律走 {DynamicResource Radius.*}。

        public const double RadiusControl = 4;
        public const double RadiusCard = 8;
        public const double RadiusLayer = 12;

        // ---------------------------------------------------------------- 轨道 A 便捷套用

        /// <summary>给已有元素套轨 A 的具名样式（供 View 内部按需使用）。</summary>
        public static void Style(FrameworkElement element, string styleKey)
        {
            ApplyStyle(element, styleKey);
        }

        /// <summary>
        /// 给 GridView 挂轨 A 的表头容器样式。
        ///
        /// 单独开一个方法是因为 GridView 继承 ListViewBase 而不是 FrameworkElement：
        /// 既没有 Style 属性（不能走 <see cref="Style"/>），
        /// 也接受不了任何 FrameworkElement 属性（实测 MC4005）。
        /// 它唯一能接的样式入口就是 ColumnHeaderContainerStyle。
        /// </summary>
        public static void StyleGridView(GridView view, string headerStyleKey)
        {
            Style style = LookupStyle(headerStyleKey);
            if (style == null)
            {
                throw new InvalidOperationException(
                    "轨 A 样式缺失：" + headerStyleKey + "。请确认 Themes/Controls.xaml 里有这个 x:Key。");
            }
            view.ColumnHeaderContainerStyle = style;
        }
    }
}
