using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：文本构件 —— 通用文本块 + 套 Text.* 具名样式的标题 / 说明 / 等宽文本。
    // 排版基线（字体、行高、文本装饰）一律跟随轨 A 样式，这里只传调用方给定的 size / secondary / bold。

    public static partial class Fluent
    {
        /// <summary>
        /// 通用文本块。size / secondary / bold 由调用方给，其余排版属性（字体、行高、
        /// 文本装饰）跟随轨 A 的 Text.* 样式基线，避免这里再抄一份字体设定。
        /// </summary>
        public static TextBlock Text(string value, double size, bool secondary, bool bold)
        {
            TextBlock text = new TextBlock();
            text.Text = value ?? string.Empty;
            text.FontSize = size;
            text.TextWrapping = TextWrapping.Wrap;
            if (bold) text.FontWeight = FontWeights.SemiBold;
            if (secondary)
            {
                text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Secondary");
            }
            else
            {
                text.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Text.Primary");
            }
            return text;
        }

        public static TextBlock Title(string value)
        {
            TextBlock text = Text(value, FontSizeH1, false, true);
            Style style = LookupStyle(StyleTextPageTitle);
            if (style != null) text.Style = style;
            return text;
        }

        public static TextBlock CardTitle(string value)
        {
            TextBlock text = Text(value, FontSizeH2, false, true);
            Style style = LookupStyle(StyleTextCardTitle);
            if (style != null) text.Style = style;
            return text;
        }

        public static TextBlock Caption(string value)
        {
            return Text(value, FontSizeCaption, true, false);
        }

        /// <summary>次级说明正文（可换行，13px）。</summary>
        public static TextBlock Hint(string value)
        {
            TextBlock text = Text(value, FontSizeSmall, true, false);
            Style style = LookupStyle(StyleTextCardSub);
            if (style != null) text.Style = style;
            return text;
        }

        // 与 Tokens.xaml 的 FontSize.* 保持一致。写在代码里是因为这些值要参与
        // 布局计算（如统计块数值的行高），不能依赖资源查找在构造期可用。
        private const double FontSizeH1 = 26;
        private const double FontSizeH2 = 15;
        private const double FontSizeBody = 14;
        private const double FontSizeSmall = 13;
        private const double FontSizeCaption = 12;
        private const double FontSizeDisplay = 22;

        /// <summary>等宽日志 / 路径文本（对应轨 A 的 Text.Mono）。</summary>
        public static TextBlock Mono(string value)
        {
            TextBlock text = Text(value, 12, true, false);
            Style style = LookupStyle(StyleTextMono);
            if (style != null) text.Style = style;
            return text;
        }

        /// <summary>页面副标题（对应轨 A 的 Text.PageDesc）。</summary>
        public static TextBlock PageDesc(string value)
        {
            TextBlock text = Text(value, FontSizeSmall, true, false);
            Style style = LookupStyle(StyleTextPageDesc);
            if (style != null) text.Style = style;
            return text;
        }
    }
}
