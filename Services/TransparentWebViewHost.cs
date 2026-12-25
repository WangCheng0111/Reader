using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using Windows.UI.Core;
using WinRT;
using WinRT.Interop;

namespace Reader.Services;

/// <summary>
/// Hosts WebView2 in visual/composition mode inside a transparent Win32 child window,
/// so transparent web content composites with the WinUI XAML content behind it.
/// </summary>
public sealed class TransparentWebViewHost : IDisposable
{
    private const uint WS_CHILD = 0x40000000;
    private const uint WS_CLIPSIBLINGS = 0x04000000;
    private const uint WS_CLIPCHILDREN = 0x02000000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    private const uint CS_HREDRAW = 0x0002;
    private const uint CS_VREDRAW = 0x0001;
    private const uint CS_DBLCLKS = 0x0008;

    private const uint WM_PAINT = 0x000F;
    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONDOWN = 0x0204;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_RBUTTONDBLCLK = 0x0206;
    private const uint WM_MBUTTONDOWN = 0x0207;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MBUTTONDBLCLK = 0x0209;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_XBUTTONDOWN = 0x020B;
    private const uint WM_XBUTTONUP = 0x020C;
    private const uint WM_XBUTTONDBLCLK = 0x020D;
    private const uint WM_MOUSEHWHEEL = 0x020E;
    private const uint WM_MOUSELEAVE = 0x02A3;

    private const uint MK_LBUTTON = 0x0001;
    private const uint MK_RBUTTON = 0x0002;
    private const uint MK_SHIFT = 0x0004;
    private const uint MK_CONTROL = 0x0008;
    private const uint MK_MBUTTON = 0x0010;
    private const uint MK_XBUTTON1 = 0x0020;
    private const uint MK_XBUTTON2 = 0x0040;

    private const uint TME_LEAVE = 0x00000002;

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_HIDEWINDOW = 0x0080;

    private const int HTCLIENT = 1;

