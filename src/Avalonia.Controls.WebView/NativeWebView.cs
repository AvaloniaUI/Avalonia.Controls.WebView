#if AVALONIA || WPF
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading.Tasks;
using AvPlatform = global::Avalonia.Platform;
using IPlatformHandle = Avalonia.Platform.IPlatformHandle;
using AvInput = Avalonia.Input;
using Core = Avalonia.Controls;
#if WPF
using System.Reflection;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Media;
using ControlSize = System.Windows.Size;
#elif AVALONIA
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ControlSize = Avalonia.Size;
#endif

#if AVALONIA
namespace Avalonia.Controls
#elif WPF
namespace Avalonia.Xpf.Controls
#endif
{
    /// <summary>
    /// NativeWebView is a control that provides a native web browser implementation for applications.
    /// It wraps platform-specific web controls and provides a unified API for web browsing functionality.
    /// </summary>
    // ReSharper disable RedundantNameQualifier
    public class NativeWebView : Control, Core.IWebView, Core.IWebViewHolder
    {
        // Adapters that render offscreen need a host from XPF, which WPF doesn't have.
#if WPF
        internal static bool SupportsCompositorHost => XpfCompositorHost.IsSupported;
#else
        internal const bool SupportsCompositorHost = true;
#endif

        private bool _ignoreNavigation;
        private bool _ignoreFocusChanges;
        private object? _lastSource;

        private EventHandler<Core.WebViewNavigationCompletedEventArgs>? _navigationCompleted;
        private EventHandler<Core.WebViewNavigationStartingEventArgs>? _navigationStarted;
        private EventHandler<Core.WebViewNewWindowRequestedEventArgs>? _newWindowRequested;
        private EventHandler<Core.WebMessageReceivedEventArgs>? _webMessageReceived;
        private EventHandler<Core.WebResourceRequestedEventArgs>? _webResourceRequested;
        private EventHandler<Core.WebViewProcessTerminatedEventArgs>? _processTerminated;

#if WPF
        public static readonly DependencyProperty SourceProperty = DependencyProperty.Register(
            nameof(Source), typeof(Uri), typeof(NativeWebView),
            new PropertyMetadata(new Uri("about:blank"), SourcePropertyChangedCallback));

        private static readonly DependencyPropertyKey AdapterInfoPropertyKey =
            DependencyProperty.RegisterReadOnly(
                name: nameof(AdapterInfo),
                propertyType: typeof(AvPlatform.WebViewAdapterInfo),
                ownerType: typeof(NativeWebView),
                typeMetadata: new FrameworkPropertyMetadata());
#elif AVALONIA
        public static readonly StyledProperty<Uri> SourceProperty = AvaloniaProperty.Register<NativeWebView, Uri>(
            nameof(Source), new Uri("about:blank"));
        public static readonly StyledProperty<IBrush?> BackgroundProperty =
            Border.BackgroundProperty.AddOwner<NativeWebView>();
        public static readonly DirectProperty<NativeWebView, AvPlatform.WebViewAdapterInfo?> AdapterInfoProperty = AvaloniaProperty
            .RegisterDirect<NativeWebView, AvPlatform.WebViewAdapterInfo?>(
                nameof(AdapterInfo),
                o => o.AdapterInfo);

        // Container.Sizing was added in 11.3, but we want to use this property before that, with a reasoable fallback (see MeasureOverride)
        private static readonly Action<NativeWebView>? s_setSizing =
            AvaloniaPropertyRegistry.Instance.GetRegisteredAttached(typeof(NativeWebView))
                .FirstOrDefault(p => p.Name == "Sizing") is { } sizingProp
            && Enum.ToObject(sizingProp.PropertyType, 3 /* ContainerSizing.WidthAndHeight */) is { } value ?
                webView => webView.SetValue(sizingProp, value) :
                null;
#endif

        private readonly TaskCompletionSource<INativeWebViewControlImpl> _controlHostImplTcs = new();
        private AvPlatform.WebViewAdapterInfo? _factoryInfo;
        private bool _factoryStarted;
        private bool _isAttached;
        private bool _hostPublished;
#if WPF
        private bool _ignoreKeyboardFocus;
        private bool _hasResignedKeyboardFocus;
#endif

        static NativeWebView()
        {
#if WPF
            WpfWebViewDispatcher.Setup();
            FocusableProperty.OverrideMetadata(typeof(NativeWebView), new FrameworkPropertyMetadata(true));
            BackgroundProperty.OverrideMetadata(typeof(NativeWebView), new FrameworkPropertyMetadata(BackgroundPropertyChangedCallback));
#elif AVALONIA
            FocusableProperty.OverrideDefaultValue<NativeWebView>(true);
#endif
        }

        public NativeWebView()
        {
#if WPF
            PresentationSource.AddSourceChangedHandler(this, OnSourceChanged);
#endif
            _navigationCompleted += (_, e) =>
            {
                var source = e.Request ?? Core.WebViewHelper.EmptyPage;

                _ignoreNavigation = true;
                try
                {
                    SetCurrentValue(SourceProperty, source);
                }
                finally
                {
                    _ignoreNavigation = false;
                }

                if (_lastSource is not ValueTuple<string, Uri>)
                {
                    _lastSource = source;
                }
            };

#if AVALONIA
            s_setSizing?.Invoke(this);
#endif
        }

        internal INativeWebViewControlImpl? TryGetImpl() =>
            _controlHostImplTcs.Task is { Status: TaskStatus.RanToCompletion } t ? t.Result : null;

        internal Core.IWebViewAdapter? TryGetAdapter() => TryGetImpl()?.TryGetAdapter();

#if WPF
        protected override int VisualChildrenCount => _hostPublished ? 1 : 0;
        protected override System.Windows.Media.Visual? GetVisualChild(int index) => (System.Windows.Media.Visual?)TryGetImpl();
#endif

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewEnvironmentRequestedEventArgs>? EnvironmentRequested;

        /// <summary>
        /// Gets or sets the exhaustive order in which compatible WebView adapters are attempted.
        /// A null or empty list uses the platform default order.
        /// </summary>
        /// <remarks>
        /// Set this property before the control is attached. Adapter preference is currently supported
        /// for WebView1 and WebView2 on Windows, and WPE WebKit and WebKitGTK on Linux.
        /// WPE WebKit and WebKitGTK can't be used in the same process: the first one that is used is the only one available.
        /// </remarks>
        public IReadOnlyList<AvPlatform.WebViewAdapterType>? AdapterPreference { get; set; }

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewNavigationCompletedEventArgs>? NavigationCompleted
        {
            add
            {
                if (this._navigationCompleted is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NavigationCompleted += WebViewAdapterOnNavigationCompleted;
                }
                this._navigationCompleted += value;
            }
            remove
            {
                this._navigationCompleted -= value;
                if (this._navigationCompleted is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NavigationCompleted -= WebViewAdapterOnNavigationCompleted;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewNavigationStartingEventArgs>? NavigationStarted
        {
            add
            {
                if (this._navigationStarted is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NavigationStarted += WebViewAdapterOnNavigationStarted;
                }
                this._navigationStarted += value;
            }
            remove
            {
                this._navigationStarted -= value;
                if (this._navigationStarted is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NavigationStarted -= WebViewAdapterOnNavigationStarted;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewNewWindowRequestedEventArgs>? NewWindowRequested
        {
            add
            {
                if (this._newWindowRequested is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NewWindowRequested += WebViewAdapterOnNewWindowRequested;
                }
                this._newWindowRequested += value;
            }
            remove
            {
                this._newWindowRequested -= value;
                if (this._newWindowRequested is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.NewWindowRequested -= WebViewAdapterOnNewWindowRequested;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<Core.WebMessageReceivedEventArgs>? WebMessageReceived
        {
            add
            {
                if (this._webMessageReceived is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.WebMessageReceived += WebViewAdapterOnWebMessageReceived;
                }
                this._webMessageReceived += value;
            }
            remove
            {
                this._webMessageReceived -= value;
                if (this._webMessageReceived is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.WebMessageReceived -= WebViewAdapterOnWebMessageReceived;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<Core.WebResourceRequestedEventArgs>? WebResourceRequested
        {
            add
            {
                if (this._webResourceRequested is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.WebResourceRequested += WebViewAdapterOnWebResourceRequested;
                }
                this._webResourceRequested += value;
            }
            remove
            {
                this._webResourceRequested -= value;
                if (this._webResourceRequested is null
                    && TryGetAdapter() is { } adapter)
                {
                    adapter.WebResourceRequested -= WebViewAdapterOnWebResourceRequested;
                }
            }
        }

        /// <inheritdoc cref="IWebViewAdapterWithProcessTermination.ProcessTerminated"/>
        public event EventHandler<Core.WebViewProcessTerminatedEventArgs>? ProcessTerminated
        {
            add
            {
                if (this._processTerminated is null
                    && TryGetAdapter() is Core.IWebViewAdapterWithProcessTermination adapter)
                {
                    adapter.ProcessTerminated += WebViewAdapterOnProcessTerminated;
                }
                this._processTerminated += value;
            }
            remove
            {
                this._processTerminated -= value;
                if (this._processTerminated is null
                    && TryGetAdapter() is Core.IWebViewAdapterWithProcessTermination adapter)
                {
                    adapter.ProcessTerminated -= WebViewAdapterOnProcessTerminated;
                }
            }
        }

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewAdapterEventArgs>? AdapterCreated;

        /// <inheritdoc/>
        public event EventHandler<Core.WebViewAdapterEventArgs>? AdapterDestroyed;

        /// <inheritdoc/>
        public Uri Source
        {
            get => (Uri)GetValue(SourceProperty);
            set => SetValue(SourceProperty, value);
        }

#if AVALONIA
        public IBrush? Background
        {
            get => GetValue(BackgroundProperty);
#else
        public new Brush? Background
        {
            get => (Brush)GetValue(BackgroundProperty);
#endif
            set => SetValue(BackgroundProperty, value);
        }

        /// <summary>
        /// Information about the underlying WebView adapter.
        /// </summary>
        public AvPlatform.WebViewAdapterInfo? AdapterInfo
        {
#if WPF
            get => (AvPlatform.WebViewAdapterInfo)GetValue(AdapterInfoPropertyKey.DependencyProperty);
            private set => SetValue(AdapterInfoPropertyKey, value);
#elif AVALONIA
            get;
            private set => SetAndRaise(AdapterInfoProperty, ref field, value);
#endif
        }

        /// <inheritdoc/>
        public Core.NativeWebViewCommandManager? TryGetCommandManager() =>
            TryGetAdapter() switch
            {
                Core.IWebViewAdapterWithCommands commands => new Core.NativeWebViewCommandManager(commands),
                { } adapter => new Core.GenericCommands(adapter),
                _ => null
            };

        /// <inheritdoc/>
        public Core.NativeWebViewCookieManager? TryGetCookieManager() =>
            TryGetAdapter() is Core.IWebViewAdapterWithCookieManager adapter ? new(adapter) : null;

        /// <inheritdoc/>
        public void ShowPrintUI()
        {
            if (TryGetAdapter() is not Core.IWebViewWithPrint adapter
                || !adapter.ShowPrintUI())
            {
                InvokeScript("window.print();");
            }
        }

        /// <inheritdoc/>
        public Task<Stream> PrintToPdfStreamAsync() => TryGetAdapter() is Core.IWebViewWithPrint adapter ?
            adapter.PrintToPdfStreamAsync() :
            Task.FromException<Stream>(new PlatformNotSupportedException());

        /// <inheritdoc cref="PrintToPdfStreamAsync()"/>
        [UnsupportedOSPlatform("macos")]
        [UnsupportedOSPlatform("ios")]
        public Task<Stream> PrintToPdfStreamAsync(AvPlatform.WebViewPrintSettings printSettings) => TryGetAdapter() is Core.IWebViewWithPrintWithOptions adapter ?
            adapter.PrintToPdfStreamAsync(printSettings) :
            Task.FromException<Stream>(new PlatformNotSupportedException());

        /// <inheritdoc/>
        public bool CanGoBack => TryGetAdapter()?.CanGoBack ?? false;

        /// <inheritdoc/>
        public bool CanGoForward => TryGetAdapter()?.CanGoForward ?? false;

        /// <summary>
        /// Gets or sets the user agent string used by the WebView for HTTP requests.
        /// Returns null if the underlying adapter is not yet initialized or the platform does not support reading the user agent.
        /// Setting to null resets to the default user agent.
        /// </summary>
        public string? UserAgent
        {
            get => TryGetAdapter()?.UserAgent;
            set
            {
                if (TryGetAdapter() is { } adapter)
                    adapter.UserAgent = value;
            }
        }

        /// <inheritdoc/>
        public bool GoBack() => TryGetAdapter()?.GoBack() ?? false;

        /// <inheritdoc/>
        public bool GoForward() => TryGetAdapter()?.GoForward() ?? false;

        /// <inheritdoc/>
        public Task<string?> InvokeScript(string script)
        {
            if (TryGetAdapter() is { } adapter)
                return adapter.InvokeScript(script);
            else
                return Task.FromException<string?>(new InvalidOperationException(
                    "Unable to invoke script before any page was loaded. Listen for NavigationCompleted event."));
        }

        /// <inheritdoc/>
        public void Navigate(Uri url)
        {
            _lastSource = url;
            TryGetAdapter()?.Navigate(url);
        }

        /// <inheritdoc/>
        public void NavigateToString([StringSyntax("html")] string text, Uri? baseUri = null)
        {
            _lastSource = (text, baseUri);
            TryGetAdapter()?.NavigateToString(text, baseUri);
        }

        /// <inheritdoc/>
        public bool Refresh() => TryGetAdapter()?.Refresh() ?? false;

        /// <inheritdoc/>
        public bool Stop() => TryGetAdapter()?.Stop() ?? false;

        /// <inheritdoc/>
        public IPlatformHandle? TryGetPlatformHandle() => TryGetAdapter();

        /// <inheritdoc cref="BeginReparentingAsync" />
        public IDisposable BeginReparenting(bool yieldOnLayoutBeforeExiting = true)
        {
            return TryGetImpl()?.BeginReparenting(yieldOnLayoutBeforeExiting) ?? EmptyDisposable.Instance;
        }

        /// <summary>
        /// This method delays destruction of the native control, ignoring any Loaded/Unloaded events and keeping control alive.
        /// When <see cref="BeginReparenting"/> scope is ended (return value is disposed),
        /// <see cref="NativeWebView"/> will reparent existing native control to a new parent, if it exist.
        /// Or destroys native control, if <see cref="NativeWebView"/> is not attached to any parent.
        /// Without <see cref="BeginReparenting"/> executed, native control will always be destroyed, when it's detached from parent before attaching to a new one.
        /// </summary>
        /// <returns>Reparenting scope. Disposing returned value will re-evaluate <see cref="NativeWebView"/> native control parenting.</returns>
        public IAsyncDisposable BeginReparentingAsync()
        {
            return TryGetImpl()?.BeginReparentingAsync() ?? EmptyDisposable.Instance;
        }

        private void WebViewAdapterOnWebMessageReceived(object? sender, Core.WebMessageReceivedEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _webMessageReceived?.Invoke(this, e);
        }

        private void WebViewAdapterOnWebResourceRequested(object? sender, Core.WebResourceRequestedEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _webResourceRequested?.Invoke(this, e);
        }

        private void WebViewAdapterOnNavigationStarted(object? sender, Core.WebViewNavigationStartingEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _navigationStarted?.Invoke(this, e);
        }

        private void WebViewAdapterOnNavigationCompleted(object? sender, Core.WebViewNavigationCompletedEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _navigationCompleted?.Invoke(this, e);
        }

        private void WebViewAdapterOnNewWindowRequested(object? sender, Core.WebViewNewWindowRequestedEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _newWindowRequested?.Invoke(this, e);
        }

        private void WebViewAdapterOnProcessTerminated(object? sender, Core.WebViewProcessTerminatedEventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _processTerminated?.Invoke(this, e);
        }

#if AVALONIA
        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            base.OnAttachedToVisualTree(e);
            _isAttached = true;
            OnAttached();
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            _isAttached = false;
            base.OnDetachedFromVisualTree(e);
        }
#elif WPF
        // A parent isn't enough: XAML can add the control to one before the app sets its properties and events.
        private void OnSourceChanged(object sender, SourceChangedEventArgs e)
        {
            _isAttached = e.NewSource is not null;
            if (_isAttached)
                OnAttached();
        }
#endif

        private async void OnAttached()
        {
            // NativeWebView currently expects internal adapter to be determined exactly once.
            // Note that NativeWebViewControlHost and NativeWebViewCompositorHost still manage proper attached/detached cycle on their own.
            // Ensuring that native handles are disposed on control detash, unless BeginReparenting is used.
            if (_factoryStarted)
            {
                // The host starts a new adapter attempt when it attaches, which happens after this call.
                if (!PublishHost() && TryGetImpl() is { } impl)
                    Core.WebViewDispatcher.InvokeAsync(() => ObserveAdapterFailure(impl));
                return;
            }

            _factoryStarted = true;
            var adapterPreference = AdapterPreference?.ToArray();
            var adapterFactory = await Core.WebViewAdapter.CreateFactory(
                args => EnvironmentRequested?.Invoke(this, args),
                adapterPreference,
                SupportsCompositorHost);
            INativeWebViewControlImpl controlHostImpl = adapterFactory switch
            {
#if WPF
                Core.WebViewAdapter.CompositorHostAdapterFactory comp when XpfCompositorHost.IsSupported =>
                    new XpfCompositorHost(new NativeWebViewCompositorHost(comp)),
#else
                // Otherwise, Tab would stop twice in the web view.
                Core.WebViewAdapter.CompositorHostAdapterFactory comp => new NativeWebViewCompositorHost(comp) { IsTabStop = false },
#endif
                Core.WebViewAdapter.NativeHostAdapterFactory native => new NativeWebViewControlHost(native),
                Core.WebViewAdapter.UnavailableAdapterFactory unavailable =>
                    new EmptyNativeWebViewControlImpl(unavailable.DetailedInfo.UnavailableReason),
                _ => new EmptyNativeWebViewControlImpl()
            };

            controlHostImpl.AdapterCreated += ControlHostImplOnAdapterCreated;
            controlHostImpl.AdapterDestroyed += ControlHostImplOnAdapterDeinitialized;
#if WPF
            if (controlHostImpl is XpfCompositorHost xpfHost)
            {
                xpfHost.WebViewGotFocus += (_, _) => SetLogicalFocus();
                xpfHost.ShortcutPreview = RaiseShortcut;
            }
#endif

            _controlHostImplTcs.TrySetResult(controlHostImpl);
            AdapterInfo = _factoryInfo = adapterFactory?.Info ?? AvPlatform.WebViewAdapterInfo.PlatformNotSupported();
            PublishHost();
        }

        private bool PublishHost()
        {
            if (!_isAttached || _hostPublished || TryGetImpl() is not { } controlHostImpl)
                return false;

            _hostPublished = true;
#if AVALONIA
            VisualChildren.Add((Control)controlHostImpl);
            InvalidateMeasure();
#elif WPF
            IsVisibleChanged += OnIsVisibleChanged;
            var visual = (System.Windows.Media.Visual)controlHostImpl;
            AddVisualChild(visual);
            AddLogicalChild(visual);
            OnVisualChildrenChanged(visual, null);

            // The web view could have got the focus before the host existed.
            if (IsKeyboardFocused)
                FocusCompositorHost();
#endif

            ObserveAdapterFailure(controlHostImpl);
            return true;
        }

        private async void ObserveAdapterFailure(INativeWebViewControlImpl controlHostImpl)
        {
            try
            {
                await controlHostImpl.GetAdapterAsync();
            }
            catch (OperationCanceledException)
            {
                // The control was detached before the adapter was ready.
            }
            catch (Exception ex)
            {
                if (AdapterInfo is AvPlatform.DetailedWebViewAdapterInfo info)
                    AdapterInfo = info with { UnavailableReason = ex.Message };
            }
        }

        private void WithFocusOnGotFocus(object? sender, EventArgs e)
        {
            Core.WebViewDispatcher.VerifyAccess();
            _ignoreFocusChanges = true;
            try
            {
#if WPF
                RaiseEvent(new RoutedEventArgs(GotFocusEvent));
                (s_getXpfHostDelegate(this) as Avalonia.Input.IInputElement)?.Focus();
                Keyboard.Focus(this);
#elif AVALONIA
                var focusManager = TopLevel.GetTopLevel(this)?.FocusManager;
                if (!ReferenceEquals(focusManager?.GetFocusedElement(), this))
                {
                    Focus();
                }
#endif
                // For example, the web view isn't focusable. On Linux, the other control would not get the keys back,
                // because a click on it doesn't change its focus.
                if (OperatingSystem.IsLinux() && !IsKeyboardFocusWithin)
                    (sender as Core.IWebViewAdapterWithFocus)?.ResignFocus();
            }
            finally
            {
                _ignoreFocusChanges = false;
            }
        }

        protected override ControlSize MeasureOverride(ControlSize availableSize)
        {
            // NativeWebView should behave like Container.Sizing was set to WidthAndHeight.
            // I.e. aggressively taking all available size if not infinity.
            // But this property is only supported in 11.3, while WebView targets 11.1 (ideally).
            // Also WPF doesn't have an equivalent.
            // Keeping this hack makes some sort of a compromise, where on Ava 11.3 we have this property and and potentially reset by user if needed.
            var measured = base.MeasureOverride(availableSize);
#if AVALONIA
            if (s_setSizing is not null)
                return measured;
#endif

            return new ControlSize(
                double.IsInfinity(availableSize.Width) ? measured.Width : availableSize.Width,
                double.IsInfinity(availableSize.Height) ? measured.Height : availableSize.Height);
        }

        private void WithFocusOnLostFocus(object? sender, Core.IWebViewAdapterWithFocus.LostFocusDirection e)
        {
            Core.WebViewDispatcher.VerifyAccess();
#if AVALONIA
            if (e != Core.IWebViewAdapterWithFocus.LostFocusDirection.Unknown)
            {
                // Avalonia may not have a focused element while the page has the focus of the system.
                WithFocusOnGotFocus(sender, EventArgs.Empty);
                // IFocusManager.TryMoveFocus can move in the wrong direction or hang before Avalonia 12.1.1.
                // Not raised on the web view itself, because an offscreen one would send the key to the page.
                var tab = new KeyEventArgs
                {
                    RoutedEvent = KeyDownEvent,
                    Key = Key.Tab,
                    PhysicalKey = PhysicalKey.Tab,
                    KeyModifiers = e == Core.IWebViewAdapterWithFocus.LostFocusDirection.Next ? KeyModifiers.None : KeyModifiers.Shift
                };
                (this.GetVisualParent() as InputElement)?.RaiseEvent(tab);
                // If the web view isn't focusable, it doesn't notice that another control has the focus now.
                if (tab.Handled && !IsKeyboardFocusWithin)
                    (sender as Core.IWebViewAdapterWithFocus)?.ResignFocus();
            }
#elif WPF
            switch (e)
            {
                case Core.IWebViewAdapterWithFocus.LostFocusDirection.Next:
                    MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                    break;
                case Core.IWebViewAdapterWithFocus.LostFocusDirection.Previous:
                    MoveFocus(new TraversalRequest(FocusNavigationDirection.Previous));
                    break;
            }
            RaiseEvent(new RoutedEventArgs(LostFocusEvent));
#endif
        }

        private void WithInputOnInput(global::Avalonia.Interactivity.RoutedEventArgs obj)
        {
            Core.WebViewDispatcher.VerifyAccess();
            AvInput.IInputElement? element;
#if AVALONIA
            element = this;
#elif WPF
            element = s_getXpfHostDelegate(this) as AvInput.IInputElement;
#endif
#if AVALONIA
            var focusManager = TopLevel.GetTopLevel(this)?.FocusManager;
            var focused = focusManager?.GetFocusedElement();

            // Avalonia does this for the keys that it gets from the system.
            if (obj is KeyEventArgs key && obj.RoutedEvent == KeyDownEvent)
                RunKeyBindings(key);
            // On macOS, the adapter decides which keys the page needs.
            if (OperatingSystem.IsMacOS() || obj is not KeyEventArgs e || !Core.PageShortcuts.IsNavigation(e.Key))
                element.RaiseEvent(obj);

            // If the page has the focus of the system, Avalonia may not have a focused element, and then OnLostFocus isn't called.
            if (focusManager?.GetFocusedElement() is { } newFocused && newFocused != focused && !IsKeyboardFocusWithin)
                (TryGetAdapter() as Core.IWebViewAdapterWithFocus)?.ResignFocus();
#elif WPF
            if (obj is AvInput.KeyEventArgs navigation && Core.PageShortcuts.IsNavigation(navigation.Key))
                navigation.Handled = RaiseShortcut(navigation, navigation.RoutedEvent == AvInput.InputElement.KeyDownEvent);
            else if (obj is AvInput.KeyEventArgs key)
                RaiseWithModifiers(key.KeyModifiers, () => element?.RaiseEvent(obj));
            else
                element?.RaiseEvent(obj);
#endif
        }

#if AVALONIA
        private void RunKeyBindings(KeyEventArgs e)
        {
            for (Visual? visual = this; visual is not null && !e.Handled; visual = visual.GetVisualParent())
            {
                // A command can change the bindings.
                foreach (var binding in (visual as InputElement)?.KeyBindings.ToArray() ?? [])
                {
                    if (e.Handled)
                        break;
                    binding.TryHandle(e);
                }
            }
        }
#endif

        private void ControlHostImplOnAdapterDeinitialized(object? sender, Core.IWebViewAdapter adapter)
        {
            adapter.NavigationStarted -= WebViewAdapterOnNavigationStarted;
            adapter.NavigationCompleted -= WebViewAdapterOnNavigationCompleted;
            adapter.WebMessageReceived -= WebViewAdapterOnWebMessageReceived;
            adapter.WebResourceRequested -= WebViewAdapterOnWebResourceRequested;
            adapter.NewWindowRequested -= WebViewAdapterOnNewWindowRequested;
            if (adapter is Core.IWebViewAdapterWithFocus withFocus)
            {
                withFocus.LostFocus -= WithFocusOnLostFocus;
                withFocus.GotFocus -= WithFocusOnGotFocus;
            }
            if (adapter is Core.IWebViewAdapterWithInputRedirect withInput)
            {
                withInput.Input -= WithInputOnInput;
            }
            if (adapter is Core.IWebViewAdapterWithProcessTermination withProcessTermination)
            {
                withProcessTermination.ProcessTerminated -= WebViewAdapterOnProcessTerminated;
            }

            AdapterDestroyed?.Invoke(this, new Core.WebViewAdapterEventArgs(adapter));
        }

        private void ControlHostImplOnAdapterCreated(object? sender, Core.IWebViewAdapter adapter)
        {
            AdapterInfo = _factoryInfo;

            if (_navigationStarted is not null)
                adapter.NavigationStarted += WebViewAdapterOnNavigationStarted;
            if (_navigationCompleted is not null)
                adapter.NavigationCompleted += WebViewAdapterOnNavigationCompleted;
            if (_webMessageReceived is not null)
                adapter.WebMessageReceived += WebViewAdapterOnWebMessageReceived;
            if (_webResourceRequested is not null)
                adapter.WebResourceRequested += WebViewAdapterOnWebResourceRequested;
            if (_newWindowRequested is not null)
                adapter.NewWindowRequested += WebViewAdapterOnNewWindowRequested;
            if (adapter is Core.IWebViewAdapterWithFocus withFocus)
            {
                withFocus.LostFocus += WithFocusOnLostFocus;
                withFocus.GotFocus += WithFocusOnGotFocus;

#if WPF
                // Another focus scope, such as a toolbar, can have the keyboard focus.
                if (IsFocused && Keyboard.FocusedElement is not null && !IsKeyboardFocusWithin)
                {
                    _hasResignedKeyboardFocus = true;
                }
                else
#endif
                if (IsFocused)
                {
                    withFocus.Focus();
                }
            }

            if (adapter is Core.IWebViewAdapterWithInputRedirect withInput)
            {
                withInput.Input += WithInputOnInput;
            }
            if (adapter is Core.IWebViewAdapterWithProcessTermination withProcessTermination
                && _processTerminated is not null)
            {
                withProcessTermination.ProcessTerminated += WebViewAdapterOnProcessTerminated;
            }

            if (_lastSource is Uri url)
            {
                adapter.Navigate(url);
            }
            else if (_lastSource is ValueTuple<string, Uri> pair)
            {
                adapter.NavigateToString(pair.Item1, pair.Item2);
            }

            EnsureBackground(Background);
            AdapterCreated?.Invoke(this, new Core.WebViewAdapterEventArgs(adapter));
        }

#if WPF
        private static void SourcePropertyChangedCallback(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var @this = (NativeWebView)d;
            if (!@this._ignoreNavigation
                && e.NewValue is Uri source)
            {
                @this.Navigate(source);
            }
        }

        private static void BackgroundPropertyChangedCallback(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var @this = (NativeWebView)d;
            if (e.NewValue is Brush background)
            {
                @this.EnsureBackground(background);
            }
        }

        private void OnIsVisibleChanged(object? sender, DependencyPropertyChangedEventArgs e)
        {
            _ = Dispatcher.InvokeAsync(() => TryGetAdapter()?.SizeChanged(PixelSize.FromSize(new Size(RenderSize.Width, RenderSize.Height), VisualTreeHelper.GetDpi(this).DpiScaleX)), DispatcherPriority.Background);
        }

        private void EnsureBackground(Brush? background)
        {
            if (TryGetAdapter() is { } adapter)
            {
                if (background is null)
                {
                    var window = Window.GetWindow(this);
                    background = window?.Background ?? Brushes.White;
                }
                adapter.DefaultBackground = background switch
                {
                    SolidColorBrush solid => new Avalonia.Media.Color(solid.Color.A, solid.Color.R, solid.Color.G, solid.Color.B),
                    // non-solid brush - try to emulate in OnRender with our own rendering
                    _ => Avalonia.Media.Colors.Transparent
                };
                InvalidateVisual();
            }
        }

#elif AVALONIA
        private double GetRenderScaling() => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

        protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
        {
            base.OnPropertyChanged(change);

            if (change.Property == SourceProperty)
            {
                if (!_ignoreNavigation
                    && change.GetNewValue<Uri?>() is { } source)
                {
                    Navigate(source);
                }
            }
            else if (change.Property == IsVisibleProperty)
            {
                _ = Dispatcher.UIThread.InvokeAsync(() => TryGetAdapter()?.SizeChanged(
                    PixelSize.FromSize(Bounds.Size, GetRenderScaling())), DispatcherPriority.Background);
            }
            else if (change.Property == BackgroundProperty)
            {
                EnsureBackground(change.GetNewValue<IBrush>());
            }
        }

        private void EnsureBackground(IBrush? background)
        {
            if (TryGetAdapter() is { } adapter)
            {
                if (background is null)
                {
                    var topLevel = TopLevel.GetTopLevel(this);
                    while (topLevel is not Window && topLevel is not null)
                        topLevel = TopLevel.GetTopLevel(topLevel.Parent as Visual);
                    background = topLevel?.Background ?? Brushes.White;
                }
                adapter.DefaultBackground = background switch
                {
                    ISolidColorBrush solid => new Avalonia.Media.Color(solid.Color.A, solid.Color.R, solid.Color.G, solid.Color.B),
                    // non-solid brush - try to emulate in OnRender with our own rendering
                    _ => Avalonia.Media.Colors.Transparent
                };
                InvalidateVisual();
            }
        }
#endif

#if WPF
        protected override void OnGotFocus(RoutedEventArgs e)
#elif AVALONIA
        protected override void OnGotFocus(FocusChangedEventArgs e)
#endif
        {
            base.OnGotFocus(e);
            if (!_ignoreFocusChanges
                && TryGetAdapter() is Core.IWebViewAdapterWithFocus adapterWithFocus)
            {
                adapterWithFocus.Focus();
            }
        }

#if WPF
        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            if (e.NewFocus != this)
                return;

            FocusCompositorHost();
            if (_hasResignedKeyboardFocus
                && !_ignoreFocusChanges
                && TryGetAdapter() is Core.IWebViewAdapterWithFocus adapterWithFocus)
            {
                adapterWithFocus.Focus();
            }
            _hasResignedKeyboardFocus = false;
        }

        // OnLostFocus isn't enough: the web view keeps the logical focus when the keyboard focus moves to another focus
        // scope, such as a toolbar, or to an Avalonia control in the window. The latter has no new focus in WPF.
        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            // Elsewhere, and in the compositor host, no new focus can also mean that the page has it.
            var hasLeftPage = e.NewFocus is not null
                || (OperatingSystem.IsLinux() && TryGetImpl() is not XpfCompositorHost);
            if (hasLeftPage
                && IsFocused
                && !IsKeyboardFocusWithin
                && !_ignoreFocusChanges
                && TryGetAdapter() is Core.IWebViewAdapterWithFocus adapterWithFocus)
            {
                adapterWithFocus.ResignFocus();
                _hasResignedKeyboardFocus = true;
            }
        }

        // XPF has no focused element while the page has the keyboard focus, so it doesn't raise the events of keys.
        private bool RaiseShortcut(AvInput.KeyEventArgs e, bool press)
        {
            if (PresentationSource.FromVisual(this) is not { } source || s_getXpfHostDelegate(this) is null)
                return false;

            var handled = false;
            RaiseWithModifiers(e.KeyModifiers, () =>
            {
                handled = Raise(press ? Keyboard.PreviewKeyDownEvent : Keyboard.PreviewKeyUpEvent);
                if (handled)
                    return;
                if (!Core.PageShortcuts.IsNavigation(e.Key))
                    handled = Raise(press ? Keyboard.KeyDownEvent : Keyboard.KeyUpEvent);
                else if (press)
                    handled = RunInputBindings(CreateArgs(Keyboard.KeyDownEvent));
            });
            return handled;

            bool Raise(RoutedEvent routedEvent)
            {
                var args = CreateArgs(routedEvent);
                RaiseEvent(args);
                return args.Handled;
            }

            // Both enums have the same values.
            KeyEventArgs CreateArgs(RoutedEvent routedEvent)
                => new(Keyboard.PrimaryDevice, source, Environment.TickCount, (Key)(int)e.Key) { RoutedEvent = routedEvent };
        }

        private bool RunInputBindings(KeyEventArgs e)
        {
            for (DependencyObject? current = this; current is not null; current = VisualTreeHelper.GetParent(current))
            {
                if (current is not UIElement element)
                    continue;

                // A command can change the bindings.
                foreach (var binding in element.InputBindings.Cast<InputBinding>().ToArray())
                {
                    if (binding.Gesture?.Matches(element, e) != true)
                        continue;

                    var target = binding.CommandTarget ?? this;
                    if (binding.Command is RoutedCommand routedCommand)
                    {
                        if (!routedCommand.CanExecute(binding.CommandParameter, target))
                            continue;
                        routedCommand.Execute(binding.CommandParameter, target);
                    }
                    else
                    {
                        if (binding.Command?.CanExecute(binding.CommandParameter) != true)
                            continue;
                        binding.Command.Execute(binding.CommandParameter);
                    }

                    return true;
                }
            }

            return false;
        }

        // XPF takes the modifiers of a key from the events of the modifier keys, and those go to the page.
        private void RaiseWithModifiers(AvInput.KeyModifiers modifiers, Action raise)
        {
            var host = s_getXpfHostDelegate(this) as AvInput.IInputElement;
            // Both enums have the same values.
            var missing = modifiers & ~(AvInput.KeyModifiers)Keyboard.Modifiers;
            RaiseModifiers(AvInput.InputElement.KeyDownEvent);
            try
            {
                raise();
            }
            finally
            {
                // Alt opens the menu when it is released without another key.
                if (missing.HasFlag(AvInput.KeyModifiers.Alt))
                {
                    RaiseKey(AvInput.InputElement.KeyDownEvent, AvInput.Key.RightCtrl, AvInput.PhysicalKey.ControlRight);
                    RaiseKey(AvInput.InputElement.KeyUpEvent, AvInput.Key.RightCtrl, AvInput.PhysicalKey.ControlRight);
                }
                RaiseModifiers(AvInput.InputElement.KeyUpEvent);
            }

            void RaiseModifiers(global::Avalonia.Interactivity.RoutedEvent routedEvent)
            {
                RaiseModifier(AvInput.KeyModifiers.Control, AvInput.Key.LeftCtrl, AvInput.PhysicalKey.ControlLeft);
                RaiseModifier(AvInput.KeyModifiers.Shift, AvInput.Key.LeftShift, AvInput.PhysicalKey.ShiftLeft);
                RaiseModifier(AvInput.KeyModifiers.Alt, AvInput.Key.LeftAlt, AvInput.PhysicalKey.AltLeft);
                RaiseModifier(AvInput.KeyModifiers.Meta, AvInput.Key.LWin, AvInput.PhysicalKey.MetaLeft);

                void RaiseModifier(AvInput.KeyModifiers modifier, AvInput.Key key, AvInput.PhysicalKey physicalKey)
                {
                    if (missing.HasFlag(modifier))
                        RaiseKey(routedEvent, key, physicalKey);
                }
            }

            void RaiseKey(global::Avalonia.Interactivity.RoutedEvent routedEvent, AvInput.Key key, AvInput.PhysicalKey physicalKey)
                => host?.RaiseEvent(new AvInput.KeyEventArgs { RoutedEvent = routedEvent, Key = key, PhysicalKey = physicalKey });
        }

        // The page has the keyboard focus. Only the logical focus of XPF has to follow.
        private void SetLogicalFocus()
        {
            _ignoreKeyboardFocus = true;
            try
            {
                FocusManager.SetFocusedElement(FocusManager.GetFocusScope(this), this);
            }
            finally
            {
                _ignoreKeyboardFocus = false;
            }
        }

        // FocusManager also requests the keyboard focus, which would take it from the page.
        protected override void OnPreviewGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnPreviewGotKeyboardFocus(e);
            if (_ignoreKeyboardFocus && e.NewFocus == this)
                e.Handled = true;
        }

        private void FocusCompositorHost()
        {
            if (TryGetImpl() is not XpfCompositorHost host)
                return;

            // After the current input event: otherwise, the Tab key that moved the focus here also moves it away from the page.
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsKeyboardFocused)
                    host.FocusWebView();
            }, DispatcherPriority.Input);
        }
#endif

#if WPF
        protected override void OnLostFocus(RoutedEventArgs e)
#elif AVALONIA
        protected override void OnLostFocus(FocusChangedEventArgs e)
#endif
        {
            base.OnLostFocus(e);
#if WPF
            _hasResignedKeyboardFocus = false;
#endif
            if (!_ignoreFocusChanges
                && TryGetAdapter() is Core.IWebViewAdapterWithFocus adapterWithFocus)
            {
                adapterWithFocus.ResignFocus();
            }
        }
#endif

#if WPF
        protected override void OnRender(DrawingContext context)
        {
            var backgroundToDraw = Background is { } brush and not SolidColorBrush ? brush : Brushes.Transparent;
            context.DrawRectangle(backgroundToDraw, null, new System.Windows.Rect(default, RenderSize));
            base.OnRender(context);
        }
#elif AVALONIA

        public override void Render(DrawingContext context)
        {
            var backgroundToDraw = Background is { } brush and not ISolidColorBrush ? brush : Brushes.Transparent;
            context.DrawRectangle(backgroundToDraw, null, Bounds);
            base.Render(context);
        }

        // An offscreen host handles its own input. These are the keys for the web view itself, when it has the focus.
        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.Source == this)
                (TryGetImpl() as NativeWebViewCompositorHost)?.SendKey(e, press: true);
            base.OnKeyDown(e);
        }

        protected override void OnKeyUp(KeyEventArgs e)
        {
            if (e.Source == this)
                (TryGetImpl() as NativeWebViewCompositorHost)?.SendKey(e, press: false);
            base.OnKeyUp(e);
        }

        protected override void OnTextInput(TextInputEventArgs e)
        {
            if (e.Source == this)
                (TryGetImpl() as NativeWebViewCompositorHost)?.SendText(e);
            base.OnTextInput(e);
        }
#endif

#if WPF
        private static readonly Func<System.Windows.Media.Visual?, object?> s_getXpfHostDelegate = GetXpfHostDelegate();
        [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, "Atlantis.AtlantisPresentationCoreExtensions", "PresentationCore")]
        private static Func<System.Windows.Media.Visual?, object?> GetXpfHostDelegate()
        {
            var members = Type.GetType("Atlantis.AtlantisPresentationCoreExtensions, PresentationCore", false)
                ?.FindMembers(
                    MemberTypes.Method,
                    BindingFlags.Public | BindingFlags.Static,
                    static (m, _) => m.Name == "GetXpfHost" && ((MethodInfo)m).GetParameters().Length == 1,
                    null);
            if (members?.Length == 1)
            {
                return (Func<System.Windows.Media.Visual?, object?>)Delegate.CreateDelegate(typeof(Func<System.Windows.Media.Visual?, object?>), null, (MethodInfo)members[0]);
            }
            return _ => null;
        }
#endif

    }
}
