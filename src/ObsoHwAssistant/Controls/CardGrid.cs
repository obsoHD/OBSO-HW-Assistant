using System.Windows;
using System.Windows.Controls;

namespace ObsoHwAssistant.Controls;

/// <summary>
/// A wrap panel of equal-width cards that fills its row: as many columns of at least
/// <see cref="MinCardWidth"/> as fit, stretched to share the leftover space, so a gallery doesn't end
/// in a ragged gap on the right. Children keep their own right and bottom margins as the gutter.
/// </summary>
public sealed class CardGrid : WrapPanel
{
    public double MinCardWidth { get; set; } = 200;
    public double Gutter { get; set; } = 10;

    protected override Size MeasureOverride(Size constraint)
    {
        if (double.IsFinite(constraint.Width) && constraint.Width > 0)
        {
            // Every card carries the gutter as its right margin, the last one in a row included
            int columns = Math.Max(1, (int)(constraint.Width / (MinCardWidth + Gutter)));
            double width = Math.Floor(constraint.Width / columns - Gutter);
            foreach (UIElement child in InternalChildren)
                if (child is FrameworkElement { Margin.Right: > 0 } card) card.Width = width;
        }
        return base.MeasureOverride(constraint);
    }
}
