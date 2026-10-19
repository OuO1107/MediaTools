using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：卡片 / 统计块 / 间隔条 —— 只组合布局，不定义任何样式。
    // 类型选择的硬约束（决策 A）：
    //   Card / Stat / KeyCap / Row 返回 Border，而轨 A 的 Card / StatCard / HotkeyKey
    //   是 ContentControl（因为要 hover 抬升，RenderTransform 必须写在模板内部）。
    //   ContentControl 的样式套不到 Border 上，所以轨 A 另有一份等规格的 Border 宿主：
    //   CardShell / StatShell / HotkeyKeyShell / HotkeyKeyGhostShell。
    //   同一批令牌、同一套视觉，只是宿主类型不同。

    public static partial class Fluent
    {
        /// <summary>
        /// 卡片：标题（左）+ 副说明（右，贴标题同一行的右端）+ 内容。
        /// 套轨 A 的 CardShell —— hover 抬升 -2px、描边染 34% 强调色。
        /// </summary>
        public static Border Card(string title, string subtitle, UIElement content)
        {
            Border card = new Border();
            ApplyStyle(card, StyleCard);
            // 卡片间距读 Space.CardGap 令牌（2026-10-19）：之前这里是字面值 16，
            // 与 Tokens.xaml 的 16 是「同一个值写两遍」—— 改令牌时这张卡不会跟着变。
            card.Margin = new Thickness(0, 0, 0, TokenDouble("Space.CardGap", 16));

            StackPanel panel = new StackPanel();
            if (!string.IsNullOrEmpty(title) || !string.IsNullOrEmpty(subtitle))
            {
                DockPanel header = new DockPanel();
                header.Margin = new Thickness(0, 0, 0, TokenDouble("Space.4", 4));
                if (!string.IsNullOrEmpty(title)) header.Children.Add(CardTitle(title));
                if (!string.IsNullOrEmpty(subtitle))
                {
                    TextBlock hint = Caption(subtitle);
                    hint.HorizontalAlignment = HorizontalAlignment.Right;
                    DockPanel.SetDock(hint, Dock.Right);
                    header.Children.Add(hint);
                }
                panel.Children.Add(header);
            }
            if (!string.IsNullOrEmpty(title) && content != null)
            {
                panel.Children.Add(Spacer(TokenDouble("Space.12", 12)));
            }
            if (content != null) panel.Children.Add(content);
            card.Child = panel;
            return card;
        }

        /// <summary>
        /// 统计块。
        ///
        /// <b>反射契约（决策 A 的硬约束，勿改）</b>：SorterView 用
        ///   (TextBlock)((StackPanel)card.Child).Children[1]
        /// 取数值 TextBlock 做实时刷新。所以 .Child 必须是 StackPanel，
        /// Children[0] 是标题、Children[1] 必须是那个数值 TextBlock。
        /// </summary>
        public static Border Stat(string label, string value)
        {
            Border card = new Border();
            ApplyStyle(card, StyleStat);

            StackPanel panel = new StackPanel();
            TextBlock key = Text(label, FontSizeCaption, true, false);
            Style keyStyle = LookupStyle(StyleTextStatKey);
            if (keyStyle != null) key.Style = keyStyle;
            panel.Children.Add(key);

            TextBlock number = Text(value, FontSizeDisplay, false, true);
            Style valueStyle = LookupStyle(StyleTextStatValue);
            if (valueStyle != null) number.Style = valueStyle;
            panel.Children.Add(number);

            card.Child = panel;
            return card;
        }

        /// <summary>固定高度间隔。宽度撑满，让 StackPanel 纵向排列时生效。</summary>
        public static UIElement Spacer(double height)
        {
            Border spacer = new Border();
            spacer.Height = height;
            return spacer;
        }
    }
}
