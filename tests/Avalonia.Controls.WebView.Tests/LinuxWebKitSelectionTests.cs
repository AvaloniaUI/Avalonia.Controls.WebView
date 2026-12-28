using System;
using Avalonia.Controls.Linux;
using Avalonia.Platform;
using Xunit;

namespace Avalonia.Controls.WebView.Tests;

public class LinuxWebKitSelectionTests
{
    private const WebViewAdapterType Gtk = WebViewAdapterType.WebKitGtk;
    private const WebViewAdapterType Wpe = WebViewAdapterType.WpeWebKit;

    [Fact]
    public void Should_Keep_First_Selected_Library()
    {
        var selection = new LinuxWebKitSelection();
        Assert.Null(selection.GetConflict(Gtk));

        Assert.True(selection.TrySelect(Wpe));
        Assert.True(selection.TrySelect(Wpe));
        Assert.False(selection.TrySelect(Gtk));
        Assert.NotNull(selection.GetConflict(Gtk));
        Assert.Throws<InvalidOperationException>(() => selection.OnLoading(Gtk));
    }

    [Fact]
    public void Should_Allow_Other_Library_Only_If_Failed_Before_Loading()
    {
        var selection = new LinuxWebKitSelection();
        selection.TrySelect(Wpe);
        selection.OnFailed(Wpe);
        Assert.True(selection.TrySelect(Gtk));

        selection.OnFailed(Wpe);
        Assert.False(selection.TrySelect(Wpe));

        selection.OnLoading(Gtk);
        selection.OnFailed(Gtk);
        Assert.False(selection.TrySelect(Wpe));
    }
}
