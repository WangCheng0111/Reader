using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Reader.Services;
using Reader.ViewModels;
using Reader.Views;
using System;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Windows.Foundation;
using Windows.Graphics;
using Windows.UI;
using Rect = Windows.Foundation.Rect;

namespace Reader
{
    public sealed partial class MainWindow : Window
    {
        public MainViewModel ViewModel { get; } = new();

        private readonly Storyboard _borderFocusIn = new();
        private readonly Storyboard _borderFocusOut = new();

        private const double MinSidebarWidth = 180;
        private double _sidebarWidth = 261;
        private Storyboard? _sidebarStoryboard;
        private bool _isResizingSidebar;
        private double _resizeStartPointerX;
        private double _resizeStartWidth;
        private int _overlayPopupVersion;
        private TaskCompletionSource<bool>? _errorDialogCompletion;
        private readonly NoDropOleTarget _noDropOleTarget = new();

        public MainWindow()
        {
            App.MainWindow = this;
            InitializeComponent();
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            rootGrid.DataContext = ViewModel;
            InitializeTitleBarButtonForegrounds();

            _captionButtons = new[] { MinimizeButton, MaximizeButton, CloseButton };

            _appWindow = this.AppWindow;
            _appWindow.SetIcon("Assets/Tiles/GalleryIcon.ico");
            InitializeNonClientInput();
            InitializeWindowSubclass();

            ExtendsContentIntoTitleBar = true;
            _appWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;

            SetupAnimations();

            AppWindow.Changed += AppWindow_Changed;
            Activated += MainWindow_Activated;
            AppTitleBar.SizeChanged += AppTitleBar_SizeChanged;
            AppTitleBar.Loaded += AppTitleBar_Loaded;

            ViewModel.PropertyChanged += (s, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.IsSidebarExpanded))
                {
                    AnimateSidebar();
                }
                else if (e.PropertyName == nameof(MainViewModel.IsSettingsOpen))
                {
                    if (ViewModel.IsSettingsOpen)
                    {
                        OpenOverlayPopup();
                        settingsHost.Show();
                    }
                    else
                    {
                        settingsHost.Hide();
                        CloseOverlayPopupLater();
                    }
                }
                else if (e.PropertyName == nameof(MainViewModel.IsBooksOpen))
                {
                    if (ViewModel.IsBooksOpen)
                    {
                        OpenOverlayPopup();
                        booksHost.Show();
                    }
                    else
                    {
                        booksHost.Hide();
                        CloseOverlayPopupLater();
                    }
                }
                else if (e.PropertyName == nameof(MainViewModel.SelectedChapter))
                {
                    if (ViewModel.IsProgrammaticChapterSelection)
                    {
                        ScrollToSelectedChapter();
                    }
                }
            };

            CenterWindow();

