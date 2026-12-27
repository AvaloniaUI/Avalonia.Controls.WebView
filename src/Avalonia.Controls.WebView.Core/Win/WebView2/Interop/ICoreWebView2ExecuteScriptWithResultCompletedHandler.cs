using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Avalonia.Controls.Win.WebView2.Interop;

[GeneratedComInterface(Options = ComInterfaceOptions.ManagedObjectWrapper)]
[Guid("1BB5317B-8238-4C67-A7FF-BAF6558F289D")]
internal partial interface ICoreWebView2ExecuteScriptWithResultCompletedHandler
{
    void Invoke(int errorCode, ICoreWebView2ExecuteScriptResult? result);
}
