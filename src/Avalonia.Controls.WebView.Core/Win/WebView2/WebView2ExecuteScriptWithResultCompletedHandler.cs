using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using Avalonia.Controls.Win.WebView2.Interop;

namespace Avalonia.Controls.Win.WebView2;

[GeneratedComClass]
[SupportedOSPlatform("windows")]
internal partial class WebView2ExecuteScriptWithResultCompletedHandler : CallbackBase,
    ICoreWebView2ExecuteScriptWithResultCompletedHandler
{
    public TaskCompletionSource<string?> Result { get; } = new();

    public void Invoke(int errorCode, ICoreWebView2ExecuteScriptResult? result)
    {
        try
        {
            if (errorCode != 0)
                Result.TrySetException(Marshal.GetExceptionForHR(errorCode) ?? new Win32Exception(errorCode));
            else if (result is null)
                Result.TrySetResult(null);
            else if (result.get_Succeeded() != 0)
                Result.TrySetResult(result.get_ResultAsJson());
            else
                Result.TrySetException(new JavaScriptException(result.get_Exception()?.get_Message() ?? "Script failed"));
        }
        catch (Exception ex)
        {
            // Without this the caller would wait forever.
            Result.TrySetException(ex);
        }
    }
}
