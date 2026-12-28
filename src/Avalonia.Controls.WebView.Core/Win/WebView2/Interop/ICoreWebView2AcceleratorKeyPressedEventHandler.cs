using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Avalonia.Controls.Win.WebView2.Interop;

internal enum COREWEBVIEW2_KEY_EVENT_KIND
{
    COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN,
    COREWEBVIEW2_KEY_EVENT_KIND_KEY_UP,
    COREWEBVIEW2_KEY_EVENT_KIND_SYSTEM_KEY_DOWN,
    COREWEBVIEW2_KEY_EVENT_KIND_SYSTEM_KEY_UP
}

[StructLayout(LayoutKind.Sequential)]
internal struct COREWEBVIEW2_PHYSICAL_KEY_STATUS
{
    public uint RepeatCount;
    public uint ScanCode;
    public int IsExtendedKey;
    public int IsMenuKeyDown;
    public int WasKeyDown;
    public int IsKeyReleased;
}

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("B29C7E28-FA79-41A8-8E44-65811C76DCB2")]
internal partial interface ICoreWebView2AcceleratorKeyPressedEventHandler
{
    void Invoke(ICoreWebView2Controller sender, ICoreWebView2AcceleratorKeyPressedEventArgs args);
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("9F760F8A-FB79-42BE-9990-7B56900FA9C7")]
internal partial interface ICoreWebView2AcceleratorKeyPressedEventArgs
{
    COREWEBVIEW2_KEY_EVENT_KIND GetKeyEventKind();
    uint GetVirtualKey();
    int GetKeyEventLParam();
    COREWEBVIEW2_PHYSICAL_KEY_STATUS GetPhysicalKeyStatus();
    [return: MarshalAs(UnmanagedType.Bool)]
    bool GetHandled();
    void SetHandled([MarshalAs(UnmanagedType.Bool)] bool handled);
}
