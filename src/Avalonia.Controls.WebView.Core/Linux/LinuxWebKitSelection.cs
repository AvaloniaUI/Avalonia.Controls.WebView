using System;
using Avalonia.Platform;

namespace Avalonia.Controls.Linux;

/// <summary>
/// WebKitGTK and WPE WebKit register GObject types with the same names, so a process can use only one of them.
/// </summary>
internal sealed class LinuxWebKitSelection
{
    public static LinuxWebKitSelection Current { get; } = new();

    private readonly object _lock = new();
    private WebViewAdapterType? _selected;
    private bool _isLoaded;

    /// <summary>
    /// Selects a library for the process. Returns false if the other one is selected.
    /// </summary>
    public bool TrySelect(WebViewAdapterType type)
    {
        lock (_lock)
        {
            _selected ??= type;
            return _selected == type;
        }
    }

    /// <summary>
    /// Makes the selection final. Call this before the first call that registers types of WebKit.
    /// </summary>
    public void OnLoading(WebViewAdapterType type)
    {
        lock (_lock)
        {
            if (!TrySelect(type))
                throw new InvalidOperationException(GetConflict(type));
            _isLoaded = true;
        }
    }

    /// <summary>
    /// Allows the other library again after a failure, unless the selection is final.
    /// </summary>
    public void OnFailed(WebViewAdapterType type)
    {
        lock (_lock)
        {
            if (!_isLoaded && _selected == type)
                _selected = null;
        }
    }

    /// <summary>
    /// Returns why a library can't be used, or null if it can.
    /// </summary>
    public string? GetConflict(WebViewAdapterType type)
    {
        lock (_lock)
        {
            return _selected is { } selected && selected != type
                ? $"The process already uses {selected}. {type} can't be used in the same process."
                : null;
        }
    }
}
