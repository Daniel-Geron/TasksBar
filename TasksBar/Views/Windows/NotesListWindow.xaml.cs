using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;

namespace TasksBar
{
    /// <summary>
    /// A quick list of every sticky note, opened with its own shortcut: type to search, Up/Down to pick,
    /// Enter to open. Each note can also be renamed (F2), deleted (Delete) or set to open at startup,
    /// from the buttons on hover or its right-click menu. Closes as soon as it loses focus, like a menu.
    /// </summary>
    public partial class NotesListWindow : FluentWindow
    {
        public sealed class Row : INotifyPropertyChanged
        {
            public Row(StickyNoteModel note, bool isOpen)
            {
                Note = note;
                IsOpen = isOpen;
            }

            public StickyNoteModel Note { get; }
            public bool IsOpen { get; }
            public string Title => Note.DisplayTitle;
            public string Subtitle
            {
                get
                {
                    string state = IsOpen ? "Open" : "Closed";
                    if (Note.OpenOnStartup) state += " Â· Opens at startup";
                    string preview = Note.Preview;
                    return string.IsNullOrEmpty(preview) ? state : $"{state} Â· {preview}";
                }
            }
            public bool OpensAtStartup => Note.OpenOnStartup;

            private bool _isRenaming;
            public bool IsRenaming
            {
                get => _isRenaming;
                set { _isRenaming = value; Changed(nameof(IsRenaming)); }
            }

            public void Refresh()
            {
                Changed(nameof(Title));
                Changed(nameof(Subtitle));
                Changed(nameof(OpensAtStartup));
            }

            public event PropertyChangedEventHandler? PropertyChanged;
            private void Changed(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }

        private static NotesListWindow? _current;
        private List<Row> _rows = new List<Row>();
        private bool _closing;

        public NotesListWindow()
        {
            InitializeComponent();
            WindowBackdropType = AppConfig.Settings.UseAcrylic ? WindowBackdropType.Acrylic : WindowBackdropType.Mica;

            var openNotes = new HashSet<StickyNoteModel>(Application.Current.Windows.OfType<StickyNoteWindow>().Select(w => w.GetModel()));
            _rows = LocalDataManager.ActiveNotes
                .Select(n => new Row(n, openNotes.Contains(n)))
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
                if (e.Key == Key.Escape && _renaming == null) { CloseQuietly(); e.Handled = true; }
                else Window_PreviewKeyDown(s, e);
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
            if (e.OriginalSource is System.Windows.Controls.TextBox) return; // Typing a new name
            if (e.Key == Key.Enter)
            {
                OpenSelected();
                e.Handled = true;
            }
        }

        // F2 renames and Delete deletes the selected note (Delete only once the search box is empty,
        // so it still edits the search text)
        private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.OriginalSource is System.Windows.Controls.TextBox box && box.Name == "RenameBox") return;
            if (NotesList.SelectedItem is not Row row) return;

            if (e.Key == Key.F2)
            {
                BeginRename(row);
                e.Handled = true;
            }
            else if (e.Key == Key.Delete && string.IsNullOrEmpty(SearchBox.Text))
            {
                Delete(row);
                e.Handled = true;
            }
        }

        // --- PER-NOTE ACTIONS ---

        private static Row? RowOf(object sender) => (sender as FrameworkElement)?.DataContext as Row;

