namespace Avalonia.Controls.Linux;

/// <summary>
/// Tells the loads of an app apart from the error pages of WebKit. After a failure, WebKit loads its error page with
/// the same address, and reports that as a successful load.
/// </summary>
internal sealed class WebKitLoadTracker
{
    // WebKitLoadEvent
    private const int LoadStarted = 0;

    // The codes of WebKitNetworkError, WebKitPolicyError and WebKitMediaError for loads that get no error page.
    private const int Cancelled = 302;
    private const int InterruptedByPolicyChange = 102;
    private const int WillHandleLoad = 204;

    private string? _nextErrorPage;
    private bool _isErrorPage;
    private bool _hasFailed;

    /// <summary>
    /// Handles the "load-changed" signal. Returns false if the event isn't part of a successful load of the app.
    /// </summary>
    public bool OnLoadChanged(int loadEvent, string? uri)
    {
        if (loadEvent == LoadStarted)
        {
            _isErrorPage = _nextErrorPage is not null && _nextErrorPage == uri;
            _nextErrorPage = null;
            _hasFailed = false;
        }

        return !_isErrorPage && !_hasFailed;
    }

    /// <summary>
    /// Handles the "load-failed" signal. Returns false if only the error page failed.
    /// </summary>
    public bool OnLoadFailed(string? uri, int errorCode)
    {
        if (_isErrorPage)
            return false;

        _hasFailed = true;
        if (errorCode is not (Cancelled or InterruptedByPolicyChange or WillHandleLoad))
            _nextErrorPage = uri;
        return true;
    }
}
