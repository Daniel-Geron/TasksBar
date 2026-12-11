using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace TasksBar
{
    public class StickyNoteModel
    {
        public string Id { get; set; } = Guid.NewGuid().ToString();
        public string Text { get; set; } = "";
        public double Left { get; set; } = 0;
        public double Top { get; set; } = 0;
        public string InkData { get; set; } = "";

        // Whether this note's window opens when TasksBar starts. Synced to Google with the note.
        public bool OpenOnStartup { get; set; } = true;

        // Name given in Settings > Sticky Notes. Empty means "use the default" (see DisplayTitle). Synced with the note.
        public string Title { get; set; } = "";

        /// <summary>The custom title, else the first line of text, else a description of what the note holds.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string DisplayTitle => !string.IsNullOrWhiteSpace(Title) ? Title.Trim() : DefaultTitle;

        [System.Text.Json.Serialization.JsonIgnore]
        public string DefaultTitle
        {
            get
            {
                string firstLine = FirstTextLine;
                if (firstLine.Length > 0) return firstLine.Length > 80 ? firstLine.Substring(0, 80) + "…" : firstLine;

                int images = Images.Count;
                string imagePart = images == 1 ? "image" : $"{images} images";
                if (HasDrawing && images > 0) return $"Drawing with {imagePart}";
                if (HasDrawing) return "Drawing";
                if (images > 0) return images == 1 ? "Image" : $"{images} images";
                return "Empty note";
            }
        }

        /// <summary>Second line in the notes list: the text under the title, or what else the note contains.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string Preview
        {
            get
            {
                var lines = (Text ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
                // Without a custom title the first line is already the title
                if (string.IsNullOrWhiteSpace(Title) && lines.Count > 0) lines.RemoveAt(0);
                string text = string.Join("  ·  ", lines);
                if (text.Length > 0) return text;

                var parts = new List<string>();
                if (HasDrawing) parts.Add("Drawing");
                if (Images.Count > 0) parts.Add(Images.Count == 1 ? "1 image" : $"{Images.Count} images");
                return parts.Count > 0 && !string.IsNullOrWhiteSpace(Title) ? string.Join(" · ", parts) : "";
            }
        }

        private string FirstTextLine =>
            (Text ?? "").Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";

        private bool HasDrawing => Services.StickyNoteSync.HasStrokes(InkData);

        // Pasted images floating on the note. The pixels live in note_images/{Id}.jpg (see Services/NoteImageStore.cs)
        public System.Collections.Generic.List<NoteImage> Images { get; set; } = new System.Collections.Generic.List<NoteImage>();

        // Google subtasks already holding each image's data, so an image is uploaded only once
        public System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>> ImageTaskIds { get; set; } = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<string>>();

        // Google Tasks sync state (see Services/StickyNoteSync.cs). Position stays per-device.
        public string? GoogleTaskId { get; set; }
        public System.Collections.Generic.List<string> PartTaskIds { get; set; } = new System.Collections.Generic.List<string>();
        public string? RemoteUpdated { get; set; }
        public bool IsDirty { get; set; }
    }

    public class NoteImage
    {
        public string Id { get; set; } = ""; // Hash of the JPEG bytes, so identical images share one file
        public double X { get; set; }
        public double Y { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public double Rotation { get; set; } // Degrees clockwise around the image's center
    }

    public class LocalTaskList
    {
        public string Id { get; set; } = "@default";
        public string Title { get; set; } = "My Tasks";
    }

    public static class LocalDataManager
    {
        private static string NotesFile => AppPaths.File("local_notes.json");
        private static string ListsFile => AppPaths.File("local_lists.json");
        private static readonly JsonSerializerOptions JsonOptions = new JsonSerializerOptions { WriteIndented = true };

        // --- LOCAL LISTS ---
        public static System.Collections.Generic.List<LocalTaskList> GetLocalLists()
        {
            if (!File.Exists(ListsFile)) return new System.Collections.Generic.List<LocalTaskList> { new LocalTaskList() };
            try { return JsonSerializer.Deserialize<System.Collections.Generic.List<LocalTaskList>>(File.ReadAllText(ListsFile)) ?? new System.Collections.Generic.List<LocalTaskList> { new LocalTaskList() }; }
            catch { return new System.Collections.Generic.List<LocalTaskList> { new LocalTaskList() }; }
        }

        public static void SaveLocalLists(System.Collections.Generic.List<LocalTaskList> lists)
        {
            File.WriteAllText(ListsFile, JsonSerializer.Serialize(lists, JsonOptions));
        }

        // --- LOCAL TASKS ---
        // CalDAV list ids are URLs, so every character that can't be in a file name becomes "_"
        // (Google and local ids only ever had ":" to replace, so their file names stay the same)
        private static string GetTasksFile(string listId)
        {
            var invalid = Path.GetInvalidFileNameChars();
            string safe = new string(listId.Select(c => c == ':' || Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray());
            return AppPaths.File($"local_tasks_{safe}.json");
        }

        public static void SaveTasks(IEnumerable<TaskItem> tasks, string listId)
        {
            File.WriteAllText(GetTasksFile(listId), JsonSerializer.Serialize(tasks, JsonOptions));
        }

        // --- SYNCED TASKS CACHE ---
        // The last tasks downloaded from the sync service, so they show right away at startup and
        // while offline. Kept apart from the local-only lists' files.
        private static string GetCacheFile(string listId) =>
            GetTasksFile(listId).Replace("local_tasks_", "synced_tasks_");

        public static void SaveCachedTasks(IEnumerable<TaskItem> tasks, string listId)
        {
            try { File.WriteAllText(GetCacheFile(listId), JsonSerializer.Serialize(tasks, JsonOptions)); }
            catch { /* Only a cache */ }
        }

        public static System.Collections.Generic.List<TaskItem> LoadCachedTasks(string listId)
        {
            string file = GetCacheFile(listId);
            if (!File.Exists(file)) return new System.Collections.Generic.List<TaskItem>();
            try { return JsonSerializer.Deserialize<System.Collections.Generic.List<TaskItem>>(File.ReadAllText(file)) ?? new System.Collections.Generic.List<TaskItem>(); }
            catch { return new System.Collections.Generic.List<TaskItem>(); }
        }

        public static System.Collections.Generic.List<TaskItem> LoadTasks(string listId)
        {
            string file = GetTasksFile(listId);
            if (!File.Exists(file)) return new System.Collections.Generic.List<TaskItem>();
            try { return JsonSerializer.Deserialize<System.Collections.Generic.List<TaskItem>>(File.ReadAllText(file)) ?? new System.Collections.Generic.List<TaskItem>(); }
            catch { return new System.Collections.Generic.List<TaskItem>(); }
        }

        // --- STICKY NOTES ---
        public static System.Collections.Generic.List<StickyNoteModel> ActiveNotes { get; set; } = new System.Collections.Generic.List<StickyNoteModel>();

        public static void SaveNotes()
        {
            File.WriteAllText(NotesFile, JsonSerializer.Serialize(ActiveNotes, JsonOptions));
        }

        public static void LoadNotes()
        {
            if (!File.Exists(NotesFile)) return;
            try { ActiveNotes = JsonSerializer.Deserialize<System.Collections.Generic.List<StickyNoteModel>>(File.ReadAllText(NotesFile)) ?? new System.Collections.Generic.List<StickyNoteModel>(); }
            catch { ActiveNotes = new System.Collections.Generic.List<StickyNoteModel>(); }
        }
    }
}