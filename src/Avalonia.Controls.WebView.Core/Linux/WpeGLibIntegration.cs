using System;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls.Linux.Interop;
using Avalonia.Threading;

namespace Avalonia.Controls.Linux;

/// <summary>
/// Integrates the GLib main context with the Avalonia UI thread using the proper
/// prepare → query → poll → check → dispatch cycle.
///
/// A background thread performs the blocking poll() on GLib's file descriptors,
/// then posts check + dispatch back to the Avalonia UI thread. This avoids the
/// fixed-interval DispatcherTimer and gives event-driven, low-latency processing.
///
/// Multiple WPE views share one integration instance. It keeps running after the last view is gone, because
/// WebKit leaves sources in the context that still have to be served. For example, the app stays registered on
/// the accessibility bus, and a client would wait forever for an answer.
/// While there are no views, the context isn't owned during poll(), so that another thread, such as the one
/// of GTK, can run it.
/// </summary>
internal static unsafe class WpeGLibIntegration
{
    private static int s_viewCount;
    private static IntPtr s_mainContext;
    private static bool s_contextAcquired;

    // False when the cycle ended because another thread runs the context, and no view needs it.
    private static bool s_cycleActive;

    // Unmanaged buffer for GPollFD entries returned by g_main_context_query.
    // Only accessed sequentially: UI thread writes (prepare/query), then poll thread
    // reads (poll), then UI thread reads (check/dispatch), then repeat.
    private static GPollFD* s_fds;
    private static int s_fdsCapacity;
    private static int s_nFds;
    private static int s_timeout;
    private static int s_maxPriority;

    // Handshake: UI thread sets this after prepare+query; poll thread waits on it.
    private static readonly ManualResetEventSlim s_pollReady = new(false);

#pragma warning disable CA1416 // Platform compatibility — this class is only used on Linux
    /// <summary>
    /// Serves the GLib context for one more view.
    /// </summary>
    public static void AddView()
    {
        Dispatcher.UIThread.VerifyAccess();

        s_viewCount++;
        if (s_mainContext == IntPtr.Zero)
        {
            s_mainContext = WpeInterop.g_main_context_ref_thread_default();
            s_fdsCapacity = 64;
            s_fds = (GPollFD*)NativeMemory.Alloc((nuint)(s_fdsCapacity * sizeof(GPollFD)));

            new Thread(PollThreadProc) { IsBackground = true, Name = "GLib-Poll" }.Start();
        }

        if (!s_cycleActive)
        {
            s_cycleActive = true;
            PrepareAndQuery();
        }
        else if (s_viewCount == 1)
        {
            // Own the context during poll() again.
            Wakeup();
        }
    }

    public static void RemoveView()
    {
        Dispatcher.UIThread.VerifyAccess();

        s_viewCount--;

        // Give up the context if this was the last view.
        if (s_viewCount == 0)
            Wakeup();
    }
#pragma warning restore CA1416

    public static void Wakeup()
    {
        if (s_mainContext != IntPtr.Zero)
            WpeInterop.g_main_context_wakeup(s_mainContext);
    }

    /// <summary>
    /// Runs on the UI thread. Acquires the GLib context, calls prepare + query to
    /// collect the file descriptors and timeout, then signals the poll thread.
    /// </summary>
    private static void PrepareAndQuery()
    {
        if (!WpeInterop.g_main_context_acquire(s_mainContext))
        {
            if (s_viewCount == 0)
            {
                // The other thread serves the context.
                s_cycleActive = false;
                return;
            }

            // Another thread owns the context — retry on next dispatcher cycle.
            Dispatcher.UIThread.Post(PrepareAndQuery, DispatcherPriority.Background);
            return;
        }
        s_contextAcquired = true;

        int priority;
        WpeInterop.g_main_context_prepare(s_mainContext, &priority);

        int timeout;
        int nFds = WpeInterop.g_main_context_query(s_mainContext, priority, &timeout, s_fds, s_fdsCapacity);

        // Grow the buffer if needed, then re-query.
        if (nFds > s_fdsCapacity)
        {
            s_fdsCapacity = nFds + 16;
            NativeMemory.Free(s_fds);
            s_fds = (GPollFD*)NativeMemory.Alloc((nuint)(s_fdsCapacity * sizeof(GPollFD)));
            nFds = WpeInterop.g_main_context_query(s_mainContext, priority, &timeout, s_fds, s_fdsCapacity);
        }

        s_nFds = nFds;
        s_timeout = timeout;
        s_maxPriority = priority;

        if (s_viewCount == 0)
            ReleaseContext();

        // Hand off to the poll thread.
        s_pollReady.Set();
    }

    /// <summary>
    /// Background thread that blocks in poll() on GLib's file descriptors.
    /// When poll returns (event or timeout), posts check + dispatch to the UI thread.
    /// </summary>
    private static void PollThreadProc()
    {
        while (true)
        {
#pragma warning disable CA1416 // Platform compatibility — this class is only used on Linux
            s_pollReady.Wait();
            s_pollReady.Reset();
            LibC.poll(s_fds, s_nFds, s_timeout);
#pragma warning restore CA1416

            // Post check + dispatch to the UI thread.
            Dispatcher.UIThread.Post(CheckAndDispatch, DispatcherPriority.Render);
        }
    }

    /// <summary>
    /// Runs on the UI thread. Passes poll results to GLib via check, dispatches
    /// ready sources, releases the context, and starts the next cycle.
    /// </summary>
    private static void CheckAndDispatch()
    {
        if (s_contextAcquired)
        {
            WpeInterop.g_main_context_check(s_mainContext, s_maxPriority, s_fds, s_nFds);
            WpeInterop.g_main_context_dispatch(s_mainContext);
            ReleaseContext();
        }
        else
        {
            // The poll results can be outdated, because the context wasn't owned in the meantime.
            // Does nothing if another thread owns the context now.
            WpeInterop.g_main_context_iteration(s_mainContext, false);
        }

        // Immediately begin the next iteration.
        PrepareAndQuery();
    }

    private static void ReleaseContext()
    {
        s_contextAcquired = false;
        WpeInterop.g_main_context_release(s_mainContext);
    }
}
