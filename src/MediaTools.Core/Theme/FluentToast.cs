using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：轻提示（Toast）—— ContentControl + 横向 StackPanel（图标 + 文案），
    // 返回的元素需要挂到覆盖整个窗口的浮层容器（MainWindow.ToastLayer 就是）。

    public static partial class Fluent
    {
        /// <summary>
        /// 轻提示（轨 A 的 Toast 样式）。返回的元素需要挂到一个浮层容器里，
        /// 容器建议是覆盖整个窗口的 Grid（MainWindow.ToastLayer 就是）。
        /// 3.2s 后自动淡出并自行移除，调用方只管 Show。
        /// </summary>
        public static ContentControl Toast(string message)
        {
            ContentControl toast = new ContentControl();
            ApplyStyle(toast, StyleToast);

            StackPanel panel = new StackPanel();
            panel.Orientation = Orientation.Horizontal;
            panel.Children.Add(Icon("Geo.Icon.Check", StyleIcon));
            panel.Children.Add(Text(message, FontSizeSmall, false, false));
            toast.Content = panel;
            return toast;
        }
    }
}
