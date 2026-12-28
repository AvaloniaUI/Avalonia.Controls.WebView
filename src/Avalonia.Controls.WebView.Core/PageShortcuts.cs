using System;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace Avalonia.Controls;

/// <summary>
/// The app gets a shortcut before the page does. The page gets all other keys first, so that typing stays independent
/// of the app.
/// </summary>
internal static class PageShortcuts
{
    public static bool IsShortcut(Key key, KeyModifiers modifiers)
        => key is not (Key.None or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
               or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
           && ((modifiers & (KeyModifiers.Control | KeyModifiers.Alt | KeyModifiers.Meta)) != 0
               || key is >= Key.F1 and <= Key.F24);

    /// <summary>
    /// Whether the controls around a web view use this key to move the focus or to scroll, with any modifiers. They would
    /// take it from the page, so only key bindings see it.
    /// </summary>
    public static bool IsNavigation(Key key)
        => key is Key.Tab or Key.Left or Key.Right or Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End;

    /// <summary>
    /// Raises the key event of a shortcut in the host, and returns whether the app handled it.
    /// </summary>
    public static bool Raise(Action<RoutedEventArgs>? input, bool press, Key key, PhysicalKey physicalKey, KeyModifiers modifiers)
    {
        if (input is null)
            return false;

        var args = new KeyEventArgs
        {
            RoutedEvent = press ? InputElement.KeyDownEvent : InputElement.KeyUpEvent,
            Key = key,
            PhysicalKey = physicalKey,
            KeyModifiers = modifiers
        };
        input(args);
        return args.Handled;
    }
}
