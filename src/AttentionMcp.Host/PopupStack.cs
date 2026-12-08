using System.Windows;

namespace AttentionMcp.Host;

/// <summary>Where popups stack on the primary work area's right edge.</summary>
public enum PopupPosition
{
    BottomRight,
    RightCenter,
    TopRight,
}

/// <summary>
/// Stacks popups along the right edge of the primary work area: upward from the bottom, downward from the top,
/// or as a column centred vertically. The overflow card always goes last.
/// </summary>
public sealed class PopupStack
{
    private const double Overlap = 12;
    private const double Cascade = 24;
    private readonly List<Window> _windows = [];
    private readonly Func<PopupPosition> _position;

    public PopupStack(Func<PopupPosition> position)
    {
        _position = position;
    }

    public void Add(Window window)
    {
        _windows.Add(window);
        window.Left = SystemParameters.WorkArea.Right;
        window.Top = SystemParameters.WorkArea.Bottom;
        window.SizeChanged += (_, _) => Layout();
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            Layout();
        };
    }

    public void Layout()
    {
        var area = SystemParameters.WorkArea;
        var stacked = _windows.Where(w => w is not PopupWindow { IsPinned: true }).OrderBy(w => w is OverflowCard).ToList();
        if (_position() == PopupPosition.BottomRight)
        {
            LayoutUpward(stacked, area);
        }
        else
        {
            LayoutDownward(stacked, area, StartTop(stacked, area));
        }
    }

    private static void LayoutUpward(List<Window> windows, Rect area)
    {
        var bottom = area.Bottom;
        var cascade = 0;
        foreach (var window in windows)
        {
            var height = HeightOf(window);
            if (bottom - height < area.Top)
            {
                bottom = area.Bottom - (++cascade * Cascade);
            }

            window.Left = area.Right - window.ActualWidth - (cascade * Cascade);
            window.Top = bottom - height;
            bottom = window.Top + Overlap;
        }
    }

    private static void LayoutDownward(List<Window> windows, Rect area, double startTop)
    {
        var top = startTop;
        var cascade = 0;
        foreach (var window in windows)
        {
            var height = HeightOf(window);
            if (top + height > area.Bottom && top > area.Top)
            {
                top = area.Top + (++cascade * Cascade);
            }

            window.Left = area.Right - window.ActualWidth - (cascade * Cascade);
            window.Top = top;
            top = top + height - Overlap;
        }
    }

    /// <summary>Top of the column: the work area's top, or for RightCenter where a centred column starts.</summary>
    private double StartTop(List<Window> windows, Rect area)
    {
        if (_position() != PopupPosition.RightCenter || windows.Count == 0)
        {
            return area.Top;
        }

        var total = windows.Sum(HeightOf) - (Overlap * (windows.Count - 1));
        return Math.Max(area.Top, area.Top + ((area.Height - total) / 2));
    }

    private static double HeightOf(Window window) => window.ActualHeight == 0 ? 200 : window.ActualHeight;
}
