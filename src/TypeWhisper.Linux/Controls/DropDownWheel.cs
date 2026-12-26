using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace TypeWhisper.Linux.Controls;

/// <summary>
///     Avalonia's focused, closed ComboBox picks another value on a wheel turn. This leaves the wheel
///     over every closed drop-down to the page.
/// </summary>
public static class DropDownWheel
{
    private static PointerWheelEventArgs? s_hidden;

    public static void Register()
    {
        // ComboBox skips a handled event: mark it on the way down, unmark it after ComboBox for the page.
        InputElement.PointerWheelChangedEvent.AddClassHandler<ComboBox>(Hide, RoutingStrategies.Tunnel);
        InputElement.PointerWheelChangedEvent.AddClassHandler<ComboBox>(Restore, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    private static void Hide(ComboBox comboBox, PointerWheelEventArgs e)
    {
        if (comboBox.IsDropDownOpen)
        {
            return;
        }

        s_hidden = e;
        e.Handled = true;
    }

    private static void Restore(ComboBox comboBox, PointerWheelEventArgs e)
    {
        if (!ReferenceEquals(s_hidden, e))
        {
            return;
        }

        s_hidden = null;
        e.Handled = false;
    }
}
