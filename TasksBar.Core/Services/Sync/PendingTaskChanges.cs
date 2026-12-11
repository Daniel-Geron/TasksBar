using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using System.Threading.Tasks;

namespace TasksBar.Services.Sync
{
    public enum TaskChangeKind { Create, Update, Delete }

    /// <summary>One change to a synced task that still has to reach the server.</summary>
    public class TaskChange
    {
        public TaskChangeKind Kind { get; set; }
        public string ListId { get; set; } = "";

        /// <summary>The task's id, or a temporary "pending:" id for a task that hasn't been created on the server yet.</summary>
        public string TaskId { get; set; } = "";

        public string Title { get; set; } = "";
        public string Notes { get; set; } = "";
        public bool Completed { get; set; }
        public DateTime? Due { get; set; }

        // Being sent right now: later changes are queued after it instead of merged into it
        internal bool InFlight;
    }

    /// <summary>
    /// Every change to a synced task goes through this queue. It's sent right away when online; when the
    /// server can't be reached it's kept (in pending_task_changes.json, so it survives a restart) and sent
    /// once the connection is back, instead of being lost. Runs on the UI thread.
    /// </summary>
    public static class PendingTaskChanges
    {
        public const string TempPrefix = "pending:";

        private static List<TaskChange>? _changes;
        private static bool _flushing;
        private static bool _flushAgain;

        private static string FilePath => AppPaths.File("pending_task_changes.json");

        /// <summary>Raised when the number of waiting changes, or the offline state, changes.</summary>
        public static event Action? Changed;

        /// <summary>A temporary id for a new task, swapped for the real one once the server has created it.</summary>
        public static event Action<string, string>? IdAssigned;

        /// <summary>True after a send failed because the server couldn't be reached.</summary>
        public static bool IsOffline { get; private set; }

        public static int Count => Changes.Count;

        public static string NewTempId() => TempPrefix + Guid.NewGuid().ToString("N");

        public static bool IsTemp(string? id) => id != null && id.StartsWith(TempPrefix, StringComparison.Ordinal);

        private static List<TaskChange> Changes
        {
            get
            {
                if (_changes != null) return _changes;
                try
                {
                    _changes = File.Exists(FilePath)
                        ? JsonSerializer.Deserialize<List<TaskChange>>(File.ReadAllText(FilePath)) ?? new List<TaskChange>()
                        : new List<TaskChange>();
                }
                catch { _changes = new List<TaskChange>(); }
                return _changes;
            }
        }

        /// <summary>True while a change for this task is still waiting (or being sent).</summary>
        public static bool IsWaiting(string? taskId) => taskId != null && Changes.Any(c => c.TaskId == taskId);

        /// <summary>Changes waiting for the given list (to show them on top of what the server sent).</summary>
        public static List<TaskChange> For(string listId) => Changes.Where(c => c.ListId == listId).ToList();

        /// <summary>Queues a change, merged with earlier ones for the same task where possible.</summary>
        public static void Add(TaskChange change)
        {
            var list = Changes;
            var waiting = list.Where(c => !c.InFlight && c.ListId == change.ListId && c.TaskId == change.TaskId).ToList();

            switch (change.Kind)
            {
                case TaskChangeKind.Update:
                    var create = waiting.FirstOrDefault(c => c.Kind == TaskChangeKind.Create);
                    if (create != null)
                    {
                        // Not created yet: just create it with the latest values
                        create.Title = change.Title;
                        create.Notes = change.Notes;
                        create.Completed = change.Completed;
                        create.Due = change.Due;
                        break;
                    }
                    if (waiting.Any(c => c.Kind == TaskChangeKind.Delete)) return; // Already being deleted
                    list.RemoveAll(c => waiting.Contains(c) && c.Kind == TaskChangeKind.Update);
                    list.Add(change);
                    break;

                case TaskChangeKind.Delete:
                    bool neverSent = waiting.Any(c => c.Kind == TaskChangeKind.Create);
                    list.RemoveAll(c => waiting.Contains(c));
                    // A task the server never heard of needs no delete (unless its create is being sent right now)
                    if (!neverSent) list.Add(change);
                    break;

                default:
                    list.Add(change);
                    break;
            }
            Save();
            Changed?.Invoke();
        }

