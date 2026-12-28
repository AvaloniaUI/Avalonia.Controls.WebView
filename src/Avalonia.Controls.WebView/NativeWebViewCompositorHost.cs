using System;
using System.Threading.Tasks;
using Avalonia.Controls.Rendering;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Logging;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Rendering.Composition;
using Avalonia.Threading;
#if WPF
using Avalonia.Controls;
#endif

#if AVALONIA
namespace Avalonia.Controls;
#elif WPF
namespace Avalonia.Xpf.Controls;
#endif

internal class NativeWebViewCompositorHost(WebViewAdapter.CompositorHostAdapterFactory factory) : Control, INativeWebViewControlImpl
{
    private WebViewTextInputMethodClient? _imClient;
    private TaskCompletionSource<IWebViewAdapterWithOffscreenBuffer?>? _webViewReadyCompletion;
    //private ReparentingScope? _reparentingScope;
    private CompositionCustomVisual? _customVisual;
    private BitmapFrameChain? _frameChain;
    private PixelSize _adapterSize;
    private bool _hasPendingShortcut;

    static NativeWebViewCompositorHost()
    {
        FocusableProperty.OverrideDefaultValue<NativeWebViewCompositorHost>(true);
        TextInputMethodClientRequestedEvent.AddClassHandler<NativeWebViewCompositorHost>((host, e) =>
        {
            e.Client = host._imClient ??= new WebViewTextInputMethodClient(host);
        });
    }

    /// <inheritdoc />
    public event EventHandler<IWebViewAdapter>? AdapterCreated;

    /// <inheritdoc />
    public event EventHandler<IWebViewAdapter>? AdapterDestroyed;

    /// <inheritdoc />
    public IWebViewAdapter? TryGetAdapter() => _webViewReadyCompletion?.Task.Status == TaskStatus.RanToCompletion ?
        _webViewReadyCompletion.Task.Result :
        null;

    /// <inheritdoc />
    public void FocusWebView() => Focus();

    /// <inheritdoc />
    public async Task<IWebViewAdapter?> GetAdapterAsync() =>
        _webViewReadyCompletion is null ? null : await _webViewReadyCompletion.Task;

    /// <inheritdoc />
    public IDisposable BeginReparenting(bool yieldOnLayoutBeforeExiting) => EmptyDisposable.Instance;

    /// <inheritdoc />
    public IAsyncDisposable BeginReparentingAsync() => EmptyDisposable.Instance;

    protected override Size ArrangeOverride(Size finalSize)
    {
        var size = base.ArrangeOverride(finalSize);
        if (_customVisual is not null)
        {
            _customVisual.Size = new Vector(size.Width, size.Height);
        }
        UpdateAdapterSize(size);
        return size;
    }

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

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        var compositorVisual = ElementComposition.GetElementVisual(this)!;
        _customVisual = compositorVisual.Compositor.CreateCustomVisual(new VisualHandler());
        _customVisual.Size = new Vector(Bounds.Width, Bounds.Height);
        ElementComposition.SetElementChildVisual(this, _customVisual);

        var completion = _webViewReadyCompletion =
            new TaskCompletionSource<IWebViewAdapterWithOffscreenBuffer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        CompleteAdapter();

        async void CompleteAdapter()
        {
            IWebViewAdapterWithOffscreenBuffer adapter;
            try
            {
                adapter = await factory.InvokeAsync(this);
            }
            catch (Exception ex)
            {
                Logger.TryGet(LogEventLevel.Warning, "WebView")?.Log(this,
                    "Failed to initialize the WebView adapter: {Exception}", ex);
                completion.TrySetException(ex);
                _ = completion.Task.Exception; // Already logged, mark as observed.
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

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);

        var adapter = (IWebViewAdapterWithOffscreenBuffer?)TryGetAdapter();

        _webViewReadyCompletion?.TrySetCanceled();
        _webViewReadyCompletion = null;

        if (adapter is not null)
        {
            adapter.DrawRequested -= OffscreenAdapter_OnDrawRequested;
            if (adapter is IWebViewAdapterWithExplicitCursor cursorAdapter)
            {
                cursorAdapter.CursorChanged -= CursorAdapter_OnCursorChanged;
            }
            AdapterDestroyed?.Invoke(this, adapter);
            adapter.Dispose();
        }

        if (_customVisual is not null)
        {
            _customVisual.SendHandlerMessage(VisualHandler.Stop);
            ElementComposition.SetElementChildVisual(this, null);
            _customVisual = null;
        }

        // Not disposed on purpose - the consumer might still be holding frames on the render thread.
        _frameChain = null;
        _adapterSize = default;
    }

    private void WebViewAdapterOnInitialized(IWebViewAdapterWithOffscreenBuffer adapter)
    {
        _frameChain = new BitmapFrameChain(adapter.BufferPixelFormat, adapter.BufferAlphaFormat);
        _customVisual?.SendHandlerMessage(_frameChain.Consumer);

        _webViewReadyCompletion?.TrySetResult(adapter);
        AdapterCreated?.Invoke(this, adapter);
        adapter.DrawRequested += OffscreenAdapter_OnDrawRequested;

        UpdateAdapterSize(Bounds.Size);
        if (adapter is IWebViewAdapterWithExplicitCursor cursorAdapter)
        {
            Cursor = new Cursor(cursorAdapter.CurrentCursorType);
            cursorAdapter.CursorChanged += CursorAdapter_OnCursorChanged;
        }
    }

