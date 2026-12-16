namespace VoiceType.Uno.Services;

/// <summary>
/// Height reservation for live text whose tail is revised (the live translation: every draft pass can add a line
/// and the next one take it away again). The reserved height only grows, so a line that a draft added stays
/// reserved when a later draft or the final translation is shorter: the text above never moves and auto-scroll
/// to the end never jumps back and forth. The reservation starts over when the text is cleared or the width
/// changes (the text wraps differently, the old height means nothing).
/// The view applies <see cref="Reserved"/> as the text element's MinHeight; the element must be top-aligned
/// so that its height is the text's own height and not the viewport's.
/// </summary>
public sealed class GrowOnlyHeight
{
    private const double WidthTolerance = 0.5;

    private double _width = double.NaN;

    /// <summary>The height to keep at least (0 = nothing reserved).</summary>
    public double Reserved { get; private set; }

    /// <summary>
    /// Reports the element's laid-out size and returns the height to reserve. A width change drops the
    /// reservation (returns 0) so the element is measured again at the new width.
    /// </summary>
    public double Observe(double width, double height)
    {
        if (!double.IsFinite(width) || !double.IsFinite(height) || width <= 0 || height < 0)
            return Reserved;

        if (double.IsNaN(_width) || Math.Abs(width - _width) > WidthTolerance)
        {
            var first = double.IsNaN(_width);
            _width = width;
            // First measurement: nothing reserved yet, keep what is there. Width change: start over.
            Reserved = first ? height : 0;
            return Reserved;
        }

        if (height > Reserved)
            Reserved = height;
        return Reserved;
    }

    /// <summary>The text was cleared (new session, Clear, translation off): nothing is reserved any more.</summary>
    public double Reset()
    {
        Reserved = 0;
        _width = double.NaN;
        return Reserved;
    }
}
