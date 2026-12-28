#if AVALONIA || WPF
using System;
using System.Threading.Tasks;
using Avalonia.Logging;
using IPlatformHandle = Avalonia.Platform.IPlatformHandle;
using Core = Avalonia.Controls;
#if WPF
using Avalonia.Controls;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using NativeControlHost = AvaloniaUI.Xpf.WpfAbstractions.NativeControlHost;
#elif AVALONIA
using Avalonia.Threading;
#endif

#if AVALONIA
namespace Avalonia.Controls
#elif WPF
namespace Avalonia.Xpf.Controls
#endif
{
    internal class NativeWebViewControlHost(WebViewAdapter.NativeHostAdapterFactory factory) : NativeControlHost, INativeWebViewControlImpl
    {
        private TaskCompletionSource<IWebViewAdapter?>? _webViewReadyCompletion;
        private ReparentingScope? _reparentingScope;
        private IPlatformHandle? _defaultChildHandle;
#if AVALONIA
        private PixelSize _adapterSize;
#endif

        /// <inheritdoc />
        public event EventHandler<IWebViewAdapter>? AdapterCreated;

        /// <inheritdoc />
        public event EventHandler<IWebViewAdapter>? AdapterDestroyed;

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            if (_reparentingScope is { HasPendingAdapter: true })
            {
                return _reparentingScope.ReparentRequested(parent);
            }

            var completion = _webViewReadyCompletion =
                new TaskCompletionSource<IWebViewAdapter?>(TaskCreationOptions.RunContinuationsAsynchronously);

            IPlatformHandle? defaultChildHandle = null;
            WebViewAdapter.AdapterWrapper adapterWrapper;
            try
            {
                adapterWrapper = factory.InvokeAsync(parent, p => defaultChildHandle = base.CreateNativeControlCore(p));
            }
            catch (Exception ex)
            {
                Logger.TryGet(LogEventLevel.Warning, "WebView")?.Log(this,
                    "Failed to create the WebView adapter: {Exception}", ex);
                SetFailed(completion, ex);
                if (defaultChildHandle is not null)
                    base.DestroyNativeControlCore(defaultChildHandle);

                return _defaultChildHandle = base.CreateNativeControlCore(parent);
            }

            _defaultChildHandle = defaultChildHandle;
            CompleteAdapter(adapterWrapper);
            return adapterWrapper.AdapterHandle;

            async void CompleteAdapter(WebViewAdapter.AdapterWrapper wrapper)
            {
                IWebViewAdapter adapter;
                try
                {
                    adapter = await wrapper.AdapterInitializeTask;
                }
                catch (Exception ex)
                {
                    Logger.TryGet(LogEventLevel.Warning, "WebView")?.Log(this,
                        "Failed to initialize the WebView adapter: {Exception}", ex);
                    SetFailed(completion, ex);
                    return;
                }

                if (!ReferenceEquals(_webViewReadyCompletion, completion))
                {
                    adapter.Dispose();
                    return;
                }

                WebViewAdapterOnInitialized(adapter);
            }
        }

        private static void SetFailed(TaskCompletionSource<IWebViewAdapter?> completion, Exception ex)
        {
            completion.TrySetException(ex);
            _ = completion.Task.Exception; // Already logged, mark as observed.
        }

        /// <inheritdoc />
        public Task<IWebViewAdapter?> GetAdapterAsync() =>
            _webViewReadyCompletion?.Task ?? Task.FromResult<IWebViewAdapter?>(null);

        /// <inheritdoc />
        public IWebViewAdapter? TryGetAdapter() => _webViewReadyCompletion?.Task.Status == TaskStatus.RanToCompletion ?
            _webViewReadyCompletion.Task.Result :
            null;

        /// <inheritdoc />
        public void FocusWebView() => (TryGetAdapter() as Core.IWebViewAdapterWithFocus)?.Focus();

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            var adapter = TryGetAdapter();
            if (adapter is not null && _reparentingScope is not null)
            {
                _reparentingScope.SetDestroyingAdapter(adapter);
                return;
            }

            _webViewReadyCompletion?.TrySetCanceled();
            _webViewReadyCompletion = null;
#if AVALONIA
            _adapterSize = default;
#endif

            if (adapter is not null)
            {
                AdapterDestroyed?.Invoke(this, adapter);
                adapter.Dispose();
            }

            if (_defaultChildHandle is { } defaultChildHandle)
            {
                _defaultChildHandle = null;
                base.DestroyNativeControlCore(defaultChildHandle);
            }
        }

        private void WebViewAdapterOnInitialized(IWebViewAdapter adapter)
        {
            _webViewReadyCompletion?.TrySetResult(adapter);
            AdapterCreated?.Invoke(this, adapter);

#if AVALONIA
            // Force-update position once control is initialized.
            InvalidateMeasure();
            if (!TryUpdateNativeControlPosition())
            {
                _ = Dispatcher.UIThread.InvokeAsync(TryUpdateNativeControlPosition);
            }
#elif WPF
            // The size could have been set before the adapter was created.
            UpdateAdapterSize();
#endif
        }

