using System.Windows;

namespace WaNut.App.Behaviors;

/// <summary>
/// The icon of a side tab, and the small caption above the first tab of a group.
/// Usage: &lt;TabItem behaviors:SideTab.Glyph="&amp;#xE80F;" behaviors:SideTab.Caption="{res:Text Main_TabsDaily}" /&gt;
/// </summary>
public static class SideTab
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(SideTab), new PropertyMetadata(null));

    public static readonly DependencyProperty CaptionProperty = DependencyProperty.RegisterAttached(
        "Caption", typeof(string), typeof(SideTab), new PropertyMetadata(null));

    public static string? GetGlyph(DependencyObject element) => (string?)element.GetValue(GlyphProperty);

    public static void SetGlyph(DependencyObject element, string? value) => element.SetValue(GlyphProperty, value);

    public static string? GetCaption(DependencyObject element) => (string?)element.GetValue(CaptionProperty);

    public static void SetCaption(DependencyObject element, string? value) => element.SetValue(CaptionProperty, value);
}
