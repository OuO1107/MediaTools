using System.Windows;
using System.Windows.Controls;

namespace MediaTools.Core.Theme
{
    // Fluent 分部：状态徽标（Pill）、键帽（KeyCap）与侧栏徽标（NavBadge）——
    // 都是「Border + 一个 TextBlock」的极小组合，样式全部来自轨 A 具名样式。

    public static partial class Fluent
    {
        /// <summary>状态徽标。kind = "ok" / "warn" / "error" / "idle"（默认 idle）。</summary>
        public static Border Pill(string text, string kind)
        {
            string styleKey = StylePillIdle;
            if (kind == "ok") styleKey = StylePillOk;
            else if (kind == "warn") styleKey = StylePillWarn;
            else if (kind == "error") styleKey = StylePillError;

            Border pill = new Border();
            ApplyStyle(pill, styleKey);
            TextBlock label = Text(text, 11, false, true);
            label.TextWrapping = TextWrapping.NoWrap;
            pill.Child = label;
            return pill;
        }

        /// <summary>
        /// 键帽：34px 方块 / 圆角 4 / 2px 下边框，套轨 A 的 HotkeyKeyShell。
        /// 文字为空时用 HotkeyKeyGhostShell（虚线占位），与轨 A 的 HotkeyKeyGhost 对齐。
        /// </summary>
        public static Border KeyCap(string text)
        {
            bool empty = string.IsNullOrEmpty(text);
            Border key = new Border();
            ApplyStyle(key, empty ? StyleKeyCapGhost : StyleKeyCap);

            TextBlock label = Text(text ?? string.Empty, 13, false, true);
            label.HorizontalAlignment = HorizontalAlignment.Center;
            label.VerticalAlignment = VerticalAlignment.Center;
            label.TextWrapping = TextWrapping.NoWrap;
            key.Child = label;
            return key;
        }

        /// <summary>
        /// 侧栏徽标（轨 A 的 NavBadge）：强调色底 + 强调色字 + 胶囊圆角。
        /// 宽度自适应内容，垂直居中（原型里是 margin-left:auto 靠右）。
        ///
        /// 这里<b>不能</b>复用 Text()：它会无条件写 FontSize，而 FontSize 的合法
        /// 下限是 1，传 0 / 传 double.NaN 都会抛 ArgumentException
        /// （"不是属性 FontSize 的有效值"），ClearValue 也救不回来 ——
        /// 异常在赋值那一刻就抛了。所以直接建 TextBlock，字号由
        /// NavBadge 样式的 TextElement.FontSize（11px）经继承链下发。
        /// </summary>
        public static Border NavBadge(string text)
        {
            Border badge = new Border();
            ApplyStyle(badge, StyleNavBadge);
            TextBlock label = new TextBlock();
            label.Text = text ?? string.Empty;
            label.FontWeight = FontWeights.SemiBold;
            label.SetResourceReference(TextBlock.ForegroundProperty, "Brush.Accent");
            badge.Child = label;
            return badge;
        }
    }
}
