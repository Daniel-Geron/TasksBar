using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace TasksBar
{
    /// <summary>
    /// A quick list of every sticky note, opened with its own shortcut: type to search, Up/Down to pick,
    /// Enter to open. Closes as soon as it loses focus, like a menu.
    /// </summary>
    public partial class NotesListWindow : FluentWindow
    {
        private sealed record Row(StickyNoteModel Note, string Title, string Subtitle);

        private static NotesListWindow? _current;
        private List<Row> _rows = new List<Row>();
        private bool _closing;

        public NotesListWindow()
        {
            InitializeComponent();
            WindowBackdropType = AppConfig.Settings.UseAcrylic ? WindowBackdropType.Acrylic : WindowBackdropType.Mica;

            var openNotes = new HashSet<StickyNoteModel>(Application.Current.Windows.OfType<StickyNoteWindow>().Select(w => w.GetModel()));
            _rows = LocalDataManager.ActiveNotes
                .Select(n => new Row(n, n.DisplayTitle, Describe(n, openNotes.Contains(n))))
                .ToList();
            Filter("");

            Loaded += (s, e) =>
            {
                Activate();
                SearchBox.Focus();
            };
            Deactivated += (s, e) => CloseQuietly();
            PreviewKeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { CloseQuietly(); e.Handled = true; }
            };
        }

        /// <summary>Shows the list, or closes it if it's already showing (so the shortcut toggles it).</summary>
        public static void Toggle()
        {
            if (_current != null)
            {
                _current.CloseQuietly();
                return;
            }
            _current = new NotesListWindow();
            _current.Closed += (s, e) => _current = null;
            _current.Show();
        }

        private static string Describe(StickyNoteModel note, bool isOpen)
        {
            string preview = note.Preview;
            string state = isOpen ? "Open" : "Closed";
            return string.IsNullOrEmpty(preview) ? state : $"{state} · {preview}";
        }

        private void Filter(string query)
        {
            query = query.Trim();
            var shown = query.Length == 0
                ? _rows
                : _rows.Where(r => r.Title.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                                   (r.Note.Text ?? "").Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
            NotesList.ItemsSource = shown;
            if (shown.Count > 0) NotesList.SelectedIndex = 0;

            EmptyText.Text = _rows.Count == 0 ? "No sticky notes yet" : "No notes match your search";
            EmptyText.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OpenSelected()
        {
            if (NotesList.SelectedItem is not Row row) return;
            CloseQuietly();
            Services.HotkeyManager.ShowNote(row.Note);
        }

        private void CloseQuietly()
        {
            if (_closing) return;
            _closing = true;
            Close();
        }

        private void SearchBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => Filter(SearchBox.Text);

        // The search box keeps focus while Up/Down move through the list
        private void SearchBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            int count = NotesList.Items.Count;
            switch (e.Key)
            {
                case Key.Down when count > 0:
                    NotesList.SelectedIndex = Math.Min(count - 1, NotesList.SelectedIndex + 1);
                    NotesList.ScrollIntoView(NotesList.SelectedItem);
                    e.Handled = true;
                    break;
                case Key.Up when count > 0:
                    NotesList.SelectedIndex = Math.Max(0, NotesList.SelectedIndex - 1);
                    NotesList.ScrollIntoView(NotesList.SelectedItem);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    OpenSelected();
                    e.Handled = true;
                    break;
            }
        }

        private void NotesList_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OpenSelected();
                e.Handled = true;
            }
        }

        private void NotesList_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left) return;
            // Only clicks on a row, not on the scrollbar or empty space
            if (e.OriginalSource is DependencyObject source &&
                System.Windows.Controls.ItemsControl.ContainerFromElement(NotesList, source) is System.Windows.Controls.ListBoxItem)
                OpenSelected();
        }

        private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource == sender) DragMove();
        }

        private void NewNote_Click(object sender, RoutedEventArgs e)
        {
            CloseQuietly();
            Services.HotkeyManager.OpenNewNote();
        }

        private void OpenAll_Click(object sender, RoutedEventArgs e)
        {
            CloseQuietly();
            Services.HotkeyManager.OpenAllNotes();
        }
    }
}
