using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using LingoDock.Interop;
using LingoDock.Models;
using LingoDock.Services;
using LingoDock.ViewModels;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace LingoDock;

public partial class MainWindow : Window
{
    private const double ShellMargin = 14;
    private const double PeekWidth = 11;
    private const double SnapThreshold = 30;
    private const string AppDisplayName = "LingoDock 悬浮词典";

    private enum DockSide
    {
        None,
        Left,
        Right
    }

    private readonly StartupOptions _startupOptions;
    private readonly StateService _stateService;
    private readonly MainViewModel _viewModel;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _memoryTrimTimer;

    private HwndSource? _windowSource;
    private Forms.NotifyIcon? _trayIcon;
    private Forms.ToolStripMenuItem? _toggleMenuItem;
    private Forms.ToolStripMenuItem? _pinMenuItem;
    private Forms.ToolStripMenuItem? _autoHideMenuItem;
    private Forms.ToolStripMenuItem? _lowMemoryMenuItem;
    private Forms.ToolStripMenuItem? _leftDockMenuItem;
    private Forms.ToolStripMenuItem? _rightDockMenuItem;
    private Forms.ToolStripMenuItem? _startupMenuItem;

    private DockSide _dockSide = DockSide.None;
    private bool _isHidden;
    private bool _isPinnedOpen;
    private bool _isAnimating;
    private bool _isExiting;
    private bool _hasLoaded;
    private bool _isTrayMenuOpen;
    private bool _startHiddenAtLaunch;
    private int _animationToken;
    private DateTime _lastKeyboardActivity = DateTime.Now;

    public MainWindow(StartupOptions startupOptions)
    {
        InitializeComponent();

        _startupOptions = startupOptions;
        _startHiddenAtLaunch = startupOptions.StartHidden;
        _stateService = StateService.Load();
        _viewModel = new MainViewModel(_stateService);
        DataContext = _viewModel;

        _isPinnedOpen = _stateService.State.Settings.PinnedOpen;

        _autoHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(900)
        };
        _autoHideTimer.Tick += AutoHideTimer_Tick;