    private async void OffscreenAdapter_OnDrawRequested()
    {
        try
        {
            var adapter = (IWebViewAdapterWithOffscreenBuffer?)TryGetAdapter();
            if (adapter is null || _frameChain is null)
                return;

            var topLevel = TopLevel.GetTopLevel(this);
            if (topLevel is null)
                return;

            var adapterSize = PixelSize.FromSize(Bounds.Size, topLevel.RenderScaling);
            if (adapterSize == default)
                return;

            // Covers a draw that arrives before the host was arranged for the first time.
            UpdateAdapterSize(Bounds.Size);

            await adapter.UpdateWriteableBitmap(adapterSize, _frameChain.Producer);
            _customVisual?.SendHandlerMessage(VisualHandler.DrawRequested);
        }
        catch (Exception ex)
        {
            Logger.TryGet(LogEventLevel.Warning, "WebView")?.Log(this,
                "OffscreenAdapter.OnDrawRequested failed with an error: {Exception}", ex);
        }
    }

    private void CursorAdapter_OnCursorChanged(object? sender, EventArgs e)
    {
        Cursor = new Cursor(((IWebViewAdapterWithExplicitCursor)sender!).CurrentCursorType);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, Bounds.WithX(0).WithY(0));
        base.Render(context);
    }

    private double GetRenderScaling() => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.PointerInput(e.GetCurrentPoint(this), e.ClickCount, GetRenderScaling(), e.KeyModifiers);
        }
        base.OnPointerPressed(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        if (TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.PointerInput(e.GetCurrentPoint(this), 1, GetRenderScaling(), e.KeyModifiers);
        }
        base.OnPointerReleased(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        if (TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.PointerInput(e.GetCurrentPoint(this), 1, GetRenderScaling(), e.KeyModifiers);
        }
        base.OnPointerMoved(e);
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        if (TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.PointerLeaveInput(e.GetCurrentPoint(this), GetRenderScaling(), e.KeyModifiers);
        }
        base.OnPointerExited(e);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        if (TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.PointerWheelInput(e.Delta, e.GetCurrentPoint(this), GetRenderScaling(), e.KeyModifiers);
        }
        base.OnPointerWheelChanged(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        SendKey(e, press: true);
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        SendKey(e, press: false);
        base.OnKeyUp(e);
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        SendText(e);
        base.OnTextInput(e);
    }

    internal void SendKey(KeyEventArgs e, bool press)
    {
        if (TryGetAdapter() is not IWebViewAdapterWithOffscreenInput input)
            return;

        _hasPendingShortcut = false;
        var isShortcut = PageShortcuts.IsShortcut(e.Key, e.KeyModifiers);
        if (isShortcut && ShortcutPreview?.Invoke(e, press) == true)
        {
            e.Handled = true;
            return;
        }

        // Avalonia has already run the key bindings.
        if (!isShortcut || PageShortcuts.IsNavigation(e.Key))
        {
            e.Handled = input.KeyInput(press, e.PhysicalKey, e.KeySymbol, e.KeyModifiers);
            return;
        }

        _hasPendingShortcut = press;
        // The page gets the key after all handlers of the app, and before the next key.
        Dispatcher.UIThread.Post(() =>
        {
            _hasPendingShortcut = false;
            if (!e.Handled && TryGetAdapter() == input)
                input.KeyInput(press, e.PhysicalKey, e.KeySymbol, e.KeyModifiers);
        }, DispatcherPriority.Send);
    }

    /// <summary>
    /// Shows a shortcut to a host that doesn't get the key events of Avalonia. Returns whether the host handled it.
    /// </summary>
    internal Func<KeyEventArgs, bool, bool>? ShortcutPreview { get; set; }

    internal void SendText(TextInputEventArgs e)
    {
        // X11 also has text for a shortcut that nobody handled. The page decides itself what the key does.
        if (_hasPendingShortcut)
        {
            e.Handled = true;
            return;
        }

        if (e.Text is { Length: > 0 } && TryGetAdapter() is IWebViewAdapterWithOffscreenInput input)
        {
            e.Handled = input.TextInput(e.Text);
        }
    }

    private class VisualHandler : CompositionCustomVisualHandler
    {
        public static readonly object DrawRequested = new();
        public static readonly object Stop = new();

        private FrameChainBase<WriteableBitmap, PixelSize>.IConsumer? _frameConsumer;

        public override void OnMessage(object message)
        {
            if (message is FrameChainBase<WriteableBitmap, PixelSize>.IConsumer consumer)
            {
                _frameConsumer = consumer;
                RegisterForNextAnimationFrameUpdate();
            }
            else if (message == DrawRequested)
            {
                RegisterForNextAnimationFrameUpdate();
            }
            else if (message == Stop)
            {
                _frameConsumer = null;
                RegisterForNextAnimationFrameUpdate();
            }

            base.OnMessage(message);
        }

        public override void OnAnimationFrameUpdate()
        {
            var hasNextFrame = _frameConsumer?.NextFrame() == true;
            if (hasNextFrame)
                Invalidate();
        }

        public override void OnRender(ImmediateDrawingContext drawingContext)
        {
            if (_frameConsumer?.CurrentFrame is { } frame)
            {
                drawingContext.DrawBitmap(frame, GetRenderBounds());
            }
        }
    }

    private sealed class WebViewTextInputMethodClient(NativeWebViewCompositorHost owner) : TextInputMethodClient
    {
        public override Visual TextViewVisual => owner;
        public override bool SupportsPreedit => false;
        public override bool SupportsSurroundingText => false;
        public override string SurroundingText => string.Empty;
        public override Rect CursorRectangle => new(0, 0, 1, 20);
        public override TextSelection Selection { get; set; }
    }
}
