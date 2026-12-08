using System.Windows;

namespace AttentionMcp.Host;

/// <summary>Stacks popups upward from the bottom-right corner of the primary work area; the overflow card goes on top.</summary>
public sealed class PopupStack
{
    private const double Overlap = 12;
    private readonly List<Window> _windows = [];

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
        var bottom = area.Bottom;
        var cascade = 0;
        foreach (var window in _windows.Where(w => w is not PopupWindow { IsPinned: true }).OrderBy(w => w is OverflowCard))
        {
            var height = window.ActualHeight == 0 ? 200 : window.ActualHeight;
            if (bottom - height < area.Top)
            {
                bottom = area.Bottom - (++cascade * 24);
            }

            window.Left = area.Right - window.ActualWidth - (cascade * 24);
            window.Top = bottom - height;
            bottom = window.Top + Overlap;
        }
    }
}
