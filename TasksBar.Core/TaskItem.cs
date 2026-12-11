using System;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace TasksBar
{
    public class TaskItem : INotifyPropertyChanged
    {
        public string Id { get; set; }
        public bool IsNew { get; set; } // Tells the UI to auto-focus when created

        // Id of the parent task when this is a subtask on the sync service (keeps it under its parent when reordered)
        public string? ParentId { get; set; }

        private string _title;
        public string Title
        {
            get => _title;
            set { _title = value; OnPropertyChanged(); }
        }

        private string _details;
        public string Details
        {
            get => _details;
            set { _details = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasDetails)); }
        }

        // Checks if there is text in the details field
        public bool HasDetails => !string.IsNullOrEmpty(Details);

        private bool _isCompleted;
        public bool IsCompleted
        {
            get => _isCompleted;
            set { _isCompleted = value; OnPropertyChanged(); OnPropertyChanged(nameof(IsOverdue)); OnPropertyChanged(nameof(IsDueToday)); }
        }

        private DateTime? _due;
        /// <summary>The day the task is due (no time), or null.</summary>
        public DateTime? Due
        {
            get => _due;
            set
            {
                _due = value?.Date;
                OnPropertyChanged();
                RefreshDue();
            }
        }

        [JsonIgnore] public bool HasDue => _due != null;
        [JsonIgnore] public bool IsOverdue => _due != null && _due.Value < DateTime.Today && !_isCompleted;
        [JsonIgnore] public bool IsDueToday => _due != null && _due.Value == DateTime.Today && !_isCompleted;
        [JsonIgnore] public string DueText => FormatDue(_due);

        /// <summary>Updates "Today"/"Tomorrow"/overdue after the day changes.</summary>
        public void RefreshDue()
        {
            OnPropertyChanged(nameof(HasDue));
            OnPropertyChanged(nameof(IsOverdue));
            OnPropertyChanged(nameof(IsDueToday));
            OnPropertyChanged(nameof(DueText));
        }

        public static string FormatDue(DateTime? due)
        {
            if (due == null) return "";
            var culture = CultureInfo.CurrentCulture;
            int days = (due.Value.Date - DateTime.Today).Days;
            return days switch
            {
                0 => "Today",
                1 => "Tomorrow",
                -1 => "Yesterday",
                > 1 and < 7 => due.Value.ToString("dddd", culture),
                _ when due.Value.Year == DateTime.Today.Year => due.Value.ToString("ddd, MMM d", culture),
                _ => due.Value.ToString("ddd, MMM d, yyyy", culture)
            };
        }

        public event PropertyChangedEventHandler PropertyChanged;
        protected void OnPropertyChanged([CallerMemberName] string propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }
}