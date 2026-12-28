using Avalonia.Controls.Win;
using Avalonia.Input;
using Xunit;

namespace Avalonia.Controls.WebView.Tests;

public class PageShortcutsTests
{
    [Theory]
    [InlineData(Key.C, KeyModifiers.Control, true)]
    [InlineData(Key.F, KeyModifiers.Alt | KeyModifiers.Shift, true)]
    [InlineData(Key.F5, KeyModifiers.None, true)]
    [InlineData(Key.C, KeyModifiers.Shift, false)]
    [InlineData(Key.Left, KeyModifiers.Shift, false)]
    [InlineData(Key.Tab, KeyModifiers.None, false)]
    [InlineData(Key.LeftCtrl, KeyModifiers.Control, false)]
    public void Should_Tell_Shortcuts_From_Typing(Key key, KeyModifiers modifiers, bool expected)
        => Assert.Equal(expected, PageShortcuts.IsShortcut(key, modifiers));

    // The first and last key of each range.
    [Theory]
    [InlineData(0x20, Key.Space)]
    [InlineData(0x2F, Key.Help)]
    [InlineData(0x30, Key.D0)]
    [InlineData(0x5A, Key.Z)]
    [InlineData(0x60, Key.NumPad0)]
    [InlineData(0x6F, Key.Divide)]
    [InlineData(0x70, Key.F1)]
    [InlineData(0x87, Key.F24)]
    [InlineData(0xA6, Key.BrowserBack)]
    [InlineData(0xAC, Key.BrowserHome)]
    [InlineData(0xBA, Key.OemSemicolon)]
    [InlineData(0xC0, Key.OemTilde)]
    [InlineData(0xDB, Key.OemOpenBrackets)]
    [InlineData(0xDF, Key.Oem8)]
    public void Should_Map_Virtual_Keys(uint virtualKey, Key expected)
        => Assert.Equal(expected, VirtualKeyTransform.ToKey(virtualKey));

    [Theory]
    [InlineData(',', PhysicalKey.W, Key.OemComma)] // Dvorak
    [InlineData('a', PhysicalKey.Q, Key.A)] // AZERTY
    [InlineData('-', PhysicalKey.Digit6, Key.D6)] // AZERTY
    [InlineData(0x6C6, PhysicalKey.A, Key.A)] // Cyrillic
    public void Should_Use_The_Keyboard_Layout_Of_X11(uint keyval, PhysicalKey physicalKey, Key expected)
        => Assert.Equal(expected, Gtk.KeyTransform.ToKey(keyval, physicalKey));
}
