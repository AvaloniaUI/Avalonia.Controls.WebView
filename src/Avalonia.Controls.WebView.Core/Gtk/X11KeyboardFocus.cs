using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static Avalonia.Controls.Gtk.GtkInterop;
using static Avalonia.Controls.Gtk.X11Interop;

namespace Avalonia.Controls.Gtk;

/// <summary>
/// Moves the X input focus between the window of the app and a GTK window inside it. Without the input focus, the GTK
/// window gets keys only while the pointer is over it. Use this only on the GTK thread.
/// </summary>
internal sealed class X11KeyboardFocus(IntPtr window) : IDisposable
{
    // The same in Xlib and XInput2
    private const int FocusIn = 9;
    private const int GenericEvent = 35;
    private const int RevertToParent = 2;
    private const int GdkFocusChangeMask = 1 << 14;

    private static readonly unsafe IntPtr s_filterCallback =
        new((delegate* unmanaged[Cdecl]<XEventHeader*, IntPtr, IntPtr, int>)&FilterCallback);

    private readonly IntPtr _gdkDisplay = gdk_display_get_default();
    private GCHandle _self;
    private IntPtr _appWindow;
    private IntPtr _appGdkWindow;

    /// <summary>
    /// Whether the GTK window should have the input focus while the window of the app is active.
    /// </summary>
    public bool IsRequested { get; private set; }

    public void Request()
    {
        IsRequested = true;
        RunTrapped(display =>
        {
            TrackAppWindow(FindAppWindow(display));

            // Another app can have the focus. The window manager focuses the window of the app when it becomes active.
            if (_appWindow != IntPtr.Zero && IsInAppWindow(display, GetFocus(display)))
                XSetInputFocus(display, window, RevertToParent, IntPtr.Zero);
        });
    }

    public void Release()
    {
        if (!IsRequested)
            return;

        IsRequested = false;
        RunTrapped(display =>
        {
            // When a focused window goes away, X11 focuses its parent, and then no window at all.
            var focus = GetFocus(display);
            if (_appWindow != IntPtr.Zero
                && (focus == IntPtr.Zero || focus == window || focus == GetParent(display, window)))
            {
                XSetInputFocus(display, _appWindow, RevertToParent, IntPtr.Zero);
            }
        });
    }

    public void Dispose()
    {
        Release();
        RunTrapped(_ => TrackAppWindow(IntPtr.Zero));
    }

    private void TrackAppWindow(IntPtr appWindow)
    {
        if (_appWindow == appWindow)
            return;

        if (_appGdkWindow != IntPtr.Zero)
        {
            gdk_window_remove_filter(_appGdkWindow, s_filterCallback, GCHandle.ToIntPtr(_self));
            g_object_unref(_appGdkWindow);
            _self.Free();
            _appGdkWindow = IntPtr.Zero;
        }

        _appWindow = appWindow;
        if (appWindow == IntPtr.Zero)
            return;

        _appGdkWindow = gdk_x11_window_foreign_new_for_display(_gdkDisplay, appWindow);
        if (_appGdkWindow == IntPtr.Zero)
            return;

        _self = GCHandle.Alloc(this);
        gdk_window_set_events(_appGdkWindow, GdkFocusChangeMask);
        gdk_window_add_filter(_appGdkWindow, s_filterCallback, GCHandle.ToIntPtr(_self));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FilterCallback(XEventHeader* xEvent, IntPtr gdkEvent, IntPtr data)
    {
        // The window manager activated the window of the app. GTK gets this as an XInput2 event, if the server has XInput2.
        var type = xEvent->Type == GenericEvent ? xEvent->GenericType : xEvent->Type;
        if (type == FocusIn
            && GCHandle.FromIntPtr(data).Target is X11KeyboardFocus { IsRequested: true } focus)
        {
            focus.Request();
        }

        return 0; // GDK_FILTER_CONTINUE
    }

    private void RunTrapped(Action<IntPtr> action)
    {
        // The windows of the app can be destroyed or hidden at any time, and an untrapped X error ends the process.
        gdk_x11_display_error_trap_push(_gdkDisplay);
        try
        {
            action(gdk_x11_display_get_xdisplay(_gdkDisplay));
        }
        finally
        {
            gdk_x11_display_error_trap_pop(_gdkDisplay);
        }
    }

    private static IntPtr GetFocus(IntPtr display)
    {
        XGetInputFocus(display, out var focus, out _);
        return focus;
    }

    private bool IsInAppWindow(IntPtr display, IntPtr candidate)
    {
        // Zero is "no window", and one is "the window under the pointer".
        while (candidate != IntPtr.Zero && candidate != 1)
        {
            if (candidate == _appWindow)
                return true;
            candidate = GetParent(display, candidate);
        }

        return false;
    }

    /// <summary>
    /// Finds the window that the window manager knows. It can have a frame around it.
    /// </summary>
    private IntPtr FindAppWindow(IntPtr display)
    {
        var wmState = XInternAtom(display, "WM_STATE", false);
        var topmost = IntPtr.Zero;
        for (var current = GetParent(display, window); current != IntPtr.Zero; current = GetParent(display, current))
        {
            if (HasProperty(display, current, wmState))
                return current;
            topmost = current;
        }

        return topmost;
    }

    /// <summary>
    /// Returns zero for children of the root window.
    /// </summary>
    private static IntPtr GetParent(IntPtr display, IntPtr child)
    {
        if (XQueryTree(display, child, out var root, out var parent, out var children, out _) == 0)
            return IntPtr.Zero;
        if (children != IntPtr.Zero)
            XFree(children);
        return parent == root ? IntPtr.Zero : parent;
    }

    private static bool HasProperty(IntPtr display, IntPtr target, IntPtr property)
    {
        if (XGetWindowProperty(display, target, property, 0, 0, false, IntPtr.Zero,
                out var actualType, out _, out _, out _, out var value) != 0)
        {
            return false;
        }

        if (value != IntPtr.Zero)
            XFree(value);
        return actualType != IntPtr.Zero;
    }

    /// <summary>
    /// The start of XEvent. The last two fields are only valid for a GenericEvent.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct XEventHeader
    {
        public int Type;
        public nuint Serial;
        public int SendEvent;
        public IntPtr Display;
        public int Extension;
        public int GenericType;
    }
}
