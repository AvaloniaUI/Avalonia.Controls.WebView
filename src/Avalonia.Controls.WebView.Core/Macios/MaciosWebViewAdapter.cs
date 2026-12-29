using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Macios.Interop;
using Avalonia.Controls.Macios.Interop.WebKit;
using Avalonia.Controls.Utils;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;

namespace Avalonia.Controls.Macios;

[SupportedOSPlatform("macos")]
[SupportedOSPlatform("ios")]
internal class MaciosWebViewAdapter : IWebViewAdapterWithFocus, IWebViewAdapterWithInputRedirect,
    IWebViewAdapterWithCookieManager, IWebViewAdapterWithCommands, IWebViewAdapterWithProcessTermination,
    IWebViewWithPrint, IAppleWKWebViewPlatformHandle
{
    private const int SchemeTaskChunkSize = 64 * 1024;

    private readonly string _scriptHandlerMessageName;
    private readonly NSString _scriptHandlerMessageNameNative;
    private readonly WKWebViewConfiguration _config;
    private readonly WKWebView _webView;
    private readonly WKNavigationDelegate _navDelegate;
    private readonly WKScriptMessageHandler _scriptHandler;
    private readonly string[] _customSchemes;
    private readonly WKURLSchemeHandler? _schemeHandler;
    private readonly Dictionary<IntPtr, (WKURLSchemeTask Task, CancellationTokenSource Cancellation)> _schemeTasks = [];
    private bool _disposed;

    static MaciosWebViewAdapter()
    {
        WebKit.PreloadWebKit();
    }

    public MaciosWebViewAdapter(AppleWKWebViewEnvironmentRequestedEventArgs options)
    {
        _customSchemes = WebResourceResponseHelper.GetCustomSchemes(options);
        foreach (var scheme in _customSchemes)
        {
            // WebKit raises an Objective-C exception for these.
            if (WKWebView.HandlesURLScheme(scheme))
                throw new ArgumentException($"WKWebView handles the '{scheme}' scheme itself.", nameof(options));
        }

        _scriptHandler = new WKScriptMessageHandler();
        _scriptHandler.DidReceiveScriptMessage += OnScriptHandlerOnDidReceiveScriptMessage;

        _scriptHandlerMessageName = options.ScriptHandlerMessageName ?? WebViewHelper.PostAvWebViewMessageName;
        _scriptHandlerMessageNameNative = NSString.Create(_scriptHandlerMessageName);
        _config = new WKWebViewConfiguration { JavaScriptEnabled = true };
        _config.AddScriptMessageHandler(_scriptHandler, _scriptHandlerMessageNameNative);
        _config.AddUserScript(WebViewHelper.BuildWebKitInvokeCSharpActionScript(_scriptHandlerMessageName, stringify: true));

        if (_customSchemes.Length > 0)
        {
            _schemeHandler = new WKURLSchemeHandler();
            _schemeHandler.StartURLSchemeTask += OnSchemeHandlerStartURLSchemeTask;
            _schemeHandler.StopURLSchemeTask += OnSchemeHandlerStopURLSchemeTask;
            foreach (var scheme in _customSchemes)
            {
                using var nsScheme = NSString.Create(scheme);
                _config.SetURLSchemeHandler(_schemeHandler, nsScheme);
            }
        }

        if (options.ApplicationNameForUserAgent is not null)
        {
            using var appName = NSString.Create(options.ApplicationNameForUserAgent);
            _config.ApplicationNameForUserAgent = appName;
        }

        if (OperatingSystem.IsIOSVersionAtLeast(14, 0)
            || OperatingSystem.IsMacOSVersionAtLeast(11, 0))
        {
            _config.LimitsNavigationsToAppBoundDomains = options.LimitsNavigationsToAppBoundDomains;
        }

        if (OperatingSystem.IsIOSVersionAtLeast(14, 5)
            || OperatingSystem.IsMacOSVersionAtLeast(11, 3))
        {
            _config.UpgradeKnownHostsToHTTPS = options.UpgradeKnownHostsToHTTPS;
        }

        _config.WebsiteDataStore = (options.NonPersistentDataStore, options.DataStoreIdentifier) switch
        {
            (true, _) => WKWebsiteDataStore.NonPersistent,
            var (_, id)
                when id != Guid.Empty && (OperatingSystem.IsIOSVersionAtLeast(17, 0) ||
                                          OperatingSystem.IsMacOSVersionAtLeast(14, 0))
                => WKWebsiteDataStore.ForIdentifier(id),
            _ => WKWebsiteDataStore.Default,
        };

        _config.Preferences.MediaDevicesEnabled = true; // undocumented, but necessary for getUserMedia to work
        _config.Preferences.DeveloperExtrasEnabled = options.EnableDevTools;

        _navDelegate = new WKNavigationDelegate();
        _navDelegate.DidFinishNavigation += OnDelegateOnDidFinishNavigation;
        _navDelegate.DidFailNavigation += OnDelegateOnDidFailNavigation;
        _navDelegate.DecidePolicyNavigation += OnDelegateOnDecidePolicyNavigation;
        _navDelegate.WebContentProcessDidTerminate += OnDelegateOnWebContentProcessDidTerminate;

        _webView = new WKWebView(_config);
        // The view is released explicitly in ReleaseWebView, never by the wrapper.
        // Otherwise, the wrapper finalizer would release an NSView/UIView on the GC finalizer thread,
        // while AppKit and UIKit views must be released on the main thread.
        _webView.UnsafeDisown();
        try
        {
            _webView.NavigationDelegate = _navDelegate;
            _webView.Opaque = false;
            if (OperatingSystem.IsMacOS())
                _webView.DrawsBackground = false;
            _webView.PerformKeyEquivalent += WebViewOnPerformKeyEquivalent;
            _webView.BecomeFirstResponder += OnWebViewOnBecomeFirstResponder;
            _webView.ResignFirstResponder += OnWebViewOnResignFirstResponder;

            if (OperatingSystem.IsIOS() && options.EnableDevTools)
            {
                using var key = NSString.Create("inspectable");
                Libobjc.void_objc_msgSend(
                    _webView.Handle,
                    Libobjc.sel_getUid("setValue:forKey:"),
                    NSNumber.Yes.Handle,
                    key.Handle);
            }
        }
        catch
        {
            _webView.NavigationDelegate = null;
            ReleaseWebView();
            throw;
        }
    }

    /// <summary>
    /// The WKWebView handle, or <see cref="IntPtr.Zero"/> once the adapter is disposed and the view is released.
    /// </summary>
    public IntPtr Handle => _disposed ? IntPtr.Zero : _webView.Handle;
    public string HandleDescriptor => OperatingSystem.IsMacOS() ? "NSView" : "UIView";

    public bool CanGoBack => _webView.CanGoBack;
    public bool CanGoForward => _webView.CanGoForward;

    public string? UserAgent
    {
        get
        {
            using var custom = _webView.CustomUserAgent;
            if (custom?.GetString() is { Length: > 0 } customStr)
                return customStr;
            var defaultUa = _webView.ValueForKey(WKWebView.UserAgentKey);
            return defaultUa != IntPtr.Zero ? NSString.TryGetString(defaultUa) : null;
        }
        set
        {
            if (value is not null)
            {
                using var nsValue = NSString.Create(value);
                _webView.CustomUserAgent = nsValue;
            }
            else
            {
                _webView.CustomUserAgent = null;
            }
        }
    }

    public Uri Source
    {
        get
        {
            using var sourceUrl = _webView.Url;
            return Uri.TryCreate(sourceUrl?.AbsoluteString, UriKind.RelativeOrAbsolute, out var source) ?
                source :
                WebViewHelper.EmptyPage;
        }
        set => Navigate(value);
    }

    public Color DefaultBackground
    {
        set
        {
            using var color = AppleColor.FromRGBA(
                value.R / 255f, value.G / 255f, value.B / 255f, value.A / 255f);
            _webView.BackgroundColor = color;
            if (OperatingSystem.IsIOS())
                _webView.ScrollView!.BackgroundColor = color;
        }
    }

    public event EventHandler<WebViewNavigationCompletedEventArgs>? NavigationCompleted;
    public event EventHandler<WebViewNavigationStartingEventArgs>? NavigationStarted;
    public event EventHandler<WebViewNewWindowRequestedEventArgs>? NewWindowRequested;
    public event EventHandler<WebMessageReceivedEventArgs>? WebMessageReceived;
    public event EventHandler<WebResourceRequestedEventArgs>? WebResourceRequested;
    public event EventHandler? GotFocus;
    public event EventHandler<IWebViewAdapterWithFocus.LostFocusDirection>? LostFocus;
    public event EventHandler<WebViewProcessTerminatedEventArgs>? ProcessTerminated;
    public event Action<RoutedEventArgs>? Input;
    public bool GoBack() => _webView.GoBack() != default;
    public bool GoForward() => _webView.GoForward() != default;

    public async Task<string?> InvokeScript(string script)
    {
        try
        {
            return await _webView.EvaluateJavaScriptAsync(script);
        }
        catch (NSErrorException ex)
            when (ex is { Domain: "WKErrorDomain", Code: 4 } && ex.Data.Contains("WKJavaScriptExceptionMessage"))
        {
            throw new JavaScriptException(ex.Data["WKJavaScriptExceptionMessage"]!.ToString()!, ex);
        }
    }

    public void Navigate(Uri url)
    {
        using var request = NSURLRequest.FromUri(url);
        _ = _webView.LoadRequest(request);
    }

    public void NavigateToString(string text, Uri? baseUri)
    {
        using var baseUrlStr = NSString.Create(baseUri?.ToString() ?? "http://localhost:12345/");
        using var baseUrl = new NSUrl(baseUrlStr);
        using var html = NSString.Create(text);
        _ = _webView.LoadHtmlString(html, baseUrl);
    }

    public bool Refresh() => _webView.Reload() != default;

    public bool Stop()
    {
        _webView.StopLoading();
        return true;
    }

    public void Dispose()
    {
        // Dispose can be reached more than once (cancelled initialization, reparenting scope, user code).
        // A second pass would release the already freed view again.
        if (_disposed)
            return;
        _disposed = true;

        _webView.RemoveFromSuperview();

        _scriptHandler.DidReceiveScriptMessage -= OnScriptHandlerOnDidReceiveScriptMessage;
        _navDelegate.DidFinishNavigation -= OnDelegateOnDidFinishNavigation;
        _navDelegate.DidFailNavigation -= OnDelegateOnDidFailNavigation;
        _navDelegate.DecidePolicyNavigation -= OnDelegateOnDecidePolicyNavigation;
        _navDelegate.WebContentProcessDidTerminate -= OnDelegateOnWebContentProcessDidTerminate;
        _webView.PerformKeyEquivalent -= WebViewOnPerformKeyEquivalent;
        _webView.BecomeFirstResponder -= OnWebViewOnBecomeFirstResponder;
        _webView.ResignFirstResponder -= OnWebViewOnResignFirstResponder;

        _config.RemoveScriptMessageHandler(_scriptHandlerMessageNameNative);
        _scriptHandlerMessageNameNative.Dispose();
        _webView.NavigationDelegate = null;
        _webView.LoadRequest(null);

        if (_schemeHandler is not null)
        {
            _schemeHandler.StartURLSchemeTask -= OnSchemeHandlerStartURLSchemeTask;
            _schemeHandler.StopURLSchemeTask -= OnSchemeHandlerStopURLSchemeTask;
            foreach (var (schemeTask, cancellation) in _schemeTasks.Values)
            {
                // Not stopped by WebKit, so it still waits for an answer.
                if (!cancellation.IsCancellationRequested)
                    schemeTask.DidFailWithError(NSError.CreateUrlError(NSURLErrorCode.Cancelled));
                cancellation.Cancel();
            }
            _schemeTasks.Clear();
            _schemeHandler.Dispose();
        }

        _scriptHandler.Dispose();
        _navDelegate.Dispose();
        _config.Dispose();

        // Dispose runs on the UI thread, and the view is already removed from its superview above.
        // Release it right away: a posted release would never run if the dispatcher has already stopped,
        // leaking the WKWebView together with its WebContent process.
        ReleaseWebView();
    }

    // The wrapper is disowned, so its reference is released here, on the UI thread.
    // Without it, the WKWebView and its WebContent process outlive the control.
    private void ReleaseWebView() => _webView.Release();

    public void SizeChanged(PixelSize containerSize)
    {
    }

    public void SetParent(IPlatformHandle parent)
    {
        // no-op
        // macOS control don't need to be explicitly parented
    }

    public void Focus()
    {
        if (OperatingSystem.IsMacOS()) _webView.MakeFirstResponder();
    }

    public void ResignFocus()
    {
        if (OperatingSystem.IsMacOS()) _webView.RemoveFirstResponder();
    }

    private async void OnScriptHandlerOnDidReceiveScriptMessage(object? sender, WKScriptMessageHandler.ScriptMessageEventArgs args)
    {
        if (args.Name == _scriptHandlerMessageName)
        {
            var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var state = new WKWebView.JSCallState(_webView.Handle, tcs);
            await WKWebView.PtrResultToString(args.Body, state);
            var str = await tcs.Task;
            WebMessageReceived?.Invoke(this, new WebMessageReceivedEventArgs { Body = str });
        }
    }

    private void OnSchemeHandlerStopURLSchemeTask(object? sender, WKURLSchemeHandler.URLSchemeTaskEventArgs e)
    {
        if (_schemeTasks.TryGetValue(e.Task, out var schemeTask))
            schemeTask.Cancellation.Cancel();
    }

    private async void OnSchemeHandlerStartURLSchemeTask(object? sender, WKURLSchemeHandler.URLSchemeTaskEventArgs e)
    {
        // WebKit calls both callbacks on the main thread, and every continuation below returns to it.
        using var task = new WKURLSchemeTask(e.Task);
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        _schemeTasks[e.Task] = (task, cancellation);
        WebViewWebResourceResponse? response = null;
        try
        {
            using var request = task.Request;
            using var nsUrl = request.Url;
            var headers = new NativeHeadersCollection(new WKWebKitNativeHttpRequestHeaders(request, true));
            try
            {
                var webRequest = new WebViewWebResourceRequest
                {
                    Method = request.HTTPMethod.GetString() is { } method ? new HttpMethod(method) : HttpMethod.Get,
                    Uri = new Uri(nsUrl.AbsoluteString!),
                    Headers = headers,
                };
                // Waited without ct, so a late response is still disposed below.
                response = await WebResourceResponseHelper.RaiseAsync(this, WebResourceRequested, webRequest)
                    ?? WebResourceResponseHelper.NotFound();
                response = WebResourceResponseHelper.ApplyRange(webRequest, response);
            }
            finally
            {
                headers.Dispose();
            }

            if (ct.IsCancellationRequested)
                return;
            using (var httpResponse = NSHTTPURLResponse.Create(
                       nsUrl, (int)response.StatusCode, WebResourceResponseHelper.GetValidHeaders(response)))
            {
                task.DidReceiveResponse(httpResponse);
            }

            if (response.Content is { } content)
            {
                var buffer = new byte[SchemeTaskChunkSize];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    if (ct.IsCancellationRequested)
                        return;
                    using var data = NSData.Create(buffer.AsSpan(0, read));
                    task.DidReceiveData(data);
                }
            }

            if (!ct.IsCancellationRequested)
                task.DidFinish();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Stopped by WebKit.
        }
        catch (Exception ex)
        {
            WebResourceResponseHelper.LogError("Failed to answer a custom scheme request: {Exception}", ex);
            if (!ct.IsCancellationRequested)
                task.DidFailWithError(NSError.CreateUrlError(NSURLErrorCode.ResourceUnavailable));
        }
        finally
        {
            _schemeTasks.Remove(e.Task);
            WebResourceResponseHelper.DisposeContent(response);
        }
    }

    private void OnDelegateOnDecidePolicyNavigation(object? _, WKNavigationDelegate.DecidePolicyNavigationEventArgs args)
    {
        using var nsUrl = args.Request.Url;
        var url = new Uri(nsUrl.AbsoluteString!);

        // Custom scheme requests are raised by the scheme handler instead, where they can be answered.
        if (WebResourceRequested is { } webResourceRequested
            && !WebResourceResponseHelper.IsCustomScheme(url, _customSchemes))
        {
            var headers = new WKWebKitNativeHttpRequestHeaders(args.Request, true);
            var headersWrapper = new NativeHeadersCollection(headers);
            var webResourceArgs = new WebResourceRequestedEventArgs
            {
                Request = new WebViewWebResourceRequest
                {
                    Method = new HttpMethod(args.Request.HTTPMethod.GetString()!),
                    Uri = url,
                    Headers = headersWrapper,
                }
            };

            webResourceRequested.Invoke(this, webResourceArgs);
            headersWrapper.Dispose();
            // WebKit can't answer http(s) requests from the app.
            WebResourceResponseHelper.DisposeContentWhenDone(webResourceArgs);
        }

        if (args.TargetFrame == IntPtr.Zero)
        {
            var newWindowRequestedArgs = new WebViewNewWindowRequestedEventArgs { Request = url };
            NewWindowRequested?.Invoke(this, newWindowRequestedArgs);
            args.Cancel = newWindowRequestedArgs.Handled;
        }
        else
        {
            var startedArgs = new WebViewNavigationStartingEventArgs { Request = url };
            NavigationStarted?.Invoke(this, startedArgs);
            args.Cancel = startedArgs.Cancel;
        }
    }

    private void OnDelegateOnDidFinishNavigation(object? sender, EventArgs args)
    {
        using var url = _webView.Url;
        NavigationCompleted?.Invoke(this, new WebViewNavigationCompletedEventArgs { Request = Uri.TryCreate(url!.AbsoluteString, UriKind.Absolute, out var uri) ? uri : null, IsSuccess = true });
    }

    private void OnDelegateOnDidFailNavigation(object? sender, string? failingUrl)
    {
        NavigationCompleted?.Invoke(this, new WebViewNavigationCompletedEventArgs { Request = Uri.TryCreate(failingUrl, UriKind.Absolute, out var uri) ? uri : null, IsSuccess = false });
    }

    private void OnDelegateOnWebContentProcessDidTerminate(object? sender, EventArgs args)
    {
        // WKWebView doesn't report a termination reason.
        ProcessTerminated?.Invoke(this, new WebViewProcessTerminatedEventArgs { Reason = null });
    }

    private void OnWebViewOnResignFirstResponder(object? o, EventArgs eventArgs)
    {
        LostFocus?.Invoke(this, IWebViewAdapterWithFocus.LostFocusDirection.Unknown);
    }

    private void OnWebViewOnBecomeFirstResponder(object? o, EventArgs eventArgs)
    {
        GotFocus?.Invoke(this, EventArgs.Empty);
    }

    private void WebViewOnPerformKeyEquivalent(object? sender, AppleView.PerformKeyEquivalentEventArgs e)
    {
        if (!OperatingSystem.IsMacOS() || !_webView.IsFirstResponder)
            return;

        var code = e.Event.KeyCode;
        var modifier = e.Event.ModifierFlags;

        KeyModifiers modifiers = 0;
        if ((modifier & NSEvent.NSEventModifierMask.ControlKeyMask) != 0)
            modifiers |= KeyModifiers.Control;
        if ((modifier & NSEvent.NSEventModifierMask.ShiftKeyMask) != 0)
            modifiers |= KeyModifiers.Shift;
        if ((modifier & NSEvent.NSEventModifierMask.AlternateKeyMask) != 0)
            modifiers |= KeyModifiers.Alt;
        if ((modifier & NSEvent.NSEventModifierMask.CommandKeyMask) != 0)
            modifiers |= KeyModifiers.Meta;

        var physicalKey = KeyTransform.GetPhysicalKeyForCode(code);

        if (physicalKey != 0 &&
            (modifiers != 0 || physicalKey is >= PhysicalKey.F1 and <= PhysicalKey.F12))
        {
            if (modifiers != 0)
            {
                if (modifiers.HasFlag(KeyModifiers.Control))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyDownEvent, PhysicalKey.ControlLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Shift))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyDownEvent, PhysicalKey.ShiftLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Alt))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyDownEvent, PhysicalKey.AltLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Meta))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyDownEvent, PhysicalKey.MetaLeft, KeyModifiers.None);
            }

            var handled = RaiseKeyBubbleEvent(InputElement.KeyDownEvent, physicalKey, modifiers) ||
                      RaiseKeyBubbleEvent(InputElement.KeyUpEvent, physicalKey, modifiers);

            if (modifiers != 0)
            {
                if (modifiers.HasFlag(KeyModifiers.Control))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyUpEvent, PhysicalKey.ControlLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Shift))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyUpEvent, PhysicalKey.ShiftLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Alt))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyUpEvent, PhysicalKey.AltLeft, KeyModifiers.None);
                if (modifiers.HasFlag(KeyModifiers.Meta))
                    _ = RaiseKeyBubbleEvent(InputElement.KeyUpEvent, PhysicalKey.MetaLeft, KeyModifiers.None);
            }

            if (handled)
            {
                e.Handled = true;
                return;
            }
        }

        // The app gets the shortcut first, and can move the focus or remove the web view without handling it.
        if (e.Event.Type == 10 /* NSEventType.KeyDown */ && _webView.IsFirstResponder)
            e.Handled = RunEditCommand(e.Event.CharactersIgnoringModifiers, modifiers);
    }

    private bool RunEditCommand(string? chars, KeyModifiers modifiers)
    {
        if (!modifiers.HasFlag(KeyModifiers.Meta))
            return false;

        switch (chars)
        {
            case "c":
                _webView.Copy();
                return true;
            case "v":
                _webView.Paste();
                return true;
            case "x":
                _webView.Cut();
                return true;
            case "a":
                _webView.SelectAll();
                return true;
            // why charactersIgnoringModifiers didn't ignore modifiers?
            case "z" or "Z" when modifiers.HasFlag(KeyModifiers.Shift):
                return _webView.Redo();
            case "z":
                return _webView.Undo();
            default:
                return false;
        }
    }

    private bool RaiseKeyBubbleEvent(RoutedEvent routedEvent, PhysicalKey physicalKey, KeyModifiers modifiers)
    {
        var args = new KeyEventArgs
        {
            RoutedEvent = routedEvent,
            Route = RoutingStrategies.Bubble,
            PhysicalKey = physicalKey,
            Key = physicalKey.ToQwertyKey(),
            KeyModifiers = modifiers
        };
        WebViewDispatcher.InvokeInput(() => Input?.Invoke(args));
        return args.Handled;
    }

    public void AddOrUpdateCookie(Cookie cookie)
    {
        using var cookieStore = _config.WebsiteDataStore.HttpCookieStore;
        cookieStore.SetCookie(cookie);
    }

    public void DeleteCookie(string name, string domain, string path)
    {
        DeleteCookie(new Cookie(name, ".", path, domain));
    }

    public void DeleteCookie(Cookie cookie)
    {
        using var cookieStore = _config.WebsiteDataStore.HttpCookieStore;
        cookieStore.DeleteCookie(cookie);
    }

    public async Task<IReadOnlyList<Cookie>> GetCookiesAsync()
    {
        using var cookieStore = _config.WebsiteDataStore.HttpCookieStore;
        return await cookieStore.GetAllCookies();
    }

    public bool ShowPrintUI()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11, 0))
            return false;

        var window = AppleView.GetWindow(_webView.Handle);
        if (window == IntPtr.Zero)
            return false;

        var printInfo = new NSPrintInfo();
        var operation = _webView.PrintOperationWithPrintInto(printInfo);
        if (operation is null)
            return false;

        _ = operation.RunOperationModalForWindow(window);
        return true;
    }

    public async Task<Stream> PrintToPdfStreamAsync()
    {
        if (!OperatingSystem.IsMacOSVersionAtLeast(11, 0)
            && !OperatingSystem.IsIOSVersionAtLeast(14, 0))
            throw new PlatformNotSupportedException();

        using var configuration = new WKPDFConfiguration();
        if (OperatingSystem.IsIOS() && _webView.ScrollView?.ContentSize is { } contentSize)
            configuration.Rect = new CGRect(0, 0, contentSize.Width, contentSize.Height);
        return await _webView.CreatePdf(configuration);
    }

    public void Copy() => _webView.Copy();
    public void Cut() => _webView.Cut();
    public void Paste() => _webView.Paste();
    public void SelectAll() => _webView.SelectAll();
    public void Undo() => _webView.Undo();
    public void Redo() => _webView.Redo();

    IntPtr IAppleWKWebViewPlatformHandle.WKWebView => Handle;
    IntPtr IAppleWKWebViewPlatformHandle.GetWKWebViewRetained() =>
        _disposed ? throw new ObjectDisposedException(nameof(MaciosWebViewAdapter)) : _webView.Retain();

    internal static DetailedWebViewAdapterInfo GetWkWebViewInfo(WebViewEmbeddingScenario scenarios = WebViewEmbeddingScenario.NativeControlHost)
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsIOS())
        {
            return WebViewAdapterInfo.PlatformNotSupported(WebViewAdapterType.WkWebView);
        }

        string? unavailableReason = null;
        bool isAvailable = true;

        if (!OperatingSystem.IsMacOSVersionAtLeast(10, 10)
            && !OperatingSystem.IsIOSVersionAtLeast(8, 0))
        {
            isAvailable = false;
            unavailableReason = "WKWebView requires macOS 10.10+ or iOS 8.0+.";
        }

        if (isAvailable && !WebKit.PreloadWebKit())
        {
            isAvailable = false;
            unavailableReason = "WebKit.framework is not loaded";
        }

        return new DetailedWebViewAdapterInfo(
            WebViewAdapterType.WkWebView,
            WebViewEngine.WebKit,
            IsSupported: isAvailable,
            IsInstalled: isAvailable,
            Version: null,
            UnavailableReason: unavailableReason,
            SupportedScenarios: isAvailable ? scenarios : WebViewEmbeddingScenario.None);
    }
}

