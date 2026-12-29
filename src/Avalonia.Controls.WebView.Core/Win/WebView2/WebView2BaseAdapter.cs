using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;
using Avalonia.Controls.Utils;
using Avalonia.Controls.Win.WebView2.Interop;
using Windows.Win32.UI.WindowsAndMessaging;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;

namespace Avalonia.Controls.Win.WebView2;

[SupportedOSPlatform("windows6.1")] // win7
internal abstract partial class WebView2BaseAdapter(ICoreWebView2Controller controller)
    : IWebViewAdapterWithCookieManager, IWebViewAdapterWithFocus, IWebViewAdapterWithInputRedirect, IWebViewAdapterWithProcessTermination,
    IWindowsWebView2PlatformHandle, IWebViewWithPrintWithOptions
{
    // Documented limit of ICoreWebView2::NavigateToString.
    private const int MaxNavigateToStringBytes = 2 * 1024 * 1024;

    private EventHandler<WebResourceRequestedEventArgs>? _webResourceRequested;
    private Action? _subscriptions;
    private bool _hasResignedFocus;

    protected bool Disposed { get; private set; } = false;
    internal string[] CustomSchemes { get; private set; } = [];
    internal ICoreWebView2Environment? WebViewEnvironment { get; private set; }
    public abstract IntPtr Handle { get; }
    public abstract string? HandleDescriptor { get; }

    protected unsafe ICoreWebView2? TryGetWebView2()
    {
        try
        {
            return controller?.GetCoreWebView2();
        }
        // That's what WPF control does.
        catch (COMException ex) when (ex.HResult == -2147019873)
        {
            return null;
        }
    }

    public bool CanGoBack => TryGetWebView2()?.GetCanGoBack() == 1;

    public bool CanGoForward => TryGetWebView2()?.GetCanGoForward() == 1;

    public string? UserAgent
    {
        get => TryGetWebView2()?.GetSettings() is ICoreWebView2Settings2 settings2 ? settings2.UserAgent() : null;
        set
        {
            if (TryGetWebView2()?.GetSettings() is ICoreWebView2Settings2 settings2)
                settings2.SetUserAgent(value ?? "");
        }
    }

    public Uri Source
    {
        get => Uri.TryCreate(TryGetWebView2()?.GetSource(), UriKind.Absolute, out var url) ? url : null!;
        set => Navigate(value);
    }

    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarted;
    public event EventHandler<WebViewNewWindowRequestedEventArgs>? NewWindowRequested;
    public event EventHandler<WebMessageReceivedEventArgs>? WebMessageReceived;
    public event EventHandler<WebResourceRequestedEventArgs>? WebResourceRequested
    {
        add
        {
            if (TryGetWebView2() is { } webView2
                && _webResourceRequested is null)
            {
                webView2.AddWebResourceRequestedFilter("*", 0);
            }
            _webResourceRequested += value;
        }
        remove
        {
            _webResourceRequested -= value;
            if (_webResourceRequested is null && TryGetWebView2() is { } webView2)
            {
                webView2.RemoveWebResourceRequestedFilter("*", 0);
            }
        }
    }

    public event EventHandler? GotFocus;
    public event Action<RoutedEventArgs>? Input;
    public event EventHandler<IWebViewAdapterWithFocus.LostFocusDirection>? LostFocus;
    public event EventHandler<WebViewProcessTerminatedEventArgs>? ProcessTerminated;

    public Color DefaultBackground
    {
        set
        {
            if (controller is ICoreWebView2Controller2 controller2)
            {
                controller2.SetDefaultBackgroundColor(new COREWEBVIEW2_COLOR
                {
                    // WebView2 doesn't support any decimal alpha channel
                    A = Environment.OSVersion.Version <= new Version(6, 1) ?
                        (byte)255 : // Any A value other than 255 will result in E_INVALIDARG on Windows 7.
                        (value.A > 130 ? (byte)255 : (byte)0), // WebView2 doesn't support any decimal alpha channel
                    R = value.R,
                    G = value.G,
                    B = value.B,
                });
            }
        }
    }

    public bool GoBack()
    {
        if (TryGetWebView2() is { } webView2)
        {
            webView2.GoBack();
            return true;
        }
        return false;
    }

    public bool GoForward()
    {
        if (TryGetWebView2() is { } webView2)
        {
            webView2.GoForward();
            return true;
        }
        return false;
    }

    public async Task<string?> InvokeScript(string scriptName)
    {
        if (TryGetWebView2() is { } webView2)
        {
            if (webView2 is ICoreWebView2_21 webView21)
            {
                var resultHandler = new WebView2ExecuteScriptWithResultCompletedHandler();
                webView21.ExecuteScriptWithResult(scriptName, resultHandler);
                return ScriptResultHelper.FromJson(await resultHandler.Result.Task);
            }

            // Older runtimes report a failed script as null.
            var handler = new WebView2ExecuteScriptCompletedHandler();
            webView2.ExecuteScript(scriptName, handler);
            return ScriptResultHelper.FromJson(await handler.Result.Task);
        }

        return null;
    }

    public void Navigate(Uri url)
    {
        TryGetWebView2()?.Navigate(url.AbsoluteUri);
    }

    public void NavigateToString(string text, Uri? baseUri)
    {
        try
        {
            TryGetWebView2()?.NavigateToString(text);
        }
        // Surfaces as ArgumentException or COMException depending on the interop path.
        catch (Exception ex) when (ex.HResult == HResult.EInvalidArg
                                   && Encoding.UTF8.GetByteCount(text) > MaxNavigateToStringBytes)
        {
            throw new ArgumentException(
                $"WebView2 does not support NavigateToString content larger than 2 MB ({MaxNavigateToStringBytes} bytes). " +
                "Save the content to a file and call Navigate with its URI, or move large inline scripts and styles to separate files.",
                nameof(text), ex);
        }
    }

    public bool Refresh()
    {
        TryGetWebView2()?.Reload();
        return true;
    }

    public bool Stop()
    {
        TryGetWebView2()?.Stop();
        return true;
    }

    public virtual void SizeChanged(PixelSize containerSize)
    {
        // The controller can be closed before this runs, by the app or because the browser process exited.
        WebViewDispatcher.InvokeAsync(() => SafeCallController(() => SizeChangedCore(containerSize)));
    }

    protected virtual void SizeChangedCore(PixelSize containerSize)
    {
        // If HWND is available, prefer its size.
        if (HandleDescriptor == "HWND" && PInvoke.GetWindowRect(new HWND(Handle), out var rect))
        {
            controller.SetBounds(new tagRECT
            {
                right = rect.Width,
                bottom = rect.Height
            });
        }
        else
        {
            controller.SetBounds(new tagRECT
            {
                right = containerSize.Width,
                bottom = containerSize.Height
            });
        }
        controller.NotifyParentWindowPositionChanged();
    }
    
    public virtual void SetParent(IPlatformHandle parent)
    {
        if (parent.HandleDescriptor != "HWND")
            throw new InvalidOperationException("IPlatformHandle.HandleDescriptor must be HWND");

        controller.SetParentWindow(parent.Handle);
    }

    public bool ShowPrintUI()
    {
        if (TryGetWebView2() is not { } webView)
        {
            throw new InvalidOperationException("WebView Adapter is not initialized");
        }

        if (webView is not ICoreWebView2_16 webView16)
        {
            return false;
        }

        webView16.ShowPrintUI(0);
        return true;
    }

    public Task<Stream> PrintToPdfStreamAsync(WebViewPrintSettings settings) => PrintToPdfStreamAsyncInternal(settings);
    public Task<Stream> PrintToPdfStreamAsync() => PrintToPdfStreamAsyncInternal(null);

    private Task<Stream> PrintToPdfStreamAsyncInternal(WebViewPrintSettings? settings)
    {
        if (TryGetWebView2() is not ICoreWebView2_16 webView)
        {
            return Task.FromException<Stream>(new InvalidOperationException("WebView Adapter is not initialized"));
        }

        var printSettings = ((ICoreWebView2Environment6)webView.Environment()).CreatePrintSettings();
        // WebView2 expects margins in inches.
        const double pixelsPerInch = 96;
        // by default, remove margins to match GTK and Apple implementations
        printSettings.put_MarginLeft((settings?.MarginLeft ?? 0) / pixelsPerInch);
        printSettings.put_MarginRight((settings?.MarginRight ?? 0) / pixelsPerInch);
        printSettings.put_MarginTop((settings?.MarginTop ?? 0) / pixelsPerInch);
        printSettings.put_MarginBottom((settings?.MarginBottom ?? 0) / pixelsPerInch);
        printSettings.put_ShouldPrintHeaderAndFooter(false);
        // printSettings.put_ShouldPrintBackgrounds(false);

        if (settings is not null)
        {
            printSettings.put_Orientation(settings.Orientation == WebViewPrintOrientation.Landscape ?
                COREWEBVIEW2_PRINT_ORIENTATION.COREWEBVIEW2_PRINT_ORIENTATION_LANDSCAPE :
                COREWEBVIEW2_PRINT_ORIENTATION.COREWEBVIEW2_PRINT_ORIENTATION_PORTRAIT);
            printSettings.put_ScaleFactor(settings.ScaleFactor);
        }

        var handler = new WebView2PrintToPdfStreamCompletedHandler();
        webView.PrintToPdfStream(printSettings, handler);
        return handler.Result.Task;
    }

    public void Focus()
    {
        _hasResignedFocus = false;
        SafeCallController(() =>
            controller.MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC));
    }

    public void ResignFocus() => _hasResignedFocus = true;

    // The host moves only its own focus, so the page would still get the keys.
    // If the focus has already left the page's window, another web view can have it.
    private void ReturnFocusToHost(HWND pageFocus) => SafeCallController(() =>
    {
        var parent = new HWND(controller.GetParentWindow());
        var focus = PInvoke.GetFocus();
        if (!focus.IsNull && focus == pageFocus && PInvoke.IsChild(parent, focus))
            PInvoke.SetFocus(PInvoke.GetAncestor(parent, GET_ANCESTOR_FLAGS.GA_ROOT));
    });

    /// <summary>
    /// Asks the host to move the focus out of the page, and returns whether it did.
    /// </summary>
    internal bool OnMoveFocusRequested(IWebViewAdapterWithFocus.LostFocusDirection direction)
    {
        _hasResignedFocus = false;
        var focus = PInvoke.GetFocus();
        LostFocus?.Invoke(this, direction);
        if (_hasResignedFocus)
            ReturnFocusToHost(focus);
        return _hasResignedFocus;
    }

    internal bool OnAcceleratorKeyPressed(ICoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        var key = VirtualKeyTransform.ToKey(e.GetVirtualKey());
        var modifiers = VirtualKeyTransform.GetModifiers();
        if (!PageShortcuts.IsShortcut(key, modifiers))
            return false;

        var press = e.GetKeyEventKind() is COREWEBVIEW2_KEY_EVENT_KIND.COREWEBVIEW2_KEY_EVENT_KIND_KEY_DOWN
            or COREWEBVIEW2_KEY_EVENT_KIND.COREWEBVIEW2_KEY_EVENT_KIND_SYSTEM_KEY_DOWN;
        // X11 uses the same scan codes with an offset, except for the extended keys and the keys after F12.
        var status = e.GetPhysicalKeyStatus();
        var physicalKey = status is { IsExtendedKey: 0, ScanCode: <= 0x58 }
            ? Gtk.KeyTransform.PhysicalKeyFromScanCode((ushort)(status.ScanCode + 8))
            : PhysicalKey.None;

        // The host also resigns when the page gets the focus, so this counts only while the app handles the shortcut.
        // Another shortcut can arrive during that, if the app processes messages.
        var hadResignedFocus = _hasResignedFocus;
        _hasResignedFocus = false;
        // The browser process waits until it knows whether the key is handled. This releases it if the app processes
        // messages while the handler runs, for example in a modal window.
        var isRunning = true;
        WebViewDispatcher.InvokeAsync(() =>
        {
            if (isRunning && !Disposed)
                SafeCallController(() => e.SetHandled(true));
        });
        var focus = PInvoke.GetFocus();
        try
        {
            var handled = PageShortcuts.Raise(Input, press, key, physicalKey, modifiers);
            if (_hasResignedFocus)
                ReturnFocusToHost(focus);
            return handled;
        }
        finally
        {
            isRunning = false;
            _hasResignedFocus = hadResignedFocus;
        }
    }

    private void SafeCallController(Action action)
    {
        if (Disposed || controller == null)
        {
            return;
        }
        try
        {
            action();
        }
        catch (ArgumentException ex) when (ex.HResult == HResult.EInvalidArg)
        {
            // Controller rejected MoveFocus with E_INVALIDARG — transient state during
            // async init or window-activation race. Safe to ignore; focus re-establishes
            // naturally once the controller reaches a ready state.
        }
        catch (COMException ex) when (ex.HResult is HResult.EInvalidArg or HResult.EInvalidState)
        {
            // Same transient rejection surfaced as COMException depending on the
            // source-generated interop path (e.g. during controller teardown).
        }
    }

    private static class HResult
    {
        // E_INVALIDARG (0x80070057): returned by MoveFocus during async init or window-activation races,
        // and by NavigateToString for content over the size limit.
        public const int EInvalidArg = unchecked((int)0x80070057);
        // ERROR_INVALID_STATE (0x8007139F): observed in teardown-phase rejections.
        public const int EInvalidState = unchecked((int)0x8007139F);
    }

    internal EventHandler<WebViewNavigationStartingEventArgs>? GetNavigationStarted() => NavigationStarted;
    internal EventHandler<WebViewNavigationCompletedEventArgs>? GetNavigationCompleted() => NavigationCompleted;
    internal EventHandler<WebMessageReceivedEventArgs>? GetWebMessageReceived() => WebMessageReceived;
    internal EventHandler<WebResourceRequestedEventArgs>? GetWebResourceRequested() => _webResourceRequested;
    internal EventHandler<WebViewNewWindowRequestedEventArgs>? GetNewWindowRequested() => NewWindowRequested;
    internal EventHandler? GetGotFocus()
    {
        _hasResignedFocus = false;
        return GotFocus;
    }
    internal EventHandler<WebViewProcessTerminatedEventArgs>? GetProcessTerminated() => ProcessTerminated;

    public async Task InitializeAsync(WindowsWebView2EnvironmentRequestedEventArgs environmentArgs)
    {
        CustomSchemes = WebResourceResponseHelper.GetCustomSchemes(environmentArgs);

        var addScriptCompletion = new AddScriptToExecuteOnDocumentCreatedCompletedHandler();
        var webView = TryGetWebView2() ?? throw new InvalidOperationException("WebView2 is not initialized.");
        WebViewEnvironment = (webView as ICoreWebView2_2)?.Environment();
        webView.AddScriptToExecuteOnDocumentCreated(
            WebViewHelper.BuildInvokeCSharpActionScript("window.chrome.webview", stringify: false), addScriptCompletion);
        _ = await addScriptCompletion.Result.Task;

        controller.SetIsVisible(1);

        if (controller is ICoreWebView2Controller3 controller3)
        {
            controller3.SetShouldDetectMonitorScaleChanges(0);
            controller3.SetBoundsMode(COREWEBVIEW2_BOUNDS_MODE.COREWEBVIEW2_BOUNDS_MODE_USE_RAW_PIXELS);
        }

        var settings = webView.GetSettings();
        settings.SetAreDevToolsEnabled(environmentArgs.EnableDevTools);

        // https://github.com/MicrosoftEdge/WebView2Feedback/issues/4993
        // if (settings is ICoreWebView2Settings2 settings2 
        //     && environmentArgs.UserAgent is { Length: > 0 } userAgent)
        // {
        //     settings2.SetUserAgent(userAgent);
        // }

        SizeChanged(default);

        _subscriptions = AddHandlers(webView);

        if (_webResourceRequested is not null)
        {
            webView.AddWebResourceRequestedFilter("*", 0);
        }

        // Always filtered, so unanswered requests still get a 404.
        foreach (var scheme in CustomSchemes)
        {
            webView.AddWebResourceRequestedFilter(scheme + ":*", 0);
        }
    }

    protected virtual void RegisterCallbacks(WebViewCallbacks callbacks)
    {
    }

    protected virtual void UnregisterCallbacks()
    {
    }

    private Action AddHandlers(ICoreWebView2 webView)
    {
        var callbacks = new WebViewCallbacks(new WeakReference<WebView2BaseAdapter>(this));
        webView.add_NavigationStarting(callbacks, out var navigationStartingToken);
        webView.add_NavigationCompleted(callbacks, out var navigationCompletedToken);
        webView.add_WebMessageReceived(callbacks, out var webMessageReceivedToken);
        webView.add_WebResourceRequested(callbacks, out var webResourceRequestedToken);
        webView.add_NewWindowRequested(callbacks, out var newWindowRequestedToken);
        webView.add_ProcessFailed(callbacks, out var processFailedToken);
        controller.add_MoveFocusRequested(callbacks, out var moveFocusRequestedToken);
        controller.add_GotFocus(callbacks, out var gotFocusToken);
        controller.add_AcceleratorKeyPressed(callbacks, out var acceleratorKeyPressedToken);
        RegisterCallbacks(callbacks);

        return () =>
        {
            webView.remove_NavigationStarting(navigationStartingToken);
            webView.remove_NavigationCompleted(navigationCompletedToken);
            webView.remove_WebMessageReceived(webMessageReceivedToken);
            webView.remove_WebResourceRequested(webResourceRequestedToken);
            webView.remove_NewWindowRequested(newWindowRequestedToken);
            webView.remove_ProcessFailed(processFailedToken);
            controller.remove_MoveFocusRequested(moveFocusRequestedToken);
            controller.remove_GotFocus(gotFocusToken);
            controller.remove_AcceleratorKeyPressed(acceleratorKeyPressedToken);
            UnregisterCallbacks();
        };
    }

    public void AddOrUpdateCookie(Cookie cookie)
    {
        if (TryGetWebView2() is ICoreWebView2_2 webView2)
        {
            var cookieManager = webView2.GetCookieManager();
            var unitEpoch = DateTime.SpecifyKind(new DateTime(1970, 1, 1), DateTimeKind.Utc);
            var seconds = (cookie.Expires.ToUniversalTime() - unitEpoch).TotalSeconds;

            var webViewCookie = cookieManager.CreateCookie(cookie.Name, cookie.Value, cookie.Domain, cookie.Path);
            webViewCookie.SetIsHttpOnly(cookie.HttpOnly ? 1 : 0);
            webViewCookie.SetIsSecure(cookie.Secure ? 1 : 0);
            webViewCookie.SetExpires(seconds < 0 ? -1.0d : seconds);
            cookieManager.AddOrUpdateCookie(webViewCookie);
        }
    }

    public void DeleteCookie(string name, string domain, string path)
    {
        if (TryGetWebView2() is ICoreWebView2_2 webView2)
        {
            var cookieManager = webView2.GetCookieManager();
            cookieManager.DeleteCookiesWithDomainAndPath(name, domain, path);
        }
    }

    public void DeleteCookie(Cookie cookie)
    {
        DeleteCookie(cookie.Name, cookie.Domain, cookie.Path);
    }

    public async Task<IReadOnlyList<Cookie>> GetCookiesAsync()
    {
        if (TryGetWebView2() is ICoreWebView2_2 webView2)
        {
            var cookieManager = webView2.GetCookieManager();
            var handler = new WebView2GetCookiesCompletedHandler();
            var unitEpoch = DateTime.SpecifyKind(new DateTime(1970, 1, 1), DateTimeKind.Utc);

            cookieManager.GetCookies(null, handler);
            var list = await handler.Result.Task;

            var cookies = new List<Cookie>();
            for (uint i = 0; i < list.GetCount(); i++)
            {
                var cookie = list.GetValueAtIndex(i);
                var seconds = cookie.GetExpires();
                cookies.Add(new Cookie(cookie.GetName(), cookie.GetValue(), cookie.GetPath(), cookie.GetDomain())
                {
                    Expires = seconds < 0.0 ?
                        DateTime.MinValue :
                        seconds * 10000000.0 + unitEpoch.Ticks > DateTime.MaxValue.Ticks ?
                            DateTime.MaxValue :
                            unitEpoch.AddSeconds(seconds),
                    HttpOnly = cookie.GetIsHttpOnly() == 1,
                    Secure = cookie.GetIsSecure() == 1,
                });
            }

            return cookies;
        }

        return [];
    }

    protected virtual void Dispose(bool disposing)
    {
        if (!disposing || Disposed)
        {
            return;
        }

        Disposed = true;
        // Late deferred responses become no-ops.
        WebViewEnvironment = null;
        Interlocked.Exchange(ref _subscriptions, null)?.Invoke();
        controller?.Close();
    }

    public void Dispose()
    {
        Dispose(true);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Disposes the adapter after a failed initialization.
    /// A cleanup error is logged, so the caller can rethrow the original error.
    /// </summary>
    internal void DisposeAfterFailure()
    {
        try
        {
            Dispose();
        }
        catch (Exception ex)
        {
            Logger.TryGet(LogEventLevel.Warning, "WebView2")?.Log(this,
                "Failed to dispose the WebView2 adapter: {Exception}", ex);
        }
    }

    ~WebView2BaseAdapter()
    {
        Dispose(false);
    }

    IntPtr IWindowsWebView2PlatformHandle.CoreWebView2 => TryGetWebView2() is { } webView ?
        WindowsUtility.GetBorrowedComPointer(webView) :
        IntPtr.Zero;

    IntPtr IWindowsWebView2PlatformHandle.CoreWebView2Controller =>
        WindowsUtility.GetBorrowedComPointer(controller);

    internal static DetailedWebViewAdapterInfo GetWebView2Info(
        string? browserExecutableFolder,
        WebViewEmbeddingScenario scenarios = WebViewEmbeddingScenario.NativeControlHost)
    {
        if (!OperatingSystem.IsWindows())
        {
            return WebViewAdapterInfo.PlatformNotSupported(WebViewAdapterType.WebView2);
        }

        var error = Win.WebView2.CoreWebView2Environment.TryFindWebView2Runtime(
            browserExecutableFolder, out var runtimeHandle, out var version);
        if (runtimeHandle == IntPtr.Zero && error is not null)
        {
            return new DetailedWebViewAdapterInfo(
                WebViewAdapterType.WebView2,
                WebViewEngine.Blink,
                IsSupported: true,
                IsInstalled: false,
                Version: null,
                UnavailableReason: error,
                SupportedScenarios: scenarios);
        }

        return new DetailedWebViewAdapterInfo(
            WebViewAdapterType.WebView2,
            WebViewEngine.Blink,
            IsSupported: true,
            IsInstalled: true,
            Version: version,
            UnavailableReason: null,
            SupportedScenarios: scenarios);
    }
}
