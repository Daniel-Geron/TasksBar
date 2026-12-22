using Google.Apis.Auth.OAuth2;
using Google.Apis.Services;
using Google.Apis.Tasks.v1;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks; // Explicitly using this for background Tasks
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Wpf.Ui;
using Wpf.Ui.Controls;
using System.Diagnostics;

namespace TasksBar
{

    public partial class TasksFlyoutWindow : FluentWindow
    {

        [DllImport("kernel32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessWorkingSetSize(IntPtr process, int minimumWorkingSetSize, int maximumWorkingSetSize);
        public ObservableCollection<TaskItem> MyTasks { get; set; }
        private WidgetPosition _currentPosition = WidgetPosition.BottomRight;
        private bool _isOpeningSettings = false;
        private SettingsWindow _settingsWindow;
        private bool _isCustomDragged = false;
        private double _customLeft = 0;
        private double _customTop = 0;
        // The connected sync service (Google Tasks or CalDAV/Tasks.org), null when tasks are local only
        private Services.Sync.ITaskBackend? _backend => Services.Sync.TaskSync.Current;
        private System.Windows.Forms.NotifyIcon _trayIcon;
        public TasksFlyoutWindow()
        {
            AppConfig.Load();
            Services.StickyNoteSync.Host = new Services.WpfStickyNoteHost();

            // 1. Create the window in memory FIRST
            InitializeComponent();
            SetupTrayIcon();

            // 2. Now that the window exists, apply the theme (with its accent colour) and backdrop
            Services.Themes.ApplyTheme(this);
            Services.Themes.ApplyBackdrop(this, reset: false);
            this.Topmost = AppConfig.Settings.StayOnTop;
            _currentPosition = AppConfig.Settings.Position;

            // Force the Pin icon to match the loaded setting immediately!
            UpdatePinIcon();

          

            MyTasks = new ObservableCollection<TaskItem>();
            MyTasks.CollectionChanged += (s, e) => QueueTaskbarUpdate();
            TasksListView.ItemsSource = MyTasks;

            // Drag tasks to reorder them. New (unsaved) and completed tasks stay put.
            _reorder = new TaskReorder(TasksListView, DragLayer, MyTasks,
                task => !task.IsCompleted && !string.IsNullOrWhiteSpace(task.Title) && (IsSaved(task) || !Services.Sync.TaskSync.IsEnabled),
                OnTaskReordered);
            TasksListView.PreviewKeyDown += TasksListView_PreviewKeyDown;
            SetUpDragToList();
            _reorder.DragEnded += () =>
            {
                HideListRail();
                // A refresh that arrived mid-drag was held back so the list didn't change under the pointer
                if (_refreshAfterDrag)
                {
                    _refreshAfterDrag = false;
                    _ = SyncTasksFromRemote();
                }
            };

            this.Loaded += async (s, e) =>
            {
                PlaySlideAnimation();

                LocalDataManager.LoadNotes();
                Services.WpfInk.ConvertLegacyNotes();
                Services.NoteImageStore.RemoveUnused(LocalDataManager.ActiveNotes);
                foreach (var note in LocalDataManager.ActiveNotes.Where(n => n.OpenOnStartup))
                {
                    new StickyNoteWindow(note).Show();
                }

                Services.TypingSounds.Initialize();
                Services.HotkeyManager.Initialize();
                ApplyTaskbarWidget();

                StartAutoRefresh();

                if (Services.Sync.TaskSync.IsEnabled)
                {
                    // The last downloaded tasks show right away (and while offline) until fresh ones arrive
                    ShowCachedTasks();
                    await InitializeSyncAsync(interactive: false);
                }
                else
                {
                    // Load tasks from JSON if sync is off
                    LoadLocalTasks();
                }
            };

            // A task created while offline (or still being created) gets its real id once the server has it
            Services.Sync.PendingTaskChanges.IdAssigned += (tempId, realId) =>
            {
                foreach (var task in MyTasks.Where(t => t.Id == tempId)) task.Id = realId;
                if (_pendingDelete?.Task.Id == tempId) _pendingDelete.Task.Id = realId;
                SaveShownTasks();
            };
            Services.Sync.PendingTaskChanges.Changed += UpdateSyncStatus;
            Application.Current.Exit += (s, e) => CommitPendingDelete();

            this.StateChanged += Window_StateChanged;
            this.Deactivated += Window_Deactivated;
            this.Activated += Window_Activated;
        }
        public void LoadLocalTasks()
        {
            // Pass the SelectedListId so it knows which JSON file to pull from!
            var localTasks = LocalDataManager.LoadTasks(AppConfig.Settings.SelectedListId);
            foreach (var old in MyTasks) old.PropertyChanged -= OnTaskPropertyChanged;
            MyTasks.Clear();
            _shownListId = AppConfig.Settings.SelectedListId;

            foreach (var task in localTasks)
            {
                task.PropertyChanged += OnTaskPropertyChanged;
                MyTasks.Add(task);
            }

            _ = PopulateTrayMenu();
        }
        private void FlushMemory()
        {
            try
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                SetProcessWorkingSetSize(Process.GetCurrentProcess().Handle, -1, -1);
            }
            catch { }
        }
        private void HideAndFlushMemory()
        {
            this.Hide(); // Hide the window
            this.Topmost = AppConfig.Settings.StayOnTop;

            Services.TaskSoundPlayer.Release();
            FlushMemory();
        }
        private async void OnTaskPropertyChanged(object sender, System.ComponentModel.PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(TaskItem.Title) || e.PropertyName == nameof(TaskItem.IsCompleted) ||
                e.PropertyName == nameof(TaskItem.Details) || e.PropertyName == nameof(TaskItem.Due)) QueueTaskbarUpdate();

            // Values arriving from the server aren't changes to send back
            if (_applyingRemote) return;

            // 1. Check if the sender is actually a TaskItem
            if (sender is TaskItem taskItem)
            {
                // 2. Pass it to your existing logic
                await TaskItem_PropertyChanged(taskItem, e.PropertyName);
            }
        }
        private void SetupTrayIcon()
        {
            _trayIcon = new System.Windows.Forms.NotifyIcon();
            _trayIcon.Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location);
            _trayIcon.Text = "TasksBar";
            _trayIcon.Visible = true;

            // Add a default menu instantly so right-click is never broken
            _trayMenu = new System.Windows.Controls.ContextMenu();
            _trayMenu.Items.Add(_notesTrayItem);
            _trayMenu.Items.Add(CreateExitTrayItem());

            // Handle Left-Click to toggle the window, Right-Click for the themed list menu
            _trayIcon.MouseClick += (s, e) =>
            {
                if (e.Button == System.Windows.Forms.MouseButtons.Right)
                {
                    ShowTrayMenu();
                }
                else if (e.Button == System.Windows.Forms.MouseButtons.Left)
                {
                    ToggleFlyout();
                }
            };

            // The same for TasksBar's widget in the taskbar, when it's switched on
            Services.TaskbarWidget.Clicked += ToggleFlyout;
            Services.TaskbarWidget.RightClicked += ShowTrayMenu;
        }

        private void ToggleFlyout()
        {
            if (this.IsVisible && this.Opacity > 0)
            {
                PlaySlideOutAnimation();
            }
            else
            {
                this.Show();
                this.Activate();
                this.Focus();
                PlaySlideAnimation();
                OnFlyoutOpened();
            }
        }

        // --- TASKBAR WIDGET ---

        private bool _taskbarUpdateQueued;