        /// <summary>
        /// Sends waiting changes in order. Returns true when nothing is left. Stops (keeping the rest) when the
        /// server can't be reached; throws when the sign-in no longer works, like a direct request would.
        /// Other errors drop that one change and are passed to <paramref name="onError"/>.
        /// </summary>
        public static async Task<bool> FlushAsync(ITaskBackend backend, Action<Exception>? onError = null)
        {
            if (_flushing)
            {
                _flushAgain = true;
                return false;
            }

            _flushing = true;
            bool wasOffline = IsOffline;
            try
            {
                do
                {
                    _flushAgain = false;
                    while (Changes.Count > 0)
                    {
                        var change = Changes[0];
                        change.InFlight = true;
                        try
                        {
                            await SendAsync(backend, change);
                        }
                        catch (RemoteNotFoundException)
                        {
                            // Deleted elsewhere (or its list was): nothing left to change
                        }
                        catch (Exception ex) when (IsOfflineError(ex))
                        {
                            change.InFlight = false;
                            IsOffline = true;
                            return false;
                        }
                        catch (Exception ex) when (!TaskSync.IsAuthError(ex))
                        {
                            onError?.Invoke(ex);
                        }
                        catch
                        {
                            change.InFlight = false;
                            throw;
                        }

                        Changes.Remove(change);
                        IsOffline = false;
                        Save();
                        Changed?.Invoke();
                    }
                } while (_flushAgain);

                IsOffline = false;
                return true;
            }
            finally
            {
                _flushing = false;
                if (wasOffline != IsOffline) Changed?.Invoke();
            }
        }

        /// <summary>Marks the connection as working again (after a successful download).</summary>
        public static void MarkOnline()
        {
            if (!IsOffline) return;
            IsOffline = false;
            Changed?.Invoke();
        }

        /// <summary>Marks the server as unreachable (a download or sign-in failed for lack of a connection).</summary>
        public static void MarkOffline()
        {
            if (IsOffline) return;
            IsOffline = true;
            Changed?.Invoke();
        }

        /// <summary>Forgets everything waiting (e.g. after switching to another account, where these ids mean nothing).</summary>
        public static void Clear()
        {
            Changes.Clear();
            IsOffline = false;
            Save();
            Changed?.Invoke();
        }

        private static async Task SendAsync(ITaskBackend backend, TaskChange change)
        {
            switch (change.Kind)
            {
                case TaskChangeKind.Create:
                    var created = await backend.CreateTaskAsync(change.ListId, new RemoteTask
                    {
                        Title = change.Title,
                        Notes = change.Notes,
                        Completed = change.Completed,
                        Due = change.Due
                    });
                    // Later changes to this task (queued while it was being created) now use the real id
                    string tempId = change.TaskId;
                    foreach (var later in Changes.Where(c => c.TaskId == tempId))
                        later.TaskId = created.Id;
                    IdAssigned?.Invoke(tempId, created.Id);
                    break;

                case TaskChangeKind.Update:
                    await backend.UpdateTaskAsync(change.ListId, new RemoteTask
                    {
                        Id = change.TaskId,
                        Title = change.Title,
                        Notes = change.Notes,
                        Completed = change.Completed,
                        Due = change.Due,
                        UpdateDue = true
                    });
                    break;

                case TaskChangeKind.Delete:
                    await backend.DeleteTaskAsync(change.ListId, change.TaskId);
                    break;
            }
        }

        /// <summary>True when the request failed because the server couldn't be reached (no internet, DNS, timeout, server down).</summary>
        public static bool IsOfflineError(Exception ex)
        {
            for (var e = ex; e != null; e = e.InnerException)
            {
                switch (e)
                {
                    case SocketException:
                    case TimeoutException:
                    case TaskCanceledException:
                    case IOException:
                        return true;
                    case HttpRequestException http when http.StatusCode == null || (int)http.StatusCode >= 500:
                        return true;
                    case WebException:
                        return true;
                    case Google.GoogleApiException google when (int)google.HttpStatusCode >= 500:
                        return true;
                }
            }
            return false;
        }

        private static void Save()
        {
            try
            {
                if (Changes.Count == 0)
                {
                    if (File.Exists(FilePath)) File.Delete(FilePath);
                    return;
                }
                File.WriteAllText(FilePath, JsonSerializer.Serialize(Changes));
            }
            catch { /* Kept in memory; retried on the next change */ }
        }
    }
}
