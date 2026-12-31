using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MoaZip;

public class MoaButton : Button
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(Geometry), typeof(MoaButton));
    public Geometry? Glyph
    {
        get => (Geometry?)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }
}
