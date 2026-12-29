using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using static Avalonia.Controls.Gtk.GtkInterop;
using static Avalonia.Controls.Gtk.AvaloniaGtk;
using static Avalonia.Controls.Gtk.X11Interop;

namespace Avalonia.Controls.Gtk;

internal sealed class GtkX11WebViewAdapter : GtkWebViewAdapter, IPlatformHandle, IWebViewAdapterWithInputRedirect
{
    private static readonly IntPtr s_display = XOpenDisplay(IntPtr.Zero);

    private static readonly unsafe IntPtr s_buttonPressCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, GdkEvent*, IntPtr, int>)&ButtonPressCallback);

    private static readonly unsafe IntPtr s_visibilityNotifyCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, int>)&VisibilityNotifyCallback);

    private static readonly unsafe IntPtr s_keyCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, GdkEvent*, IntPtr, int>)&KeyCallback);

    private const int GdkVisibilityNotifyMask = 1 << 17;

    private GtkSignal? _buttonPressSignal;
    private GtkSignal? _visibilityNotifySignal;
    private GtkSignal? _keyPressSignal;
    private GtkSignal? _keyReleaseSignal;
    private readonly GtkKeyQueue _keyQueue;

    private readonly IntPtr _x11Window;
    private readonly X11KeyboardFocus _keyboardFocus;
    private IntPtr _windowHandle;
    private IntPtr _currentParent;
    private PixelSize _sizeRequest;

    private GtkX11WebViewAdapter(GtkWebViewEnvironmentRequestedEventArgs environmentArgs) : base(environmentArgs)
    {
        _windowHandle = gtk_window_new(0 /* GTK_WINDOW_TOPLEVEL */);
        gtk_container_add(_windowHandle, WebViewHandle);
        gtk_widget_show_all(WebViewHandle);
        gtk_widget_add_events(_windowHandle, GdkVisibilityNotifyMask);
        gtk_widget_realize(_windowHandle);

        var gdkWindow = gtk_widget_get_window(_windowHandle);
        _x11Window = gdk_x11_window_get_xid(gdkWindow);
        _keyboardFocus = new X11KeyboardFocus(gdkWindow);

        // Reparenting this window into the Avalonia window takes it away from the window manager,
        // so the _NET_WM_FRAME_DRAWN replies GDK throttles drawing on never arrive.
        // Without this GTK paints one frame and then waits forever.
        gdk_x11_window_set_frame_sync_enabled(gdkWindow, false);

        // Reparenting also means no window manager and no XEmbed handshake, so a click on the page doesn't focus it.
        _buttonPressSignal = new GtkSignal(WebViewHandle, "button-press-event", s_buttonPressCallback, this);
        _visibilityNotifySignal = new GtkSignal(_windowHandle, "visibility-notify-event", s_visibilityNotifyCallback, this);
        _keyQueue = new GtkKeyQueue(IsShortcut, ShowShortcutToApp);
        _keyPressSignal = new GtkSignal(_windowHandle, "key-press-event", s_keyCallback, this);
        _keyReleaseSignal = new GtkSignal(_windowHandle, "key-release-event", s_keyCallback, this);
    }

    public event Action<RoutedEventArgs>? Input;

    protected override IntPtr ToplevelHandle => _windowHandle;

    // X11 also sends focus events after the requests of the host, and when its window is activated. They can arrive when
    // the host has moved the focus elsewhere, and reporting them would steal it back. Only a click focuses the page
    // without the host.
    protected override bool ReportsGtkFocus => false;

    protected override void FocusWebView(IntPtr handle)
    {
        _keyboardFocus.Request();
        base.FocusWebView(handle);
    }

    protected override void UnfocusWebView()
    {
        _keyboardFocus.Release();
        base.UnfocusWebView();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int ButtonPressCallback(IntPtr widget, GdkEvent* gdkEvent, IntPtr data)
    {
        if (GtkSignal.TryGetState<GtkX11WebViewAdapter>(data, out var adapter))
        {
            var hostFocusesPage = adapter._keyboardFocus.IsRequested;
            adapter.FocusWebView(widget);
            if (!hostFocusesPage)
                adapter.ReportGotFocus();
        }

        // Never handled here: WebKit still gets the click.
        return False;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VisibilityNotifyCallback(IntPtr widget, IntPtr gdkEvent, IntPtr data)
    {
        // X11 can't focus a hidden window. The host shows the window after it focuses a new or hidden web view.
        if (GtkSignal.TryGetState<GtkX11WebViewAdapter>(data, out var adapter) && adapter._keyboardFocus.IsRequested)
            adapter._keyboardFocus.Request();

        return False;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int KeyCallback(IntPtr widget, GdkEvent* gdkEvent, IntPtr data)
        => GtkSignal.TryGetState<GtkX11WebViewAdapter>(data, out var adapter) && adapter._keyQueue.HoldBack(gdkEvent) ? True : False;

    private static bool IsShortcut(GdkEventKey e)
    {
        var (key, _, modifiers) = FromGtk(e);
        return PageShortcuts.IsShortcut(key, modifiers);
    }

    private void ShowShortcutToApp(GdkEventKey e, Action<bool> callback)
    {
        var (key, physicalKey, modifiers) = FromGtk(e);
        var press = e.type == GdkEventType.GDK_KEY_PRESS;
        // Unlike InvokeAsync, this reports an exception of the app like for any other key.
        Dispatcher.UIThread.Post(() =>
        {
            var handled = false;
            try
            {
                handled = PageShortcuts.Raise(Input, press, key, physicalKey, modifiers);
            }
            finally
            {
                RunOnGlibThreadAsync(() => callback(handled));
            }
        }, DispatcherPriority.Input);
    }

    private static (Key, PhysicalKey, KeyModifiers) FromGtk(in GdkEventKey e)
    {
        var physicalKey = KeyTransform.PhysicalKeyFromScanCode(e.hardware_keycode);
        return (KeyTransform.ToKey(e.keyval, physicalKey), physicalKey, FromGtk(e.state));
    }

    private static KeyModifiers FromGtk(GdkModifierType state)
    {
        var modifiers = KeyModifiers.None;
        if (state.HasFlag(GdkModifierType.GDK_SHIFT_MASK))
            modifiers |= KeyModifiers.Shift;
        if (state.HasFlag(GdkModifierType.GDK_CONTROL_MASK))
            modifiers |= KeyModifiers.Control;
        if (state.HasFlag(GdkModifierType.GDK_ALT_MASK))
            modifiers |= KeyModifiers.Alt;
        if (state.HasFlag(GdkModifierType.GDK_MOD4_MASK))
            modifiers |= KeyModifiers.Meta;
        return modifiers;
    }

    public static Task<WebViewAdapter.NativeWebViewAdapterBuilder> CreateBuilder(
        GtkWebViewEnvironmentRequestedEventArgs environmentArgs)
    {
        WebViewAdapter.NativeWebViewAdapterBuilder builder = (parent, _) =>
        {
            WebViewDispatcher.VerifyAccess();
            using var backendScope = PrepareGdkBackendForGtkInit(environmentArgs.ForceX11GdkBackend);
            var adapter = RunOnGlibThread(() => new GtkX11WebViewAdapter(environmentArgs));
            adapter.SetParent(parent);
            return new WebViewAdapter.AdapterWrapper(adapter, Task.FromResult<IWebViewAdapter>(adapter));
        };

        return Task.FromResult(builder);
    }
    
    public override void SetParent(IPlatformHandle parent)
    {
        if (parent.HandleDescriptor != "XID")
            throw new InvalidOperationException("Parent is not supported");

        if (s_display == IntPtr.Zero)
            throw new Exception("XOpenDisplay failed");

        if (_currentParent != parent.Handle)
        {
            _currentParent = parent.Handle;

            XReparentWindow(s_display, _x11Window, parent.Handle, 0, 0);
            _ = XFlush(s_display);
            XSync(s_display, false);

            _ = XMapWindow(s_display, _x11Window);
            _ = XRaiseWindow(s_display, parent.Handle);

            RunOnGlibThreadAsync(() => gtk_widget_show_all(_windowHandle));
        }
    }

    public override void SizeChanged(PixelSize containerSize)
    {
        if (containerSize.Width <= 0 || containerSize.Height <= 0)
            return;

        _sizeRequest = containerSize;
        RunOnGlibThreadAsync(() =>
        {
            if (_windowHandle == IntPtr.Zero)
                return;

            gtk_window_resize(_windowHandle, _sizeRequest.Width, _sizeRequest.Height);
        });
    }

    public override Color DefaultBackground
    {
        set
        {
            // Transparency doesn't seem to work well
            // var screen = gtk_window_get_screen (_windowHandle);
            // var rgbaVisual = gdk_screen_get_rgba_visual (screen);
            //
            // if (rgbaVisual == IntPtr.Zero)
            //     return;
            //
            // gtk_widget_set_visual (_windowHandle, rgbaVisual);
            // gtk_widget_set_app_paintable (_windowHandle, true);

            base.DefaultBackground = value;
        }
    }

    protected override void DisposeSafe(bool disposing)
    {
        Interlocked.Exchange(ref _buttonPressSignal, null)?.Dispose();
        Interlocked.Exchange(ref _visibilityNotifySignal, null)?.Dispose();
        Interlocked.Exchange(ref _keyPressSignal, null)?.Dispose();
        Interlocked.Exchange(ref _keyReleaseSignal, null)?.Dispose();
        _keyQueue?.Dispose();
        _keyboardFocus?.Dispose(); // Null if the constructor failed

        var window = Interlocked.Exchange(ref _windowHandle, IntPtr.Zero);
        if (window != IntPtr.Zero)
        {
            gtk_container_remove(window, WebViewHandle);
        }

        base.DisposeSafe(disposing);

        if (window != IntPtr.Zero)
        {
            gtk_widget_destroy(window);
        }
    }

    IntPtr IPlatformHandle.Handle => _x11Window;
    string IPlatformHandle.HandleDescriptor => "XID";
}
