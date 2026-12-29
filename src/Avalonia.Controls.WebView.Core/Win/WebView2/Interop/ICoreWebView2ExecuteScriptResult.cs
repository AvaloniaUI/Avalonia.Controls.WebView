using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;

namespace Avalonia.Controls.Win.WebView2.Interop;

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("0CE15963-3698-4DF7-9399-71ED6CDD8C9F")]
internal partial interface ICoreWebView2ExecuteScriptResult
{
    int get_Succeeded();

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string get_ResultAsJson();

    void TryGetResultAsString([MarshalAs(UnmanagedType.LPWStr)] out string stringResult, out int value);

    ICoreWebView2ScriptException? get_Exception();
}

[GeneratedComInterface(Options = ComInterfaceOptions.ComObjectWrapper)]
[Guid("054DAE00-84A3-49FF-BC17-4012A90BC9FD")]
internal partial interface ICoreWebView2ScriptException
{
    uint get_LineNumber();
    uint get_ColumnNumber();

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string get_Name();

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string get_Message();

    [return: MarshalAs(UnmanagedType.LPWStr)]
    string get_ToJson();
}