#if AVALONIA
        protected override void OnSizeChanged(SizeChangedEventArgs e)
        {
            base.OnSizeChanged(e);
            UpdateAdapterSize(e.NewSize);
        }

        // Native control host only moves and resizes the native handle, the adapter needs to be notified separately.
        private void UpdateAdapterSize(Size size)
        {
            if (TryGetAdapter() is not { } adapter || TopLevel.GetTopLevel(this) is not { } topLevel)
                return;

            var pixelSize = PixelSize.FromSize(size, topLevel.RenderScaling);
            if (pixelSize.Width <= 0 || pixelSize.Height <= 0 || pixelSize == _adapterSize)
                return;

            _adapterSize = pixelSize;
            adapter.SizeChanged(pixelSize);
        }
#elif WPF
        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            UpdateAdapterSize(sizeInfo.NewSize, VisualTreeHelper.GetDpi(this));
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            UpdateAdapterSize(RenderSize, newDpi);
        }

        internal void UpdateAdapterSize() => UpdateAdapterSize(RenderSize, VisualTreeHelper.GetDpi(this));

        // Native control host only moves and resizes the native handle, the adapter needs to be notified separately.
        private void UpdateAdapterSize(System.Windows.Size size, DpiScale dpi)
        {
            var pixelSize = PixelSize.FromSize(new Avalonia.Size(size.Width, size.Height), dpi.DpiScaleX);
            if (pixelSize.Width > 0 && pixelSize.Height > 0)
                TryGetAdapter()?.SizeChanged(pixelSize);
        }
#endif

        /// <inheritdoc />
        public IDisposable BeginReparenting(bool yieldOnLayoutBeforeExiting = true)
        {
            if (_reparentingScope is not null)
                throw new InvalidOperationException("Nested BeginReparenting is not allowed.");

            return _reparentingScope = new ReparentingScope(this, yieldOnLayoutBeforeExiting);
        }

        /// <inheritdoc />
        public IAsyncDisposable BeginReparentingAsync()
        {
            if (_reparentingScope is not null)
                throw new InvalidOperationException("Nested BeginReparenting is not allowed.");

            return _reparentingScope = new ReparentingScope(this, true);
        }

        private sealed class ReparentingScope(NativeWebViewControlHost webView, bool yieldOnLayoutBeforeExiting) : IDisposable, IAsyncDisposable
        {
            private IWebViewAdapter? _pendingAdapter;
            public bool HasPendingAdapter => _pendingAdapter is not null;
            public void Dispose()
            {
                var task = DisposeAsync().AsTask();
                if (!task.IsCompleted)
                {
                    Core.WebViewDispatcher.PushFrameForTask(task);
                }

                task.GetAwaiter().GetResult();
            }

            public async ValueTask DisposeAsync()
            {
                if (_pendingAdapter is not null && yieldOnLayoutBeforeExiting)
                {
#if WPF
                    await Dispatcher.Yield(DispatcherPriority.Render);
#elif AVALONIA
                    var tcs = new TaskCompletionSource<bool>();
                    Dispatcher.UIThread.Post(_ => tcs.TrySetResult(true), DispatcherPriority.Render);
                    await tcs.Task.ConfigureAwait(false);
#endif
                }

                webView._reparentingScope = null;
                if (_pendingAdapter is not null
#if WPF
                    && PresentationSource.FromVisual(webView) is null)
#elif AVALONIA
                    && TopLevel.GetTopLevel(webView) is null)
#endif
                {
                    webView.DestroyNativeControlCore(_pendingAdapter);
                }
            }

            public void SetDestroyingAdapter(IWebViewAdapter adapter)
            {
                if (_pendingAdapter is not null)
                {
                    throw new InvalidOperationException("NativeWebView was detached second time without being attached.");
                }

                _pendingAdapter = adapter;
            }

            public IPlatformHandle ReparentRequested(IPlatformHandle parent)
            {
                if (_pendingAdapter is null)
                {
                    throw new InvalidOperationException("NativeWebView wasn't detached from previous parent.");
                }

                var currentAdapter = _pendingAdapter;
                _pendingAdapter = null;

                currentAdapter.SetParent(parent);
                return currentAdapter;
            }
        }
    }
#endif
}
