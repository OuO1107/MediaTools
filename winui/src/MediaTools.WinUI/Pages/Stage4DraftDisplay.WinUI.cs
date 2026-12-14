#nullable enable
using Microsoft.UI.Xaml;

namespace MediaTools.WinUI.Pages;

internal sealed partial class Stage4DraftDisplay
{
    public Thickness RowIndent => IsSubTimeline ? new Thickness(16, 0, 0, 0) : new Thickness(0);
    public Visibility SubBranchVisibility => IsSubTimeline ? Visibility.Visible : Visibility.Collapsed;
    public Visibility ParentLabelVisibility => IsSubTimeline && ParentName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility StatusBadgeVisibility => StatusBadgeText.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}
