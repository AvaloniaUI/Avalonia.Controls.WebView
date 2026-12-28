using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

namespace Avalonia.Controls.Gtk;

/// <summary>
/// Lets two threads call each other and wait for the result. A thread that waits runs the calls of the other thread in
/// the meantime. Otherwise both threads would wait forever when they call each other at the same time, or when a call
/// leads to a call back.
/// </summary>
/// <param name="postToFirst">Queues an action on the first thread. The task fails if the action can't run.</param>
/// <param name="postToSecond">Queues an action on the second thread. The task fails if the action can't run.</param>
internal sealed class ThreadPairInvoker(Func<Action, Task> postToFirst, Func<Action, Task> postToSecond)
{
    private readonly object _lock = new();
    private readonly Queue<Call> _firstCalls = new();
    private readonly Queue<Call> _secondCalls = new();

    /// <summary>
    /// Runs an action on the first thread. Call this only on the second thread.
    /// </summary>
    public void InvokeOnFirst(Action action) => Invoke(action, _firstCalls, postToFirst, _secondCalls);

    /// <summary>
    /// Runs an action on the second thread. Call this only on the first thread.
    /// </summary>
    public void InvokeOnSecond(Action action) => Invoke(action, _secondCalls, postToSecond, _firstCalls);

    private void Invoke(Action action, Queue<Call> targetCalls, Func<Action, Task> postToTarget, Queue<Call> ownCalls)
    {
        var call = new Call(action);
        lock (_lock)
        {
            targetCalls.Enqueue(call);
            Monitor.PulseAll(_lock);
        }

        // The target runs the call here, or earlier if it is waiting.
        postToTarget(() => RunNext(targetCalls)).ContinueWith(
            task => Complete(call, task.Exception!.InnerException!),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        while (true)
        {
            Call ownCall;
            lock (_lock)
            {
                while (!call.IsCompleted && ownCalls.Count == 0)
#pragma warning disable CA1416 // Only used with GTK on Linux
                    Monitor.Wait(_lock);
#pragma warning restore CA1416
                if (call.IsCompleted)
                    break;
                ownCall = ownCalls.Dequeue();
            }

            Run(ownCall);
        }

        if (call.Exception is not null)
            ExceptionDispatchInfo.Throw(call.Exception);
    }

    private void RunNext(Queue<Call> calls)
    {
        Call call;
        lock (_lock)
        {
            if (calls.Count == 0)
                return;
            call = calls.Dequeue();
        }

        Run(call);
    }

    private void Run(Call call)
    {
        Exception? exception = null;
        try
        {
            call.Action();
        }
        catch (Exception ex)
        {
            exception = ex;
        }

        Complete(call, exception);
    }

    private void Complete(Call call, Exception? exception)
    {
        lock (_lock)
        {
            call.Exception = exception;
            call.IsCompleted = true;
            Monitor.PulseAll(_lock);
        }
    }

    private sealed class Call(Action action)
    {
        public Action Action { get; } = action;
        public bool IsCompleted { get; set; }
        public Exception? Exception { get; set; }
    }
}