    private static readonly object ClassLock = new();
    private static bool _windowClassRegistered;
    private static WndProcDelegate? _staticWndProc;
    private static TransparentWebViewHost? _activeHost;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PAINTSTRUCT
    {
        public IntPtr hdc;
        public int fErase;
        public RECT rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DispatcherQueueOptions
    {
        public int dwSize;
        public int threadType;
        public int apartmentType;
    }

    [ComImport]
    [Guid("29E691FA-4567-4DCA-B319-D0F207EB6807")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICompositorDesktopInterop
    {
        [PreserveSig]
        int CreateDesktopWindowTarget(IntPtr hwndTarget, [MarshalAs(UnmanagedType.Bool)] bool isTopmost, out IntPtr result);
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle, string lpClassName, string? lpWindowName, uint dwStyle,
        int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu,
        IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("user32.dll")]
    private static extern bool ScreenToClient(IntPtr hWnd, ref POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr GetCapture();

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("CoreMessaging.dll")]
    private static extern int CreateDispatcherQueueController(DispatcherQueueOptions options, out IntPtr controller);

    private readonly FrameworkElement _placeholder;
    private readonly Dictionary<CoreCursorType, IntPtr> _cursorCache = new();
    private ContentFileDropTarget? _contentDropTarget;
    private bool _dropTargetRegistered;

    private IntPtr _childHwnd;
    private CoreWebView2Environment? _environment;
    private CoreWebView2CompositionController? _controller;
    private CoreWebView2? _core;
    private Compositor? _compositor;
    private DesktopWindowTarget? _desktopTarget;
    private ContainerVisual? _rootVisual;
    private ContainerVisual? _webViewVisual;
    private IntPtr _dispatcherQueueController;
    private Microsoft.UI.Windowing.AppWindow? _appWindow;

    private Task? _initTask;
    private bool _controllerReady;
    private bool _shown;
    private bool _disposed;
    private bool _mouseTracking;

    private int _lastX = -1;
    private int _lastY = -1;
    private int _lastW = -1;
    private int _lastH = -1;
    private double _lastScale = -1;

    private CoreCursorType _cursorType = CoreCursorType.Arrow;

    public event Action<IReadOnlyList<string>>? FilesDropped;

    public TransparentWebViewHost(FrameworkElement placeholder)
    {
        _placeholder = placeholder;
        _placeholder.SizeChanged += Placeholder_SizeChanged;
        _placeholder.LayoutUpdated += Placeholder_LayoutUpdated;
        _placeholder.Loaded += Placeholder_Loaded;
    }

    public CoreWebView2? CoreWebView2 => _core;

    public Task EnsureCoreWebView2Async()
    {
        _initTask ??= InitializeAsync();
        return _initTask;
    }

    public void SyncBounds()
    {
        if (_disposed || _childHwnd == IntPtr.Zero)
        {
            return;
        }

        var xamlRoot = _placeholder.XamlRoot;
        if (xamlRoot == null || !_placeholder.IsLoaded)
        {
            HideWindow();
            return;
        }

        var visible = _placeholder.Visibility == Visibility.Visible &&
                      _placeholder.ActualWidth > 0.5 &&
                      _placeholder.ActualHeight > 0.5 &&
                      _controllerReady;
        if (!visible)
        {
            HideWindow();
            return;
        }

        var scale = xamlRoot.RasterizationScale;
        Point origin;
        if (App.MainWindow?.Content is FrameworkElement root)
        {
            origin = _placeholder.TransformToVisual(root).TransformPoint(new Point(0, 0));
        }
        else
        {
            origin = _placeholder.TransformToVisual(null).TransformPoint(new Point(0, 0));
        }

        var x = (int)Math.Round(origin.X * scale);
        var y = (int)Math.Round(origin.Y * scale);
        var w = (int)Math.Round(_placeholder.ActualWidth * scale);
        var h = (int)Math.Round(_placeholder.ActualHeight * scale);
        if (w <= 0 || h <= 0)
        {
            HideWindow();
            return;
        }

        var boundsChanged = !_shown || x != _lastX || y != _lastY || w != _lastW || h != _lastH;
        if (boundsChanged)
        {
            SetWindowPos(_childHwnd, IntPtr.Zero, x, y, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW);
            _lastX = x;
            _lastY = y;
            _lastW = w;
            _lastH = h;
            _shown = true;
        }

        UpdateWebViewBounds(w, h, scale);

        if (!_dropTargetRegistered && OleDropTarget.Register(_childHwnd, _contentDropTarget ??= new ContentFileDropTarget(_childHwnd, files => FilesDropped?.Invoke(files))) == 0)
        {
            _dropTargetRegistered = true;
        }
    }

    private async Task InitializeAsync()
    {
        try
        {
            if (App.MainWindow is not { } mainWindow)
            {
                return;
            }

            var parentHwnd = WindowNative.GetWindowHandle(mainWindow);
            if (parentHwnd == IntPtr.Zero)
            {
                return;
            }

            EnsureWindowClass();
            _activeHost = this;
            _childHwnd = CreateChildWindow(parentHwnd);
            if (_childHwnd == IntPtr.Zero)
            {
                Debug.WriteLine($"创建透明 WebView 子窗口失败: {Marshal.GetLastWin32Error()}");
                return;
            }

            EnsureWindowsDispatcherQueue();
            _compositor = new Compositor();
            _rootVisual = _compositor.CreateContainerVisual();
            _rootVisual.RelativeSizeAdjustment = new System.Numerics.Vector2(1f, 1f);
            _webViewVisual = _compositor.CreateContainerVisual();
            _webViewVisual.RelativeSizeAdjustment = new System.Numerics.Vector2(1f, 1f);
            _rootVisual.Children.InsertAtTop(_webViewVisual);

            var desktopInterop = _compositor.As<ICompositorDesktopInterop>();
            var hr = desktopInterop.CreateDesktopWindowTarget(_childHwnd, false, out var targetPtr);
            if (hr != 0 || targetPtr == IntPtr.Zero)
            {
                Debug.WriteLine($"创建 DesktopWindowTarget 失败: 0x{hr:X8}");
                return;
            }

            _desktopTarget = DesktopWindowTarget.FromAbi(targetPtr);
            _desktopTarget.Root = _rootVisual;

            _environment = await CoreWebView2Environment.CreateAsync();
            var windowRef = CoreWebView2ControllerWindowReference.CreateFromWindowHandle(
                unchecked((ulong)_childHwnd.ToInt64()));
            _controller = await _environment.CreateCoreWebView2CompositionControllerAsync(windowRef);
            if (_controller == null)
            {
                return;
            }

            _controller.DefaultBackgroundColor = Color.FromArgb(0, 0, 0, 0);
            _controller.ShouldDetectMonitorScaleChanges = false;
            _controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
            _controller.RootVisualTarget = _webViewVisual;
            _controller.CursorChanged += Controller_CursorChanged;
            _core = _controller.CoreWebView2;
            _controllerReady = true;

            mainWindow.Closed += (_, _) => Dispose();
            _appWindow = mainWindow.AppWindow;
            _appWindow.Changed += AppWindow_Changed;
            SyncBounds();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"透明 WebView2 初始化失败: {ex}");
        }
    }

    private void AppWindow_Changed(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowChangedEventArgs args)
    {
        if (args.DidPositionChange)
        {
            _controller?.NotifyParentWindowPositionChanged();
        }
    }

    private static void EnsureWindowClass()
    {
        lock (ClassLock)
        {
            if (_windowClassRegistered) return;

            _staticWndProc = StaticWndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
                style = CS_HREDRAW | CS_VREDRAW | CS_DBLCLKS,
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_staticWndProc),
                hInstance = GetModuleHandleW(null),
                hCursor = IntPtr.Zero,
                hbrBackground = IntPtr.Zero,
                lpszClassName = "ReaderTransparentWebViewHost"
            };
            var atom = RegisterClassExW(ref wc);
            if (atom == 0)
            {
                Debug.WriteLine($"注册透明 WebView 窗口类失败: {Marshal.GetLastWin32Error()}");
                return;
            }
            _windowClassRegistered = true;
        }
    }

    private static IntPtr CreateChildWindow(IntPtr parentHwnd)
    {
        var style = WS_CHILD | WS_CLIPSIBLINGS | WS_CLIPCHILDREN;
        var hwnd = CreateWindowExW(
            WS_EX_NOREDIRECTIONBITMAP, "ReaderTransparentWebViewHost", "", style,
            0, 0, 1, 1, parentHwnd, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        if (hwnd == IntPtr.Zero)
        {
            hwnd = CreateWindowExW(
                0, "ReaderTransparentWebViewHost", "", style,
                0, 0, 1, 1, parentHwnd, IntPtr.Zero, GetModuleHandleW(null), IntPtr.Zero);
        }
        return hwnd;
    }

    private void EnsureWindowsDispatcherQueue()
    {
        if (Windows.System.DispatcherQueue.GetForCurrentThread() != null)
        {
            return;
        }

        if (_dispatcherQueueController != IntPtr.Zero)
        {
            return;
        }

        var options = new DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<DispatcherQueueOptions>(),
            threadType = 2,     // DQTYPE_THREAD_CURRENT
            apartmentType = 2   // DQTAT_COM_STA
        };
        var hr = CreateDispatcherQueueController(options, out _dispatcherQueueController);
        if (hr != 0)
        {
            Debug.WriteLine($"创建 DispatcherQueueController 失败: 0x{hr:X8}");
        }
    }

    private void UpdateWebViewBounds(int width, int height, double scale)
    {
        if (_controller == null)
        {
            return;
        }

        if (Math.Abs(scale - _lastScale) > 0.0001)
        {
            _lastScale = scale;
            _controller.RasterizationScale = scale;
        }

        _controller.BoundsMode = CoreWebView2BoundsMode.UseRawPixels;
        _controller.Bounds = new Rect(0, 0, width, height);
        if (_rootVisual != null)
        {
            _rootVisual.Size = new System.Numerics.Vector2(width, height);
        }
        if (_webViewVisual != null)
        {
            _webViewVisual.Size = new System.Numerics.Vector2(width, height);
        }
        _controller.IsVisible = true;
    }

    private void HideWindow()
    {
        if (_childHwnd != IntPtr.Zero && _shown)
        {
            SetWindowPos(_childHwnd, IntPtr.Zero, 0, 0, 0, 0,
                SWP_NOACTIVATE | SWP_HIDEWINDOW);
            _shown = false;
        }
        _lastX = _lastY = _lastW = _lastH = -1;
        if (_controller != null)
        {
            _controller.IsVisible = false;
        }
    }

    private void Placeholder_Loaded(object sender, RoutedEventArgs e) => SyncBounds();
    private void Placeholder_SizeChanged(object sender, SizeChangedEventArgs e) => SyncBounds();
    private void Placeholder_LayoutUpdated(object? sender, object e) => SyncBounds();

    private void Controller_CursorChanged(CoreWebView2CompositionController sender, object args)
    {
        try
        {
            _cursorType = sender.Cursor?.Type ?? CoreCursorType.Arrow;
        }
        catch
        {
            _cursorType = CoreCursorType.Arrow;
        }
    }

    private static IntPtr StaticWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        var host = _activeHost;
        if (host != null && !host._disposed)
        {
            try
            {
                var result = host.HandleWindowMessage(hWnd, msg, wParam, lParam, out var handled);
                if (handled)
                {
                    return result;
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"透明 WebView 子窗口消息处理失败: {ex}");
            }
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private IntPtr HandleWindowMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam, out bool handled)
    {
        handled = false;
        switch (msg)
        {
            case WM_ERASEBKGND:
                handled = true;
                return (IntPtr)1;

            case WM_PAINT:
                BeginPaint(hWnd, out var ps);
                EndPaint(hWnd, ref ps);
                handled = true;
                return IntPtr.Zero;

            case WM_SETCURSOR:
                if (((long)lParam & 0xFFFF) == HTCLIENT)
                {
                    SetCursor(GetCursorHandle(_cursorType));
                    handled = true;
                    return (IntPtr)1;
                }
                break;

            case WM_MOUSEMOVE:
            case WM_LBUTTONDOWN:
            case WM_LBUTTONUP:
            case WM_LBUTTONDBLCLK:
            case WM_RBUTTONDOWN:
            case WM_RBUTTONUP:
            case WM_RBUTTONDBLCLK:
            case WM_MBUTTONDOWN:
            case WM_MBUTTONUP:
            case WM_MBUTTONDBLCLK:
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
            case WM_XBUTTONDBLCLK:
            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
            case WM_MOUSELEAVE:
                handled = true;
                ForwardMouseMessage(hWnd, msg, wParam, lParam);
                return IntPtr.Zero;
        }

        return IntPtr.Zero;
    }

    private void ForwardMouseMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_controller == null)
        {
            return;
        }

        var x = 0;
        var y = 0;
        if (msg != WM_MOUSELEAVE)
        {
            if (msg == WM_MOUSEWHEEL || msg == WM_MOUSEHWHEEL)
            {
                var point = new POINT
                {
                    X = unchecked((short)((long)lParam & 0xFFFF)),
                    Y = unchecked((short)(((long)lParam >> 16) & 0xFFFF))
                };
                ScreenToClient(hWnd, ref point);
                x = point.X;
                y = point.Y;
            }
            else
            {
                x = unchecked((short)((long)lParam & 0xFFFF));
                y = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
            }
        }

        var mouseData = 0u;
        var virtualKeys = GetVirtualKeys(wParam);
        switch (msg)
        {
            case WM_MOUSEWHEEL:
            case WM_MOUSEHWHEEL:
                mouseData = unchecked((uint)(int)(short)(((long)wParam >> 16) & 0xFFFF));
                break;
            case WM_XBUTTONDOWN:
            case WM_XBUTTONUP:
            case WM_XBUTTONDBLCLK:
                mouseData = (uint)(((long)wParam >> 16) & 0xFFFF);
                break;
            case WM_MOUSEMOVE:
                if (!_mouseTracking)
                {
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hWnd
                    };
                    TrackMouseEvent(ref tme);
                    _mouseTracking = true;
                }
                break;
            case WM_MOUSELEAVE:
                _mouseTracking = false;
                virtualKeys = CoreWebView2MouseEventVirtualKeys.None;
                mouseData = 0;
                x = 0;
                y = 0;
                break;
        }

        if (msg == WM_LBUTTONDOWN || msg == WM_MBUTTONDOWN || msg == WM_RBUTTONDOWN || msg == WM_XBUTTONDOWN)
        {
            if (GetCapture() != hWnd)
            {
                SetCapture(hWnd);
            }
            SetFocus(hWnd);
            try
            {
                _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic);
            }
            catch
            {
            }
        }
        else if (msg == WM_LBUTTONUP || msg == WM_MBUTTONUP || msg == WM_RBUTTONUP || msg == WM_XBUTTONUP)
        {
            if (GetCapture() == hWnd)
            {
                ReleaseCapture();
            }
        }

        try
        {
            _controller.SendMouseInput(
                (CoreWebView2MouseEventKind)msg,
                virtualKeys,
                mouseData,
                new Point(x, y));
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"转发 WebView 鼠标消息失败: {ex.Message}");
        }
    }

    private static CoreWebView2MouseEventVirtualKeys GetVirtualKeys(IntPtr wParam)
    {
        var keys = (uint)((long)wParam & 0xFFFF);
        var result = CoreWebView2MouseEventVirtualKeys.None;
        if ((keys & MK_LBUTTON) != 0) result |= CoreWebView2MouseEventVirtualKeys.LeftButton;
        if ((keys & MK_RBUTTON) != 0) result |= CoreWebView2MouseEventVirtualKeys.RightButton;
        if ((keys & MK_SHIFT) != 0) result |= CoreWebView2MouseEventVirtualKeys.Shift;
        if ((keys & MK_CONTROL) != 0) result |= CoreWebView2MouseEventVirtualKeys.Control;
        if ((keys & MK_MBUTTON) != 0) result |= CoreWebView2MouseEventVirtualKeys.MiddleButton;
        if ((keys & MK_XBUTTON1) != 0) result |= CoreWebView2MouseEventVirtualKeys.XButton1;
        if ((keys & MK_XBUTTON2) != 0) result |= CoreWebView2MouseEventVirtualKeys.XButton2;
        return result;
    }

    private IntPtr GetCursorHandle(CoreCursorType type)
    {
        if (_cursorCache.TryGetValue(type, out var cached))
        {
            return cached;
        }

        var id = type switch
        {
            CoreCursorType.IBeam => 32513,
            CoreCursorType.Wait => 32514,
            CoreCursorType.Cross => 32515,
            CoreCursorType.UpArrow => 32516,
            CoreCursorType.SizeNorthwestSoutheast => 32642,
            CoreCursorType.SizeNortheastSouthwest => 32643,
            CoreCursorType.SizeWestEast => 32644,
            CoreCursorType.SizeNorthSouth => 32645,
            CoreCursorType.SizeAll => 32646,
            CoreCursorType.UniversalNo => 32648,
            CoreCursorType.Hand => 32649,
            CoreCursorType.Help => 32651,
            _ => 32512
        };
        var handle = LoadCursorW(IntPtr.Zero, (IntPtr)id);
        _cursorCache[type] = handle;
        return handle;
    }

    public async Task<string> ExecuteScriptAsync(string script)
    {
        if (_core == null)
        {
            return "";
        }
        return await _core.ExecuteScriptAsync(script);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        if (_appWindow != null)
        {
            _appWindow.Changed -= AppWindow_Changed;
            _appWindow = null;
        }

        _placeholder.SizeChanged -= Placeholder_SizeChanged;
        _placeholder.LayoutUpdated -= Placeholder_LayoutUpdated;
        _placeholder.Loaded -= Placeholder_Loaded;

        try
        {
            if (_controller != null)
            {
                _controller.CursorChanged -= Controller_CursorChanged;
                _controller.RootVisualTarget = null;
                _controller.Close();
            }
        }
        catch
        {
        }

        _controller = null;
        _core = null;
        _environment = null;

        try
        {
            if (_desktopTarget != null)
            {
                _desktopTarget.Root = null;
                _desktopTarget.Dispose();
            }
        }
        catch
        {
        }
        _desktopTarget = null;
        _rootVisual?.Dispose();
        _rootVisual = null;
        _webViewVisual?.Dispose();
        _webViewVisual = null;
        _compositor?.Dispose();
        _compositor = null;

        if (_childHwnd != IntPtr.Zero)
        {
            DestroyWindow(_childHwnd);
            _childHwnd = IntPtr.Zero;
        }

        if (ReferenceEquals(_activeHost, this))
        {
            _activeHost = null;
        }

        if (_dispatcherQueueController != IntPtr.Zero)
        {
            try
            {
                Marshal.Release(_dispatcherQueueController);
            }
            catch
            {
            }
            _dispatcherQueueController = IntPtr.Zero;
        }
    }
}
