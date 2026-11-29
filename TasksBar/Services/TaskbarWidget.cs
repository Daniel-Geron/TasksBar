using System;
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
    /// left. Clicking it opens the flyout, right-clicking shows the tray menu.
    ///
    /// The widget is a small window made a child of the taskbar (Shell_TrayWnd). It runs on its own UI
    /// thread: a child window shares input with its parent, so if it lived on the app's main thread, a busy
    /// moment there (syncing, a garbage collection) would briefly freeze the whole taskbar.
    /// </summary>
    public static class TaskbarWidget
    {
        private static Thread? _thread;
        private static Dispatcher? _widgetDispatcher;
        private static Dispatcher? _appDispatcher;
        private static WidgetWindow? _window;
        private static string _title = "TasksBar", _subtitle = "";

        /// <summary>Raised on the app's main thread.</summary>
        public static event Action? Clicked;
        /// <summary>Raised on the app's main thread.</summary>
        public static event Action? RightClicked;

        /// <summary>Shows or removes the widget to match the setting.</summary>
        public static void Apply()
        {
            if (AppConfig.Settings.ShowInTaskbar) Start();
            else Stop();
        }

        /// <summary>What the widget shows. Can be called from any thread.</summary>
        public static void SetContent(string title, string subtitle)
        {
            _title = title;
            _subtitle = subtitle;
            _widgetDispatcher?.BeginInvoke(() => _window?.SetContent(_title, _subtitle));
        }

        private static void Start()
        {
            if (_thread != null) return;
            _appDispatcher = Application.Current.Dispatcher;

            using var ready = new ManualResetEventSlim();
            _thread = new Thread(() =>
            {
                _widgetDispatcher = Dispatcher.CurrentDispatcher;
                ready.Set();
                _widgetDispatcher.BeginInvoke(CreateWindow);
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
            _thread = null;
            _widgetDispatcher = null;
            if (dispatcher == null) return;

            dispatcher.BeginInvoke(() =>
            {
                _window?.Remove();
                _window = null;
                dispatcher.InvokeShutdown();
            });
        }

        // Runs on the widget thread
        private static void CreateWindow()
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            if (dispatcher != _widgetDispatcher) return; // Stopped meanwhile

            // No taskbar yet (signing in, or Explorer restarting): try again shortly
            if (NativeMethods.FindWindow("Shell_TrayWnd", null) == IntPtr.Zero)
            {
                RetryLater(dispatcher);
                return;
            }

            var window = new WidgetWindow();
            window.SetContent(_title, _subtitle);
            window.Clicked += () => _appDispatcher?.BeginInvoke(() => Clicked?.Invoke());
            window.RightClicked += () => _appDispatcher?.BeginInvoke(() => RightClicked?.Invoke());

            // Destroyed along with the taskbar when Explorer restarts: come back once it's back
            window.Closed += (s, e) =>
            {
                if (_window != window) return;
                _window = null;
                if (!window.IsBeingRemoved) RetryLater(dispatcher);
            };

            _window = window;
            window.Attach();
        }

        private static void RetryLater(Dispatcher dispatcher)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = TimeSpan.FromSeconds(2) };
            timer.Tick += (s, e) =>
            {
                timer.Stop();
                CreateWindow();
            };
            timer.Start();
        }

        // ------------------------------------------------------------------ the widget window

        private sealed class WidgetWindow : Window
        {
            public event Action? Clicked;
            public event Action? RightClicked;
            public bool IsBeingRemoved { get; private set; }

            private readonly Border _chrome;
            private readonly TextBlock _title, _subtitle;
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

            public WidgetWindow()
            {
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
                var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                text.Children.Add(_title);
                text.Children.Add(_subtitle);

                var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                row.Children.Add(icon);
                row.Children.Add(text);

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

            public void SetContent(string title, string subtitle)
            {
                _title.Text = title;
                _subtitle.Text = subtitle;
                _subtitle.Visibility = subtitle.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
                _contentWidth = -1;
                Place();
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
                _taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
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
                Close();
            }

            private void Place()
            {
                if (_hwnd == IntPtr.Zero) return;

                IntPtr taskbar = NativeMethods.FindWindow("Shell_TrayWnd", null);
                if (taskbar == IntPtr.Zero) return;
                if (taskbar != _taskbar || NativeMethods.GetParent(_hwnd) != taskbar)
                {
                    NativeMethods.SetParent(_hwnd, taskbar);
                    _taskbar = taskbar;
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
                    return;
                }

                double scale = NativeMethods.GetDpiForWindow(taskbar) / 96.0;
                if (scale <= 0) scale = 1;

                // Size to the text (in pixels at the taskbar's scale), as tall as the taskbar
                if (_contentWidth < 0)
                {
                    _chrome.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    _contentWidth = _chrome.DesiredSize.Width;
                }
                int width = (int)Math.Ceiling(_contentWidth * scale);
                int height = barHeight;

                // Just left of the system tray (clock, Wi-Fi, notification icons)
                int trayLeft = bar.Right;
                IntPtr tray = NativeMethods.FindWindowEx(taskbar, IntPtr.Zero, "TrayNotifyWnd", null);
                if (tray != IntPtr.Zero && NativeMethods.GetWindowRect(tray, out var trayRect) && trayRect.Left > bar.Left)
                    trayLeft = trayRect.Left;
                int x = trayLeft - bar.Left - width - (int)(4 * scale);
                if (x < 0) x = 0;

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
        }
    }
}
