using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.Gtk;
using Xunit;

namespace Avalonia.Controls.WebView.Tests;

public sealed class ThreadPairInvokerTests : IDisposable
{
    private readonly TestThread _first = new();
    private readonly TestThread _second = new();
    private readonly ThreadPairInvoker _invoker;

    public ThreadPairInvokerTests()
        => _invoker = new ThreadPairInvoker(_first.Post, _second.Post);

    public void Dispose()
    {
        _first.Dispose();
        _second.Dispose();
    }

    [Fact]
    public async Task Should_Not_Deadlock_When_Threads_Call_Each_Other_At_The_Same_Time()
    {
        using var barrier = new Barrier(2);
        for (var i = 0; i < 200; ++i)
        {
            Thread? onFirst = null, onSecond = null;
            var first = _first.Post(() =>
            {
                barrier.SignalAndWait();
                _invoker.InvokeOnSecond(() => onSecond = Thread.CurrentThread);
            });
            var second = _second.Post(() =>
            {
                barrier.SignalAndWait();
                _invoker.InvokeOnFirst(() => onFirst = Thread.CurrentThread);
            });
            await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            Assert.Same(_first.Thread, onFirst);
            Assert.Same(_second.Thread, onSecond);
        }
    }

    [Fact]
    public async Task Should_Not_Deadlock_When_A_Call_Calls_Back()
    {
        var depth = 0;
        await _first.Post(() => CallSecond(5)).WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal(10, depth);

        void CallSecond(int remaining) => _invoker.InvokeOnSecond(() =>
        {
            depth++;
            _invoker.InvokeOnFirst(() =>
            {
                depth++;
                if (remaining > 1)
                    CallSecond(remaining - 1);
            });
        });
    }

    [Fact]
    public async Task Should_Rethrow_Exceptions()
    {
        await Assert.ThrowsAsync<NotSupportedException>(
            () => _first.Post(() => _invoker.InvokeOnSecond(() => throw new NotSupportedException())));

        // For example, GTK isn't installed.
        var invoker = new ThreadPairInvoker(_first.Post, _ => Task.FromException(new NotSupportedException()));
        await Assert.ThrowsAsync<NotSupportedException>(() => _first.Post(() => invoker.InvokeOnSecond(() => { })));
    }

    private sealed class TestThread : IDisposable
    {
        private readonly BlockingCollection<Action> _actions = new();

        public TestThread()
        {
            Thread = new Thread(() =>
            {
                foreach (var action in _actions.GetConsumingEnumerable())
                    action();
            }) { IsBackground = true };
            Thread.Start();
        }

        public Thread Thread { get; }

        public Task Post(Action action)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _actions.Add(() =>
            {
                try
                {
                    action();
                    completion.SetResult();
                }
                catch (Exception exception)
                {
                    completion.SetException(exception);
                }
            });
            return completion.Task;
        }

        public void Dispose() => _actions.CompleteAdding();
    }
}
