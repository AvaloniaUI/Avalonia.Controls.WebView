using System;
using System.Net.Http;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using Avalonia.Controls.Utils;
using Avalonia.Controls.Win.WebView2.Interop;

namespace Avalonia.Controls.Win.WebView2;

[GeneratedComClass]
[SupportedOSPlatform("windows6.1")]
internal partial class WebViewCallbacks(WeakReference<WebView2BaseAdapter> weakAdapter) : ICoreWebView2NavigationStartingEventHandler,
    ICoreWebView2NavigationCompletedEventHandler, ICoreWebView2WebMessageReceivedEventHandler,
    ICoreWebView2NewWindowRequestedEventHandler, ICoreWebView2WebResourceRequestedEventHandler,
    ICoreWebView2MoveFocusRequestedEventHandler, ICoreWebView2FocusChangedEventHandler, ICoreWebView2CursorChangedEventHandler,
    ICoreWebView2ProcessFailedEventHandler, ICoreWebView2AcceleratorKeyPressedEventHandler
{
    public void Invoke(ICoreWebView2Controller sender, ICoreWebView2AcceleratorKeyPressedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter) && adapter.OnAcceleratorKeyPressed(e))
            e.SetHandled(true);
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2NavigationStartingEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetNavigationStarted() is { } handler
            && Uri.TryCreate(e.GetUri(), UriKind.Absolute, out var uri))
        {
            var args = new WebViewNavigationStartingEventArgs { Request = uri };
            handler.Invoke(adapter, args);
            if (args.Cancel) e.SetCancel(1);
        }
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2ProcessFailedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetProcessTerminated() is { } handler)
        {
            var kind = e.GetProcessFailedKind();
            // Only browser and main-frame render process exits mean the web content is gone.
            // A frame-only render exit leaves the top-level document running and replaces the
            // affected frames with error pages, so it is not reported here. WebView2 recreates
            // the remaining processes automatically (unresponsive, GPU, utility, sandbox helper).
            if (kind is COREWEBVIEW2_PROCESS_FAILED_KIND.COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED
                or COREWEBVIEW2_PROCESS_FAILED_KIND.COREWEBVIEW2_PROCESS_FAILED_KIND_RENDER_PROCESS_EXITED)
            {
                var reason = kind switch
                {
                    COREWEBVIEW2_PROCESS_FAILED_KIND.COREWEBVIEW2_PROCESS_FAILED_KIND_BROWSER_PROCESS_EXITED => "BrowserProcessExited",
                    _ => "RenderProcessExited",
                };
                handler.Invoke(adapter, new WebViewProcessTerminatedEventArgs { Reason = reason });
            }
        }
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2NavigationCompletedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetNavigationCompleted() is { } handler)
        {
            handler.Invoke(adapter,
                new WebViewNavigationCompletedEventArgs
                {
                    Request = new Uri(sender.GetSource()), IsSuccess = e.GetIsSuccess() == 1
                });
        }
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2WebMessageReceivedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetWebMessageReceived() is { } handler)
        {
            // this `Try` method can throw undescriptive ArgumentException. Keep going WinRT.
            if (e.TryGetWebMessageAsString(out var message) != 0)
            {
                message = e.WebMessageAsJson();
            }

            handler.Invoke(adapter, new WebMessageReceivedEventArgs { Body = message });
        }
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2NewWindowRequestedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetNewWindowRequested() is { } handler
            && Uri.TryCreate(e.GetUri(), UriKind.Absolute, out var uri))
        {
            var args = new WebViewNewWindowRequestedEventArgs { Request = uri };
            handler.Invoke(adapter, args);
            if (args.Handled) e.SetHandled(1);
        }
    }

    public void Invoke(ICoreWebView2 sender, ICoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!weakAdapter.TryGetTarget(out var adapter))
            return;

        var nativeRequest = e.GetRequest();
        if (!Uri.TryCreate(nativeRequest.GetUri(), UriKind.Absolute, out var uri))
            return;

        var isCustomScheme = WebResourceResponseHelper.IsCustomScheme(uri, adapter.CustomSchemes);
        if (adapter.GetWebResourceRequested() is not { } handler)
        {
            WebView2ResourceResponse.Answer(adapter, e, null, isCustomScheme, null);
            return;
        }

        var headersWrapper = new NativeHeadersCollection(
            new WebView2NativeHttpRequestHeaders(nativeRequest.GetHeaders()));
        var request = new WebViewWebResourceRequest
        {
            Headers = headersWrapper,
            Method = new HttpMethod(nativeRequest.GetMethod()),
            Uri = uri
        };

        var args = new WebResourceRequestedEventArgs { Request = request };
        WebResourceResponseHelper.Raise(adapter, handler, args);
        WebView2ResourceResponse.Answer(adapter, e, args, isCustomScheme, headersWrapper);
    }

    public void Invoke(ICoreWebView2Controller sender, ICoreWebView2MoveFocusRequestedEventArgs e)
    {
        if (weakAdapter.TryGetTarget(out var adapter))
        {
            var reason = e.GetReason();
            var hasMoved = adapter.OnMoveFocusRequested(reason switch
            {
                COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_NEXT => IWebViewAdapterWithFocus.LostFocusDirection.Next,
                COREWEBVIEW2_MOVE_FOCUS_REASON.COREWEBVIEW2_MOVE_FOCUS_REASON_PREVIOUS => IWebViewAdapterWithFocus.LostFocusDirection.Previous,
                _ => IWebViewAdapterWithFocus.LostFocusDirection.Unknown
            });
            // Otherwise, WebView2 looks for the next window itself, or starts again in the page.
            if (hasMoved)
                e.SetHandled(true);
        }
    }

    void ICoreWebView2FocusChangedEventHandler.Invoke(ICoreWebView2Controller sender, IntPtr args)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter.GetGotFocus() is { } handler)
        {
            handler.Invoke(adapter, EventArgs.Empty);
        }
    }

    [SupportedOSPlatform("windows10.0.17763.0")]
    void ICoreWebView2CursorChangedEventHandler.Invoke(ICoreWebView2CompositionController sender, IntPtr args)
    {
        if (weakAdapter.TryGetTarget(out var adapter)
            && adapter is WebView2CompAdapter compAdapter
            && compAdapter.GetCursorChanged() is { } handler)
        {
            handler.Invoke(adapter, EventArgs.Empty);
        }
    }
}
