using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls.Linux.Interop;
using Avalonia.Threading;

namespace Avalonia.Controls.Linux;

/// <summary>
/// Runs the GLib event sources of WPE WebKit on the Avalonia UI thread.
/// </summary>
/// <remarks>
/// WebKit has a context of its own. It aborts the process if another thread runs its sources, and Avalonia has
/// a GTK thread that runs the default context of the process.
/// </remarks>
internal static class WpeGLibIntegration
{
    private static Pump? s_webKitPump;
    private static Pump? s_defaultPump;

    /// <summary>
    /// Call this before the first call that creates a WebKit or WPE object: they keep the context of their thread.
    /// </summary>
    public static void EnsureStarted()
    {
        Dispatcher.UIThread.VerifyAccess();

        if (s_webKitPump is not null)
            return;

        var context = WpeInterop.g_main_context_new();
        WpeInterop.g_main_context_push_thread_default(context);
        s_webKitPump = new Pump(context);
        s_webKitPump.Start();
    }

    /// <summary>
    /// Serves the default context of the process, until another thread or the main loop of Avalonia runs it.
    /// WebKit registers the app on the accessibility bus. The requests arrive in the default context, and a client
    /// waits forever without an answer.
    /// </summary>
    public static void EnsureDefaultContextServed()
    {
        Dispatcher.UIThread.VerifyAccess();

        if (s_defaultPump is not null)
            return;

        s_defaultPump = new Pump(WpeInterop.g_main_context_default(), maxTimeout: 500);
        s_defaultPump.Start();
    }

    public static void Wakeup() => s_webKitPump?.Wakeup();

    /// <summary>
    /// Runs one iteration of the context of WebKit.
    /// </summary>
    public static void Iterate(bool mayBlock) => s_webKitPump?.Iterate(mayBlock);

    /// <summary>
    /// Waits for events of a GLib context on a background thread, and dispatches them on the UI thread.
    /// The context isn't owned during the wait, so that another thread can start to run it.
    /// </summary>
    /// <param name="context">The GLib context.</param>
    /// <param name="maxTimeout">
    /// The longest wait in milliseconds, or -1. GLib doesn't wake up a context without an owner when another
    /// thread adds a source to it.
    /// </param>
    private sealed unsafe class Pump(IntPtr context, int maxTimeout = -1)
    {
        // The UI thread writes these in Prepare, then the poll thread reads them. They never do it at the same time.
        private GPollFD* _fds;
        private int _fdsCapacity;
        private int _fdsCount;
        private int _timeout;

        private readonly AutoResetEvent _prepared = new(false);

        public void Start()
        {
#pragma warning disable CA1416 // Platform compatibility — this class is only used on Linux
            new Thread(PollThreadProc) { IsBackground = true, Name = "GLib-Poll" }.Start();
#pragma warning restore CA1416
            Prepare();
        }

        public void Wakeup() => WpeInterop.g_main_context_wakeup(context);

        public void Iterate(bool mayBlock) => WpeInterop.g_main_context_iteration(context, mayBlock);

        private void Prepare()
        {
            // From now on, the thread that owns the context runs it. Its sources can depend on that thread.
            if (!WpeInterop.g_main_context_acquire(context))
                return;

            int priority;
            WpeInterop.g_main_context_prepare(context, &priority);

            int timeout;
            while ((_fdsCount = WpeInterop.g_main_context_query(context, priority, &timeout, _fds, _fdsCapacity)) > _fdsCapacity)
            {
                _fdsCapacity = _fdsCount + 16;
                _fds = (GPollFD*)NativeMemory.Realloc(_fds, (nuint)(_fdsCapacity * sizeof(GPollFD)));
            }

            _timeout = timeout < 0 || (maxTimeout >= 0 && timeout > maxTimeout) ? maxTimeout : timeout;
            WpeInterop.g_main_context_release(context);
            _prepared.Set();
        }

        private void PollThreadProc()
        {
            while (true)
            {
                _prepared.WaitOne();
                LibC.poll(_fds, _fdsCount, _timeout);
                Dispatcher.UIThread.Post(Dispatch, DispatcherPriority.Render);
            }
        }

        private void Dispatch()
        {
            // Avalonia can use the main loop of GLib, which then runs the default context on this thread.
            if (this == s_defaultPump && WpeInterop.g_main_context_is_owner(context))
                return;

            Iterate(false);
            Prepare();
        }
    }
}
