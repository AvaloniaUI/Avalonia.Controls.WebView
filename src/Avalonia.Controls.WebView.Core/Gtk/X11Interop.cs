using System;
using System.Runtime.InteropServices;

namespace Avalonia.Controls.Gtk;

internal static partial class X11Interop
{
    private const string libX11 = "libX11.so.6";

    [DllImport(libX11)]
    public static extern IntPtr XOpenDisplay(IntPtr display);

    [LibraryImport(libX11)]
    public static partial int XMapWindow(IntPtr display, IntPtr window);
    [LibraryImport(libX11)]
    public static partial int XRaiseWindow(IntPtr display, IntPtr window);
    [LibraryImport(libX11)]
    public static partial int XReparentWindow(IntPtr display, IntPtr window, IntPtr parent, int x, int y);
    [LibraryImport(libX11)]
    public static partial int XFlush(IntPtr display);
    [LibraryImport(libX11)]
    public static partial int XSync(IntPtr display, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [LibraryImport(libX11)]
    public static partial int XSetInputFocus(IntPtr display, IntPtr window, int revertTo, IntPtr time);
    [LibraryImport(libX11)]
    public static partial int XGetInputFocus(IntPtr display, out IntPtr focus, out int revertTo);
    [LibraryImport(libX11)]
    public static partial int XQueryTree(IntPtr display, IntPtr window, out IntPtr root, out IntPtr parent,
        out IntPtr children, out uint childCount);
    [LibraryImport(libX11, StringMarshalling = StringMarshalling.Utf8)]
    public static partial IntPtr XInternAtom(IntPtr display, string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);
    [LibraryImport(libX11)]
    public static partial int XGetWindowProperty(IntPtr display, IntPtr window, IntPtr property, nint offset, nint length,
        [MarshalAs(UnmanagedType.Bool)] bool delete, IntPtr requestedType, out IntPtr actualType, out int actualFormat,
        out nuint itemCount, out nuint bytesAfter, out IntPtr value);
    [LibraryImport(libX11)]
    public static partial int XFree(IntPtr data);
}
