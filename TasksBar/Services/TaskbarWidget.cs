using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TasksBar.Services
{
    /// <summary>
    /// Shows TasksBar inside the Windows taskbar, next to the system tray: the next task and how many are
    /// left. Clicking it opens the flyout, right-clicking shows the tray menu. With the taskbar shown on
    /// several monitors, every one of them gets its own copy.
    ///
    /// Each widget is a small window made a child of a taskbar (Shell_TrayWnd, or Shell_SecondaryTrayWnd on
    /// other monitors). They run on their own UI thread: a child window shares input with its parent, so if
    /// they lived on the app's main thread, a busy moment there (syncing, a garbage collection) would briefly
    /// freeze the whole taskbar.
    /// </summary>
    public static class TaskbarWidget
    {
        private static Thread? _thread;
        private static Dispatcher? _widgetDispatcher;
        private static Dispatcher? _appDispatcher;
        private static readonly List<WidgetWindow> _windows = new List<WidgetWindow>(); // Widget thread only
        private static DispatcherTimer? _scanTimer;
        private static string _title = "TasksBar", _subtitle = "", _compact = "";

        /// <summary>Raised on the app's main thread.</summary>
        public static event Action? Clicked;
        /// <summary>Raised on the app's main thread.</summary>
        public static event Action? RightClicked;

        // Read from the app's thread, written on the widget thread
        private static volatile WidgetWindow? _primary, _clicked;
        private static long _clickedAt;

        /// <summary>
        /// Where the widget the flyout should open above is on screen, in physical pixels: the one just
        /// clicked, otherwise the one on the main monitor. Null when none is showing.
        /// </summary>
        public static Int32Rect? ScreenBounds
        {
            get
            {
                var clicked = _clicked;
                if (clicked != null && Environment.TickCount64 - Interlocked.Read(ref _clickedAt) < 3000 && clicked.ScreenBounds is Int32Rect bounds)
                    return bounds;
                return _primary?.ScreenBounds;
            }
        }

        /// <summary>Shows or removes the widget to match the setting.</summary>
        public static void Apply()
        {
            if (AppConfig.Settings.ShowInTaskbar) Start();
            else Stop();
        }

        /// <summary>
        /// What the widget shows. <paramref name="compact"/> is the short version (e.g. the number of tasks
        /// left) used on a taskbar too full for the whole thing. Can be called from any thread.
        /// </summary>
        public static void SetContent(string title, string subtitle, string compact)
        {
            _title = title;
            _subtitle = subtitle;
            _compact = compact;
            _widgetDispatcher?.BeginInvoke(() =>
            {
                foreach (var window in _windows) window.SetContent(_title, _subtitle, _compact);
            });
        }

        private static void Start()
        {
            if (_thread != null) return;
            _appDispatcher = Application.Current.Dispatcher;

            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                var dispatcher = _widgetDispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();

                // Taskbars come and go (monitors plugged in, Explorer restarting): keep one widget on each
                _scanTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(3) };
                _scanTimer.Tick += (s, e) => SyncWithTaskbars(dispatcher);
                _scanTimer.Start();
                dispatcher.BeginInvoke(() => SyncWithTaskbars(dispatcher));
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "TasksBar taskbar widget"
            };
            _thread.SetApartmentState(ApartmentState.STA);
            _thread.Start();
            ready.Wait();
        }

        private static void Stop()
        {
            var dispatcher = _widgetDispatcher;
            _primary = null;
            _clicked = null;
            _thread = null;
            _widgetDispatcher = null;
            if (dispatcher == null) return;

            dispatcher.BeginInvoke(() =>
            {
                _scanTimer?.Stop();
                _scanTimer = null;
                foreach (var window in _windows.ToList()) window.Remove();
                _windows.Clear();
                dispatcher.InvokeShutdown();
            });
        }

        // Runs on the widget thread: adds a widget to each new taskbar and drops those whose taskbar is gone
        private static void SyncWithTaskbars(Dispatcher dispatcher)
        {
            if (dispatcher != _widgetDispatcher) return; // Stopped meanwhile

            var taskbars = new List<IntPtr>();
            IntPtr main = NativeMethods.FindWindow("Shell_TrayWnd", null);
            if (main != IntPtr.Zero) taskbars.Add(main);
            for (IntPtr other = IntPtr.Zero; (other = NativeMethods.FindWindowEx(IntPtr.Zero, other, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero;)
                taskbars.Add(other);

            foreach (var window in _windows.Where(w => !taskbars.Contains(w.Taskbar)).ToList())
            {
                _windows.Remove(window);
                window.Remove();
            }

            foreach (var taskbar in taskbars.Where(t => _windows.All(w => w.Taskbar != t)))
            {
                var window = new WidgetWindow(taskbar, isPrimary: taskbar == main);
                window.SetContent(_title, _subtitle, _compact);
                window.Clicked += () =>
                {
                    _clicked = window;
                    Interlocked.Exchange(ref _clickedAt, Environment.TickCount64);
                    _appDispatcher?.BeginInvoke(() => Clicked?.Invoke());
                };
                window.RightClicked += () => _appDispatcher?.BeginInvoke(() => RightClicked?.Invoke());

                // Destroyed along with its taskbar (Explorer restarting, a monitor unplugged): the next scan
                // puts a new one on whatever taskbars exist then
                window.Closed += (s, e) =>
                {
                    _windows.Remove(window);
                    if (_primary == window) _primary = null;
                    if (_clicked == window) _clicked = null;
                };

                _windows.Add(window);
                if (window.IsPrimary) _primary = window;
                window.Attach();
            }
        }

        // ------------------------------------------------------------------ the widget window

        private sealed class WidgetWindow : Window
        {
            public event Action? Clicked;
            public event Action? RightClicked;
            public bool IsBeingRemoved { get; private set; }
            public IntPtr Taskbar => _taskbar;
            public bool IsPrimary { get; }

            // Boxed Int32Rect, swapped whole so the app's thread can read it while this thread writes it
            private volatile object? _screenBounds;

            /// <summary>Where it is on screen, in physical pixels, or null when it isn't showing.</summary>
            public Int32Rect? ScreenBounds => _screenBounds as Int32Rect?;

            private readonly Border _chrome;
            private readonly TextBlock _title, _subtitle, _compactText;
            private readonly StackPanel _text;
            private bool _isCompact;
            private double _compactWidth = -1;

            // Where the taskbar's app buttons end (screen pixels), measured off this thread; MinValue = unknown
            private int _buttonsRight = int.MinValue;
            private int _measuring;
            private readonly Ellipse _ring;
            private readonly Path _check;
            private readonly DispatcherTimer _timer;
            private IntPtr _hwnd, _taskbar;
            private bool? _lightTaskbar;
            private bool _hovered;
            private (int X, int Y, int W, int H) _lastBounds;
            private double _contentWidth = -1; // In DIPs; measured again only when the text changes
            private static readonly SolidColorBrush ClickableClear = Frozen(Color.FromArgb(1, 0, 0, 0));
            private static readonly SolidColorBrush LightText = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1A));
            private static readonly SolidColorBrush DarkText = Frozen(Colors.White);
            private static readonly SolidColorBrush LightHover = Frozen(Color.FromArgb(0x14, 0, 0, 0));
            private static readonly SolidColorBrush DarkHover = Frozen(Color.FromArgb(0x18, 0xFF, 0xFF, 0xFF));

            private static SolidColorBrush Frozen(Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }

            public WidgetWindow(IntPtr taskbar, bool isPrimary)
            {
                _taskbar = taskbar;
                IsPrimary = isPrimary;
                WindowStyle = WindowStyle.None;
                ResizeMode = ResizeMode.NoResize;
                ShowInTaskbar = false;
                ShowActivated = false;
                AllowsTransparency = true;
                Background = Brushes.Transparent;
                Width = 1;
                Height = 1;
                Left = -32000; // Off screen until it's placed in the taskbar

                _ring = new Ellipse { Width = 16, Height = 16, StrokeThickness = 1.5 };
                _check = new Path
                {
                    Data = Geometry.Parse("M 4.5,8.3 L 7,10.8 L 11.6,5.6"),
                    StrokeThickness = 1.5,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    StrokeLineJoin = PenLineJoin.Round,
                    Width = 16,
                    Height = 16
                };
                var icon = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
                icon.Children.Add(_ring);
                icon.Children.Add(_check);

                var font = new FontFamily("Segoe UI Variable Text, Segoe UI");
                _title = new TextBlock { FontFamily = font, FontSize = 12, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 };
                _subtitle = new TextBlock { FontFamily = font, FontSize = 11, Opacity = 0.75, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 };
                var text = _text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(_title);
                text.Children.Add(_subtitle);
                _compactText = new TextBlock { FontFamily = font, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };

                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(icon);
                row.Children.Add(text);
                row.Children.Add(_compactText);

                // Like a taskbar button: a rounded highlight on hover
                _chrome = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(10, 0, 12, 0),
                    Margin = new Thickness(0, 4, 0, 4),
                    Background = ClickableClear,
                    Child = row
                };
                Content = _chrome;

                _chrome.MouseEnter += (s, e) => { _hovered = true; ApplyTheme(); };
                _chrome.MouseLeave += (s, e) => { _hovered = false; ApplyTheme(); };
                _chrome.MouseLeftButtonUp += (s, e) => Clicked?.Invoke();
                _chrome.MouseRightButtonUp += (s, e) => { RightClicked?.Invoke(); e.Handled = true; };

                // Follows the taskbar: size, tray width, monitor and theme changes. Kept cheap, since it
                // runs while TasksBar is otherwise idle
                _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(2) };
                _timer.Tick += (s, e) => Place();
                Closed += (s, e) => _timer.Stop();
            }

            public void SetContent(string title, string subtitle, string compact)
            {
                _title.Text = title;
                _subtitle.Text = subtitle;
                _subtitle.Visibility = subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                _compactText.Text = compact;
                _compactText.Margin = compact.Length > 0 ? new Thickness(0) : new Thickness(0, 0, -10, 0);
                ToolTip = _isCompact ? $"{title}\n{subtitle}" : null;
                _contentWidth = _compactWidth = -1;
                Place();
            }

            // Full (task and count) or compact (just the count) look
            private void SetCompact(bool compact)
            {
                if (_isCompact == compact) return;
                _isCompact = compact;
                _text.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
                _compactText.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
                ToolTip = compact ? $"{_title.Text}\n{_subtitle.Text}" : null;
                _lastBounds = default;
            }

            private double MeasureWidth()
            {
                _chrome.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return _chrome.DesiredSize.Width;
            }

            /// <summary>
            /// Finds where the app buttons end, so the widget never covers them. Asks the button strip through
            /// MSAA (the classic taskbar lists its buttons there, not in UI Automation). That waits on Explorer,
            /// so it runs on a worker thread: the widget thread blocked on Explorer while Explorer waits on its
            /// child windows (this one) would freeze the taskbar.
            /// </summary>
            private void MeasureButtonsLater(IntPtr taskList, int barTop, int barBottom)
            {
                if (Interlocked.Exchange(ref _measuring, 1) == 1) return;
                System.Threading.Tasks.Task.Run(() =>
                {
                    try
                    {
                        Volatile.Write(ref _buttonsRight, MeasureButtons(taskList, barTop, barBottom));
                    }
                    catch
                    {
                        Volatile.Write(ref _buttonsRight, int.MinValue); // Couldn't tell: don't limit the widget
                    }
                    finally
                    {
                        Interlocked.Exchange(ref _measuring, 0);
                    }
                });
            }

            private static int MeasureButtons(IntPtr taskList, int barTop, int barBottom)
            {
                var iid = new Guid("618736E0-3C3D-11CF-810C-00AA00389B71"); // IAccessible
                if (NativeMethods.AccessibleObjectFromWindow(taskList, NativeMethods.OBJID_CLIENT, ref iid, out object obj) != 0 ||
                    obj is not Accessibility.IAccessible list) return int.MinValue;

                int count = list.accChildCount;
                if (count <= 0) return int.MinValue;
                var children = new object[count];
                NativeMethods.AccessibleChildren(list, 0, count, children, out int got);

                int right = int.MinValue;
                for (int i = 0; i < got; i++)
                {
                    int left, top, width, height;
                    if (children[i] is int childId) list.accLocation(out left, out top, out width, out height, childId);
                    else if (children[i] is Accessibility.IAccessible child) child.accLocation(out left, out top, out width, out height, 0);
                    else continue;
                    if (width <= 0 || height <= 0) continue;

                    // Buttons wrapped onto a row the taskbar can't show: it's full
                    if (top >= barBottom || top + height <= barTop) return int.MaxValue;
                    right = Math.Max(right, left + width);
                }
                return right;
            }

            private IntPtr _taskList;

            // The classic taskbar's app button strip (Windows 11's own taskbar has none to measure)
            private IntPtr FindTaskList()
            {
                if (_taskList != IntPtr.Zero && NativeMethods.IsWindow(_taskList)) return _taskList;
                IntPtr found = IntPtr.Zero;
                NativeMethods.EnumChildWindows(_taskbar, (child, l) =>
                {
                    var name = new System.Text.StringBuilder(64);
                    NativeMethods.GetClassName(child, name, name.Capacity);
                    if (name.ToString() != "MSTaskListWClass") return true;
                    found = child;
                    return false;
                }, IntPtr.Zero);
                return _taskList = found;
            }

            /// <summary>Makes this a child of the taskbar and places it next to the system tray.</summary>
            public void Attach()
            {
                var helper = new WindowInteropHelper(this);
                helper.EnsureHandle();
                _hwnd = helper.Handle;

                // Drawn without the graphics card: it's tiny, and using the GPU would keep the video driver's
                // memory (tens of MB) loaded all the time instead of only while the flyout is open
                if (HwndSource.FromHwnd(_hwnd)?.CompositionTarget is HwndTarget target) target.RenderMode = RenderMode.SoftwareOnly;

                // A child window lives inside its parent instead of floating as its own window
                int style = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_STYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_STYLE, (style & ~NativeMethods.WS_POPUP) | NativeMethods.WS_CHILD);
                int exStyle = NativeMethods.GetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE);
                NativeMethods.SetWindowLong(_hwnd, NativeMethods.GWL_EXSTYLE, exStyle | NativeMethods.WS_EX_NOACTIVATE | NativeMethods.WS_EX_TOOLWINDOW);
                NativeMethods.SetParent(_hwnd, _taskbar);

                // Apps that read the taskbar's accessibility tree (UI Automation) every second or so would
                // otherwise make WPF build accessibility data for this window each time, pulling tens of MB
                // back into memory. TasksBar stays reachable for screen readers through its tray icon.
                HwndSource.FromHwnd(_hwnd)?.AddHook(IgnoreAccessibilityRequests);

                Show();
                Place();
                _timer.Start();
            }

            private static IntPtr IgnoreAccessibilityRequests(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
            {
                const int WM_GETOBJECT = 0x003D;
                if (msg == WM_GETOBJECT) handled = true;
                return IntPtr.Zero;
            }

            /// <summary>Takes the widget out of the taskbar for good (the setting was switched off).</summary>
            public void Remove()
            {
                IsBeingRemoved = true;
                _screenBounds = null;
                Close();
            }

            private void Place()
            {
                if (_hwnd == IntPtr.Zero) return;

                IntPtr taskbar = _taskbar;
                if (!NativeMethods.IsWindow(taskbar)) return; // Gone: the next scan removes this widget
                if (NativeMethods.GetParent(_hwnd) != taskbar)
                {
                    NativeMethods.SetParent(_hwnd, taskbar);
                    _lastBounds = default;
                }

                ApplyTheme();

                NativeMethods.GetWindowRect(taskbar, out var bar);
                int barWidth = bar.Right - bar.Left, barHeight = bar.Bottom - bar.Top;

                // Only a horizontal taskbar has room for it
                if (barHeight >= barWidth || barHeight <= 0)
                {
                    NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
                    _lastBounds = default;
                    _screenBounds = null;
                    return;
                }

                double scale = NativeMethods.GetDpiForWindow(taskbar) / 96.0;
                if (scale <= 0) scale = 1;

                int height = barHeight;

                // Just left of the system tray (clock, Wi-Fi, notification icons). Windows 11's own taskbars on
                // other monitors have no tray window to measure: leave room for their clock instead.
                int trayLeft = IsPrimary ? bar.Right : bar.Right - (int)(110 * scale);
                IntPtr tray = NativeMethods.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                if (tray != IntPtr.Zero && NativeMethods.GetWindowRect(tray, out var trayRect) && trayRect.Left > bar.Left)
                    trayLeft = trayRect.Left;
                // Room between the last app button and the tray
                IntPtr taskList = FindTaskList();
                if (taskList != IntPtr.Zero) MeasureButtonsLater(taskList, bar.Top, bar.Bottom);
                int buttonsRight = Volatile.Read(ref _buttonsRight);
                int room = buttonsRight == int.MinValue ? int.MaxValue
                         : buttonsRight == int.MaxValue ? 0
                         : trayLeft - Math.Max(buttonsRight, bar.Left) - (int)(12 * scale);

                // Size to the text (in pixels at the taskbar's scale), as tall as the taskbar: the whole thing
                // if it fits, else just the count, else nothing
                if (_contentWidth < 0 || _compactWidth < 0)
                {
                    bool wasCompact = _isCompact;
                    SetCompact(false);
                    _contentWidth = MeasureWidth();
                    SetCompact(true);
                    _compactWidth = MeasureWidth();
                    SetCompact(wasCompact);
                }
                int fullWidth = (int)Math.Ceiling(_contentWidth * scale);
                int compactWidth = (int)Math.Ceiling(_compactWidth * scale);
                if (room < compactWidth)
                {
                    NativeMethods.ShowWindow(_hwnd, NativeMethods.SW_HIDE);
                    _lastBounds = default;
                    _screenBounds = null;
                    return;
                }
                SetCompact(room < fullWidth);
                int width = _isCompact ? compactWidth : fullWidth;

                int x = trayLeft - bar.Left - width - (int)(4 * scale);
                if (x < 0) x = 0;

                // Refreshed every time: the taskbar itself can move (auto-hide, another monitor) without the widget moving within it
                _screenBounds = new Int32Rect(bar.Left + x, bar.Top, width, height);

                var bounds = (x, 0, width, height);
                if (bounds == _lastBounds) return;
                _lastBounds = bounds;

                NativeMethods.SetWindowPos(_hwnd, IntPtr.Zero, x, 0, width, height,
                    NativeMethods.SWP_NOZORDER | NativeMethods.SWP_NOACTIVATE | NativeMethods.SWP_SHOWWINDOW);
            }

            // The taskbar follows Windows' own mode (Settings > Personalization > Colors), not the app's theme
            private void ApplyTheme()
            {
                bool light = IsTaskbarLight();
                if (light != _lightTaskbar)
                {
                    _lightTaskbar = light;
                    var text = light ? LightText : DarkText;
                    _title.Foreground = _subtitle.Foreground = text;
                    _ring.Stroke = _check.Stroke = text;
                }
                // Never fully transparent: Windows only sends clicks to pixels that aren't (alpha 1 looks the same)
                _chrome.Background = !_hovered ? ClickableClear : light ? LightHover : DarkHover;
            }

            private static bool IsTaskbarLight()
            {
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                    return key?.GetValue("SystemUsesLightTheme") is int value && value == 1;
                }
                catch
                {
                    return false;
                }
            }
        }

        // ------------------------------------------------------------------ Win32

        private static class NativeMethods
        {
            public const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
            public const int WS_CHILD = 0x40000000;
            public const int WS_POPUP = unchecked((int)0x80000000);
            public const int WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
            public const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_SHOWWINDOW = 0x0040;
            public const int SW_HIDE = 0;

            [StructLayout(LayoutKind.Sequential)]
            public struct RECT { public int Left, Top, Right, Bottom; }

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr FindWindow(string className, string? windowName);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern IntPtr FindWindowEx(IntPtr parent, IntPtr childAfter, string className, string? windowName);

            [DllImport("user32.dll")]
            public static extern IntPtr SetParent(IntPtr child, IntPtr newParent);

            [DllImport("user32.dll")]
            public static extern IntPtr GetParent(IntPtr hwnd);

            [DllImport("user32.dll")]
            public static extern int GetWindowLong(IntPtr hwnd, int index);

            [DllImport("user32.dll")]
            public static extern int SetWindowLong(IntPtr hwnd, int index, int value);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool ShowWindow(IntPtr hwnd, int command);

            [DllImport("user32.dll")]
            public static extern uint GetDpiForWindow(IntPtr hwnd);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool IsWindow(IntPtr hwnd);

            public const uint OBJID_CLIENT = 0xFFFFFFFC;

            [DllImport("oleacc.dll")]
            public static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint objectId, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object obj);

            [DllImport("oleacc.dll")]
            public static extern int AccessibleChildren(Accessibility.IAccessible container, int start, int count, [Out] object[] children, out int obtained);

            public delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

            [DllImport("user32.dll")]
            [return: MarshalAs(UnmanagedType.Bool)]
            public static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc callback, IntPtr lParam);

            [DllImport("user32.dll", CharSet = CharSet.Unicode)]
            public static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int maxCount);
        }
    }
}