        private void Rename_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is Row row) BeginRename(row); }
        private void Delete_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is Row row) Delete(row); }
        private void Startup_Click(object sender, RoutedEventArgs e) { if (RowOf(sender) is Row row) ToggleStartup(row); }

        private void Row_RightClick(object sender, MouseButtonEventArgs e)
        {
            if (RowOf(sender) is not Row row || sender is not FrameworkElement element) return;
            NotesList.SelectedItem = row;

            var menu = new System.Windows.Controls.ContextMenu();
            var open = new System.Windows.Controls.MenuItem { Header = "Open", Icon = new SymbolIcon(SymbolRegular.Open16), FontWeight = FontWeights.SemiBold };
            open.Click += (s, a) => OpenSelected();
            var rename = new System.Windows.Controls.MenuItem { Header = "Rename", InputGestureText = "F2", Icon = new SymbolIcon(SymbolRegular.Edit16) };
            rename.Click += (s, a) => BeginRename(row);
            var startup = new System.Windows.Controls.MenuItem { Header = "Open when TasksBar starts", IsCheckable = true, IsChecked = row.OpensAtStartup };
            startup.Click += (s, a) => ToggleStartup(row);
            var delete = new System.Windows.Controls.MenuItem { Header = "Delete", InputGestureText = "Del", Icon = new SymbolIcon(SymbolRegular.Delete16) };
            delete.Click += (s, a) => Delete(row);

            menu.Items.Add(open);
            menu.Items.Add(rename);
            menu.Items.Add(startup);
            menu.Items.Add(new System.Windows.Controls.Separator());
            menu.Items.Add(delete);
            menu.PlacementTarget = element;
            menu.IsOpen = true;
            e.Handled = true;
        }

        private void ToggleStartup(Row row)
        {
            row.Note.OpenOnStartup = !row.Note.OpenOnStartup;
            Services.StickyNoteSync.MarkDirty(row.Note);
            row.Refresh();
        }

        private void Delete(Row row)
        {
            int index = NotesList.SelectedIndex;
            StickyNoteWindow.DeleteNote(row.Note);
            _rows.Remove(row);
            Filter(SearchBox.Text);
            if (NotesList.Items.Count > 0) NotesList.SelectedIndex = Math.Clamp(index, 0, NotesList.Items.Count - 1);
            Activate(); // Closing the note's window may have taken the focus
        }

        private Row? _renaming;

        private void BeginRename(Row row)
        {
            if (_renaming != null) EndRename(save: true);
            NotesList.SelectedItem = row;
            _renaming = row;
            row.IsRenaming = true;
        }

        private void EndRename(bool save)
        {
            var row = _renaming;
            if (row == null) return;
            _renaming = null;
            row.IsRenaming = false;

            if (save && _renameText != null)
            {
                // Clearing the name (or leaving the automatic one) goes back to the automatic title
                string title = Services.StickyNoteSync.CleanTitle(_renameText);
                if (title == row.Note.DefaultTitle && string.IsNullOrEmpty(row.Note.Title)) title = "";
                if (title != (row.Note.Title ?? ""))
                {
                    row.Note.Title = title;
                    Services.StickyNoteSync.MarkDirty(row.Note);
                    row.Refresh();
                }
            }
            _renameText = null;
            SearchBox.Focus();
        }

        private string? _renameText;

        private void RenameBox_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (sender is not System.Windows.Controls.TextBox box || box.Visibility != Visibility.Visible) return;
            box.Text = RowOf(box)?.Note.DisplayTitle ?? "";
            Dispatcher.BeginInvoke(new Action(() =>
            {
                box.Focus();
                box.SelectAll();
            }), System.Windows.Threading.DispatcherPriority.Input);
        }

        private void RenameBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not System.Windows.Controls.TextBox box) return;
            if (e.Key == Key.Enter)
            {
                _renameText = box.Text;
                EndRename(save: true);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                EndRename(save: false);
                e.Handled = true; // Cancels the rename, not the whole window
            }
        }

        private void RenameBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (sender is System.Windows.Controls.TextBox box && RowOf(box) == _renaming)
            {
                _renameText = box.Text;
                EndRename(save: true);
            }
        }

        private void NotesList_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton != MouseButton.Left || e.Handled) return;

            // Not when a row's button or the rename box was clicked
            for (var element = e.OriginalSource as DependencyObject; element != null && element != NotesList; element = System.Windows.Media.VisualTreeHelper.GetParent(element))
                if (element is System.Windows.Controls.Primitives.ButtonBase || element is System.Windows.Controls.TextBox) return;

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
