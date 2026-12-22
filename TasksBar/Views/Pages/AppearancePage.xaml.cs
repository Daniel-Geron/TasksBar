using System.Linq;

using System.Windows;

using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

using Wpf.Ui.Appearance;

using Wpf.Ui.Controls;


namespace TasksBar

{

    public partial class AppearancePage : Page

    {
        // A theme in the list: a swatch of its background with its accent colour, then its name
        private static ComboBoxItem ThemeItem(Services.ThemePreset preset)
        {
            Brush background, accent;
            if (preset.Mode == null)
            {
                // Half light, half dark
                background = new LinearGradientBrush(new GradientStopCollection
                {
                    new GradientStop(Color.FromRgb(0xF3, 0xF3, 0xF3), 0), new GradientStop(Color.FromRgb(0xF3, 0xF3, 0xF3), 0.5),
                    new GradientStop(Color.FromRgb(0x20, 0x20, 0x20), 0.5), new GradientStop(Color.FromRgb(0x20, 0x20, 0x20), 1),
                }, 45);
            }
            else
            {
                var baseColor = preset.Mode == ApplicationTheme.Dark ? Color.FromRgb(0x20, 0x20, 0x20) : Color.FromRgb(0xF3, 0xF3, 0xF3);
                background = new SolidColorBrush(preset.Tint ?? baseColor);
            }
            accent = preset.Accent is Color a ? new SolidColorBrush(a) : Application.Current.TryFindResource("SystemAccentColorPrimaryBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));

            var swatch = new Grid { Width = 18, Height = 18, Margin = new Thickness(0, 0, 10, 0) };
            swatch.Children.Add(new Ellipse { Fill = background, Stroke = new SolidColorBrush(Color.FromArgb(0x60, 0x80, 0x80, 0x80)), StrokeThickness = 1 });
            swatch.Children.Add(new Ellipse { Width = 8, Height = 8, Fill = accent });

            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(swatch);
            row.Children.Add(new System.Windows.Controls.TextBlock { Text = preset.Name, VerticalAlignment = VerticalAlignment.Center });
            return new ComboBoxItem { Content = row };
        }


        private bool _isLoaded = false;


        public AppearancePage()

        {

            InitializeComponent();


            // Load visual settings

            foreach (var preset in Services.Themes.All) ThemeComboBox.Items.Add(ThemeItem(preset));
            ThemeComboBox.SelectedIndex = System.Array.IndexOf(Services.Themes.All, Services.Themes.Current);
            foreach (var name in Services.Themes.BackdropNames) BackdropComboBox.Items.Add(new ComboBoxItem { Content = name });
            BackdropComboBox.SelectedIndex = Services.Themes.BackdropSetting;


            // Load layout settings

            LockToggle.IsChecked = AppConfig.Settings.IsLocked;

            TaskbarToggle.IsChecked = AppConfig.Settings.ShowInTaskbar;

            PositionComboBox.SelectedIndex = (int)AppConfig.Settings.Position;


            _isLoaded = true;

        }


        private void Setting_Changed(object sender, RoutedEventArgs e)

        {

            if (!_isLoaded) return;


            int oldTheme = AppConfig.Settings.AppTheme;
            int oldBackdrop = Services.Themes.BackdropSetting;

            // Save visual settings
            AppConfig.Settings.AppTheme = ThemeComboBox.SelectedIndex;
            Services.Themes.BackdropSetting = BackdropComboBox.SelectedIndex;


            // Save layout settings

            AppConfig.Settings.IsLocked = LockToggle.IsChecked == true;

            AppConfig.Settings.Position = (WidgetPosition)PositionComboBox.SelectedIndex;

            bool taskbarChanged = AppConfig.Settings.ShowInTaskbar != (TaskbarToggle.IsChecked == true);
            AppConfig.Settings.ShowInTaskbar = TaskbarToggle.IsChecked == true;


            // Apply instantly
            var flyout = Application.Current.Windows.OfType<TasksFlyoutWindow>().FirstOrDefault();
            if (oldTheme != AppConfig.Settings.AppTheme && flyout != null) Services.Themes.ApplyTheme(flyout);
            else if (oldTheme != AppConfig.Settings.AppTheme || oldBackdrop != Services.Themes.BackdropSetting) Services.Themes.RefreshAll();


            AppConfig.Save();

            if (taskbarChanged)
                Application.Current.Windows.OfType<TasksFlyoutWindow>().FirstOrDefault()?.ApplyTaskbarWidget();

        }

    }

}