namespace MediaTools.Core.Theme
{
    /// <summary>
    /// Fluent 分部：样式 Key 常量表。与 Themes/Layout.xaml、Themes/Controls.xaml 里的
    /// x:Key 一一对应 —— 放在这里是为了让调用方读代码时能直接看到「这个构件对应轨 A 哪个样式」。
    /// Key 写错只在运行期炸（LookupStyle 返回 null / ApplyStyle 抛异常），所以常量必须集中管理。
    /// </summary>
    public static partial class Fluent
    {
        // ---- 卡片 / 统计 / 键帽 / 分段：C# 工厂返回 Border，故用 *Shell 宿主（决策 A 见 FluentCard.cs）
        public const string StyleCard = "CardShell";
        public const string StyleStat = "StatShell";
        public const string StyleKeyCap = "HotkeyKeyShell";
        public const string StyleKeyCapGhost = "HotkeyKeyGhostShell";
        public const string StyleSegmented = "Segmented";
        public const string StyleSegmentItem = "SegmentItem";

        // ---- 按钮
        public const string StyleAccentButton = "ButtonAccent";
        public const string StyleDangerButton = "ButtonDanger";
        public const string StyleGhostButton = "ButtonGhost";

        // ---- 导航项 / Pill 基样式
        public const string StyleNavItem = "ListOptionItem";
        public const string StylePill = "Pill";

        // ---- 表格与列表
        public const string StyleTableList = "TableList";
        public const string StyleTableRowItem = "TableRowItem";
        // 没有 StyleTableGridView：GridView 不是 FrameworkElement，WPF 硬禁止在它上面
        // 定义 Style。表头样式通过给 GridView 实例赋 ColumnHeaderContainerStyle 实现。
        public const string StyleTableHeaderCell = "TableHeaderCell";
        public const string StyleTableHeaderCellNum = "TableHeaderCellNum";
        public const string StyleListBox = "ListOptions";

        // ---- 文本（Text.* 与表格单元格）
        public const string StyleTextPageTitle = "Text.PageTitle";
        public const string StyleTextPageDesc = "Text.PageDesc";
        public const string StyleTextCardTitle = "Text.CardTitle";
        public const string StyleTextCardSub = "Text.CardSub";
        public const string StyleTextStatValue = "Text.StatValue";
        public const string StyleTextStatKey = "Text.StatKey";
        public const string StyleTextMono = "Text.Mono";
        public const string StyleTextRowTitle = "Text.RowTitle";
        public const string StyleTextRowDesc = "Text.RowDesc";
        public const string StyleProgressStatus = "ProgressStatus";
        public const string StyleProgressPercent = "ProgressPercent";
        public const string StyleTableCell = "TableCell";
        public const string StyleTableCellStrong = "TableCellStrong";
        public const string StyleTableCellNum = "TableCellNum";
        public const string StyleTableCellMuted = "TableCellMuted";

        // ---- 表格单元格模板
        // GridView 单元格模板：GridViewCell 是 WPF 内部类型无法写样式，
        // 「数字列右对齐」只能靠每列挂一个 CellTemplate，模板本身归轨 A 管。
        public const string StyleTableCellTemplate = "TableCellTemplate";
        public const string StyleTableCellNumTemplate = "TableCellNumTemplate";
        public const string StyleTableCellMutedTemplate = "TableCellMutedTemplate";

        // ---- InfoBar
        public const string StyleInfoBar = "InfoBar";
        public const string StyleInfoBarWarn = "InfoBarWarn";
        public const string StyleInfoBarError = "InfoBarError";

        // ---- Pill 状态
        public const string StylePillOk = "PillOk";
        public const string StylePillWarn = "PillWarn";
        public const string StylePillIdle = "PillIdle";
        public const string StylePillError = "PillError";

        // ---- 导航徽标 / 导航分组标题
        public const string StyleNavBadge = "NavBadge";
        public const string StyleNavCaption = "NavCaption";

        // ---- 日志 / DropZone / Toast
        // 说明：StyleLogView / StyleLogLine* 与 StyleTextCardHint / StyleTextFieldDesc /
        // StyleTextFieldLabel 这 8 个常量已随其指向的样式一起删除 —— 那些样式在
        // Themes/Layout.xaml 里被判定为 0 引用并清理掉了。保留悬空常量是陷阱：
        // 调用方拿到常量、LookupStyle 返回 null、ApplyStyle 抛异常或静默无样式。
        public const string StyleLogBox = "LogBox";
        public const string StyleDropZone = "DropZone";
        public const string StyleDropZoneDragOver = "DropZoneDragOver";
        public const string StyleToast = "Toast";

        // ---- 图标（外观在 Controls.xaml，几何在 Icons.xaml）
        public const string StyleIcon = "Icon";
        public const string StyleIconNav = "NavItemIcon";
        public const string StyleIconLarge = "IconLarge";
    }
}
