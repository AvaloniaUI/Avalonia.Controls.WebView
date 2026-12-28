using System.Runtime.Versioning;
using Windows.Win32;
using Avalonia.Input;

namespace Avalonia.Controls.Win;

internal static class VirtualKeyTransform
{
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_LCONTROL = 0xA2;
    private const int VK_RMENU = 0xA5;

    // Both enums have the keys of each range in the same order.
    public static Key ToKey(uint virtualKey) => virtualKey switch
    {
        0x08 => Key.Back,
        0x09 => Key.Tab,
        0x0D => Key.Enter,
        0x13 => Key.Pause,
        0x1B => Key.Escape,
        >= 0x20 and <= 0x2F => Key.Space + (int)(virtualKey - 0x20),
        >= 0x30 and <= 0x39 => Key.D0 + (int)(virtualKey - 0x30),
        >= 0x41 and <= 0x5A => Key.A + (int)(virtualKey - 0x41),
        >= 0x60 and <= 0x6F => Key.NumPad0 + (int)(virtualKey - 0x60),
        >= 0x70 and <= 0x87 => Key.F1 + (int)(virtualKey - 0x70),
        >= 0xA6 and <= 0xAC => Key.BrowserBack + (int)(virtualKey - 0xA6),
        >= 0xBA and <= 0xC0 => Key.OemSemicolon + (int)(virtualKey - 0xBA),
        >= 0xDB and <= 0xDF => Key.OemOpenBrackets + (int)(virtualKey - 0xDB),
        0xE2 => Key.OemBackslash,
        _ => Key.None
    };

    [SupportedOSPlatform("windows6.1")]
    public static KeyModifiers GetModifiers()
    {
        var modifiers = KeyModifiers.None;
        if (IsDown(VK_SHIFT))
            modifiers |= KeyModifiers.Shift;
        // Windows reports AltGr as these two keys. It types characters, such as @.
        if (!IsDown(VK_LCONTROL) || !IsDown(VK_RMENU))
        {
            if (IsDown(VK_CONTROL))
                modifiers |= KeyModifiers.Control;
            if (IsDown(VK_MENU))
                modifiers |= KeyModifiers.Alt;
        }
        if (IsDown(VK_LWIN) || IsDown(VK_RWIN))
            modifiers |= KeyModifiers.Meta;
        return modifiers;

        static bool IsDown(int virtualKey) => PInvoke.GetKeyState(virtualKey) < 0;
    }
}
