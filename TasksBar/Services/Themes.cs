using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace TasksBar.Services
{
    /// <summary>
    /// A colour theme: light or dark base (null follows Windows), an accent colour (null uses the
    /// Windows accent) and a colour the window background is tinted with (null for none).
    /// </summary>
    public sealed record ThemePreset(string Name, ApplicationTheme? Mode, Color? Accent, Color? Tint);

    /// <summary>
    /// Applies the theme (AppConfig.AppTheme) and window backdrop (AppConfig.Backdrop) to the app.
    /// A theme's tint colours the window's background, over Mica or Acrylic.
    /// </summary>
    public static class Themes
    {
        private static Color Hex(string hex) => (Color)ColorConverter.ConvertFromString(hex);

        // AppConfig.AppTheme indexes into this list: keep the order, and add new themes at the end
        public static readonly ThemePreset[] All =
        {
            new("System Default", null, null, null),
            new("Light", ApplicationTheme.Light, null, null),
            new("Dark", ApplicationTheme.Dark, null, null),
            new("Midnight", ApplicationTheme.Dark, Hex("#3D7BEA"), Hex("#0A1A3F")),
            new("Ocean", ApplicationTheme.Dark, Hex("#0FA3B8"), Hex("#043A48")),
            new("Forest", ApplicationTheme.Dark, Hex("#2E9E5B"), Hex("#0D3A1E")),
            new("Sunset", ApplicationTheme.Dark, Hex("#E8643A"), Hex("#4A1626")),
            new("Amethyst", ApplicationTheme.Dark, Hex("#8A55E0"), Hex("#2D1450")),
            new("Graphite", ApplicationTheme.Dark, Hex("#7A8490"), Hex("#000000")),
            new("Sky", ApplicationTheme.Light, Hex("#1F6FD1"), Hex("#CFE4FF")),
            new("Mint", ApplicationTheme.Light, Hex("#138A5E"), Hex("#CFF2E2")),
            new("Rose", ApplicationTheme.Light, Hex("#C8336A"), Hex("#FFD9E6")),
            new("Sand", ApplicationTheme.Light, Hex("#A8611C"), Hex("#F5E6CC")),
        };

        // AppConfig.Backdrop values, in the order the Settings list shows them
        public const int Mica = 0, MicaAlt = 1, Acrylic = 2, Solid = 3;
        public static readonly string[] BackdropNames = { "Mica", "Mica Alt", "Acrylic", "Solid" };

        public static ThemePreset Current =>
            AppConfig.Settings.AppTheme >= 0 && AppConfig.Settings.AppTheme < All.Length ? All[AppConfig.Settings.AppTheme] : All[0];

        // Older versions only had the Acrylic switch (UseAcrylic)
        public static int BackdropSetting
        {
            get
            {
                int b = AppConfig.Settings.Backdrop;
                return b >= Mica && b <= Solid ? b : AppConfig.Settings.UseAcrylic ? Acrylic : Mica;
            }
            set
            {
                AppConfig.Settings.Backdrop = value;
                AppConfig.Settings.UseAcrylic = value == Acrylic;
            }
        }

        public static WindowBackdropType BackdropType => BackdropSetting switch
        {
            Acrylic => WindowBackdropType.Acrylic,
            MicaAlt => WindowBackdropType.Tabbed,
            Solid => WindowBackdropType.None,
            _ => WindowBackdropType.Mica,
        };

        // The window Windows' light/dark changes are followed through, while "System Default" is chosen
        private static Window? _watched;

        /// <summary>Applies the theme and accent app-wide. Following Windows uses the system watcher on watchWindow.</summary>
        public static void ApplyTheme(Window watchWindow)
        {
            var preset = Current;
            if (preset.Mode == null)
            {
                ApplicationThemeManager.ApplySystemTheme();
                ApplicationAccentColorManager.ApplySystemAccent();
                if (_watched == null) SystemThemeWatcher.Watch(watchWindow);
                _watched = watchWindow;
                return;
            }

            // Otherwise a change of Windows' own theme would switch the app back to it
            if (_watched != null) { SystemThemeWatcher.UnWatch(_watched); _watched = null; }
            // The accent goes first: some of the theme's brushes (like a switch that's on) copy it when the theme loads
            if (preset.Accent is Color accent) ApplicationAccentColorManager.Apply(accent, preset.Mode.Value);
            else ApplicationAccentColorManager.ApplySystemAccent();
            ApplicationThemeManager.Apply(preset.Mode.Value, BackdropType, false);
        }

        /// <summary>Sets the window's backdrop and tint. With reset, the backdrop is turned off and on to make Windows redraw it.</summary>
        public static void ApplyBackdrop(FluentWindow window, bool reset = true)
        {
            // Changing the backdrop replaces the window's chrome, which can activate the window, whose
            // Activated handler comes back here. Changing it again mid-change crashes WPF, so skip that.
            if (_applying) return;
            _applying = true;
            try
            {
                var type = BackdropType;
                if (reset) window.WindowBackdropType = WindowBackdropType.None;
                window.WindowBackdropType = type;
            }
            finally { _applying = false; }

            // After the backdrop has settled: changing the window while its chrome is being replaced crashes WPF
            window.Dispatcher.BeginInvoke(new System.Action(() => ApplyTint(window)), System.Windows.Threading.DispatcherPriority.Loaded);
        }

        private static bool _applying;

        public static void RefreshAll()
        {
            foreach (var window in Application.Current.Windows.OfType<FluentWindow>())
            {
                ApplyBackdrop(window);
                if (window is StickyNoteWindow note) note.UpdateInkColor();
            }
        }

        // The tint is the window's own background: WPF UI clears it to transparent for Mica and Acrylic
        // each time the backdrop is applied, so it's set again right after.
        private static void ApplyTint(FluentWindow window)
        {
            var preset = Current;
            bool dark = ApplicationThemeManager.GetAppTheme() == ApplicationTheme.Dark;
            Color fill;
            if (BackdropSetting == Solid)
            {
                // Opaque, so nothing of the desktop shows through
                var baseColor = dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);
                fill = preset.Tint is Color t ? Blend(baseColor, t, dark ? 0.75 : 0.8) : baseColor;
            }
            else if (preset.Tint is Color tint)
            {
                // Translucent, so Mica or Acrylic still shows through, just coloured
                fill = Color.FromArgb((byte)(dark ? 0x99 : 0xB3), tint.R, tint.G, tint.B);
            }
            else fill = Colors.Transparent;

            var brush = new SolidColorBrush(fill);
            brush.Freeze();
            window.SetCurrentValue(Control.BackgroundProperty, brush);
        }

        private static Color Blend(Color a, Color b, double amountOfB) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * amountOfB),
            (byte)(a.G + (b.G - a.G) * amountOfB),
            (byte)(a.B + (b.B - a.B) * amountOfB));
    }
}
