#nullable enable

namespace MediaTools.WinUI.Settings
{
    public sealed partial record UiFontOption
    {
        // 在数据绑定求值（UI 线程）时创建 FontFamily；字体枚举本身在后台线程完成。
        public Microsoft.UI.Xaml.Media.FontFamily PreviewFontFamily =>
            new(FamilyName.Length == 0 ? UiFontCatalog.DefaultContentFamily : FamilyName);
    }
}
