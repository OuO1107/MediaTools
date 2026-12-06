using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：按钮与分段控件 —— 样式经 SetResourceReference 挂载，
    // 切主题（整体替换 MergedDictionaries[1]）后引用仍然有效，不需要重建控件。

    public static partial class Fluent
    {
        /// <summary>
        /// 按钮。accent / danger / ghost 三个变体对应轨 A 的 ButtonAccent /
        /// ButtonDanger / ButtonGhost；都不传就是轨 A 的隐式 Button 样式。
        /// 用 SetResourceReference 而不是直接赋 Style —— 这样主题字典整体替换后
        /// 样式引用仍然有效（ARCH 约定：切主题只换 MergedDictionaries[1]）。
        /// </summary>
        public static Button Button(string text, bool accent, bool danger, bool ghost)
        {
            Button button = new Button();
            button.Content = text;
            if (accent) button.SetResourceReference(FrameworkElement.StyleProperty, StyleAccentButton);
            else if (danger) button.SetResourceReference(FrameworkElement.StyleProperty, StyleDangerButton);
            else if (ghost) button.SetResourceReference(FrameworkElement.StyleProperty, StyleGhostButton);
            return button;
        }

        /// <summary>
        /// 分段控件（轨 A 的 Segmented + SegmentItem）。用于「二选一/三选一」这类
        /// 选项少、不需要下拉的场景 —— 原型里的「识别模式」「主题」都是它。
        ///
        /// 为什么不用 ComboBox：下拉把当前值藏起来，用户得点开才知道选了什么；
        /// 分段把所有选项平铺，选中态一目了然，且两个选项时比下拉少一次点击。
        ///
        /// 返回 ListBox 而非自定义控件：轨 A 的 Segmented 样式本身就是
        /// ListBox + 横向 StackPanel 的模板，套上样式即可，不需要额外类型。
        /// 调用方通过 <c>ListBox.SelectedIndex</c> 读写当前值。
        /// </summary>
        public static ListBox SegmentedListBox(string[] items, int selectedIndex)
        {
            ListBox box = new ListBox();
            box.SetResourceReference(FrameworkElement.StyleProperty, StyleSegmented);
            foreach (string item in items) box.Items.Add(item);
            if (selectedIndex >= 0 && selectedIndex < items.Length)
            {
                box.SelectedIndex = selectedIndex;
            }
            else if (items.Length > 0)
            {
                box.SelectedIndex = 0;
            }
            SegmentedIndicator.SetEnable(box, true);
            return box;
        }
    }
}
