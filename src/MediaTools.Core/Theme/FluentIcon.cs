using System;
using System.Windows;
using System.Windows.Media;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：矢量图标工厂 —— 按 Key 取 Icons.xaml 的几何资源，
    // 套轨 A 的外观样式；几何与主题无关，切主题只换 Stroke 颜色，不需要重建。

    public static partial class Fluent
    {
        /// <summary>
        /// 矢量图标。geometryKey 传 Themes/Icons.xaml 里的 x:Key（如 "Geo.Icon.Sorter"）。
        ///
        /// 用法：<c>Fluent.Icon("Geo.Icon.Sorter", Fluent.StyleIconNav)</c>。
        /// 几何资源与主题无关（纯 PathGeometry，不含颜色），
        /// 所以切主题时图标不需要重建，只有 Stroke 会跟着 DynamicResource 变。
        ///
        /// 返回类型写 System.Windows.Shapes.Path 全名：这个文件所在工程引用了
        /// System.IO，写裸 Path 会命中 System.IO.Path 而报 CS0246。
        /// </summary>
        public static System.Windows.Shapes.Path Icon(string geometryKey, string styleKey)
        {
            System.Windows.Shapes.Path path = new System.Windows.Shapes.Path();
            Style style = LookupStyle(styleKey);
            if (style != null) path.Style = style;

            Geometry geometry = LookupResource(geometryKey) as Geometry;
            if (geometry == null)
            {
                throw new InvalidOperationException(
                    "图标几何缺失：" + geometryKey + "。请确认 Themes/Icons.xaml 里有这个 x:Key。");
            }
            path.Data = geometry;
            return path;
        }
    }
}
