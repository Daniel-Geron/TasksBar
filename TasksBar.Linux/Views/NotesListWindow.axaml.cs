using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace TasksBar.Linux.Views
{
    /// <summary>
    /// A quick list of every sticky note, opened with its own shortcut: type to search, Up/Down to pick,
    /// Enter to open. Closes as soon as it loses focus, like a menu. Same as the Windows app's.
    /// </summary>
    public partial class NotesListWindow : Window
    {
        public sealed record Row(StickyNoteModel Note, string Title, string Subtitle);

        private static NotesListWindow? _current;
        private readonly List<Row> _rows;
        private bool _closing;

        public NotesListWindow()
        {
            InitializeComponent();
            Backdrop.Attach(this, Chrome);

            _rows = LocalDataManager.ActiveNotes
                .Select(n => new Row(n, n.DisplayTitle, Describe(n, StickyNoteWindow.Find(n) != null)))
                .ToList();
            Filter("");

            SearchBox.TextChanged += (s, e) => Filter(SearchBox.Text ?? "");
            SearchBox.AddHandler(KeyDownEvent, SearchBox_KeyDown, RoutingStrategies.Tunnel);
            NotesList.AddHandler(KeyDownEvent, NotesList_KeyDown, RoutingStrategies.Tunnel);
            NotesList.AddHandler(PointerReleasedEvent, NotesList_PointerReleased, RoutingStrategies.Bubble, handledEventsToo: true);
            Root.PointerPressed += (s, e) =>
            {
                if (e.Source == Root && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            };
            KeyDown += (s, e) =>
            {
                if (e.Key == Key.Escape) { CloseQuietly(); e.Handled = true; }
            };

            Opened += (s, e) =>
            {
                Activate();
                SearchBox.Focus();
                // Some window managers deactivate a new window once while it's mapped, so only start
                // closing on focus loss after it has settled
                DispatcherTimer.RunOnce(() => Deactivated += (s2, e2) => CloseQuietly(), TimeSpan.FromMilliseconds(300));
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
            EmptyText.IsVisible = shown.Count == 0;
        }

        private void OpenSelected()
        {
            if (NotesList.SelectedItem is not Row row) return;
            CloseQuietly();
            StickyNoteWindow.ShowNote(row.Note);
        }

        private void CloseQuietly()
        {
            if (_closing) return;
            _closing = true;
            Close();
        }

        // The search box keeps focus while Up/Down move through the list
        private void SearchBox_KeyDown(object? sender, KeyEventArgs e)
        {
            int count = NotesList.ItemCount;
            switch (e.Key)
            {
                case Key.Down when count > 0:
                    NotesList.SelectedIndex = Math.Min(count - 1, NotesList.SelectedIndex + 1);
                    NotesList.ScrollIntoView(NotesList.SelectedIndex);
                    e.Handled = true;
                    break;
                case Key.Up when count > 0:
                    NotesList.SelectedIndex = Math.Max(0, NotesList.SelectedIndex - 1);
                    NotesList.ScrollIntoView(NotesList.SelectedIndex);
                    e.Handled = true;
                    break;
                case Key.Enter:
                    OpenSelected();
                    e.Handled = true;
                    break;
            }
        }

        private void NotesList_KeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OpenSelected();
                e.Handled = true;
            }
        }

        private void NotesList_PointerReleased(object? sender, PointerReleasedEventArgs e)
        {
            if (e.InitialPressMouseButton != MouseButton.Left) return;
            // Only clicks on a row, not on the scrollbar or empty space
            if (e.Source is Control source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)
                OpenSelected();
        }

        private void NewNote_Click(object? sender, RoutedEventArgs e)
        {
            CloseQuietly();
            StickyNoteWindow.OpenNew((Avalonia.Application.Current as App)?.Flyout);
        }

        private void OpenAll_Click(object? sender, RoutedEventArgs e)
        {
            CloseQuietly();
            StickyNoteWindow.OpenAll();
        }
    }
}
