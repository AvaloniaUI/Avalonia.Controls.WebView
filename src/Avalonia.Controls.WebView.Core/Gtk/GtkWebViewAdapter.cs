using System;
using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Linux;
using Avalonia.Controls.Utils;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Platform;
using static Avalonia.Controls.Gtk.GtkInterop;
using static Avalonia.Controls.Gtk.AvaloniaGtk;

namespace Avalonia.Controls.Gtk;

internal abstract class GtkWebViewAdapter : IWebViewAdapterWithFocus, IGtkWebViewPlatformHandle, IWebViewWithPrintWithOptions,
    IWebViewAdapterWithProcessTermination, IWebKitUriSchemeTarget
{
    internal enum WebKitLoadEvent
    {
        Started,
        Redirected,
        Committed,
        Finished
    }

    private static readonly unsafe IntPtr s_decidePolicyCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, int, IntPtr, int>)&DecidePolicy);

    private static readonly unsafe IntPtr s_loadChangedCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&LoadChanged);

    private static readonly unsafe IntPtr s_loadFailedCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, GError*, IntPtr, int>)&LoadFailed);

    private static readonly unsafe IntPtr s_scriptCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&InvokeScriptCallback);

    private static readonly unsafe IntPtr s_focusInCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, GdkEvent*, IntPtr, int>)&FocusInCallback);

    private static readonly unsafe IntPtr s_focusOutCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, GdkEvent*, IntPtr, int>)&FocusOutCallback);

    private static readonly unsafe IntPtr s_scriptMessageReceivedCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>)&ScriptMessageReceivedCallback);

    private static readonly unsafe IntPtr s_resourceLoadStartedCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>)&ResourceLoadStartedCallback);

    private static readonly unsafe IntPtr s_processTerminatedCallback =
        new((delegate* unmanaged[Cdecl]<IntPtr, int, IntPtr, void>)&ProcessTerminatedCallback);

    private readonly IntPtr _settings;
    private readonly string[] _customSchemes;
    private IntPtr _webViewHandle;
    private IntPtr _context;
    private IntPtr _dataManager;
    private GtkSignal? _loadChangedSignal;
    private GtkSignal? _loadFailedSignal;
    private GtkSignal? _decidePolicySignal;
    private GtkSignal? _focusInSignal;
    private GtkSignal? _focusOutSignal;
    private GtkSignal? _scriptMessageReceivedSignal;
    private GtkSignal? _resourceLoadStarted;
    private GtkSignal? _processTerminatedSignal;
    private Uri _source = WebViewHelper.EmptyPage;
    private bool _hostFocusChange;
    private readonly Linux.WebKitLoadTracker _loadTracker = new();

    protected GtkWebViewAdapter(GtkWebViewEnvironmentRequestedEventArgs args)
    {
        Linux.LinuxWebKitSelection.Current.OnLoading(WebViewAdapterType.WebKitGtk);
        _customSchemes = WebResourceResponseHelper.GetCustomSchemes(args);

        IntPtr context;
        if (args.EphemeralDataManager
            || args.BaseDataDirectory is { Length: >0}
            || args.BaseCacheDirectory is { Length: >0}
            || !args.SharedProcessModel
            || args.DisableCache)
        {
            if (args.EphemeralDataManager)
            {
                context = webkit_web_context_new_ephemeral();
            }
            else if (args is { BaseDataDirectory.Length: > 0, BaseCacheDirectory.Length: > 0 })
            {
                _dataManager = webkit_website_data_manager_new(
                    "base-data-directory", args.BaseDataDirectory,
                    "base-cache-directory", args.BaseCacheDirectory,
                    IntPtr.Zero);
                context = webkit_web_context_new_with_website_data_manager(_dataManager);
            }
            else if (args.BaseDataDirectory is { Length: > 0 })
            {
                _dataManager = webkit_website_data_manager_new(
                    "base-data-directory", args.BaseDataDirectory,
                    IntPtr.Zero);
                context = webkit_web_context_new_with_website_data_manager(_dataManager);
            }
            else if (args.BaseCacheDirectory is { Length: > 0 })
            {
                _dataManager = webkit_website_data_manager_new(
                    "base-cache-directory", args.BaseCacheDirectory,
                    IntPtr.Zero);
                context = webkit_web_context_new_with_website_data_manager(_dataManager);
            }
            else
            {
                context = webkit_web_context_new();
            }
            _context = context;

            if (args is { EphemeralDataManager: false, BaseDataDirectory.Length: > 0 })
            {
                webkit_cookie_manager_set_persistent_storage(
                    webkit_web_context_get_cookie_manager(context),
                    Linux.WebKitCookies.GetStoragePath(args.BaseDataDirectory),
                    Linux.WebKitCookies.SqliteStorage);
            }
            if (args.DisableCache)
            {
                webkit_web_context_set_cache_model(context, 0 /*WEBKIT_CACHE_MODEL_DOCUMENT_VIEWER*/);
            }
            if (!args.SharedProcessModel)
            {
                webkit_web_context_set_process_model(context, 1 /*WEBKIT_PROCESS_MODEL_MULTIPLE_SECONDARY_PROCESSES*/);
            }
        }
        else
        {
            context = webkit_web_context_get_default();
        }

        // Scheme handlers have to exist before the web view.
        if (_customSchemes.Length > 0)
            WebKitUriSchemeHandler.Gtk.Register(context, _customSchemes);

        _webViewHandle = webkit_web_view_new_with_context(context);
        if (_customSchemes.Length > 0)
            WebKitUriSchemeHandler.Gtk.AddWebView(_webViewHandle, this, _customSchemes);

        var contentManager = webkit_web_view_get_user_content_manager(WebViewHandle);
        _scriptMessageReceivedSignal = new GtkSignal(contentManager, $"script-message-received::{WebViewHelper.PostAvWebViewMessageName}", s_scriptMessageReceivedCallback, this);
        webkit_user_content_manager_register_script_message_handler(contentManager, WebViewHelper.PostAvWebViewMessageName);

        var script = webkit_user_script_new(
            WebViewHelper.BuildWebKitInvokeCSharpActionScript(),
            0, 0, IntPtr.Zero, IntPtr.Zero);
        webkit_user_content_manager_add_script(contentManager, script);
        webkit_user_script_unref(script);

        g_object_ref_sink(WebViewHandle);

        _settings = webkit_web_view_get_settings(WebViewHandle);
        if (args.EnableDevTools)
        {
            webkit_settings_set_enable_developer_extras(_settings, true);
        }
        if (args.ApplicationNameForUserAgent is { Length: > 0 } appUserAgent)
        {
            webkit_settings_set_user_agent_with_application_details(_settings, appUserAgent, null);
        }

        _loadChangedSignal = new GtkSignal(WebViewHandle, "load-changed", s_loadChangedCallback, this);
        _loadFailedSignal = new GtkSignal(WebViewHandle, "load-failed", s_loadFailedCallback, this);
        _decidePolicySignal = new GtkSignal(WebViewHandle, "decide-policy", s_decidePolicyCallback, this);
        _focusInSignal = new GtkSignal(WebViewHandle, "focus-in-event", s_focusInCallback, this);
        _focusOutSignal = new GtkSignal(WebViewHandle, "focus-out-event", s_focusOutCallback, this);
        _resourceLoadStarted = new GtkSignal(WebViewHandle, "resource-load-started", s_resourceLoadStartedCallback, this);
        _processTerminatedSignal = new GtkSignal(WebViewHandle, "web-process-terminated", s_processTerminatedCallback, this);
    }

    public IntPtr WebViewHandle => _webViewHandle;

    IntPtr IPlatformHandle.Handle => WebViewHandle;
    string IPlatformHandle.HandleDescriptor => "WebKitWebView";

    public bool CanGoBack => RunOnWebView(webkit_web_view_can_go_back);
    public bool CanGoForward => RunOnWebView(webkit_web_view_can_go_forward);

    public string? UserAgent
    {
        get
        {
            var ptr = RunOnGlibThread(() => webkit_settings_get_user_agent(_settings));
            return Marshal.PtrToStringUTF8(ptr);
        }
        set
        {
            RunOnGlibThread(() => webkit_settings_set_user_agent(_settings, value));
        }
    }

    public Uri Source
    {
        get => _source;
        set => Navigate(value);
    }

    public virtual Color DefaultBackground
    {
        set
        {
            // webkit_web_view_set_background_color (WebViewHandle, new GdkRGBA
            // {
            //     alpha = value.A /  255.0f,
            //     red = value.R /  255.0f,
            //     green = value.G /  255.0f,
            //     blue = value.B /  255.0f,
            // });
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

    /// <summary>
    /// The GTK toplevel holding the web view, or zero when the adapter has none.
    /// </summary>
    protected virtual IntPtr ToplevelHandle => IntPtr.Zero;

    /// <summary>
    /// True when <see cref="ToplevelHandle"/> is a GtkOffscreenWindow, whose GdkWindow has no native window behind it.
    /// </summary>
    protected virtual bool ToplevelIsOffscreen => false;

    public void Focus() => RunOnWebView(handle => RunHostFocusChange(() => FocusWebView(handle)));

    public void ResignFocus() => RunOnWebView(_ => RunHostFocusChange(UnfocusWebView));

    /// <summary>
    /// Whether to report the focus changes of GTK to the host.
    /// </summary>
    protected virtual bool ReportsGtkFocus => true;

    protected virtual void UnfocusWebView() => SendToplevelFocusChange(false);

    protected virtual void FocusWebView(IntPtr handle)
    {
        gtk_widget_grab_focus(handle);
        gtk_widget_has_focus(handle);
        SendToplevelFocusChange(true);
    }

    // The host already knows about focus changes it asked for. GTK raises the focus events for them synchronously,
    // so they are dropped here instead of being sent back. Sending them back raced with later host focus changes
    // and could pull focus back into the web view.
    private void RunHostFocusChange(Action action)
    {
        _hostFocusChange = true;
        try
        {
            action();
        }
        finally
        {
            _hostFocusChange = false;
        }
    }

    private unsafe void SendToplevelFocusChange(bool focusIn)
    {
        var toplevel = ToplevelHandle;
        if (toplevel == IntPtr.Zero || gtk_widget_get_window(toplevel) == IntPtr.Zero)
            return;

        // Activating an offscreen toplevel on x11 queries the pointer against a window that has no X counterpart. The
        // activation still lands; only the resulting BadWindow needs swallowing, and it is fatal untrapped.
        var trapped = ToplevelIsOffscreen && IsX11Display() ? gdk_display_get_default() : IntPtr.Zero;
        if (trapped != IntPtr.Zero)
        {
            gdk_x11_display_error_trap_push(trapped);
        }

        try
        {
            using var state = new EventSendState(GdkEventType.GDK_FOCUS_CHANGE, toplevel);
            state.Event->focus_change.@in = (short)(focusIn ? 1 : 0);
            gtk_widget_send_focus_change(toplevel, new IntPtr(state.Event));
        }
        finally
        {
            if (trapped != IntPtr.Zero)
            {
                gdk_x11_display_error_trap_pop(trapped);
            }
        }
    }

    private static bool IsX11Display()
    {
        var display = gdk_display_get_default();
        if (display == IntPtr.Zero)
            return false;

        try
        {
            return g_type_check_instance_is_a(display, gdk_x11_display_get_type());
        }
        catch (EntryPointNotFoundException)
        {
            return false;
        }
    }

    public bool GoBack()
    {
        if (!CanGoBack)
        {
            return false;
        }

        RunOnWebView(static handle => webkit_web_view_go_back(handle));
        return true;
    }

    public bool GoForward()
    {
        if (!CanGoForward)
        {
            return false;
        }

        RunOnWebView(static handle => webkit_web_view_go_forward(handle));
        return true;
    }

    public async Task<string?> InvokeScript(string script)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gcHandle = GCHandle.Alloc(tcs);
        try
        {
            await RunOnGlibThreadAsync(() =>
            {
                if (WebViewHandle == IntPtr.Zero)
                {
                    tcs.TrySetException(new InvalidOperationException("Web view was already disposed."));
                    return;
                }

                webkit_web_view_run_javascript(
                    WebViewHandle,
                    script,
                    IntPtr.Zero,
                    s_scriptCallback,
                    GCHandle.ToIntPtr(gcHandle));
            }).ConfigureAwait(false);
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            gcHandle.Free();
        }
    }

    public async void Navigate(Uri url)
    {
        var uri = url.AbsoluteUri;
        await RunOnWebView(handle => webkit_web_view_load_uri(handle, uri)).ConfigureAwait(false);
    }

    public async void NavigateToString(string text, Uri? baseUri)
    {
        var uri = baseUri?.AbsoluteUri;
        await RunOnWebView(handle => webkit_web_view_load_html(handle, text, uri)).ConfigureAwait(false);
    }

    public bool Refresh()
    {
        RunOnWebView(static handle => webkit_web_view_reload(handle));
        return true;
    }

    public bool Stop()
    {
        RunOnWebView(static handle => webkit_web_view_stop_loading(handle));
        return true;
    }

    public virtual void SetParent(IPlatformHandle parent)
    {
    }

    public bool ShowPrintUI()
    {
        RunOnWebView(static handle =>
        {
            using var operation = new GtkPrintOperation(handle);
            operation.RunDialog(IntPtr.Zero);
        });
        return true;
    }

    public Task<Stream> PrintToPdfStreamAsync(WebViewPrintSettings settings) => PrintToPdfStreamAsyncInternal(settings);
    public Task<Stream> PrintToPdfStreamAsync() => PrintToPdfStreamAsyncInternal(null);

    private async Task<Stream> PrintToPdfStreamAsyncInternal(WebViewPrintSettings? settings)
    {
        var tempFile = Path.GetTempFileName();
        GtkPrintOperation? operation = null; 
        try
        {
            await RunOnGlibThreadAsync(() =>
            {
                if (WebViewHandle == IntPtr.Zero)
                {
                    throw new InvalidOperationException("Web view was already disposed.");
                }

                operation = new GtkPrintOperation(WebViewHandle);

                if (settings is not null)
                {
                    operation.ApplySettings(settings);
                }
                
                operation.PrintToFile(tempFile);
            }).ConfigureAwait(false);

            await operation!.Task.ConfigureAwait(false);

            await using var stream = File.OpenRead(tempFile);
            var memoryStream = new MemoryStream();
            await stream.CopyToAsync(memoryStream);
            memoryStream.Seek(0, SeekOrigin.Begin);
            return memoryStream;
        }
        finally
        {
            File.Delete(tempFile);
            if (operation is not null)
            {
                await RunOnGlibThreadAsync(() =>
                {
                    operation.Dispose();
                });
            }
        }
    }

    public virtual void SizeChanged(PixelSize containerSize)
    {
    }

    private Task RunOnWebView(Action<IntPtr> action) => RunOnGlibThreadAsync(() =>
    {
        if (WebViewHandle != IntPtr.Zero)
        {
            action(WebViewHandle);
        }
    });

    private T RunOnWebView<T>(Func<IntPtr, T> func) => RunOnGlibThread(() =>
        WebViewHandle != IntPtr.Zero ? func(WebViewHandle) : default!);

    private Uri GetSourceUnsafe()
    {
        if (WebViewHandle == IntPtr.Zero)
        {
            return WebViewHelper.EmptyPage;
        }

        var uriPtr = webkit_web_view_get_uri(WebViewHandle);
        if (uriPtr == IntPtr.Zero)
        {
            return WebViewHelper.EmptyPage;
        }

        var uriString = Marshal.PtrToStringAuto(uriPtr);
        return uriString != null ? new Uri(uriString) : WebViewHelper.EmptyPage;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int DecidePolicy(IntPtr webView, IntPtr decision, int type, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter))
        {
            return False;
        }

        switch (type)
        {
            // WEBKIT_POLICY_DECISION_TYPE_NAVIGATION_ACTION
            case 0:
                if (adapter.NavigationStarted is { } startedHandler &&
                    GetUrlFromPolicyDecision(decision) is { } urlStr &&
                    Uri.TryCreate(urlStr, UriKind.Absolute, out var url))
                {
                    var args = new WebViewNavigationStartingEventArgs { Request = url };
                    InvokeOnUIThread(() => startedHandler.Invoke(adapter, args));
                    if (args.Cancel)
                    {
                        webkit_policy_decision_ignore(decision);
                        return True;
                    }
                }

                return False;
            // WEBKIT_POLICY_DECISION_TYPE_NEW_WINDOW_ACTION
            case 1:
                if (adapter.NewWindowRequested is { } windowHandler &&
                    GetUrlFromPolicyDecision(decision) is { } winUrlStr &&
                    Uri.TryCreate(winUrlStr, UriKind.Absolute, out var winUrl))
                {
                    var args = new WebViewNewWindowRequestedEventArgs { Request = winUrl };
                    InvokeOnUIThread(() => windowHandler.Invoke(adapter, args));
                    if (args.Handled)
                    {
                        webkit_policy_decision_ignore(decision);
                        return True;
                    }
                }

                return False;
            default:
                return True;
        }

        static string? GetUrlFromPolicyDecision(IntPtr decision)
        {
            var navigationAction = webkit_navigation_policy_decision_get_navigation_action(decision);
            if (navigationAction == IntPtr.Zero)
            {
                return null;
            }

            var request = webkit_navigation_action_get_request(navigationAction);
            if (request == IntPtr.Zero)
            {
                return null;
            }

            var uriPtr = webkit_uri_request_get_uri(request);
            if (uriPtr == IntPtr.Zero)
            {
                return null;
            }

            return Marshal.PtrToStringAuto(uriPtr);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void LoadChanged(IntPtr webView, int loadEvent, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter))
            return;

        var isSuccess = adapter._loadTracker.OnLoadChanged(
            loadEvent, Marshal.PtrToStringUTF8(webkit_web_view_get_uri(webView)));

        switch ((WebKitLoadEvent)loadEvent)
        {
            case WebKitLoadEvent.Committed:
                adapter._source = adapter.GetSourceUnsafe();
                if (isSuccess)
                    adapter.ReportNavigationCompleted(adapter._source, isSuccess: true);
                break;
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int LoadFailed(IntPtr webView, int loadEvent, IntPtr failingUri, GError* error, IntPtr data)
    {
        if (GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            && Marshal.PtrToStringUTF8(failingUri) is var uriString
            && adapter._loadTracker.OnLoadFailed(uriString, error->Code))
        {
            Uri.TryCreate(uriString, UriKind.Absolute, out var uri);
            adapter.ReportNavigationCompleted(uri, isSuccess: false);
        }

        // WebKit shows its error page.
        return False;
    }

    private void ReportNavigationCompleted(Uri? uri, bool isSuccess)
    {
        if (NavigationCompleted is { } handler)
        {
            WebViewDispatcher.InvokeAsync(() => handler.Invoke(this,
                new WebViewNavigationCompletedEventArgs { IsSuccess = isSuccess, Request = uri }));
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe void InvokeScriptCallback(IntPtr webView, IntPtr result, IntPtr data)
    {
        if (data == IntPtr.Zero || GCHandle.FromIntPtr(data).Target is not TaskCompletionSource<string?> tcs)
        {
            return;
        }

        GError* err = null;
        var jsResult = webkit_web_view_run_javascript_finish(webView, result, &err);
        if (jsResult == IntPtr.Zero)
        {
            if (err != null)
            {
                try
                {
                    var exception = Marshal.PtrToStringAuto(err->Message);
                    tcs.SetException(new JavaScriptException(exception ?? "Script failed"));
                }
                finally
                {
                    g_error_free(err);
                }
            }
        }
        else
        {
            try
            {
                tcs.SetResult(ScriptResultHelper.FromJson(GetValueFromJsResult(jsResult, asJson: true)));
            }
            finally
            {
                webkit_javascript_result_unref(jsResult);
            }
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FocusOutCallback(IntPtr widget, GdkEvent* gdkEvent, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            || adapter._hostFocusChange
            || !adapter.ReportsGtkFocus
            || adapter.LostFocus is not { } handler)
        {
            return False;
        }

        WebViewDispatcher.InvokeAsync(() =>
        {
            handler.Invoke(adapter, IWebViewAdapterWithFocus.LostFocusDirection.Unknown);
        });
        return False;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static unsafe int FocusInCallback(IntPtr widget, GdkEvent* gdkEvent, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            || adapter._hostFocusChange
            || !adapter.ReportsGtkFocus)
        {
            return False;
        }

        adapter.ReportGotFocus();
        return False;
    }

    protected void ReportGotFocus()
    {
        if (GotFocus is { } handler)
            WebViewDispatcher.InvokeAsync(() => handler.Invoke(this, EventArgs.Empty));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ScriptMessageReceivedCallback(IntPtr widget, IntPtr jsResult, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            || adapter.WebMessageReceived is not { } handler)
        {
            return;
        }

        var result = GetValueFromJsResult(jsResult);

        WebViewDispatcher.InvokeAsync(() =>
        {
            handler.Invoke(adapter, new WebMessageReceivedEventArgs { Body = result });
        });
    }

    // Not raised once disposed, the request then gets a 404.
    public Task<WebViewWebResourceResponse?> RaiseUriSchemeRequestAsync(WebViewWebResourceRequest request) =>
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(
            () => WebResourceResponseHelper.RaiseAsync(
                this, _webViewHandle == IntPtr.Zero ? null : WebResourceRequested, request));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ProcessTerminatedCallback(IntPtr webView, int reason, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            || adapter.ProcessTerminated is not { } handler)
        {
            return;
        }

        var reasonName = WebKitWebProcessTermination.GetReasonName(reason);
        WebViewDispatcher.InvokeAsync(() =>
        {
            handler.Invoke(adapter, new WebViewProcessTerminatedEventArgs { Reason = reasonName });
        });
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void ResourceLoadStartedCallback(IntPtr widget, IntPtr resource, IntPtr request, IntPtr data)
    {
        if (!GtkSignal.TryGetState<GtkWebViewAdapter>(data, out var adapter)
            || adapter.WebResourceRequested is not { } handler)
        {
            return;
        }

        var uriPtr = webkit_uri_request_get_uri(request);
        var uriString = Marshal.PtrToStringAuto(uriPtr);
        // Custom schemes are raised by WebKitUriSchemeHandler instead, where they can be answered.
        // WebKit allows hosts that Uri rejects, like app://a%20b/, which would throw below.
        if (uriString is null
            || !Uri.TryCreate(uriString, UriKind.Absolute, out var uri)
            || WebResourceResponseHelper.IsCustomScheme(uri, adapter._customSchemes))
        {
            return;
        }

        INativeHttpRequestHeaders headersImpl;
        if (HasSoup3)
        {
            var headers = webkit_uri_request_get_http_headers(request);
            headersImpl = headers != IntPtr.Zero ?
                new Soup3HttpHeaders(headers, false) : // seems like we can't mutate headers in this callback
                DictionaryNativeHttpRequestHeaders.ImmutableInstance;
        }
        else
        {
            Logger.TryGet(LogEventLevel.Verbose, "WebView")?.Log(null,
                "LibSoup3.0 is not available, header information won't be read");
            headersImpl = DictionaryNativeHttpRequestHeaders.ImmutableInstance;
        }

        var headersWrapper = new NativeHeadersCollection(headersImpl);
        var args = new WebResourceRequestedEventArgs
        {
            Request = new WebViewWebResourceRequest
            {
                Method = HttpMethod.Get, // that's not right, but let's keep it this way
                Uri = new Uri(uriString),
                Headers = headersWrapper
            }
        };

        // Not asynchronous, because the headers are only valid during this callback.
        InvokeOnUIThread(() => handler.Invoke(adapter, args));

        headersWrapper.Dispose();
        // This signal can't answer the request.
        WebResourceResponseHelper.DisposeContentWhenDone(args);
    }

    private static string? GetValueFromJsResult(IntPtr jsResult, bool asJson = false)
    {
        var jsValue = webkit_javascript_result_get_js_value(jsResult);
        if (jsValue == IntPtr.Zero || (asJson && jsc_value_is_undefined(jsValue) != 0))
        {
            return null;
        }

        var p = asJson ? jsc_value_to_json(jsValue, 0) : jsc_value_to_string(jsValue);
        if (p == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            return Marshal.PtrToStringUTF8(p);
        }
        finally
        {
            g_free(p);
        }
    }

    protected virtual void DisposeSafe(bool disposing)
    {
        if (disposing)
        {
            Interlocked.Exchange(ref _loadChangedSignal, null)?.Dispose();
            Interlocked.Exchange(ref _loadFailedSignal, null)?.Dispose();
            Interlocked.Exchange(ref _decidePolicySignal, null)?.Dispose();
            Interlocked.Exchange(ref _focusInSignal, null)?.Dispose();
            Interlocked.Exchange(ref _focusOutSignal, null)?.Dispose();
            Interlocked.Exchange(ref _scriptMessageReceivedSignal, null)?.Dispose();
            Interlocked.Exchange(ref _resourceLoadStarted, null)?.Dispose();
            Interlocked.Exchange(ref _processTerminatedSignal, null)?.Dispose();
        }

        var webView = Interlocked.Exchange(ref _webViewHandle, IntPtr.Zero);
        if (webView != IntPtr.Zero)
        {
            if (_customSchemes.Length > 0)
                WebKitUriSchemeHandler.Gtk.RemoveWebView(webView);

            gtk_widget_destroy(webView);
            g_object_unref(webView);
        }

        var context = Interlocked.Exchange(ref _context, IntPtr.Zero);
        if (context != IntPtr.Zero)
        {
            g_object_unref(context);
        }

        var dataManager = Interlocked.Exchange(ref _dataManager, IntPtr.Zero);
        if (dataManager != IntPtr.Zero)
        {
            g_object_unref(dataManager);
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        RunOnGlibThreadAsync(() =>
        {
            DisposeSafe(true);
        });
    }

    ~GtkWebViewAdapter()
    {
        _ = RunOnGlibThreadAsync(() =>
        {
            DisposeSafe(false);
        });
    }

    IntPtr IGtkWebViewPlatformHandle.WebKitWebView => WebViewHandle;
    
    internal static DetailedWebViewAdapterInfo GetWebKitGtkInfo(WebViewEmbeddingScenario scenarios = WebViewEmbeddingScenario.NativeDialog)
    {
        if (!OperatingSystem.IsLinux())
        {
            return WebViewAdapterInfo.PlatformNotSupported(WebViewAdapterType.WebKitGtk);
        }

        var version = AvaloniaGtk.TryGetVersion();

        return new DetailedWebViewAdapterInfo(
            WebViewAdapterType.WebKitGtk,
            WebViewEngine.WebKit,
            IsSupported: true,
            IsInstalled: version is not null,
            Version: version?.ToString(),
            UnavailableReason: version is not null ? null : "WebKitGtk library is not installed. Install webkit2gtk 4.0+ package.",
            SupportedScenarios: version is not null ? scenarios : WebViewEmbeddingScenario.None);
    }
    
    protected readonly unsafe ref struct EventSendState : IDisposable
    {
        private readonly IntPtr _evPtr;

        public EventSendState(GdkEventType eventType, IntPtr handle)
        {
            _evPtr = gdk_event_new(eventType);
            var ev = (GdkEvent*)_evPtr.ToPointer();
            ev->any.window = gtk_widget_get_window(handle); // gdk window
            ev->any.send_event = 1;
            g_object_ref(ev->any.window);
        }

        public GdkEvent* Event => (GdkEvent*)_evPtr.ToPointer();

        public bool Send()
        {
            gdk_event_put(_evPtr);
            return true;
        }

        public void Dispose()
        {
            if (_evPtr != IntPtr.Zero)
            {
                gdk_event_free(_evPtr);
            }
        }
    }
}
