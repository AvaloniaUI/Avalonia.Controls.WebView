using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using IWebViewAdapter = Avalonia.Controls.IWebViewAdapter;

namespace Avalonia.Xpf.Controls;

/// <summary>
/// Shows a <see cref="NativeWebViewCompositorHost"/>, which is an Avalonia control, in the visual tree of XPF.
/// </summary>
internal sealed class XpfCompositorHost : Decorator, INativeWebViewControlImpl
{
    // Only the PresentationCore of XPF has this type. This project compiles against the one of WPF.
    private const string AvaloniaHostTypeName = "Atlantis.AvaloniaHost, PresentationCore";

    private readonly NativeWebViewCompositorHost _control;
    private Avalonia.Controls.TopLevel? _focusedTopLevel;

    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor | DynamicallyAccessedMemberTypes.PublicProperties,
        "Atlantis.AvaloniaHost", "PresentationCore")]
    public XpfCompositorHost(NativeWebViewCompositorHost control)
    {
        _control = control;
        var hostType = Type.GetType(AvaloniaHostTypeName, throwOnError: true)!;
        var host = (UIElement)Activator.CreateInstance(hostType)!;
        hostType.GetProperty("Content")!.SetValue(host, control);
        Child = host;
        control.GotFocus += OnControlGotFocus;
        control.LostFocus += OnControlLostFocus;

        // Avalonia doesn't see these properties of XPF, and would send input to a hidden page.
        control.IsVisible = IsVisible;
        IsVisibleChanged += OnIsVisibleChanged;
        IsEnabledChanged += OnIsEnabledChanged;
        IsHitTestVisibleChanged += (_, _) => _control.IsHitTestVisible = IsHitTestVisible;
    }

    /// <summary>
    /// Raised when the page gets the keyboard focus of Avalonia. XPF has no focused element then.
    /// </summary>
    public event EventHandler? WebViewGotFocus;

    /// <inheritdoc cref="NativeWebViewCompositorHost.ShortcutPreview"/>
    public Func<Avalonia.Input.KeyEventArgs, bool, bool>? ShortcutPreview
    {
        set => _control.ShortcutPreview = value;
    }

    public static bool IsSupported { get; } = Type.GetType(AvaloniaHostTypeName, throwOnError: false) is not null;

    public event EventHandler<IWebViewAdapter>? AdapterCreated
    {
        add => _control.AdapterCreated += value;
        remove => _control.AdapterCreated -= value;
    }

    public event EventHandler<IWebViewAdapter>? AdapterDestroyed
    {
        add => _control.AdapterDestroyed += value;
        remove => _control.AdapterDestroyed -= value;
    }

    public IWebViewAdapter? TryGetAdapter() => _control.TryGetAdapter();

    public Task<IWebViewAdapter?> GetAdapterAsync() => _control.GetAdapterAsync();

    public void FocusWebView() => _control.FocusWebView();

    public IDisposable BeginReparenting(bool yieldOnLayoutBeforeExiting) => _control.BeginReparenting(yieldOnLayoutBeforeExiting);

    public IAsyncDisposable BeginReparentingAsync() => _control.BeginReparentingAsync();

    private void OnControlGotFocus(object? sender, EventArgs e)
    {
        _focusedTopLevel = Avalonia.Controls.TopLevel.GetTopLevel(_control);
        WebViewGotFocus?.Invoke(this, EventArgs.Empty);
    }

    // XPF has no focused element while the page has the focus. When the page is removed, nothing would get keys anymore.
    private void OnControlLostFocus(object? sender, EventArgs e)
    {
        var topLevel = _focusedTopLevel;
        _focusedTopLevel = null;

        _ = Dispatcher.InvokeAsync(() =>
        {
            if (Avalonia.Controls.TopLevel.GetTopLevel(_control) is null
                && topLevel?.FocusManager?.GetFocusedElement() is null
                && Keyboard.FocusedElement is null)
            {
                Keyboard.Focus(null);
            }
        }, DispatcherPriority.Input);
    }

    private void OnIsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible)
            ReleaseKeyboardFocus();
        _control.IsVisible = IsVisible;
    }

    private void OnIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsEnabled)
            ReleaseKeyboardFocus();
        _control.IsEnabled = IsEnabled;
    }

    // Gives the focus to the window, which wouldn't get keys otherwise.
    private void ReleaseKeyboardFocus()
    {
        if (_control.IsKeyboardFocusWithin)
            Keyboard.Focus(null);
    }
}
