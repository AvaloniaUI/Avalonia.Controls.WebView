using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Avalonia.Controls.Macios.Interop.WebKit;

internal unsafe class WKNavigationDelegate : NSManagedObjectBase
{
    private static readonly IntPtr s_class;

    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, void>
        s_willPresentNotification = &OnDidFinishNavigation;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>
        s_didFailNavigation = &OnDidFailNavigation;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, IntPtr, IntPtr, void>
        s_decidePolicyForNavigationAction = &OnDecidePolicyForNavigationAction;
    private static readonly delegate* unmanaged[Cdecl]<IntPtr, IntPtr, IntPtr, void>
        s_webContentProcessDidTerminate = &OnWebContentProcessDidTerminate;

    static WKNavigationDelegate()
    {
        var delegateClass = AllocateClassPair("ManagedWKNavigationDelegate");

        var willPresentNotificationSel = Libobjc.sel_getUid("webView:didFinishNavigation:");
        var didFailNavigationSel = Libobjc.sel_getUid("webView:didFailNavigation:withError:");
        var didFailProvisionalNavigationSel = Libobjc.sel_getUid("webView:didFailProvisionalNavigation:withError:");
        var didReceiveNotificationResponse = Libobjc.sel_getUid("webView:decidePolicyForNavigationAction:decisionHandler:");
        var webContentProcessDidTerminateSel = Libobjc.sel_getUid("webViewWebContentProcessDidTerminate:");

        // All WKNavigationDelegate methods are optional.
        AddProtocol(delegateClass, "WKNavigationDelegate",
            new ProtocolMethod(willPresentNotificationSel, "v@:@@", false),
            new ProtocolMethod(didFailNavigationSel, "v@:@@@", false),
            new ProtocolMethod(didFailProvisionalNavigationSel, "v@:@@@", false),
            new ProtocolMethod(didReceiveNotificationResponse, "v@:@@@?", false),
            new ProtocolMethod(webContentProcessDidTerminateSel, "v@:@", false));

        AddMethod(delegateClass, willPresentNotificationSel, new IntPtr(s_willPresentNotification), "v@:@@");

        AddMethod(delegateClass, didFailNavigationSel, new IntPtr(s_didFailNavigation), "v@:@@@");
        AddMethod(delegateClass, didFailProvisionalNavigationSel, new IntPtr(s_didFailNavigation), "v@:@@@");

        AddMethod(delegateClass, didReceiveNotificationResponse, new IntPtr(s_decidePolicyForNavigationAction), "v@:@@@");

        AddMethod(delegateClass, webContentProcessDidTerminateSel, new IntPtr(s_webContentProcessDidTerminate), "v@:@");

        RegisterManagedMembers(delegateClass);

        Libobjc.objc_registerClassPair(delegateClass);
        s_class = delegateClass;
    }

    public WKNavigationDelegate() : base(s_class)
    {
        Init();
    }

    public event EventHandler? DidFinishNavigation;
    /// <summary>Has the address that failed, if WebKit reports it.</summary>
    public event EventHandler<string?>? DidFailNavigation;
    public event EventHandler<DecidePolicyNavigationEventArgs>? DecidePolicyNavigation;
    public event EventHandler? WebContentProcessDidTerminate;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDidFinishNavigation(IntPtr self, IntPtr sel, IntPtr webView, IntPtr navigation)
    {
        var managed = ReadManagedSelf<WKNavigationDelegate>(self);
        managed?.DidFinishNavigation?.Invoke(managed, EventArgs.Empty);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDidFailNavigation(IntPtr self, IntPtr sel, IntPtr webView, IntPtr navigation, IntPtr error)
    {
        var managed = ReadManagedSelf<WKNavigationDelegate>(self);
        managed?.DidFailNavigation?.Invoke(managed, NSError.GetFailingUrl(error));
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnWebContentProcessDidTerminate(IntPtr self, IntPtr sel, IntPtr webView)
    {
        var managed = ReadManagedSelf<WKNavigationDelegate>(self);
        managed?.WebContentProcessDidTerminate?.Invoke(managed, EventArgs.Empty);
    }

    private static readonly IntPtr s_actionRequest = Libobjc.sel_getUid("request");
    private static readonly IntPtr s_navigationType = Libobjc.sel_getUid("navigationType");
    private static readonly IntPtr s_targetFrame = Libobjc.sel_getUid("targetFrame");

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnDecidePolicyForNavigationAction(IntPtr self, IntPtr sel, IntPtr webView, IntPtr navigationAction, IntPtr decisionHandler)
    {
        var managed = ReadManagedSelf<WKNavigationDelegate>(self);

        using var request = NSURLRequest.FromHandle(Libobjc.intptr_objc_msgSend(navigationAction, s_actionRequest));

        var args = new DecidePolicyNavigationEventArgs
        {
            Request = request,
            TargetFrame = Libobjc.intptr_objc_msgSend(navigationAction, s_targetFrame)
        };
        managed?.DecidePolicyNavigation?.Invoke(managed, args);

        var callback = (delegate* unmanaged[Cdecl]<IntPtr, long, void>)BlockLiteral.GetCallback(decisionHandler);
        callback(decisionHandler, args.Cancel ? 0 : 1);
    }

    public class DecidePolicyNavigationEventArgs : CancelEventArgs
    {
        public required NSURLRequest Request { get; init; }
        public IntPtr TargetFrame { get; init; }
    }
}