        // Batches changes (a whole list loading fires one event per task) into one update
        private void QueueTaskbarUpdate()
        {
            if (_taskbarUpdateQueued) return;
            _taskbarUpdateQueued = true;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _taskbarUpdateQueued = false;
                if (Services.Sync.TaskSync.IsEnabled) SaveShownTasks();
                if (!AppConfig.Settings.ShowInTaskbar) return;

                var open = MyTasks.Where(t => !t.IsCompleted && !string.IsNullOrWhiteSpace(t.Title)).ToList();
                if (open.Count == 0)
                {
                    Services.TaskbarWidget.SetContent("All done!", "No tasks left", "");
                    return;
                }
                string next = (open.FirstOrDefault(t => t.ParentId == null) ?? open[0]).Title.Trim();
                string left = open.Count == 1 ? "1 task left" : $"{open.Count} tasks left";
                int overdue = open.Count(t => t.IsOverdue), today = open.Count(t => t.IsDueToday);
                // Kept short: the taskbar has little room
                if (overdue > 0) left = $"{open.Count} left · {overdue} overdue";
                else if (today > 0) left = $"{open.Count} left · {today} due today";
                Services.TaskbarWidget.SetContent(next, left, open.Count.ToString());
            }), System.Windows.Threading.DispatcherPriority.Background);
        }

        /// <summary>Shows or removes the taskbar widget to match the setting (called from Settings too).</summary>
        public void ApplyTaskbarWidget()
        {
            Services.TaskbarWidget.Apply();
            QueueTaskbarUpdate();
        }

        // The tray menu is a WPF ContextMenu (instead of a WinForms one) so it uses the same
        // WPF-UI styling and light/dark theme as the rest of the app
        private System.Windows.Controls.ContextMenu _trayMenu;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        private void ShowTrayMenu()
        {
            if (_trayMenu.IsOpen) _trayMenu.IsOpen = false;
            FillNotesTrayItem();

            _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _trayMenu.IsOpen = true;

            // The menu only closes on outside clicks if it owns the foreground, like a native tray menu
            if (PresentationSource.FromVisual(_trayMenu) is System.Windows.Interop.HwndSource source)
            {
                SetForegroundWindow(source.Handle);
            }
            _trayMenu.Focus();
        }

        // Every list gets a checkmark icon (invisible unless selected) so the titles stay aligned
        private System.Windows.Controls.MenuItem CreateTrayListItem(string title, bool isSelected)
        {
            return new System.Windows.Controls.MenuItem
            {
                Header = title,
                Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.Checkmark16) { Opacity = isSelected ? 1 : 0 },
                FontWeight = isSelected ? FontWeights.SemiBold : FontWeights.Normal
            };
        }

        // "Sticky Notes" submenu, filled each time the tray menu opens so it lists the current notes
        private readonly System.Windows.Controls.MenuItem _notesTrayItem = new System.Windows.Controls.MenuItem
        {
            Header = "Sticky Notes",
            Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.Note16)
        };

        private void FillNotesTrayItem()
        {
            _notesTrayItem.Items.Clear();
            var openNotes = new HashSet<StickyNoteModel>(Application.Current.Windows.OfType<StickyNoteWindow>().Select(w => w.GetModel()));

            foreach (var note in LocalDataManager.ActiveNotes.ToList())
            {
                string title = note.DisplayTitle;
                if (title.Length > 40) title = title.Substring(0, 40) + "…";
                // Open notes get a check, like the current list does
                var item = CreateTrayListItem(title, openNotes.Contains(note));
                item.FontWeight = FontWeights.Normal;
                item.Click += (s, e) => Services.HotkeyManager.ShowNote(note);
                _notesTrayItem.Items.Add(item);
            }
            if (LocalDataManager.ActiveNotes.Count == 0)
                _notesTrayItem.Items.Add(new System.Windows.Controls.MenuItem { Header = "No sticky notes yet", IsEnabled = false });

            _notesTrayItem.Items.Add(new System.Windows.Controls.Separator());
            var newItem = new System.Windows.Controls.MenuItem { Header = "New sticky note", Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.NoteAdd16) };
            newItem.Click += (s, e) => Services.HotkeyManager.OpenNewNote();
            _notesTrayItem.Items.Add(newItem);
            var allItem = new System.Windows.Controls.MenuItem { Header = "Open all sticky notes", Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.WindowMultiple16) };
            allItem.Click += (s, e) => Services.HotkeyManager.OpenAllNotes();
            allItem.IsEnabled = LocalDataManager.ActiveNotes.Count > 0;
            _notesTrayItem.Items.Add(allItem);
        }

        private System.Windows.Controls.MenuItem CreateExitTrayItem()
        {
            var exitItem = new System.Windows.Controls.MenuItem { Header = "Exit TasksBar" };
            exitItem.Click += (s, e) => Application.Current.Shutdown();
            return exitItem;
        }

        // Ensure the icon cleans itself up when the app completely closes
        protected override void OnClosed(EventArgs e)
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            base.OnClosed(e);
        }
        // --- TASK SYNC (Google Tasks or CalDAV / Tasks.org, see Services/Sync) ---

        private bool _connecting;
        private bool _retryConnect;

        /// <param name="interactive">False at startup and for retries: no "couldn't connect" popup when offline.</param>
        private async Task InitializeSyncAsync(bool interactive = true)
        {
            if (_connecting) return;
            _connecting = true;
            try
            {
                if (Services.Sync.TaskSync.Provider == Services.Sync.TaskSync.Google)
                {
                    // Google needs the app's own API credentials next to the exe
                    string credsPath = System.IO.Path.Combine(System.AppContext.BaseDirectory, "credentials.json");
                    if (!System.IO.File.Exists(credsPath))
                    {
                        System.Windows.MessageBox.Show(
                            "Welcome to TasksBar!\n\nTo connect to Google, you need to provide your own API credentials.\n\nPlease place your 'credentials.json' file in the same folder as this app and try again.",
                            "Missing Credentials",
                            System.Windows.MessageBoxButton.OK,
                            System.Windows.MessageBoxImage.Warning);

                        return;
                    }
                }

                // Signs in to Google (browser only if needed), or sets up the saved CalDAV account
                await Services.Sync.TaskSync.ConnectAsync();
                _retryConnect = false;

                await SyncTasksFromRemote();
                await PopulateTrayMenu();
                await Services.StickyNoteSync.SyncAsync();
            }
            catch (Exception ex) when (Services.Sync.PendingTaskChanges.IsOfflineError(ex))
            {
                // No internet yet (common right after Windows starts): keep the cached tasks and try again shortly
                Debug.WriteLine($"Couldn't reach {Services.Sync.TaskSync.ProviderName}: {ex.Message}");
                _retryConnect = true;
                Services.Sync.PendingTaskChanges.MarkOffline();
                if (interactive) ShowCustomToast("Will retry when you're back online", "Can't reach " + Services.Sync.TaskSync.ProviderName, celebrate: false);
            }
            catch (Exception ex)
            {
                System.Windows.MessageBox.Show($"Failed to connect to {Services.Sync.TaskSync.ProviderName}: {ex.Message}");
            }
            finally
            {
                _connecting = false;
                _lastRefresh = DateTime.Now;
                UpdateSyncStatus();
            }
        }
        private bool _isSyncingTasks = false;
        private bool _syncRequested = false;
        private bool _isHandlingExpiredSignIn = false;

        // "@default" is Google's name for the main list. Other services have no such alias, so it's
        // swapped for their first list (and remembered) the first time tasks are loaded.
        private async Task<string?> ResolveSelectedListAsync()
        {
            string listId = AppConfig.Settings.SelectedListId;
            if (_backend == null) return listId == "@default" && Services.Sync.TaskSync.Provider != Services.Sync.TaskSync.Google ? null : listId;
            if (listId != "@default" || Services.Sync.TaskSync.Provider == Services.Sync.TaskSync.Google) return listId;

            string? first = await _backend.GetDefaultListIdAsync();
            if (first != null)
            {
                AppConfig.Settings.SelectedListId = first;
                AppConfig.Save();
            }
            return first;
        }

        // --- KEYBOARD NAVIGATION ---
        // Up/Down walk through the text like one long document: once the caret is on the last line,
        // Down goes title → details → next task's title; Up goes the other way.

        private void TasksListView_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Up && e.Key != Key.Down) return;
            if (Keyboard.Modifiers != ModifierKeys.None) return; // Shift+arrows still extend a selection
            if (e.OriginalSource is not System.Windows.Controls.TextBox box || box.DataContext is not TaskItem task) return;

            bool isTitle = box.Name == "TaskTitleInput";
            bool isDetails = box.Name == "TaskDetailsInput";
            if (!isTitle && !isDetails) return;

            // Still room to move inside this box (wrapped lines count as lines)
            bool down = e.Key == Key.Down;
            int line = box.GetLineIndexFromCharacterIndex(box.CaretIndex);
            int lines = box.LineCount;
            if (line >= 0 && lines > 0 && (down ? line < lines - 1 : line > 0)) return;

            int index = MyTasks.IndexOf(task);
            TaskItem? target;
            bool toDetails;
            if (down)
            {
                target = isTitle ? task : (index + 1 < MyTasks.Count ? MyTasks[index + 1] : null);
                toDetails = isTitle;
            }
            else
            {
                target = isDetails ? task : (index > 0 ? MyTasks[index - 1] : null);
                toDetails = !isDetails;
            }
            if (target == null) return; // First/last field of the list: nowhere to go

            // Keep the caret's horizontal position, like moving between lines of a text editor
            var caret = box.GetRectFromCharacterIndex(box.CaretIndex);
            double windowX = caret.IsEmpty ? double.NaN : box.TranslatePoint(new Point(caret.X, 0), this).X;

            e.Handled = true;
            FocusTaskField(target, toDetails, windowX, enterFromBelow: !down);
        }

        private void FocusTaskField(TaskItem task, bool details, double windowX, bool enterFromBelow)
        {
            TasksListView.ScrollIntoView(task);
            TasksListView.UpdateLayout();
            if (TasksListView.ItemContainerGenerator.ContainerFromItem(task) is not DependencyObject container) return;

            var title = FindNamed<System.Windows.Controls.TextBox>(container, "TaskTitleInput");
            var detailsBox = FindNamed<System.Windows.Controls.TextBox>(container, "TaskDetailsInput");
            if (title == null) return;

            // An empty details box only appears while its task is being edited, so focus the task first
            if (details && detailsBox != null && detailsBox.Visibility != Visibility.Visible)
            {
                title.Focus();
                TasksListView.UpdateLayout();
            }

            var box = details && detailsBox != null && detailsBox.Visibility == Visibility.Visible ? detailsBox : title;
            box.Focus();
            box.UpdateLayout();

            // Land on the first line coming from above, the last line coming from below, at the same x
            int length = box.Text?.Length ?? 0;
            int caretIndex = enterFromBelow ? length : 0;
            if (!double.IsNaN(windowX) && length > 0)
            {
                var lineRect = box.GetRectFromCharacterIndex(enterFromBelow ? length : 0);
                if (!lineRect.IsEmpty)
                {
                    double x = this.TranslatePoint(new Point(windowX, 0), box).X;
                    int hit = box.GetCharacterIndexFromPoint(new Point(x, lineRect.Top + lineRect.Height / 2), snapToText: true);
                    if (hit >= 0)
                    {
                        var hitRect = box.GetRectFromCharacterIndex(hit);
                        var hitEnd = box.GetRectFromCharacterIndex(hit, trailingEdge: true);
                        caretIndex = x > (hitRect.Left + hitEnd.Left) / 2 ? hit + 1 : hit;
                    }
                }
            }
            box.CaretIndex = Math.Min(caretIndex, length);
        }

        private static T? FindNamed<T>(DependencyObject root, string name) where T : FrameworkElement
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match && match.Name == name) return match;
                var deeper = FindNamed<T>(child, name);
                if (deeper != null) return deeper;
            }
            return null;
        }

        private TaskReorder _reorder;
        private bool _refreshAfterDrag = false;

        // Saves the order after a task was dragged to a new place
        private async void OnTaskReordered(TaskItem moved)
        {
            if (!Services.Sync.TaskSync.IsEnabled)
            {
                LocalDataManager.SaveTasks(MyTasks, AppConfig.Settings.SelectedListId);
                return;
            }

            var backend = _backend;
            if (backend == null || !IsSaved(moved)) return;

            var order = MyTasks.Where(IsSaved)
                               .Select(t => new Services.Sync.RemoteTask { Id = t.Id, Parent = t.ParentId })
                               .ToList();
            await RunSyncRequest(() => backend.ReorderTaskAsync(AppConfig.Settings.SelectedListId, order, moved.Id));
        }

        // Never throws: a failed refresh keeps the tasks already on screen instead of crashing the app
        public async Task SyncTasksFromRemote()
        {
            if (_backend == null) return;

            if (_reorder != null && _reorder.IsDragging)
            {
                _refreshAfterDrag = true;
                return;
            }

            // Two refreshes running at once would interleave their results, so queue one more pass instead
            if (_isSyncingTasks)
            {
                _syncRequested = true;
                return;
            }

            _isSyncingTasks = true;
            try
            {
                do
                {
                    _syncRequested = false;

                    // Changes made here go up first, so the download already includes them. If they can't
                    // be sent (offline), the server's copy is out of date: keep what's on screen instead.
                    if (!await FlushPendingAsync()) break;

                    await DownloadAndShowTasks();
                    Services.Sync.PendingTaskChanges.MarkOnline();
                }
                while (_syncRequested && _backend != null);
            }
            catch (Services.Sync.RemoteNotFoundException) when (AppConfig.Settings.SelectedListId != "@default")
            {
                // The selected list was deleted elsewhere, so fall back to the default list
                AppConfig.Settings.SelectedListId = "@default";
                AppConfig.Save();
                _isSyncingTasks = false;
                await SyncTasksFromRemote();
                await PopulateTrayMenu();
            }
            catch (Exception ex)
            {
                if (Services.Sync.PendingTaskChanges.IsOfflineError(ex)) Services.Sync.PendingTaskChanges.MarkOffline();
                await HandleSyncErrorAsync(ex);
            }
            finally
            {
                _isSyncingTasks = false;
                _lastRefresh = DateTime.Now;
            }
        }

        private async Task HandleSyncErrorAsync(Exception ex)
        {
            Debug.WriteLine($"Task sync request failed: {ex}");

            if (!Services.Sync.TaskSync.IsAuthError(ex) || _isHandlingExpiredSignIn) return;

            _isHandlingExpiredSignIn = true;
            try
            {
                string service = Services.Sync.TaskSync.ProviderName;
                await Services.Sync.TaskSync.ForgetSignInAsync();

                if (Services.Sync.TaskSync.Provider == Services.Sync.TaskSync.Google)
                {
                    var answer = System.Windows.MessageBox.Show(
                        "Your Google sign-in has expired.\n\nSign in again now?",
                        "TasksBar",
                        System.Windows.MessageBoxButton.YesNo,
                        System.Windows.MessageBoxImage.Warning);

                    if (answer == System.Windows.MessageBoxResult.Yes)
                    {
                        await InitializeSyncAsync();
                    }
                }
                else
                {
                    // An app password can't be renewed from here; it has to be entered again
                    System.Windows.MessageBox.Show(
                        $"{service} no longer accepts the saved app password (it may have been revoked).\n\n" +
                        "Open Settings → Behavior & Sync and connect again with a new app password.",
                        "TasksBar",
                        System.Windows.MessageBoxButton.OK,
                        System.Windows.MessageBoxImage.Warning);
                }
            }
            finally
            {
                _isHandlingExpiredSignIn = false;
            }
        }

        // Runs a single task-level sync call. A task that was already deleted or completed elsewhere
        // just gets refreshed away, and any other failure is reported instead of crashing.
        private async Task RunSyncRequest(Func<Task> request)
        {
            try
            {
                await request();
            }
            catch (Services.Sync.RemoteNotFoundException)
            {
                await SyncTasksFromRemote();
            }
            catch (Exception ex)
            {
                await HandleSyncErrorAsync(ex);
            }
        }

        private async Task DownloadAndShowTasks()
        {
            var downloaded = new List<TaskItem>();

            string? listId = await ResolveSelectedListAsync();
            if (listId != null)
            {
                var tasks = await _backend!.GetTasksAsync(listId, AppConfig.Settings.ShowCompletedTasks);
                foreach (var remote in tasks)
                {
                    if (string.IsNullOrWhiteSpace(remote.Title)) continue;

                    downloaded.Add(new TaskItem
                    {
                        Id = remote.Id,
                        Title = remote.Title,
                        Details = remote.Notes,
                        IsCompleted = remote.Completed,
                        Due = remote.Due,
                        ParentId = remote.Parent
                    });
                }

                // Changes queued while the download was running aren't in it yet
                foreach (var change in Services.Sync.PendingTaskChanges.For(listId))
                {
                    var match = downloaded.FirstOrDefault(t => t.Id == change.TaskId);
                    if (match == null) continue;
                    if (change.Kind == Services.Sync.TaskChangeKind.Delete) downloaded.Remove(match);
                    else
                    {
                        match.Title = change.Title;
                        match.Details = change.Notes;
                        match.IsCompleted = change.Completed;
                        match.Due = change.Due;
                    }
                }

                // A deleted task waiting for its undo to run out stays hidden
                if (_pendingDelete != null) downloaded.RemoveAll(t => t.Id == _pendingDelete.Task.Id);
            }

            // Only swap the visible list once everything has arrived
            ShowTasks(downloaded, listId ?? AppConfig.Settings.SelectedListId);
        }

        // The list whose tasks are on screen (null before any are shown)
        private string? _shownListId;
        private bool _applyingRemote;

        /// <summary>
        /// Shows these tasks, updating the ones already on screen in place instead of rebuilding the list,
        /// so a refresh doesn't flicker, lose the scroll position, or interrupt a task being edited.
        /// </summary>
        private void ShowTasks(List<TaskItem> incoming, string listId)
        {
            if (_shownListId != listId)
            {
                foreach (var old in MyTasks) old.PropertyChanged -= OnTaskPropertyChanged;
                MyTasks.Clear();
            }

            var editing = (Keyboard.FocusedElement as FrameworkElement)?.DataContext as TaskItem;
            var byId = new Dictionary<string, TaskItem>();
            foreach (var task in MyTasks)
                if (task.Id != null) byId.TryAdd(task.Id, task);

            // Tasks not on the server yet (being typed, or waiting to be sent) stay on top. One whose
            // create is no longer waiting has arrived with the download under its real id.
            var result = MyTasks.Where(t => t.Id == null || (Services.Sync.PendingTaskChanges.IsTemp(t.Id) && Services.Sync.PendingTaskChanges.IsWaiting(t.Id))).ToList();
            var seen = new HashSet<TaskItem>(result);

            _applyingRemote = true;
            try
            {
                foreach (var task in incoming)
                {
                    if (task.Id != null && byId.TryGetValue(task.Id, out var existing))
                    {
                        if (!seen.Add(existing)) continue;
                        if (existing != editing)
                        {
                            if (existing.Title != task.Title) existing.Title = task.Title;
                            if (existing.Details != task.Details) existing.Details = task.Details;
                            if (existing.IsCompleted != task.IsCompleted) existing.IsCompleted = task.IsCompleted;
                            if (existing.Due != task.Due) existing.Due = task.Due;
                            existing.ParentId = task.ParentId;
                        }
                        result.Add(existing);
                    }
                    else if (seen.Add(task))
                    {
                        task.PropertyChanged += OnTaskPropertyChanged;
                        result.Add(task);
                    }
                }
            }
            finally
            {
                _applyingRemote = false;
            }

            foreach (var gone in MyTasks.Where(t => !seen.Contains(t)).ToList())
                gone.PropertyChanged -= OnTaskPropertyChanged;

            // Move things into place with as few changes to the list as possible
            for (int i = 0; i < result.Count; i++)
            {
                int current = MyTasks.IndexOf(result[i]);
                if (current == i) continue;
                if (current >= 0) MyTasks.Move(current, i);
                else MyTasks.Insert(i, result[i]);
            }
            while (MyTasks.Count > result.Count) MyTasks.RemoveAt(MyTasks.Count - 1);

            _shownListId = listId;
            SaveShownTasks();
        }

        private void ShowCachedTasks()
        {
            string listId = AppConfig.Settings.SelectedListId;
            var cached = LocalDataManager.LoadCachedTasks(listId);
            if (_pendingDelete != null) cached.RemoveAll(t => t.Id == _pendingDelete.Task.Id);
            ShowTasks(cached, listId);
        }

        /// <summary>Saves what's on screen: the task file when sync is off, the offline cache when it's on.</summary>
        private void SaveShownTasks()
        {
            if (_shownListId == null || _shownListId != AppConfig.Settings.SelectedListId) return;
            if (Services.Sync.TaskSync.IsEnabled) LocalDataManager.SaveCachedTasks(MyTasks.Where(t => t.Id != null), _shownListId);
        }

        /// <summary>On the server already (not new, and not waiting to be created).</summary>
        private static bool IsSaved(TaskItem task) => task.Id != null && !Services.Sync.PendingTaskChanges.IsTemp(task.Id);

        /// <summary>Sends queued task changes. False when some are still waiting (offline, or not connected).</summary>
        private async Task<bool> FlushPendingAsync()
        {
            var backend = _backend;
            if (backend == null) return Services.Sync.PendingTaskChanges.Count == 0;
            try
            {
                return await Services.Sync.PendingTaskChanges.FlushAsync(backend, ex => Debug.WriteLine($"Task change dropped: {ex}"));
            }
            catch (Exception ex)
            {
                await HandleSyncErrorAsync(ex);
                return false;
            }
        }

        private void QueueChange(Services.Sync.TaskChangeKind kind, TaskItem item, string? listId = null)
        {
            Services.Sync.PendingTaskChanges.Add(new Services.Sync.TaskChange
            {
                Kind = kind,
                ListId = listId ?? AppConfig.Settings.SelectedListId,
                TaskId = item.Id,
                Title = item.Title ?? "",
                Notes = item.Details ?? "",
                Completed = item.IsCompleted,
                Due = item.Due
            });
        }

        // --- STAYING UP TO DATE ---
        // Changes made on other devices show up when the flyout opens (at most every 30 s) and every few
        // minutes in the background; a failed startup connection is retried the same way.

        private DateTime _lastRefresh = DateTime.MinValue;
        private System.Windows.Threading.DispatcherTimer? _refreshTimer;

        private void StartAutoRefresh()
        {
            _refreshTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMinutes(3) };
            _refreshTimer.Tick += async (s, e) => await AutoRefreshAsync(force: true);
            _refreshTimer.Start();

            // Back online: send what's waiting and catch up right away
            System.Net.NetworkInformation.NetworkChange.NetworkAvailabilityChanged += (s, e) =>
            {
                if (e.IsAvailable) Dispatcher.BeginInvoke(new Action(async () =>
                {
                    await Task.Delay(3000); // Give the connection a moment to settle
                    await AutoRefreshAsync(force: true);
                }));
            };
        }

        private void OnFlyoutOpened()
        {
            foreach (var task in MyTasks) task.RefreshDue(); // "Today" may have become "Yesterday"
            _ = AutoRefreshAsync(force: false);
        }

        private async Task AutoRefreshAsync(bool force)
        {
            if (!Services.Sync.TaskSync.IsEnabled || _isHandlingExpiredSignIn) return;

            if (_backend == null)
            {
                if (_retryConnect) await InitializeSyncAsync(interactive: false);
                return;
            }

            if (!force && DateTime.Now - _lastRefresh < TimeSpan.FromSeconds(30)) return;

            // Don't pull the list out from under someone typing a task
            bool editing = IsActive && Keyboard.FocusedElement is System.Windows.Controls.TextBox box && box.DataContext is TaskItem;
            if (editing || MyTasks.Any(t => t.Id == null)) return;

            _lastRefresh = DateTime.Now;
            await SyncTasksFromRemote();
            if (_backend != null && !Services.Sync.PendingTaskChanges.IsOffline)
            {
                try { await Services.StickyNoteSync.SyncAsync(); }
                catch (Exception ex) { Debug.WriteLine($"Note sync failed: {ex.Message}"); }
            }
        }

        // "Offline" / "2 changes waiting" in the header
        private void UpdateSyncStatus()
        {
            if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(new Action(UpdateSyncStatus)); return; }

            int waiting = Services.Sync.PendingTaskChanges.Count;
            bool offline = Services.Sync.TaskSync.IsEnabled && (Services.Sync.PendingTaskChanges.IsOffline || (_backend == null && _retryConnect));
            if (!offline && waiting == 0)
            {
                SyncStatus.Visibility = Visibility.Collapsed;
                return;
            }

            string changes = waiting == 1 ? "1 change waiting" : $"{waiting} changes waiting";
            SyncStatusIcon.Symbol = offline ? Wpf.Ui.Controls.SymbolRegular.CloudOff20 : Wpf.Ui.Controls.SymbolRegular.CloudArrowUp20;
            SyncStatusText.Text = offline ? (waiting > 0 ? "Offline · " + changes : "Offline") : "Syncing " + (waiting == 1 ? "1 change" : $"{waiting} changes");
            SyncStatus.Visibility = Visibility.Visible;
        }
        private void UpdatePinIcon()
        {
            // If pinned, show a filled pin. If unpinned, show an empty pin outline.
            PinButton.Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.Pin20)
            {
                Filled = AppConfig.Settings.StayOnTop
            };
        }

        private void PinButton_Click(object sender, RoutedEventArgs e)
        {
            // Toggle the setting
            AppConfig.Settings.StayOnTop = !AppConfig.Settings.StayOnTop;

            // Apply it to the window immediately
            this.Topmost = AppConfig.Settings.StayOnTop;

            // Update the visual icon
            UpdatePinIcon();

            // Remember it, otherwise the next launch reverts to whatever was last saved
            AppConfig.Save();
        }

        private void AddNote_Click(object sender, RoutedEventArgs e)
        {
            // Pass the coordinates so the window knows where to save itself!
            var noteWindow = new StickyNoteWindow(this.Left - 260, this.Top);
            noteWindow.Show();
        }
        private async Task TaskItem_PropertyChanged(TaskItem item, string propertyName)
        {
            if (!Services.Sync.TaskSync.IsEnabled)
            {
                // Assign a fake ID so UI logic doesn't break, then save to JSON
                if (item.Id == null) item.Id = Guid.NewGuid().ToString();
                LocalDataManager.SaveTasks(MyTasks, AppConfig.Settings.SelectedListId);
                return;
            }

            if (propertyName != nameof(TaskItem.Title) && propertyName != nameof(TaskItem.Details) &&
                propertyName != nameof(TaskItem.IsCompleted) && propertyName != nameof(TaskItem.Due)) return;

            // Every change goes through the queue: sent right away when online, kept until the
            // connection is back when not (see PendingTaskChanges)
            if (item.Id == null)
            {
                // A new task reaches the server once it has a title
                if (string.IsNullOrWhiteSpace(item.Title)) return;
                item.Id = Services.Sync.PendingTaskChanges.NewTempId();
                QueueChange(Services.Sync.TaskChangeKind.Create, item);
            }
            else if (string.IsNullOrWhiteSpace(item.Title))
            {
                // The title was erased: that deletes the task
                QueueChange(Services.Sync.TaskChangeKind.Delete, item);
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    item.PropertyChanged -= OnTaskPropertyChanged;
                    if (MyTasks.Contains(item)) MyTasks.Remove(item);
                }));
            }
            else
            {
                QueueChange(Services.Sync.TaskChangeKind.Update, item);
            }

            SaveShownTasks();
            await FlushPendingAsync();
        }

        // --- ADDING & DELETING ---


        /// <summary>
        /// Adds a finished task from outside the flyout (the Stream Deck plugin) to the given list, or to
        /// the shown list when <paramref name="listId"/> is empty. Returns an error message, or null.
        /// </summary>
        public async Task<string?> AddTaskFromOutsideAsync(string title, string details, string? listId)
        {
            bool toShownList = string.IsNullOrEmpty(listId) || listId == AppConfig.Settings.SelectedListId;
            TaskItem NewItem(string id)
            {
                var item = new TaskItem { Id = id, Title = title, Details = details ?? "", IsCompleted = false };
                item.PropertyChanged += OnTaskPropertyChanged;
                return item;
            }

            if (!Services.Sync.TaskSync.IsEnabled)
            {
                string target = toShownList ? AppConfig.Settings.SelectedListId : listId!;
                if (toShownList)
                {
                    MyTasks.Insert(0, NewItem(Guid.NewGuid().ToString()));
                    LocalDataManager.SaveTasks(MyTasks, target);
                }
                else
                {
                    var tasks = LocalDataManager.LoadTasks(target);
                    tasks.Insert(0, new TaskItem { Id = Guid.NewGuid().ToString(), Title = title, Details = details ?? "" });
                    LocalDataManager.SaveTasks(tasks, target);
                }
                return null;
            }

            if (_backend == null && !_retryConnect) return "TasksBar isn't signed in to your sync account";
            try
            {
                string? target = toShownList ? await ResolveSelectedListAsync() : listId;
                if (target == null) return "No task list to add to";

                // Queued like any other change, so it isn't lost when offline
                var item = NewItem(Services.Sync.PendingTaskChanges.NewTempId());
                QueueChange(Services.Sync.TaskChangeKind.Create, item, target);

                // Show it right away if that list is on screen (the user may have switched meanwhile)
                if (target == AppConfig.Settings.SelectedListId) MyTasks.Insert(0, item);
                await FlushPendingAsync();
                return null;
            }
            catch (Exception ex)
            {
                await HandleSyncErrorAsync(ex);
                return ex.Message;
            }
        }

        /// <summary>Shows a list in the flyout, like picking it from the tray menu (used by the Stream Deck plugin).</summary>
        public async void ShowListFromOutside(string listId)
        {
            AppConfig.Settings.SelectedListId = listId;
            AppConfig.Save();
            if (Services.Sync.TaskSync.IsEnabled) ShowCachedTasks();
            OpenFlyoutFromTray();
            if (Services.Sync.TaskSync.IsEnabled) await SyncTasksFromRemote();
            else LoadLocalTasks();
            await PopulateTrayMenu();
        }

        private void AddTaskTop_Click(object sender, RoutedEventArgs e)
        {
            var taskItem = new TaskItem { IsNew = true, Title = "", Details = "", IsCompleted = false };

            taskItem.PropertyChanged += OnTaskPropertyChanged;

            MyTasks.Insert(0, taskItem);

            // THE IRON WALL: Only save to local JSON if sync is completely OFF
            if (!Services.Sync.TaskSync.IsEnabled)
            {
                LocalDataManager.SaveTasks(MyTasks, AppConfig.Settings.SelectedListId);
            }

            TasksListView.ScrollIntoView(taskItem);
        }

        // Automatically puts the cursor in the Title box when a new task is created
        private void TaskTitleInput_Loaded(object sender, RoutedEventArgs e)
        {
            if (sender is Wpf.Ui.Controls.TextBox tb && tb.DataContext is TaskItem task && task.IsNew)
            {
                tb.Focus();
                task.IsNew = false; // Reset so it doesn't steal focus later
            }
        }

        // Cleans up blank tasks if you click away without typing anything
        private void TaskCard_LostFocus(object sender, RoutedEventArgs e)
        {
            if (sender is System.Windows.Controls.Border border && border.DataContext is TaskItem task)
            {
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    // If focus completely left the task card
                    if (!border.IsKeyboardFocusWithin)
                    {
                        // And it has no ID (never sent to Google) and no Title, delete it locally
                        if (task.Id == null && string.IsNullOrWhiteSpace(task.Title))
                        {
                            MyTasks.Remove(task);
                        }
                    }
                }), System.Windows.Threading.DispatcherPriority.Input);
            }
        }

        private void CompleteTask_MouseEnter(object sender, MouseEventArgs e)
        {
            Services.TaskSoundPlayer.PlayHover();
        }

        private async void CompleteTask_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is System.Windows.Controls.Primitives.ToggleButton btn && btn.Tag is TaskItem task)
            {
                // 1. Catch the click INSTANTLY before the layout has a chance to shift
                e.Handled = true;

                Services.TaskSoundPlayer.PlayClick();

                // 2. Safely force the previous text box to save its changes
                Keyboard.ClearFocus();

                // 3. Manually toggle the completion state since we intercepted the raw mouse click
                task.IsCompleted = !task.IsCompleted;
                btn.IsChecked = task.IsCompleted;

                // 4. Run your original completion logic
                if (task.IsCompleted)
                {
                    // Ripple + particle burst from the check circle
                    var center = btn.TranslatePoint(new Point(btn.ActualWidth / 2, btn.ActualHeight / 2), EffectsLayer);
                    var accent = (FindResource("AccentFillColorDefaultBrush") as SolidColorBrush)?.Color ?? Color.FromRgb(0x00, 0xD5, 0xE1);
                    TaskCompletionEffects.PlayBurst(EffectsLayer, center, accent);

                    // Let the checkmark and strikethrough register before the task leaves
                    await Task.Delay(900);
                    if (!task.IsCompleted) return;

                    // Slide the row away and close the gap smoothly instead of the list jumping
                    if (TasksListView.ItemContainerGenerator.ContainerFromItem(task) is FrameworkElement row)
                    {
                        btn.IsHitTestVisible = false; // Too late to undo once it's leaving
                        await TaskCompletionEffects.SlideOutAndCollapseAsync(row);
                    }

                    // Remove from UI (the completion itself was already saved/sent when IsCompleted changed)
                    int index = MyTasks.IndexOf(task);
                    if (index < 0) return; // A refresh already took it away
                    string listId = AppConfig.Settings.SelectedListId;
                    MyTasks.Remove(task);
                    if (!Services.Sync.TaskSync.IsEnabled) LocalDataManager.SaveTasks(MyTasks, listId);

                    ShowCustomToast(task.Title, undo: () => UndoComplete(task, index, listId));
                }
            }
        }

        private void MoreOptions_PreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (sender is Wpf.Ui.Controls.Button btn)
            {
                // Stop the layout shift
                e.Handled = true;
                Keyboard.ClearFocus();

                var menu = new System.Windows.Controls.ContextMenu();
                var deleteItem = new System.Windows.Controls.MenuItem { Header = "Delete" };

                deleteItem.Click += (s, args) =>
                {
                    if (btn.Tag is TaskItem taskToDelete)
                    {
                        Application.Current.Dispatcher.BeginInvoke(new Action(() => DeleteWithUndo(taskToDelete)),
                            System.Windows.Threading.DispatcherPriority.Background);
                    }
                };

                // "Move to..." opens the lists as a menu of their own at the mouse, instead of a submenu:
                // near the screen's edge a submenu opened up and to the left, and reaching it meant crossing
                // the other items, which closed it. The lists are fetched each time, so new lists show up.
                var moveItem = new System.Windows.Controls.MenuItem { Header = "Move to..." };

                if (btn.Tag is TaskItem taskToMove)
                {
                    // A new task that hasn't been saved yet has nothing to move
                    moveItem.IsEnabled = taskToMove.Id != null && (!Services.Sync.TaskSync.IsEnabled || (IsSaved(taskToMove) && _backend != null));

                    moveItem.Click += async (s, args) =>
                    {
                        menu.IsOpen = false;

                        // Filled before it opens, so Windows places it for its full size and keeps it on screen
                        var targets = await GetMoveTargetListsAsync();
                        var listMenu = new System.Windows.Controls.ContextMenu
                        {
                            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
                        };
                        if (targets.Count == 0)
                            listMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = "No other lists", IsEnabled = false });
                        else
                        {
                            listMenu.Items.Add(new System.Windows.Controls.MenuItem { Header = "Move to", IsEnabled = false, FontWeight = FontWeights.SemiBold });
                            foreach (var (listId, listTitle) in targets)
                            {
                                var listItem = new System.Windows.Controls.MenuItem { Header = listTitle };
                                listItem.Click += async (s2, args2) => await MoveTaskToList(taskToMove, listId, listTitle);
                                listMenu.Items.Add(listItem);
                            }
                        }
                        listMenu.IsOpen = true;
                    };
                }

                if (btn.Tag is TaskItem dueTask)
                {
                    var dueItem = new System.Windows.Controls.MenuItem
                    {
                        Header = "Due date",
                        Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.CalendarLtr16)
                    };
                    FillDueMenu(dueItem, dueTask, menu);
                    menu.Items.Add(dueItem);
                }
                menu.Items.Add(moveItem);
                menu.Items.Add(deleteItem);
                menu.PlacementTarget = btn;
                menu.IsOpen = true;
            }
        }

        // --- UNDO ---

        private void UndoComplete(TaskItem task, int index, string listId)
        {
            if (listId == AppConfig.Settings.SelectedListId && _shownListId == listId)
            {
                // Back where it was, then un-completed (which saves/sends it like any other change)
                if (!MyTasks.Contains(task)) MyTasks.Insert(Math.Min(index, MyTasks.Count), task);
                task.IsCompleted = false;
                return;
            }

            // Another list is on screen now: change it without showing it
            task.PropertyChanged -= OnTaskPropertyChanged;
            task.IsCompleted = false;
            if (Services.Sync.TaskSync.IsEnabled)
            {
                if (task.Id != null)
                {
                    QueueChange(Services.Sync.TaskChangeKind.Update, task, listId);
                    _ = FlushPendingAsync();
                }
            }
            else
            {
                var tasks = LocalDataManager.LoadTasks(listId);
                tasks.Insert(Math.Min(index, tasks.Count), task);
                LocalDataManager.SaveTasks(tasks, listId);
            }
        }

        private sealed record PendingDelete(TaskItem Task, int Index, string ListId);

        // A deleted task is only really deleted once its "Undo" has run out
        private PendingDelete? _pendingDelete;

        private void DeleteWithUndo(TaskItem task)
        {
            CommitPendingDelete();

            int index = MyTasks.IndexOf(task);
            if (index < 0) return;
            string listId = AppConfig.Settings.SelectedListId;
            MyTasks.Remove(task);

            if (!Services.Sync.TaskSync.IsEnabled)
            {
                // Local files: saved right away, and put back on undo
                task.PropertyChanged -= OnTaskPropertyChanged;
                LocalDataManager.SaveTasks(MyTasks, listId);
            }
            else if (task.Id == null)
            {
                return; // Never saved: nothing to delete or undo
            }

            var pending = new PendingDelete(task, index, listId);
            _pendingDelete = pending;
            ShowCustomToast(task.Title, "Task deleted", celebrate: false,
                undo: () => UndoDelete(pending),
                expired: () => { if (_pendingDelete == pending) CommitPendingDelete(); });
        }

        private void UndoDelete(PendingDelete pending)
        {
            if (Services.Sync.TaskSync.IsEnabled)
            {
                if (_pendingDelete != pending) return; // Already sent
                _pendingDelete = null;
                if (pending.ListId == AppConfig.Settings.SelectedListId && !MyTasks.Contains(pending.Task))
                    MyTasks.Insert(Math.Min(pending.Index, MyTasks.Count), pending.Task);
                return;
            }

            if (_pendingDelete == pending) _pendingDelete = null;
            if (pending.ListId == AppConfig.Settings.SelectedListId)
            {
                pending.Task.PropertyChanged += OnTaskPropertyChanged;
                MyTasks.Insert(Math.Min(pending.Index, MyTasks.Count), pending.Task);
                LocalDataManager.SaveTasks(MyTasks, pending.ListId);
            }
            else
            {
                var tasks = LocalDataManager.LoadTasks(pending.ListId);
                tasks.Insert(Math.Min(pending.Index, tasks.Count), pending.Task);
                LocalDataManager.SaveTasks(tasks, pending.ListId);
            }
        }

        // Sends the waiting delete now (its undo ran out, another task was deleted, or the app is closing)
        private void CommitPendingDelete()
        {
            var pending = _pendingDelete;
            if (pending == null) return;
            _pendingDelete = null;
            if (!Services.Sync.TaskSync.IsEnabled) return; // Local files were saved already

            pending.Task.PropertyChanged -= OnTaskPropertyChanged;
            QueueChange(Services.Sync.TaskChangeKind.Delete, pending.Task, pending.ListId);
            _ = FlushPendingAsync();
        }

        private void ToastUndo_Click(object sender, RoutedEventArgs e)
        {
            var undo = _toastUndo;
            _toastUndo = null;
            _toastExpired = null;
            HideToast();
            undo?.Invoke();
        }

        // --- DUE DATES ---

        private void FillDueMenu(System.Windows.Controls.ItemsControl parent, TaskItem task, System.Windows.Controls.ContextMenu menu)
        {
            var today = DateTime.Today;
            int toMonday = ((int)DayOfWeek.Monday - (int)today.DayOfWeek + 7) % 7;
            if (toMonday == 0) toMonday = 7;

            void AddChoice(string header, DateTime day)
            {
                var item = new System.Windows.Controls.MenuItem
                {
                    Header = $"{header}  ·  {day.ToString("ddd, MMM d", System.Globalization.CultureInfo.CurrentCulture)}",
                    IsCheckable = false,
                    FontWeight = task.Due == day ? FontWeights.SemiBold : FontWeights.Normal
                };
                item.Click += (s, e) => SetDue(task, day);
                parent.Items.Add(item);
            }

            AddChoice("Today", today);
            AddChoice("Tomorrow", today.AddDays(1));
            AddChoice("Next week", today.AddDays(toMonday));
            parent.Items.Add(new System.Windows.Controls.Separator());

            // Any other day
            var calendar = new System.Windows.Controls.Calendar
            {
                SelectedDate = task.Due,
                DisplayDate = task.Due ?? today,
                Margin = new Thickness(-8, 0, -8, 0)
            };
            calendar.SelectedDatesChanged += (s, e) =>
            {
                if (calendar.SelectedDate is DateTime picked && picked != task.Due)
                {
                    menu.IsOpen = false;
                    SetDue(task, picked);
                }
            };
            // The calendar keeps the mouse captured after a click, which would swallow the next one
            calendar.PreviewMouseUp += (s, e) => { if (Mouse.Captured is System.Windows.Controls.Calendar || Mouse.Captured is System.Windows.Controls.Primitives.CalendarItem) Mouse.Capture(null); };
            parent.Items.Add(new System.Windows.Controls.MenuItem { Header = calendar, StaysOpenOnClick = true, Padding = new Thickness(0) });

            if (task.HasDue)
            {
                parent.Items.Add(new System.Windows.Controls.Separator());
                var remove = new System.Windows.Controls.MenuItem
                {
                    Header = "Remove due date",
                    Icon = new Wpf.Ui.Controls.SymbolIcon(Wpf.Ui.Controls.SymbolRegular.Dismiss16)
                };
                remove.Click += (s, e) => SetDue(task, null);
                parent.Items.Add(remove);
            }
        }

        private void SetDue(TaskItem task, DateTime? due)
        {
            if (task.Due == due) return;
            task.Due = due; // Saved/sent through the usual property-change path
            if (!Services.Sync.TaskSync.IsEnabled && task.Id != null) LocalDataManager.SaveTasks(MyTasks, AppConfig.Settings.SelectedListId);
        }

        // Clicking a task's due date opens the same choices
        private void DueChip_Click(object sender, MouseButtonEventArgs e)
        {
            if (sender is not FrameworkElement chip || chip.DataContext is not TaskItem task) return;
            e.Handled = true;
            var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = chip, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
            FillDueMenu(menu, task, menu);
            menu.IsOpen = true;
        }

        // --- DRAG A TASK TO ANOTHER LIST ---
        // While a task is dragged, the window widens to show the other lists' names beside the tasks
        // (on the side toward the middle of the screen); dropping the task on one moves it there.

        private List<(string Id, string Title)>? _dropTargets;   // last lists seen, so the names show instantly
        private string? _dropTargetsFor;                         // the list that was shown when they were fetched
        private DateTime _dropTargetsAt;
        private bool _loadingDropTargets;
        private System.Windows.Controls.Border? _hoverDropTarget;

        private bool _railShown;
        private bool _railOnLeft;
        private double _railRestoreLeft, _railRestoreWidth;
        private System.Windows.Threading.DispatcherTimer? _railHideTimer;

        private void SetUpDragToList()
        {
            _reorder.CanMoveToList = task => task.Id != null && (!Services.Sync.TaskSync.IsEnabled || (IsSaved(task) && _backend != null));
            _reorder.DragStarted += task =>
            {
                if (_reorder.CanMoveToList?.Invoke(task) != true) return;
                ShowListRail();
                _ = LoadDropTargetsAsync();
            };
            _reorder.IsOverListTargets = IsOverListRail;
            _reorder.ListModeHover = HoverDropTarget;
            _reorder.ListModeDrop = DropOnList;
            _reorder.ListModeEnded += () =>
            {
                if (_hoverDropTarget != null) SetDropTargetHover(_hoverDropTarget, false);
                _hoverDropTarget = null;
            };

            // Fetched ahead of time, so the names are there the moment a drag starts
            this.Activated += (s, e) =>
            {
                if (DateTime.Now - _dropTargetsAt > TimeSpan.FromMinutes(2) || _dropTargetsFor != AppConfig.Settings.SelectedListId)
                    _ = LoadDropTargetsAsync();
            };
        }

        private async Task LoadDropTargetsAsync()
        {
            if (_loadingDropTargets) return;
            _loadingDropTargets = true;
            try
            {
                string listId = AppConfig.Settings.SelectedListId;
                var lists = await GetMoveTargetListsAsync();
                // A failed fetch comes back empty: keep the lists we already had
                if (lists.Count == 0 && Services.Sync.TaskSync.IsEnabled && _dropTargets?.Count > 0 && _dropTargetsFor == listId) return;
                bool changed = _dropTargets == null || _dropTargetsFor != listId || !_dropTargets.SequenceEqual(lists);
                _dropTargets = lists;
                _dropTargetsFor = listId;
                _dropTargetsAt = DateTime.Now;
                if (_railShown && changed) FillDropTargets();
            }
            finally { _loadingDropTargets = false; }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out NativeRect rect);

        private const double RailWidth = 170;
        private NativeRect _railBaseRect;          // the window without the names, in pixels
        private double _railScale = 1;
        private double _railFrom, _railTo, _railWidthNow;
        private TimeSpan _railDuration;
        private readonly Stopwatch _railClock = new Stopwatch();
        private bool _railAnimating;
        private Action? _railDone;

        private void ShowListRail()
        {
            _railHideTimer?.Stop();
            if (_railShown)
            {
                // Was sliding back in: slide out again from where it is
                AnimateRail(RailWidth, TimeSpan.FromMilliseconds(220), null);
                return;
            }

            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out _railBaseRect)) return;
            _railShown = true;
            _railScale = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
            _railRestoreLeft = Left;
            _railRestoreWidth = Width;

            FillDropTargets();
            ListDropScroll.ScrollToTop();

            // Toward the middle of the screen, where there's room
            var area = System.Windows.Forms.Screen.FromHandle(hwnd).WorkingArea;
            _railOnLeft = (_railBaseRect.Left + _railBaseRect.Right) / 2.0 > area.Left + area.Width / 2.0;

            System.Windows.Controls.Grid.SetColumn(ListRail, _railOnLeft ? 0 : 2);
            ListRail.BorderThickness = _railOnLeft ? new Thickness(0, 0, 1, 0) : new Thickness(1, 0, 0, 0);
            // The names stay against the tasks, so widening uncovers them as if sliding out from behind
            ListRailContent.HorizontalAlignment = _railOnLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            ListRail.Width = 0;
            _railWidthNow = 0;
            ListRail.Visibility = Visibility.Visible;
            // While it slides, the window's size comes from the frames below rather than from WPF
            Width = double.NaN;

            AnimateRail(RailWidth, TimeSpan.FromMilliseconds(220), null);
        }

        // After the dropped card has finished landing (or shrinking into a list)
        private void HideListRail()
        {
            if (!_railShown) return;
            if (_railHideTimer == null)
            {
                _railHideTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
                _railHideTimer.Tick += (s, e) =>
                {
                    _railHideTimer.Stop();
                    if (!_railShown || _reorder.IsDragging) return;
                    _hoverDropTarget = null;
                    AnimateRail(0, TimeSpan.FromMilliseconds(240), () =>
                    {
                        _railShown = false;
                        ListRail.Visibility = Visibility.Collapsed;
                        // Exactly back where it was
                        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out var now))
                            SetWindowPos(hwnd, IntPtr.Zero, _railBaseRect.Left, now.Top, _railBaseRect.Right - _railBaseRect.Left, now.Bottom - now.Top, 0x0004 | 0x0010);
                        Width = _railRestoreWidth;
                        Left = _railRestoreLeft;
                    });
                };
            }
            _railHideTimer.Stop();
            _railHideTimer.Start();
        }

        // The window's width is animated a frame at a time, growing (or shrinking) on the names' side
        private void AnimateRail(double to, TimeSpan duration, Action? done)
        {
            _railFrom = _railWidthNow;
            _railTo = to;
            _railDuration = duration;
            _railDone = done;
            _railClock.Restart();
            if (!_railAnimating)
            {
                _railAnimating = true;
                System.Windows.Media.CompositionTarget.Rendering += OnRailFrame;
            }
        }

        private void OnRailFrame(object? sender, EventArgs e)
        {
            double t = Math.Min(1, _railClock.Elapsed.TotalMilliseconds / _railDuration.TotalMilliseconds);
            // Out: quick start, gentle stop. In: gentle both ends
            double eased = _railTo > _railFrom
                ? 1 - Math.Pow(1 - t, 3)
                : (t < 0.5 ? 4 * t * t * t : 1 - Math.Pow(-2 * t + 2, 3) / 2);
            SetRailWidth(_railFrom + (_railTo - _railFrom) * eased);

            if (t >= 1)
            {
                System.Windows.Media.CompositionTarget.Rendering -= OnRailFrame;
                _railAnimating = false;
                var done = _railDone;
                _railDone = null;
                done?.Invoke();
            }
        }

        private void SetRailWidth(double width)
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var now)) return;

            // Whole pixels, so the tasks' edge doesn't wobble as the window grows on the other side
            int extra = (int)Math.Round(width * _railScale);
            int left = _railOnLeft ? _railBaseRect.Left - extra : _railBaseRect.Left;
            int fullWidth = _railBaseRect.Right - _railBaseRect.Left + extra;

            _railWidthNow = width;
            ListRail.Width = extra / _railScale;
            ListRailContent.Opacity = Math.Min(1, width / RailWidth * 1.6);

            const uint SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
            SetWindowPos(hwnd, IntPtr.Zero, left, now.Top, fullWidth, now.Bottom - now.Top, SWP_NOZORDER | SWP_NOACTIVATE);
        }

        // Over the names, or past them at the window's edge
        private bool IsOverListRail(Point layerPoint)
        {
            if (!_railShown || ListRail.ActualWidth <= 0) return false;
            var p = DragLayer.TranslatePoint(layerPoint, ListRail);
            return _railOnLeft ? p.X <= ListRail.ActualWidth : p.X >= 0;
        }

        private void FillDropTargets()
        {
            ListDropTargets.Children.Clear();
            _hoverDropTarget = null;

            var targets = _dropTargetsFor == AppConfig.Settings.SelectedListId ? _dropTargets : null;
            if (targets == null || targets.Count == 0)
            {
                var message = new System.Windows.Controls.TextBlock
                {
                    Text = targets == null ? "Loading lists..." : "No other lists",
                    FontSize = 13,
                    Margin = new Thickness(2, 4, 0, 0)
                };
                message.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                ListDropTargets.Children.Add(message);
                return;
            }

            foreach (var target in targets)
            {
                var text = new System.Windows.Controls.TextBlock
                {
                    Text = target.Title,
                    FontSize = 13,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                var chip = new System.Windows.Controls.Border
                {
                    Tag = target,
                    Child = text,
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8, 10, 8),
                    Margin = new Thickness(0, 0, 0, 4),
                    BorderThickness = new Thickness(1),
                    RenderTransformOrigin = new Point(0.5, 0.5),
                    RenderTransform = new System.Windows.Media.ScaleTransform(1, 1)
                };
                chip.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "ControlFillColorDefaultBrush");
                chip.SetResourceReference(System.Windows.Controls.Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");
                ListDropTargets.Children.Add(chip);
            }
        }

        private System.Windows.Controls.Border? DropTargetAt(Point layerPoint)
        {
            if (!_railShown) return null;

            // Lists scrolled out of view don't count
            var inScroll = DragLayer.TranslatePoint(layerPoint, ListDropScroll);
            if (inScroll.X < 0 || inScroll.Y < 0 || inScroll.X > ListDropScroll.ActualWidth || inScroll.Y > ListDropScroll.ActualHeight) return null;

            foreach (var chip in ListDropTargets.Children.OfType<System.Windows.Controls.Border>())
            {
                var p = DragLayer.TranslatePoint(layerPoint, chip);
                if (p.X >= 0 && p.Y >= 0 && p.X <= chip.ActualWidth && p.Y <= chip.ActualHeight) return chip;
            }
            return null;
        }

        private void HoverDropTarget(Point layerPoint)
        {
            var chip = DropTargetAt(layerPoint);
            if (chip != _hoverDropTarget)
            {
                if (_hoverDropTarget != null) SetDropTargetHover(_hoverDropTarget, false);
                _hoverDropTarget = chip;
                if (chip != null) SetDropTargetHover(chip, true);
            }

            // Near the top or bottom, scroll to the lists that don't fit
            var inScroll = DragLayer.TranslatePoint(layerPoint, ListDropScroll);
            if (inScroll.X >= 0 && inScroll.X <= ListDropScroll.ActualWidth)
            {
                if (inScroll.Y < 24) ListDropScroll.ScrollToVerticalOffset(ListDropScroll.VerticalOffset - 12);
                else if (inScroll.Y > ListDropScroll.ActualHeight - 24) ListDropScroll.ScrollToVerticalOffset(ListDropScroll.VerticalOffset + 12);
            }
        }

        private static void SetDropTargetHover(System.Windows.Controls.Border chip, bool hover)
        {
            chip.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, hover ? "AccentFillColorDefaultBrush" : "ControlFillColorDefaultBrush");
            if (chip.Child is System.Windows.Controls.TextBlock text)
                text.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, hover ? "TextOnAccentFillColorPrimaryBrush" : "TextFillColorPrimaryBrush");
            if (chip.RenderTransform is System.Windows.Media.ScaleTransform scale)
            {
                var grow = new System.Windows.Media.Animation.DoubleAnimation(hover ? 1.04 : 1, TimeSpan.FromMilliseconds(120));
                scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, grow);
                scale.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, grow);
            }
        }

        private Point? DropOnList(TaskItem task, Point layerPoint)
        {
            if (DropTargetAt(layerPoint) is not System.Windows.Controls.Border chip || chip.Tag is not ValueTuple<string, string> target) return null;
            var centre = chip.TranslatePoint(new Point(chip.ActualWidth / 2, chip.ActualHeight / 2), DragLayer);
            _ = MoveTaskToList(task, target.Item1, target.Item2);
            return centre;
        }

        // Every list except the one being shown (and the hidden sticky notes list)
        private async Task<List<(string Id, string Title)>> GetMoveTargetListsAsync()
        {
            var targets = new List<(string Id, string Title)>();

            if (Services.Sync.TaskSync.IsEnabled)
            {
                var backend = _backend;
                if (backend == null) return targets;
                try
                {
                    foreach (var lst in await backend.GetListsAsync())
                    {
                        if (lst.Id == AppConfig.Settings.SelectedListId || Services.StickyNoteSync.IsNotesList(lst.Id, lst.Title)) continue;
                        targets.Add((lst.Id, lst.Title));
                    }
                }
                catch (Exception ex)
                {
                    await HandleSyncErrorAsync(ex);
                }
            }
            else
            {
                foreach (var lst in LocalDataManager.GetLocalLists())
                {
                    if (lst.Id == AppConfig.Settings.SelectedListId) continue;
                    targets.Add((lst.Id, lst.Title));
                }
            }

            return targets;
        }

        private async Task MoveTaskToList(TaskItem task, string destinationListId, string destinationTitle)
        {
            string sourceListId = AppConfig.Settings.SelectedListId;
            bool moved = false;

            // Leaves the list right away (it comes back if the move fails), so a dropped task doesn't linger
            int index = MyTasks.IndexOf(task);
            if (index >= 0)
            {
                task.PropertyChanged -= OnTaskPropertyChanged;
                MyTasks.Remove(task);
            }

            if (Services.Sync.TaskSync.IsEnabled)
            {
                var backend = _backend;
                if (backend == null || !IsSaved(task)) return;

                await RunSyncRequest(async () =>
                {
                    await backend.MoveTaskAsync(sourceListId, task.Id, destinationListId);
                    moved = true;
                });

                if (!moved && _backend != null)
                {
                    System.Windows.MessageBox.Show(
                        $"Couldn't move \"{task.Title}\" to {destinationTitle}.\n\nCheck your connection and try again.",
                        "TasksBar", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                }
            }
            else
            {
                var destinationTasks = LocalDataManager.LoadTasks(destinationListId);
                destinationTasks.Insert(0, task);
                LocalDataManager.SaveTasks(destinationTasks, destinationListId);
                moved = true;
            }

            // The list may have changed while the request was running
            bool sameList = AppConfig.Settings.SelectedListId == sourceListId;
            if (!moved)
            {
                if (index >= 0 && sameList && !MyTasks.Contains(task))
                {
                    MyTasks.Insert(Math.Min(index, MyTasks.Count), task);
                    task.PropertyChanged += OnTaskPropertyChanged;
                }
                return;
            }

            if (sameList)
            {
                // A refresh during the request may have brought it back
                if (MyTasks.Remove(task)) task.PropertyChanged -= OnTaskPropertyChanged;
                if (!Services.Sync.TaskSync.IsEnabled)
                {
                    LocalDataManager.SaveTasks(MyTasks, sourceListId);
                }
            }

            ShowCustomToast(task.Title, $"Moved to {destinationTitle}", celebrate: false);
        }

        // --- WINDOW MANAGEMENT & CALCULATED ANIMATIONS ---

        private void Settings_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsWindow != null && _settingsWindow.IsLoaded)
            {
                _settingsWindow.Focus();
                return;
            }

            _isOpeningSettings = true;

            // Remember which sync account was in use, to notice a switch (e.g. Google to Tasks.org)
            bool previousSyncState = Services.Sync.TaskSync.IsEnabled;
            string previousAccount = Services.Sync.TaskSync.AccountKey;

            _settingsWindow = new SettingsWindow();

            _settingsWindow.Closed += async (s, args) =>
            {
                Services.Themes.ApplyBackdrop(this);
                this.Topmost = AppConfig.Settings.StayOnTop;
                _currentPosition = AppConfig.Settings.Position;
                UpdatePinIcon();
                PlaySlideAnimation();

                if (Services.Sync.TaskSync.IsEnabled)
                {
                    bool accountChanged = previousAccount != Services.Sync.TaskSync.AccountKey;

                    // Picks up a Google login made in Settings without opening the browser again
                    if (_backend == null && !accountChanged) Services.Sync.TaskSync.ConnectWithoutPrompt();

                    if (accountChanged)
                    {
                        // Waiting changes belong to the old account's tasks
                        Services.Sync.PendingTaskChanges.Clear();
                        _shownListId = null;
                    }

                    if (_backend == null || accountChanged)
                    {
                        // Not connected yet, or a different service/account was chosen: run the full init
                        await InitializeSyncAsync();
                    }
                    else
                    {
                        // Otherwise, just refresh the list!
                        await SyncTasksFromRemote();
                        await PopulateTrayMenu();
                        await Services.StickyNoteSync.SyncAsync();
                    }
                }
                else if (previousSyncState)
                {
                    Services.Sync.TaskSync.Disconnect();
                    _retryConnect = false;
                    UpdateSyncStatus();
                    foreach (var old in MyTasks) old.PropertyChanged -= OnTaskPropertyChanged;
                    MyTasks.Clear();
                    _shownListId = null;
                    LoadLocalTasks(); // Show the local lists if they just turned sync off
                }
            };

            _settingsWindow.Show();
            _isOpeningSettings = false;
        }
        private void TaskTitleInput_KeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                // 1. Clear the keyboard focus to force the current task to save
                Keyboard.ClearFocus();

                // 2. Wait a split second, then click the "Add Task" button for them
                Application.Current.Dispatcher.BeginInvoke(new Action(() =>
                {
                    AddTaskTop_Click(null, null);
                }), System.Windows.Threading.DispatcherPriority.Background);

                e.Handled = true;
            }
        }
        private void RootGrid_MouseDown(object sender, MouseButtonEventArgs e)
        {
            // Same kill-switch for when you click the empty space inside the app
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(this), null);
            Keyboard.ClearFocus();
        }
        private void Window_StateChanged(object sender, EventArgs e)
        {
            if (this.WindowState == WindowState.Normal)
            {
                PlaySlideAnimation();
            }
            else if (this.WindowState == WindowState.Minimized)
            {
                // Force memory flush immediately upon OS minimization
                FlushMemory();
            }
        }
        private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!AppConfig.Settings.IsLocked && e.ChangedButton == MouseButton.Left)
            {
                // 1. CLEAR the animation locks! 
                // This forces Windows to release the coordinates so DragMove can properly update them.
                this.BeginAnimation(Window.TopProperty, null);
                this.BeginAnimation(Window.OpacityProperty, null);

                // 2. Start the drag operation (Pauses code until you let go of the mouse)
                this.DragMove();

                // 3. Save the exact, true location to our memory variables
                _isCustomDragged = true;
                _customLeft = this.Left;
                _customTop = this.Top;
            }
        }
        private void Window_Deactivated(object sender, EventArgs e)
        {
            FocusManager.SetFocusedElement(FocusManager.GetFocusScope(this), null);
            Keyboard.ClearFocus();

            // Check if the settings window is currently open
            bool isSettingsOpen = _settingsWindow != null && _settingsWindow.IsLoaded;

            // This perfectly translates to: "If unfocused AND not pinned"
            if (!AppConfig.Settings.StayOnTop && !_isOpeningSettings)
            {
                // Temporarily force the window to stay on top so it doesn't 
                // get hidden behind the app you just clicked while it tries to animate!
                this.Topmost = true;

                // Trigger the sleek exit animation
                PlaySlideOutAnimation();
            }
        }
        private void Window_Activated(object sender, EventArgs e)
        {
            // Windows 11 intentionally drops Acrylic when a window loses focus. 
            // Sometimes it "forgets" to redraw it when focus returns. 
            // Toggling to None and back instantly forces the DWM to redraw the blur!

            Services.Themes.ApplyBackdrop(this);
        }
        private bool _anchoredToTaskbar;

        // Where TasksBar's widget sits in the taskbar, and the free area of its monitor, in this window's units (DIPs)
        private bool TryGetTaskbarAnchor(out double centerX, out double top, out double bottom, out Rect workArea)
        {
            centerX = top = bottom = 0;
            workArea = SystemParameters.WorkArea;
            if (!AppConfig.Settings.ShowInTaskbar) return false;
            if (Services.TaskbarWidget.ScreenBounds is not Int32Rect px || px.Width <= 0) return false;

            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null) return false;
            var fromDevice = source.CompositionTarget.TransformFromDevice;

            var topLeft = fromDevice.Transform(new Point(px.X, px.Y));
            var bottomRight = fromDevice.Transform(new Point(px.X + px.Width, px.Y + px.Height));
            centerX = (topLeft.X + bottomRight.X) / 2;
            top = topLeft.Y;
            bottom = bottomRight.Y;

            // The widget may be on another monitor's taskbar
            var area = System.Windows.Forms.Screen.FromRectangle(new System.Drawing.Rectangle(px.X, px.Y, px.Width, px.Height)).WorkingArea;
            workArea = new Rect(fromDevice.Transform(new Point(area.Left, area.Top)), fromDevice.Transform(new Point(area.Right, area.Bottom)));
            return true;
        }

        private void PlaySlideAnimation()
        {
            var desktopWorkingArea = SystemParameters.WorkArea;
            double finalLeft = 0;
            double finalTop = 0;
            double startTop = 0;

            // 0. With TasksBar shown in the taskbar, open right above it, like Windows' own taskbar flyouts
            _anchoredToTaskbar = TryGetTaskbarAnchor(out double anchorCenter, out double anchorTop, out double anchorBottom, out Rect anchorArea);
            if (_anchoredToTaskbar)
            {
                desktopWorkingArea = anchorArea;
                finalLeft = anchorCenter - (this.Width / 2);
                finalLeft = Math.Max(desktopWorkingArea.Left + 12, Math.Min(finalLeft, desktopWorkingArea.Right - this.Width - 12));

                if (anchorTop >= desktopWorkingArea.Top + (desktopWorkingArea.Height / 2))
                {
                    finalTop = Math.Min(anchorTop, desktopWorkingArea.Bottom) - this.Height - 12;
                    startTop = finalTop + 50;
                }
                else // A taskbar along the top of the screen
                {
                    finalTop = Math.Max(anchorBottom, desktopWorkingArea.Top) + 12;
                    startTop = finalTop - 50;
                }
            }
            // 1. Check if the user dragged it to a custom spot
            else if (_isCustomDragged)
            {
                finalLeft = _customLeft;
                finalTop = _customTop;

                // Smart animation direction based on where you dragged it
                if (finalTop < (desktopWorkingArea.Height / 2))
                    startTop = finalTop - 50; // Top half of screen -> slide down
                else
                    startTop = finalTop + 50; // Bottom half of screen -> slide up
            }
            // 2. Otherwise, use the standard Settings grid
            else
            {
                if (_currentPosition == WidgetPosition.TopLeft || _currentPosition == WidgetPosition.BottomLeft)
                    finalLeft = desktopWorkingArea.Left + 12;
                else if (_currentPosition == WidgetPosition.TopCenter || _currentPosition == WidgetPosition.BottomCenter)
                    finalLeft = desktopWorkingArea.Left + (desktopWorkingArea.Width / 2) - (this.Width / 2);
                else
                    finalLeft = desktopWorkingArea.Right - this.Width - 12;

                if (_currentPosition == WidgetPosition.TopLeft || _currentPosition == WidgetPosition.TopCenter || _currentPosition == WidgetPosition.TopRight)
                {
                    finalTop = desktopWorkingArea.Top + 12;
                    startTop = finalTop - 50;
                }
                else
                {
                    finalTop = desktopWorkingArea.Bottom - this.Height - 12;
                    startTop = finalTop + 50;
                }
            }

            this.Left = finalLeft;

            CubicEase cubicEaseOut = new CubicEase { EasingMode = EasingMode.EaseOut };

            DoubleAnimation slideAnim = new DoubleAnimation()
            {
                From = startTop,
                To = finalTop,
                Duration = new Duration(TimeSpan.FromMilliseconds(350)),
                EasingFunction = cubicEaseOut
            };

            DoubleAnimation fadeAnim = new DoubleAnimation()
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(250)),
                EasingFunction = cubicEaseOut
            };

            this.BeginAnimation(Window.TopProperty, slideAnim);
            this.BeginAnimation(Window.OpacityProperty, fadeAnim);
        }
        private void PlaySlideOutAnimation()
        {
            var desktopWorkingArea = SystemParameters.WorkArea;
            double startTop = this.Top; // Start from wherever it currently is
            double finalTop = 0;

            // Recalculate the "hidden" position based on where it is on the screen
            if (_anchoredToTaskbar)
            {
                // Back down into the taskbar (or up, for a taskbar along the top)
                bool belowIsTaskbar = Services.TaskbarWidget.ScreenBounds is not Int32Rect px ||
                    System.Windows.Forms.Screen.FromRectangle(new System.Drawing.Rectangle(px.X, px.Y, Math.Max(1, px.Width), Math.Max(1, px.Height))).Bounds is var screen &&
                    px.Y > screen.Top + screen.Height / 2;
                finalTop = belowIsTaskbar ? this.Top + 50 : this.Top - 50;
            }
            else if (_isCustomDragged)
            {
                if (this.Top < (desktopWorkingArea.Height / 2))
                    finalTop = this.Top - 50; // Top half -> slide up
                else
                    finalTop = this.Top + 50; // Bottom half -> slide down
            }
            else
            {
                if (_currentPosition == WidgetPosition.TopLeft || _currentPosition == WidgetPosition.TopCenter || _currentPosition == WidgetPosition.TopRight)
                    finalTop = this.Top - 50;
                else
                    finalTop = this.Top + 50;
            }

            // EaseIn makes it start slow and accelerate out (perfect for exit animations)
            CubicEase cubicEaseIn = new CubicEase { EasingMode = EasingMode.EaseIn };

            DoubleAnimation slideAnim = new DoubleAnimation()
            {
                From = startTop,
                To = finalTop,
                Duration = new Duration(TimeSpan.FromMilliseconds(200)), // Slightly faster exit feels snappier
                EasingFunction = cubicEaseIn
            };

            DoubleAnimation fadeAnim = new DoubleAnimation()
            {
                From = 1,
                To = 0,
                Duration = new Duration(TimeSpan.FromMilliseconds(150)),
                EasingFunction = cubicEaseIn
            };

            // Wait for the fade out to finish, THEN completely hide and flush the RAM
            fadeAnim.Completed += (s, args) =>
            {
                HideAndFlushMemory();
            };

            this.BeginAnimation(Window.TopProperty, slideAnim);
            this.BeginAnimation(Window.OpacityProperty, fadeAnim);
        }
        public async Task PopulateTrayMenu()
        {
            // 1. Fetch the data on the background thread FIRST
            List<Services.Sync.RemoteList>? remoteLists = null;
            var backend = _backend;

            if (Services.Sync.TaskSync.IsEnabled && backend != null)
            {
                try
                {
                    remoteLists = await backend.GetListsAsync();
                }
                catch { /* Failsafe if offline */ }
            }

            // 2. Build the menu strictly on the main thread
            Application.Current.Dispatcher.Invoke(() =>
            {
                _trayMenu.Items.Clear();

                if (Services.Sync.TaskSync.IsEnabled && backend != null)
                {
                    if (remoteLists != null)
                    {
                        foreach (var lst in remoteLists)
                        {
                            if (Services.StickyNoteSync.IsNotesList(lst.Id, lst.Title)) continue;
                            var item = CreateTrayListItem(lst.Title, lst.Id == AppConfig.Settings.SelectedListId);
                            item.Click += async (s, e) =>
                            {
                                AppConfig.Settings.SelectedListId = lst.Id;
                                AppConfig.Save();
                                ShowCachedTasks();
                                await SyncTasksFromRemote();
                                await PopulateTrayMenu();
                                OpenFlyoutFromTray();
                            };
                            _trayMenu.Items.Add(item);
                        }
                    }
                }
                else
                {
                    var localLists = LocalDataManager.GetLocalLists();
                    foreach (var lst in localLists)
                    {
                        var item = CreateTrayListItem(lst.Title, lst.Id == AppConfig.Settings.SelectedListId);
                        item.Click += async (s, e) =>
                        {
                            AppConfig.Settings.SelectedListId = lst.Id;
                            AppConfig.Save();
                            LoadLocalTasks();
                            await PopulateTrayMenu();
                            OpenFlyoutFromTray();
                        };
                        _trayMenu.Items.Add(item);
                    }
                }

                _trayMenu.Items.Add(new System.Windows.Controls.Separator());
                _trayMenu.Items.Add(_notesTrayItem);
                _trayMenu.Items.Add(CreateExitTrayItem());
            });
        }
        public void OpenFlyoutFromTray()
        {
            Application.Current.Dispatcher.Invoke(() =>
            {
                this.Show();
                this.Activate();
                this.Focus();
                PlaySlideAnimation();
                OnFlyoutOpened();
            });
        }
        private int _toastCounter = 0;
        private int _comboCount = 0;
        private DateTime _lastCompletionToast = DateTime.MinValue;
        private static readonly Random _toastRandom = new Random();
        private static readonly string[] _cheers =
        {
            "Task completed", "Nice work!", "Done!", "Crushed it!", "One less thing!", "Great job!", "Nailed it!", "Checked off!"
        };

        /// <summary>
        /// Shows the toast at the bottom of the flyout. Completions (<paramref name="celebrate"/>) get the full
        /// treatment: springy pop, check badge drawing in, a shine sweep, confetti and a combo counter when
        /// several tasks are finished in a row. Other messages (like "Moved to...") use a calmer version.
        /// </summary>
        private Action? _toastUndo;
        private Action? _toastExpired;

        private async void ShowCustomToast(string title, string header = null, bool celebrate = true, Action? undo = null, Action? expired = null)
        {
            // A toast being replaced has run out as far as its undo is concerned
            var previousExpired = _toastExpired;
            _toastExpired = expired;
            _toastUndo = undo;
            previousExpired?.Invoke();

            ToastUndoButton.Visibility = undo != null ? Visibility.Visible : Visibility.Collapsed;
            CustomToastPopup.IsHitTestVisible = undo != null;

            _toastCounter++;
            int currentToast = _toastCounter;
            var accent = (TryFindResource("AccentFillColorDefaultBrush") as SolidColorBrush)?.Color ?? Color.FromRgb(0x00, 0x78, 0xD4);

            if (celebrate)
            {
                var now = DateTime.Now;
                _comboCount = (now - _lastCompletionToast).TotalSeconds < 10 ? _comboCount + 1 : 1;
                _lastCompletionToast = now;
            }
            bool combo = celebrate && _comboCount >= 2;

            ToastHeader.Text = header ?? (_comboCount switch
            {
                2 => "Double!",
                3 => "Triple!",
                >= 4 => "On a roll!",
                _ => _cheers[_toastRandom.Next(_cheers.Length)]
            });
            ToastTaskTitle.Text = title;
            ToastCombo.Visibility = combo ? Visibility.Visible : Visibility.Collapsed;
            ToastComboText.Text = "×" + _comboCount;

            // Accent tint and outline so the card belongs to the (acrylic) window instead of being a dark slab
            ToastTint.Background = new LinearGradientBrush(
                TaskCompletionEffects.WithAlpha(accent, 0x50), TaskCompletionEffects.WithAlpha(accent, 0x0C), new Point(0, 0), new Point(1, 1));
            ToastOutline.BorderBrush = new LinearGradientBrush(
                TaskCompletionEffects.WithAlpha(accent, 0xC8), TaskCompletionEffects.WithAlpha(accent, 0x30), new Point(0, 0), new Point(1, 1));

            bool wasVisible = CustomToastPopup.Opacity > 0.5;

            // Card: springy pop in, or a little bump if it's already showing
            if (!wasVisible)
            {
                CustomToastPopup.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(160)));
                ToastTransform.BeginAnimation(TranslateTransform.YProperty,
                    new DoubleAnimation(28, 0, Ms(480)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.55 } });
                AnimateScale(ToastScale, new DoubleAnimation(0.72, 1, Ms(650))
                {
                    EasingFunction = new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 2, Springiness = 6 }
                });
            }
            else
            {
                CustomToastPopup.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Ms(120)));
                ToastTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, Ms(200)));
                var bump = new DoubleAnimationUsingKeyFrames();
                bump.KeyFrames.Add(new EasingDoubleKeyFrame(1.09, KeyTime.FromTimeSpan(Ms(90)), new QuadraticEase { EasingMode = EasingMode.EaseOut }));
                bump.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(Ms(520)),
                    new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 2, Springiness = 5 }));
                AnimateScale(ToastScale, bump);
            }

            // Glow flare behind the card
            var glow = new DoubleAnimationUsingKeyFrames();
            glow.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            glow.KeyFrames.Add(new EasingDoubleKeyFrame(celebrate ? (combo ? 0.75 : 0.55) : 0.25, KeyTime.FromTimeSpan(Ms(180)),
                new QuadraticEase { EasingMode = EasingMode.EaseOut }));
            glow.KeyFrames.Add(new EasingDoubleKeyFrame(celebrate ? 0.12 : 0, KeyTime.FromTimeSpan(Ms(1100)),
                new CubicEase { EasingMode = EasingMode.EaseInOut }));
            ToastGlow.BeginAnimation(OpacityProperty, glow);

            // Shine sweep
            ToastShineOffset.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(-1.2, 1.2, Ms(750))
            {
                BeginTime = Ms(170),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut }
            });

            // Check badge: circle springs in, check draws, ring ripples out
            AnimateScale(ToastIconScale, new DoubleAnimation(0, 1, Ms(550))
            {
                BeginTime = Ms(70),
                EasingFunction = new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 1, Springiness = 4 }
            });
            ToastCheck.BeginAnimation(System.Windows.Shapes.Shape.StrokeDashOffsetProperty, new DoubleAnimation(8, 0, Ms(260))
            {
                BeginTime = Ms(240),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            AnimateScale(ToastIconRingScale, new DoubleAnimation(1, 2.1, Ms(650))
            {
                BeginTime = Ms(220),
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            });
            ToastIconRing.BeginAnimation(OpacityProperty, new DoubleAnimation(0.9, 0, Ms(650)) { BeginTime = Ms(220) });

            // Text slides in, staggered
            SlideInText(ToastHeader, ToastHeaderShift, Ms(110));
            SlideInText(ToastTaskTitle, ToastTitleShift, Ms(180));

            if (combo)
            {
                AnimateScale(ToastComboScale, new DoubleAnimation(0, 1, Ms(600))
                {
                    BeginTime = Ms(280),
                    EasingFunction = new ElasticEase { EasingMode = EasingMode.EaseOut, Oscillations = 2, Springiness = 4 }
                });
            }

            // Time-left bar
            int holdMs = undo != null ? 5000 : 3200; // Time to reach the Undo button
            ToastProgressScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(1, 0, Ms(holdMs)) { BeginTime = Ms(250) });

            // Confetti out of the badge, more for bigger combos
            int waited = 0;
            if (celebrate)
            {
                await Task.Delay(230);
                waited = 230;
                if (currentToast != _toastCounter) return;
                var center = ToastIcon.TranslatePoint(new Point(ToastIcon.ActualWidth / 2, ToastIcon.ActualHeight / 2), EffectsLayer);
                TaskCompletionEffects.PlayConfetti(EffectsLayer, center, accent, 20 + Math.Min(_comboCount - 1, 4) * 7);
            }

            await Task.Delay(holdMs + 250 - waited);

            // Only hide if nothing else was shown in the meantime
            if (currentToast == _toastCounter)
            {
                var runOut = _toastExpired;
                _toastExpired = null;
                _toastUndo = null;
                HideToast();
                runOut?.Invoke();
            }
        }

        private void HideToast()
        {
            _toastCounter++; // A pending hide of this toast has nothing left to do
            CustomToastPopup.IsHitTestVisible = false;
            var easeIn = new CubicEase { EasingMode = EasingMode.EaseIn };
            ToastTransform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, 14, Ms(230)) { EasingFunction = easeIn });
            AnimateScale(ToastScale, new DoubleAnimation(1, 0.9, Ms(230)) { EasingFunction = easeIn });
            CustomToastPopup.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Ms(230)));
            ToastGlow.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Ms(200)));
        }

        private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

        private static void AnimateScale(ScaleTransform scale, AnimationTimeline animation)
        {
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, animation);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, animation);
        }

        private static void SlideInText(UIElement text, TranslateTransform shift, TimeSpan delay)
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(12, 0, Ms(320)) { BeginTime = delay, EasingFunction = ease });
            text.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, Ms(260)) { BeginTime = delay });
        }

    }
}