            rootGrid.Loaded += (_, _) =>
            {
                RegisterNoDropTargets();
                settingsHost.DataContext = ViewModel.Settings;
                settingsHost.CloseRequested += (_, _) => ViewModel.CloseSettingsCommand.Execute(null);
                booksHost.CloseRequested += (_, _) => ViewModel.CloseBooksCommand.Execute(null);
                searchBoxBorder.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler(SearchBox_PointerEntered), true);
                searchBoxBorder.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler(SearchBox_PointerExited), true);
                searchBoxBorder.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SearchBox_PointerPressed), true);
                searchBoxBorder.Shadow = new Microsoft.UI.Xaml.Media.ThemeShadow();
                searchBoxBorder.Translation = new Vector3(0, 0, 4);
                rootGrid.SizeChanged += (_, _) =>
                {
                    if (overlayPopup.IsOpen)
                    {
                        overlayPopupHost.Width = rootGrid.ActualWidth;
                        overlayPopupHost.Height = rootGrid.ActualHeight;
                    }
                };

                ScrollToSelectedChapter();
            };

            overlayPopup.Opened += (_, _) => RegisterNoDropTargets();
            Closed += (_, _) => BookLibrary.Instance.Save();
        }

        public async Task ShowImportErrorAsync(Exception error)
        {
            errorMessageText.Text = string.Format(LocalizationService.Instance["Import.Error"], error.Message);
            errorOkButton.Content = LocalizationService.Instance["Common.OK"];
            errorOverlay.Visibility = Visibility.Visible;
            OpenOverlayPopup();

            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _errorDialogCompletion = completion;
            errorOkButton.Focus(FocusState.Programmatic);

            await completion.Task;
            errorOverlay.Visibility = Visibility.Collapsed;
            if (!ViewModel.IsSettingsOpen && !ViewModel.IsBooksOpen)
            {
                CloseOverlayPopupLater();
            }
        }

        private void ErrorOkButton_Click(object sender, RoutedEventArgs e)
        {
            _errorDialogCompletion?.TrySetResult(true);
            _errorDialogCompletion = null;
        }

        private void OpenOverlayPopup()
        {
            ++_overlayPopupVersion;
            overlayPopupHost.Width = rootGrid.ActualWidth;
            overlayPopupHost.Height = rootGrid.ActualHeight;
            overlayPopup.IsOpen = true;
        }

        private void CloseOverlayPopupLater()
        {
            var version = ++_overlayPopupVersion;
            _ = CloseOverlayPopupAsync(version);
        }

        private async Task CloseOverlayPopupAsync(int version)
        {
            await Task.Delay(260);
            if (_overlayPopupVersion != version)
            {
                return;
            }

            DispatcherQueue.TryEnqueue(() =>
            {
                if (_overlayPopupVersion == version &&
                    !ViewModel.IsSettingsOpen &&
                    !ViewModel.IsBooksOpen)
                {
                    overlayPopup.IsOpen = false;
                }
            });
        }

        private void CenterWindow()
        {
            var displayArea = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary);
            var workArea = displayArea.WorkArea;
            var width = (int)(workArea.Width * 0.75);
            var height = (int)(workArea.Height * 0.80);
            var winX = workArea.X + (workArea.Width - width) / 2;
            var winY = workArea.Y + (workArea.Height - height) / 2;
            AppWindow.MoveAndResize(new RectInt32(winX, winY, width, height));
        }

        private void ScrollToSelectedChapter()
        {
            var chapter = ViewModel.SelectedChapter;
            if (chapter == null) return;

            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                if (ViewModel.SelectedChapter != chapter) return;
                chapterList.ScrollIntoView(chapter, ScrollIntoViewAlignment.Leading);
            });
        }

        private void SetupAnimations()
        {
            var borderEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var borderDuration = TimeSpan.FromMilliseconds(200);

            var focusIn = new ColorAnimation
            {
                To = Color.FromArgb(0xFF, 0x70, 0x70, 0x70),
                Duration = borderDuration,
                EasingFunction = borderEase
            };
            Storyboard.SetTarget(focusIn, searchBoxBorder);
            Storyboard.SetTargetProperty(focusIn, "(Border.BorderBrush).(SolidColorBrush.Color)");
            _borderFocusIn.Children.Add(focusIn);

            var focusOut = new ColorAnimation
            {
                To = Color.FromArgb(0x60, 0x90, 0x90, 0x90),
                Duration = borderDuration,
                EasingFunction = borderEase
            };
            Storyboard.SetTarget(focusOut, searchBoxBorder);
            Storyboard.SetTargetProperty(focusOut, "(Border.BorderBrush).(SolidColorBrush.Color)");
            _borderFocusOut.Children.Add(focusOut);
        }

        private void AnimateBackground(Color to, int durationMs)
        {
            var anim = new ColorAnimation
            {
                To = to,
                Duration = TimeSpan.FromMilliseconds(durationMs),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            var sb = new Storyboard();
            sb.Children.Add(anim);
            Storyboard.SetTarget(anim, searchBoxBorder);
            Storyboard.SetTargetProperty(anim, "(Border.Background).(SolidColorBrush.Color)");
            sb.Begin();
        }

        private void AnimateSidebar()
        {
            _sidebarStoryboard?.Stop();
            var storyboard = BuildSidebarStoryboard(ViewModel.IsSidebarExpanded);
            _sidebarStoryboard = storyboard;
            if (ViewModel.IsSidebarExpanded)
            {
                sidebarSeparator.Visibility = Visibility.Visible;
            }
            storyboard.Begin();
        }

        private Storyboard BuildSidebarStoryboard(bool expand)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            var duration = TimeSpan.FromMilliseconds(250);

            var storyboard = new Storyboard();

            var xAnim = new DoubleAnimation
            {
                From = expand ? -_sidebarWidth : 0,
                To = expand ? 0 : -_sidebarWidth,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(xAnim, sidebarTransform);
            Storyboard.SetTargetProperty(xAnim, "X");
            storyboard.Children.Add(xAnim);

            var opacityAnim = new DoubleAnimation
            {
                From = expand ? 0 : 1,
                To = expand ? 1 : 0,
                Duration = duration,
                EasingFunction = ease
            };
            Storyboard.SetTarget(opacityAnim, sidebarContent);
            Storyboard.SetTargetProperty(opacityAnim, "Opacity");
            storyboard.Children.Add(opacityAnim);

            var widthAnim = new DoubleAnimation
            {
                From = expand ? 0 : _sidebarWidth,
                To = expand ? _sidebarWidth : 0,
                Duration = duration,
                EasingFunction = ease,
                EnableDependentAnimation = true
            };
            Storyboard.SetTarget(widthAnim, contentSpacer);
            Storyboard.SetTargetProperty(widthAnim, "Width");
            storyboard.Children.Add(widthAnim);

            if (!expand)
            {
                storyboard.Completed += (_, _) =>
                {
                    if (!ViewModel.IsSidebarExpanded)
                    {
                        sidebarSeparator.Visibility = Visibility.Collapsed;
                    }
                };
            }

            return storyboard;
        }

        private double MaxSidebarWidth => rootGrid.ActualWidth * 0.5;

        private void SidebarResizeHandle_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (!ViewModel.IsSidebarExpanded) return;

            _sidebarStoryboard?.Stop();
            sidebarTransform.X = 0;
            sidebarContent.Opacity = 1;
            contentSpacer.Width = _sidebarWidth;
            sidebarSeparator.Visibility = Visibility.Visible;

            _isResizingSidebar = true;
            _resizeStartPointerX = e.GetCurrentPoint(rootGrid).Position.X;
            _resizeStartWidth = _sidebarWidth;
            sidebarResizeHandle.CapturePointer(e.Pointer);
            e.Handled = true;
        }

        private void SidebarResizeHandle_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (!_isResizingSidebar) return;

            var currentX = e.GetCurrentPoint(rootGrid).Position.X;
            var newWidth = Math.Clamp(_resizeStartWidth + (currentX - _resizeStartPointerX), MinSidebarWidth, MaxSidebarWidth);
            if (Math.Abs(newWidth - _sidebarWidth) < 0.5) return;

            _sidebarWidth = newWidth;
            sidebarContainer.Width = newWidth;
            contentSpacer.Width = newWidth;
            sidebarTransform.X = 0;
        }

        private void SidebarResizeHandle_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            if (!_isResizingSidebar) return;
            _isResizingSidebar = false;
            sidebarResizeHandle.ReleasePointerCapture(e.Pointer);
        }

        private void SidebarResizeHandle_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (!_isResizingSidebar) return;
            _isResizingSidebar = false;
            sidebarResizeHandle.ReleasePointerCapture(e.Pointer);
        }

        private void SearchBox_GotFocus(object sender, RoutedEventArgs e)
        {
            _borderFocusOut.Stop();
            _borderFocusIn.Begin();
        }

        private void SearchBox_LostFocus(object sender, RoutedEventArgs e)
        {
            _borderFocusOut.Begin();
        }

        private void SearchBox_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            var color = searchBox.FocusState != FocusState.Unfocused
                ? Color.FromArgb(0xFF, 0xFB, 0xFB, 0xFA)
                : Color.FromArgb(0xFF, 0xF4, 0xF4, 0xF4);
            AnimateBackground(color, 150);
        }

        private void SearchBox_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            AnimateBackground(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 150);
        }

        private void SearchBox_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            AnimateBackground(Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 80);
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr FindWindowEx(IntPtr parent, IntPtr after, string className, string? windowTitle);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        private void RegisterNoDropTargets()
        {
            var mainHwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
            OleDropTarget.Register(FindWindowEx(mainHwnd, IntPtr.Zero, "Microsoft.UI.Content.DesktopChildSiteBridge", null), _noDropOleTarget);

            var processId = (uint)Environment.ProcessId;
            IntPtr popup = IntPtr.Zero;
            while ((popup = FindWindowEx(IntPtr.Zero, popup, "Microsoft.UI.Content.PopupWindowSiteBridge", null)) != IntPtr.Zero)
            {
                GetWindowThreadProcessId(popup, out var pid);
                if (pid == processId)
                {
                    OleDropTarget.Register(popup, _noDropOleTarget);
                }
            }
        }

        private void AppWindow_Changed(AppWindow sender, AppWindowChangedEventArgs args)
        {
            if (args.DidPresenterChange)
            {
                switch (sender.Presenter.Kind)
                {
                    case AppWindowPresenterKind.CompactOverlay:
                        AppTitleBar.Visibility = Visibility.Collapsed;
                        sender.TitleBar.ResetToDefault();
                        break;

                    case AppWindowPresenterKind.FullScreen:
                        AppTitleBar.Visibility = Visibility.Collapsed;
                        sender.TitleBar.ExtendsContentIntoTitleBar = true;
                        break;

                    case AppWindowPresenterKind.Overlapped:
                        AppTitleBar.Visibility = Visibility.Visible;
                        sender.TitleBar.ExtendsContentIntoTitleBar = true;
                        break;

                    default:
                        sender.TitleBar.ResetToDefault();
                        break;
                }
            }
        }
    }
}
