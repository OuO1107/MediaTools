#nullable enable

using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;

namespace MediaTools.WinUI.Controls;

/// <summary>工作台统一分段切换条：凹槽底框（L2）+ 2px 内距 + 横向分段按钮容器。</summary>
[ContentProperty(Name = nameof(Items))]
public sealed partial class StudioSegmentBar : UserControl
{
    public StudioSegmentBar()
    {
        InitializeComponent();
    }

    public UIElementCollection Items => SegmentPanel.Children;
}