        _memoryTrimTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(12)
        };
        _memoryTrimTimer.Tick += MemoryTrimTimer_Tick;

        SourceInitialized += Window_SourceInitialized;
        PreviewMouseDown += Window_PreviewMouseDown;
    }

    private bool ShouldAutoHide =>
        _hasLoaded
        && _stateService.State.Settings.AutoHide
        && !_startupOptions.DisableAutoHide
        && !_isPinnedOpen
        && !_isTrayMenuOpen;

    private void Window_SourceInitialized(object? sender, EventArgs e)
    {
        var handle = new WindowInteropHelper(this).Handle;
        _windowSource = HwndSource.FromHwnd(handle);
        _windowSource?.AddHook(WindowProc);

        RegisterGlobalHotkeys(handle);
        PositionAtStartup();

        if (_startupOptions.StartHidden)
        {
            _isHidden = true;
            UpdateEdgeGrips();
            SetLeftImmediately(HiddenLeft(GetWorkArea(), _dockSide));
        }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        _hasLoaded = true;
        UpdatePinVisual();
        CreateTrayIcon();
        if (_isHidden)
        {
            ScheduleMemoryTrim();
        }

        if (!string.IsNullOrWhiteSpace(_startupOptions.InitialSearch))
        {
            _viewModel.Query = _startupOptions.InitialSearch;
            Dispatcher.BeginInvoke(async () =>
            {
                await _viewModel.SearchAsync();
            }, DispatcherPriority.Background);
        }

        if (!_startupOptions.StartHidden)
        {
            Activate();
            Dispatcher.BeginInvoke(() =>
            {
                QueryBox.Focus();
                QueryBox.SelectAll();
            }, DispatcherPriority.ApplicationIdle);

            ScheduleAutoHide(2200);
        }

        if (!_stateService.State.Settings.HasLaunchedBefore && _trayIcon is not null)
        {
            _trayIcon.ShowBalloonTip(
                3200,
                AppDisplayName,
                "已停靠在屏幕边缘。鼠标移入边缘即可展开，" + "Ctrl" + "+" + "Alt" + "+" + "E" + " 随时呼出。",
                Forms.ToolTipIcon.Info);
            _stateService.State.Settings.HasLaunchedBefore = true;
            _stateService.SaveSettings();
        }
    }

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_isExiting)
        {
            e.Cancel = true;
            HideToEdge();
            return;
        }

        _autoHideTimer.Stop();
        _memoryTrimTimer.Stop();
        _viewModel.Dispose();
        _trayIcon?.Dispose();
        _trayIcon = null;
    }

    private void Window_MouseEnter(object sender, MouseEventArgs e)
    {
        _autoHideTimer.Stop();
        CancelMemoryTrim();
        if (_isHidden)
        {
            _startHiddenAtLaunch = false;
            ShowFromEdge(activate: false);
        }
        else
        {
            ScheduleAutoHide(1600);
        }
    }

    private void Window_MouseLeave(object sender, MouseEventArgs e)
    {
        if (ShouldAutoHide && !_isHidden)
        {
            ScheduleAutoHide(1000);
        }
    }

    private void Window_Activated(object? sender, EventArgs e)
    {
        CancelMemoryTrim();
        _lastKeyboardActivity = DateTime.Now;
        _autoHideTimer.Stop();
        if (_isHidden)
        {
            if (!_startHiddenAtLaunch)
            {
                ShowFromEdge(activate: false);
            }
        }
        else if (_hasLoaded)
        {
            ScheduleAutoHide(2200);
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (ShouldAutoHide && !_isHidden && !_isTrayMenuOpen)
        {
            ScheduleAutoHide(600);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        _lastKeyboardActivity = DateTime.Now;

        if (e.Key == Key.Escape)
        {
            if (_viewModel.HasSuggestions)
            {
                _viewModel.CloseSuggestions();
            }
            else if (!string.IsNullOrWhiteSpace(_viewModel.Query))
            {
                _viewModel.ClearQueryCommand.Execute(null);
            }
            else if (_dockSide != DockSide.None)
            {
                HideToEdge();
            }

            e.Handled = true;
        }
    }

    private void Window_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _lastKeyboardActivity = DateTime.Now;
        var source = e.OriginalSource as DependencyObject;
        if (_viewModel.HasSuggestions
            && !IsDescendantOfElement(source, SuggestionsPanel)
            && !IsDescendantOfElement(source, SearchShell))
        {
            _viewModel.CloseSuggestions();
        }
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (IsDescendantOf<Button>(e.OriginalSource as DependencyObject))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            TogglePin();
            return;
        }

        try
        {
            DragMove();
        }
        catch
        {
            return;
        }

        HandleDragEnded();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        TogglePin();
    }

    private void DockButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isHidden)
        {
            ShowFromEdge(activate: true);
            return;
        }

        if (_dockSide != DockSide.None)
        {
            HideToEdge();
            return;
        }

        DockTo(DockSide.Right, animate: true);
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        HideToEdge();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        HideToEdge();
    }

    private void QueryBox_KeyDown(object sender, KeyEventArgs e)
    {
        _lastKeyboardActivity = DateTime.Now;
        if (e.Key == Key.Enter)
        {
            if (_viewModel.SearchCommand.CanExecute(null))
            {
                _viewModel.SearchCommand.Execute(null);
            }

            e.Handled = true;
        }
    }

    private void QueryBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        _lastKeyboardActivity = DateTime.Now;
    }

    private void TogglePin()
    {
        _isPinnedOpen = !_isPinnedOpen;
        _stateService.State.Settings.PinnedOpen = _isPinnedOpen;
        _stateService.SaveSettings();
        UpdatePinVisual();

        if (_isPinnedOpen)
        {
            _autoHideTimer.Stop();
        }
        else
        {
            ScheduleAutoHide(1000);
        }
    }

    private void UpdatePinVisual()
    {
        PinGlyph.Foreground = (Brush)FindResource(_isPinnedOpen ? "AccentBrush" : "TextMutedBrush");
        PinButton.Background = _isPinnedOpen
            ? (Brush)FindResource("AccentSoftBrush")
            : Brushes.Transparent;
        PinButton.ToolTip = _isPinnedOpen
            ? "已保持展开，点击恢复自动隐藏"
            : "保持展开（不自动隐藏）";
    }

    private void ScheduleAutoHide(int delayMilliseconds)
    {
        if (!ShouldAutoHide || _dockSide == DockSide.None || _isHidden)
        {
            return;
        }

        _autoHideTimer.Stop();
        _autoHideTimer.Interval = TimeSpan.FromMilliseconds(delayMilliseconds);
        _autoHideTimer.Start();
    }

    private void AutoHideTimer_Tick(object? sender, EventArgs e)
    {
        _autoHideTimer.Stop();

        if (!ShouldAutoHide || _dockSide == DockSide.None || _isHidden || _isAnimating)
        {
            return;
        }

        if (IsCursorInsideWindow() || _viewModel.HasSuggestions || _viewModel.IsLoading)
        {
            ScheduleAutoHide(1000);
            return;
        }

        if (IsKeyboardFocusWithin
            && DateTime.Now - _lastKeyboardActivity < TimeSpan.FromSeconds(7))
        {
            ScheduleAutoHide(1200);
            return;
        }

        HideToEdge();
    }

    private bool IsCursorInsideWindow()
    {
        try
        {
            var cursor = Forms.Cursor.Position;
            var point = PointFromScreen(new Point(cursor.X, cursor.Y));
            return point.X >= 0
                   && point.Y >= 0
                   && point.X < ActualWidth
                   && point.Y < ActualHeight;
        }
        catch
        {
            return IsMouseOver;
        }
    }

    private void HideToEdge()
    {
        if (_dockSide == DockSide.None)
        {
            DockTo(DetermineNearestSide(), animate: false);
        }

        if (_dockSide == DockSide.None || _isHidden)
        {
            return;
        }

        _autoHideTimer.Stop();
        _isHidden = true;
        UpdateEdgeGrips();
        AnimateLeft(HiddenLeft(GetWorkArea(), _dockSide), 190);
        ScheduleMemoryTrim();
    }

    private void ShowFromEdge(bool activate)
    {
        CancelMemoryTrim();
        _startHiddenAtLaunch = false;
        if (!IsVisible)
        {
            Show();
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        if (_dockSide != DockSide.None && _isHidden)
        {
            _isHidden = false;
            UpdateEdgeGrips();
            AnimateLeft(DockedLeft(GetWorkArea(), _dockSide), 180);
        }

        if (activate)
        {
            Activate();
            var handle = new WindowInteropHelper(this).Handle;
            if (handle != IntPtr.Zero)
            {
                NativeMethods.SetForegroundWindow(handle);
            }

            Dispatcher.BeginInvoke(() =>
            {
                QueryBox.Focus();
                QueryBox.SelectAll();
            }, DispatcherPriority.ApplicationIdle);
        }

        if (_trayIcon is not null)
        {
            _trayIcon.Text = AppDisplayName;
        }

        ScheduleAutoHide(1800);
    }

    private void ScheduleMemoryTrim()
    {
        _memoryTrimTimer.Stop();
        if (!_stateService.State.Settings.LowMemoryMode || !_isHidden)
        {
            return;
        }

        _memoryTrimTimer.Start();
    }

    private void CancelMemoryTrim()
    {
        _memoryTrimTimer.Stop();
    }

    private void MemoryTrimTimer_Tick(object? sender, EventArgs e)
    {
        _memoryTrimTimer.Stop();
        if (!_stateService.State.Settings.LowMemoryMode || !_isHidden || _isTrayMenuOpen)
        {
            return;
        }

        _viewModel.PrepareForIdle();
        var workingSet = MemoryOptimizer.TrimWorkingSet();
        if (_trayIcon is not null)
        {
            var workingSetMb = Math.Max(1, workingSet / (1024 * 1024));
            _trayIcon.Text = $"{AppDisplayName} · 驻留 {workingSetMb} MB";
        }
    }

    private void ShowAndFocus()
    {
        if (_isHidden || !IsVisible)
        {
            ShowFromEdge(activate: true);
        }
        else
        {
            Activate();
            QueryBox.Focus();
            QueryBox.SelectAll();
        }
    }

    private void ToggleFromHotkey()
    {
        if (_isHidden)
        {
            ShowFromEdge(activate: true);
            return;
        }

        if (IsVisible && IsActive)
        {
            HideToEdge();
        }
        else
        {
            ShowFromEdge(activate: true);
        }
    }

    private void HandleDragEnded()
    {
        if (_dockSide != DockSide.None && _isHidden)
        {
            _isHidden = false;
        }

        var workArea = GetWorkArea();
        var shellLeft = Left + ShellMargin;
        var shellRight = Left + Width - ShellMargin;
        var leftDistance = shellLeft - workArea.Left;
        var rightDistance = workArea.Right - shellRight;

        if (leftDistance <= SnapThreshold)
        {
            DockTo(DockSide.Left, animate: true);
            return;
        }

        if (rightDistance <= SnapThreshold)
        {
            DockTo(DockSide.Right, animate: true);
            return;
        }

        _dockSide = DockSide.None;
        _isHidden = false;
        _stateService.State.Settings.DockSide = "None";
        _stateService.SaveSettings();
        UpdateEdgeGrips();

        Top = Math.Clamp(Top, workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8));
        Left = Math.Clamp(
            Left,
            workArea.Left - ShellMargin,
            Math.Max(workArea.Left - ShellMargin, workArea.Right - Width + ShellMargin));
        _autoHideTimer.Stop();
    }

    private void DockTo(DockSide side, bool animate)
    {
        if (side == DockSide.None)
        {
            return;
        }

        _dockSide = side;
        _isHidden = false;
        _stateService.State.Settings.DockSide = side.ToString();
        _stateService.SaveSettings();

        var workArea = GetWorkArea();
        Top = Math.Clamp(Top, workArea.Top + 8, Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8));
        UpdateEdgeGrips();

        if (animate)
        {
            AnimateLeft(DockedLeft(workArea, side), 170);
        }
        else
        {
            SetLeftImmediately(DockedLeft(workArea, side));
        }

        ScheduleAutoHide(1500);
    }

    private void PositionAtStartup()
    {
        var workArea = GetWorkArea();
        var savedSide = _stateService.State.Settings.DockSide;
        _dockSide = savedSide switch
        {
            "Left" => DockSide.Left,
            "Right" => DockSide.Right,
            _ => DockSide.None
        };

        if (_dockSide == DockSide.None && !_startupOptions.StartHidden)
        {
            Left = workArea.Right - Width - 26;
        }
        else
        {
            if (_dockSide == DockSide.None)
            {
                _dockSide = DockSide.Right;
            }

            Left = DockedLeft(workArea, _dockSide);
        }

        Top = workArea.Top + Math.Max(8, (workArea.Height - Height) / 2);
        UpdateEdgeGrips();
    }

    private Rect GetWorkArea()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var screen = handle != IntPtr.Zero
                ? Forms.Screen.FromHandle(handle)
                : Forms.Screen.PrimaryScreen;

            if (screen is null)
            {
                return SystemParameters.WorkArea;
            }

            var source = PresentationSource.FromVisual(this);
            var transform = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
            var topLeft = transform.Transform(new Point(screen.WorkingArea.Left, screen.WorkingArea.Top));
            var bottomRight = transform.Transform(new Point(screen.WorkingArea.Right, screen.WorkingArea.Bottom));
            return new Rect(topLeft, bottomRight);
        }
        catch
        {
            return SystemParameters.WorkArea;
        }
    }

    private double DockedLeft(Rect workArea, DockSide side) =>
        side == DockSide.Left
            ? workArea.Left - ShellMargin
            : workArea.Right - Width + ShellMargin;

    private double HiddenLeft(Rect workArea, DockSide side) =>
        side == DockSide.Left
            ? workArea.Left - Width + ShellMargin + PeekWidth
            : workArea.Right - PeekWidth - ShellMargin;

    private void UpdateEdgeGrips()
    {
        RightEdgeGrip.Visibility = Visibility.Collapsed;
        LeftEdgeGrip.Visibility = Visibility.Collapsed;

        if (_dockSide == DockSide.Right)
        {
            if (_isHidden)
            {
                LeftEdgeGrip.Visibility = Visibility.Visible;
            }
            else
            {
                RightEdgeGrip.Visibility = Visibility.Visible;
            }
        }
        else if (_dockSide == DockSide.Left)
        {
            if (_isHidden)
            {
                RightEdgeGrip.Visibility = Visibility.Visible;
            }
            else
            {
                LeftEdgeGrip.Visibility = Visibility.Visible;
            }
        }
    }

    private void AnimateLeft(double target, int durationMilliseconds)
    {
        var token = ++_animationToken;
        _isAnimating = true;
        var animation = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(durationMilliseconds),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };

        animation.Completed += (_, _) =>
        {
            if (token != _animationToken)
            {
                return;
            }

            BeginAnimation(LeftProperty, null);
            Left = target;
            _isAnimating = false;
        };

        BeginAnimation(LeftProperty, animation);
    }

    private void SetLeftImmediately(double value)
    {
        _animationToken++;
        BeginAnimation(LeftProperty, null);
        Left = value;
        _isAnimating = false;
    }

    private DockSide DetermineNearestSide()
    {
        var workArea = GetWorkArea();
        var center = Left + Width / 2;
        return center < workArea.Left + workArea.Width / 2 ? DockSide.Left : DockSide.Right;
    }

    private void RegisterGlobalHotkeys(IntPtr handle)
    {
        const uint modifiers = NativeMethods.ModControl | NativeMethods.ModAlt | NativeMethods.ModNoRepeat;
        NativeMethods.RegisterHotKey(handle, NativeMethods.HotkeyToggle, modifiers, 0x45); // Ctrl + Alt + E
        NativeMethods.RegisterHotKey(handle, NativeMethods.HotkeySearch, modifiers, 0x44); // Ctrl + Alt + D
    }

    private IntPtr WindowProc(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == NativeMethods.WmHotkey)
        {
            switch (wParam.ToInt32())
            {
                case NativeMethods.HotkeyToggle:
                    ToggleFromHotkey();
                    handled = true;
                    break;
                case NativeMethods.HotkeySearch:
                    ShowAndFocus();
                    handled = true;
                    break;
            }
        }
        else if (message == NativeMethods.ShowWindowMessage)
        {
            Dispatcher.BeginInvoke(ShowAndFocus);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void CreateTrayIcon()
    {
        try
        {
            var iconStream = Application.GetResourceStream(
                new Uri("pack://application:,,,/Assets/AppIcon.ico"))?.Stream;
            if (iconStream is null)
            {
                return;
            }

            var contextMenu = new Forms.ContextMenuStrip
            {
                ShowImageMargin = false,
                Font = new Drawing.Font("Microsoft YaHei UI", 9F)
            };
            contextMenu.Opening += (_, _) =>
            {
                _isTrayMenuOpen = true;
                CancelMemoryTrim();
                UpdateTrayChecks();
            };
            contextMenu.Closed += (_, _) =>
            {
                _isTrayMenuOpen = false;
                ScheduleAutoHide(800);
                ScheduleMemoryTrim();
            };

            _toggleMenuItem = new Forms.ToolStripMenuItem("显示 / 隐藏", null, (_, _) =>
            {
                if (_isHidden || !IsVisible || !IsActive)
                {
                    ShowFromEdge(activate: true);
                }
                else
                {
                    HideToEdge();
                }
            });
            _pinMenuItem = new Forms.ToolStripMenuItem("保持展开", null, (_, _) => TogglePin());
            _autoHideMenuItem = new Forms.ToolStripMenuItem("自动隐藏", null, (_, _) =>
            {
                var settings = _stateService.State.Settings;
                settings.AutoHide = !settings.AutoHide;
                _stateService.SaveSettings();
                if (!settings.AutoHide)
                {
                    _autoHideTimer.Stop();
                }
                else
                {
                    ScheduleAutoHide(900);
                }

                UpdateTrayChecks();
            });
            _lowMemoryMenuItem = new Forms.ToolStripMenuItem("低内存后台驻留", null, (_, _) =>
            {
                var settings = _stateService.State.Settings;
                settings.LowMemoryMode = !settings.LowMemoryMode;
                _stateService.SaveSettings();
                if (settings.LowMemoryMode)
                {
                    ScheduleMemoryTrim();
                }
                else
                {
                    CancelMemoryTrim();
                    if (_trayIcon is not null)
                    {
                        _trayIcon.Text = AppDisplayName;
                    }
                }

                UpdateTrayChecks();
            });

            var dockMenu = new Forms.ToolStripMenuItem("停靠到");
            _leftDockMenuItem = new Forms.ToolStripMenuItem("屏幕左侧", null, (_, _) =>
            {
                DockTo(DockSide.Left, animate: true);
                ShowFromEdge(activate: true);
            });
            _rightDockMenuItem = new Forms.ToolStripMenuItem("屏幕右侧", null, (_, _) =>
            {
                DockTo(DockSide.Right, animate: true);
                ShowFromEdge(activate: true);
            });
            dockMenu.DropDownItems.Add(_leftDockMenuItem);
            dockMenu.DropDownItems.Add(_rightDockMenuItem);

            _startupMenuItem = new Forms.ToolStripMenuItem("开机自动启动", null, (_, _) =>
            {
                var enabled = !StartupService.IsEnabled();
                if (StartupService.SetEnabled(enabled))
                {
                    _stateService.State.Settings.StartWithWindows = enabled;
                    _stateService.SaveSettings();
                    UpdateTrayChecks();
                }
                else
                {
                    _trayIcon?.ShowBalloonTip(
                        2000,
                        AppDisplayName,
                        "无法修改开机启动项，请检查系统权限。",
                        Forms.ToolTipIcon.Warning);
                }
            });

            var exitMenuItem = new Forms.ToolStripMenuItem("退出 LingoDock", null, (_, _) => ExitApplication());

            contextMenu.Items.Add(_toggleMenuItem);
            contextMenu.Items.Add(_pinMenuItem);
            contextMenu.Items.Add(new Forms.ToolStripSeparator());
            contextMenu.Items.Add(_autoHideMenuItem);
            contextMenu.Items.Add(_lowMemoryMenuItem);
            contextMenu.Items.Add(dockMenu);
            contextMenu.Items.Add(_startupMenuItem);
            contextMenu.Items.Add(new Forms.ToolStripSeparator());
            contextMenu.Items.Add(exitMenuItem);

            _trayIcon = new Forms.NotifyIcon
            {
                Text = AppDisplayName,
                Icon = new Drawing.Icon(iconStream),
                Visible = true,
                ContextMenuStrip = contextMenu
            };
            _trayIcon.DoubleClick += (_, _) => ShowFromEdge(activate: true);

            UpdateTrayChecks();
        }
        catch
        {
            // The tray is a convenience. Hotkeys and the edge handle remain usable.
        }
    }

    private void UpdateTrayChecks()
    {
        if (_toggleMenuItem is not null)
        {
            _toggleMenuItem.Text = _isHidden ? "展开 LingoDock" : "隐藏到侧边";
        }

        if (_pinMenuItem is not null)
        {
            _pinMenuItem.Checked = _isPinnedOpen;
        }

        if (_autoHideMenuItem is not null)
        {
            _autoHideMenuItem.Checked = _stateService.State.Settings.AutoHide;
        }

        if (_lowMemoryMenuItem is not null)
        {
            _lowMemoryMenuItem.Checked = _stateService.State.Settings.LowMemoryMode;
        }

        if (_leftDockMenuItem is not null)
        {
            _leftDockMenuItem.Checked = _dockSide == DockSide.Left;
        }

        if (_rightDockMenuItem is not null)
        {
            _rightDockMenuItem.Checked = _dockSide == DockSide.Right;
        }

        if (_startupMenuItem is not null)
        {
            _startupMenuItem.Checked = StartupService.IsEnabled();
        }
    }

    private void ExitApplication()
    {
        _isExiting = true;
        _stateService.SaveSettings();
        _autoHideTimer.Stop();
        _memoryTrimTimer.Stop();
        UnregisterGlobalHotkeys();
        _trayIcon?.Dispose();
        _trayIcon = null;
        Close();
        Application.Current.Shutdown();
    }

    private void UnregisterGlobalHotkeys()
    {
        if (_windowSource is null)
        {
            return;
        }

        var handle = _windowSource.Handle;
        NativeMethods.UnregisterHotKey(handle, NativeMethods.HotkeyToggle);
        NativeMethods.UnregisterHotKey(handle, NativeMethods.HotkeySearch);
        _windowSource.RemoveHook(WindowProc);
        _windowSource = null;
    }

    private static bool IsDescendantOf<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T)
            {
                return true;
            }

            element = GetParent(element);
        }

        return false;
    }

    private static bool IsDescendantOfElement(DependencyObject? element, DependencyObject ancestor)
    {
        while (element is not null)
        {
            if (ReferenceEquals(element, ancestor))
            {
                return true;
            }

            element = GetParent(element);
        }

        return false;
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        if (element is Visual)
        {
            return VisualTreeHelper.GetParent(element);
        }

        if (element is FrameworkContentElement contentElement)
        {
            return contentElement.Parent;
        }

        return LogicalTreeHelper.GetParent(element);
    }
}
