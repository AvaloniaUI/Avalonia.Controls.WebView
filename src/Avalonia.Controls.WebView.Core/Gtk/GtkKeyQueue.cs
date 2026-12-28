using System;
using System.Collections.Generic;
using static Avalonia.Controls.Gtk.GtkInterop;

namespace Avalonia.Controls.Gtk;

/// <summary>
/// Holds shortcuts back from the page until the app has seen them, without blocking the GTK thread: the app can open a
/// dialog that needs this thread. Keys that follow wait too, so that the page gets them in order.
/// Use this only on the GTK thread.
/// </summary>
/// <param name="showToApp">Shows a shortcut to the app, and calls back on the GTK thread with whether the app handled it.</param>
internal sealed unsafe class GtkKeyQueue(Func<GdkEventKey, bool> isShortcut, Action<GdkEventKey, Action<bool>> showToApp) : IDisposable
{
    // Enough for the keys that repeat while a busy page doesn't answer.
    private const int MaxSentKeys = 1024;

    private readonly Queue<IntPtr> _waitingKeys = new();
    private readonly Queue<(GdkEventType, uint, ushort)> _sentKeys = new();
    private bool _isSending;
    private bool _isDisposed;

    /// <summary>
    /// Returns false if the page can have the key now.
    /// </summary>
    public bool HoldBack(GdkEvent* gdkEvent)
    {
        // WebKit sends a key that the page didn't handle to the window again, and has to get it back.
        // An input method can do the same before that.
        if (_isSending || _sentKeys.Contains(GetId(gdkEvent->key)))
            return false;

        if (_waitingKeys.Count == 0 && !isShortcut(gdkEvent->key))
        {
            AddSentKey(gdkEvent->key);
            return false;
        }

        _waitingKeys.Enqueue(gdk_event_copy(new IntPtr(gdkEvent)));
        if (_waitingKeys.Count == 1)
            ProcessNext();
        return true;
    }

    public void Dispose()
    {
        _isDisposed = true;
        while (_waitingKeys.Count > 0)
            gdk_event_free(_waitingKeys.Dequeue());
    }

    private void ProcessNext()
    {
        while (_waitingKeys.Count > 0)
        {
            var key = ((GdkEvent*)_waitingKeys.Peek())->key;
            if (isShortcut(key))
            {
                showToApp(key, handled =>
                {
                    if (_isDisposed)
                        return;
                    SendNext(discard: handled);
                    ProcessNext();
                });
                return;
            }

            SendNext(discard: false);
        }
    }

    private void SendNext(bool discard)
    {
        var gdkEvent = _waitingKeys.Dequeue();
        try
        {
            if (discard)
                return;

            AddSentKey(((GdkEvent*)gdkEvent)->key);
            _isSending = true;
            gtk_main_do_event(gdkEvent);
        }
        finally
        {
            _isSending = false;
            gdk_event_free(gdkEvent);
        }
    }

    private void AddSentKey(in GdkEventKey key)
    {
        _sentKeys.Enqueue(GetId(key));
        if (_sentKeys.Count > MaxSentKeys)
            _sentKeys.Dequeue();
    }

    private static (GdkEventType, uint, ushort) GetId(in GdkEventKey key) => (key.type, key.time, key.hardware_keycode);
}
