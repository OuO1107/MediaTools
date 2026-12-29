#nullable enable

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace MediaTools.WinUI.Controls;

/// <summary>分段器共用轨道和跟随选中项滑移的背景药丸。</summary>
[ContentProperty(Name = nameof(Items))]
public sealed partial class StudioSegmentBar : UserControl
{
    public StudioSegmentBar()
    {
        InitializeComponent();
    }

    public UIElementCollection Items => SegmentPanel.Children;
}
