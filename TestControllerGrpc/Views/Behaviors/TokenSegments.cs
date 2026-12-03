using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using TestControllerGrpc.Services;

namespace TestControllerGrpc.Views.Behaviors;

/// <summary>
/// Renders resolved-field segments into a TextBlock: literal text plain, each token its own run with a hover naming
/// its value and source layer, unresolved tokens in red. Runs, not a single string, so each token can have a tooltip.
/// </summary>
public static class TokenSegments
{
    public static readonly DependencyProperty SegmentsProperty = DependencyProperty.RegisterAttached(
        "Segments", typeof(IReadOnlyList<DisplaySegment>), typeof(TokenSegments),
        new PropertyMetadata(null, OnSegmentsChanged));

    public static IReadOnlyList<DisplaySegment>? GetSegments(DependencyObject o) => (IReadOnlyList<DisplaySegment>?)o.GetValue(SegmentsProperty);
    public static void SetSegments(DependencyObject o, IReadOnlyList<DisplaySegment>? value) => o.SetValue(SegmentsProperty, value);

    private static void OnSegmentsChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block) return;
        block.Inlines.Clear();
        foreach (var segment in (IReadOnlyList<DisplaySegment>?)e.NewValue ?? [])
        {
            var run = new Run(segment.Text);
            if (segment.IsUnresolved)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "AccRed");
                run.FontWeight = FontWeights.SemiBold;
            }
            else if (segment.IsToken)
            {
                run.SetResourceReference(TextElement.ForegroundProperty, "AccGreen");
                run.TextDecorations = TextDecorations.Underline;
            }
            if (segment.IsToken) run.ToolTip = segment.Tooltip;
            block.Inlines.Add(run);
        }
    }
}
