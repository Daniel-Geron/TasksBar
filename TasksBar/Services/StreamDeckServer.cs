using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;

namespace TasksBar.Services
{
    /// <summary>
    /// A small local HTTP API for the TasksBar Stream Deck plugin, on http://localhost:37542/api/.
    /// Only programs on this PC can reach it. Web pages can't: requests from a browser (they carry an
    /// Origin header) are refused, so a website can't read your notes or add tasks.
    /// <list type="bullet">
    /// <item>GET  status: is TasksBar running (the plugin checks this)</item>
    /// <item>GET  get-lists: [{ id, title }] of the task lists</item>
    /// <item>GET  get-notes: [{ id, title }] of the sticky notes</item>
    /// <item>POST add-task { title, details?, listId? }: adds a task (to the shown list when listId is empty)</item>
    /// <item>POST new-note: opens a new sticky note</item>
    /// <item>POST switch-list { listId }: shows that list in the flyout</item>
    /// <item>POST toggle-note { id }: opens the note, or closes it if it's open</item>
    /// </list>
    /// </summary>
    public class StreamDeckServer
    {
        public const int Port = 37542;
        public static StreamDeckServer? Instance { get; private set; }

        private HttpListener? _listener;

        /// <summary>Why the server couldn't start (e.g. the port is taken), or null.</summary>
        public string? StartError { get; private set; }

        public bool IsRunning => _listener?.IsListening == true;

        public StreamDeckServer()
        {
            Instance = this;
        }

        public bool Start()
        {
            if (IsRunning) return true;
            StartError = null;
            try
            {
                // A stopped HttpListener can't be restarted, so each start gets a new one
                var listener = new HttpListener();
                listener.Prefixes.Add($"http://localhost:{Port}/api/");
                listener.Start();
                _listener = listener;
                _ = ListenAsync(listener);
                return true;
            }
            catch (Exception ex)
            {
                StartError = ex is HttpListenerException ? $"Port {Port} is already in use by another app" : ex.Message;
                _listener = null;
                return false;
            }
        }

        public void Stop()
        {
            var listener = _listener;
            _listener = null;
            try { listener?.Close(); } catch { }
        }

        private static async Task ListenAsync(HttpListener listener)
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch { break; } // Stopped
                _ = Task.Run(() => HandleAsync(context));
            }
        }

        private static async Task HandleAsync(HttpListenerContext context)
        {
            var response = context.Response;
            try
            {
                var (status, result) = await RouteAsync(context.Request);
                await WriteJsonAsync(response, status, result);
            }
            catch (Exception ex)
            {
                try { await WriteJsonAsync(response, 500, new { ok = false, error = ex.Message }); } catch { }
            }
        }

        private static async Task WriteJsonAsync(HttpListenerResponse response, int status, object result)
        {
            byte[] buffer = JsonSerializer.SerializeToUtf8Bytes(result);
            response.StatusCode = status;
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = buffer.Length;
            await response.OutputStream.WriteAsync(buffer);
            response.Close();
        }

        private static object Ok() => new { ok = true };
        private static (int, object) Error(int status, string message) => (status, new { ok = false, error = message });

        private static async Task<(int, object)> RouteAsync(HttpListenerRequest request)
        {
            // Browsers always send Origin on cross-site requests; the plugin (Node.js) doesn't. The Host
            // check stops websites that point their own domain name at 127.0.0.1 (DNS rebinding).
            if (!string.IsNullOrEmpty(request.Headers["Origin"])) return Error(403, "Requests from web pages aren't allowed");
            string host = (request.Headers["Host"] ?? "").ToLowerInvariant();
            if (host != $"localhost:{Port}" && host != $"127.0.0.1:{Port}") return Error(403, "Unknown host");

            string action = request.Url!.AbsolutePath.ToLowerInvariant().TrimEnd('/');
            action = action.StartsWith("/api/") ? action.Substring(5) : "";

            if (request.HttpMethod == "GET")
            {
                switch (action)
                {
                    case "status":
                        return (200, new { ok = true, app = "TasksBar", version = typeof(StreamDeckServer).Assembly.GetName().Version?.ToString(3) });
                    case "get-lists":
                        return (200, await GetListsAsync());
                    case "get-notes":
                        return (200, await OnUiAsync(() => LocalDataManager.ActiveNotes
                            .Select(n => (object)new { id = n.Id, title = n.DisplayTitle }).ToList()));
                }
                return Error(404, "Unknown action");
            }

            if (request.HttpMethod != "POST") return Error(405, "Use GET or POST");

            JsonElement body = default;
            if (request.HasEntityBody)
            {
                using var reader = new StreamReader(request.InputStream, Encoding.UTF8);
                string text = await reader.ReadToEndAsync();
                if (text.Trim().Length > 0)
                {
                    try { body = JsonSerializer.Deserialize<JsonElement>(text); }
                    catch (JsonException) { return Error(400, "The body isn't valid JSON"); }
                }
            }
            string Field(string name) =>
                body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : "";

            var flyout = await OnUiAsync(() => Application.Current.Windows.OfType<TasksFlyoutWindow>().FirstOrDefault());
            if (flyout == null) return Error(503, "TasksBar is still starting");

            switch (action)
            {
                case "add-task":
                {
                    string title = Field("title").Trim();
                    if (title.Length == 0) return Error(400, "The task needs a title");
                    var add = await OnUiAsync(() => flyout.AddTaskFromOutsideAsync(title, Field("details"), Field("listId")));
                    string? error = await add;
                    return error == null ? (200, Ok()) : Error(502, error);
                }
                case "new-note":
                    await OnUiAsync(HotkeyManager.OpenNewNote);
                    return (200, Ok());
                case "switch-list":
                {
                    string listId = Field("listId");
                    if (listId.Length == 0) return Error(400, "No list chosen");
                    await OnUiAsync(() => flyout.ShowListFromOutside(listId));
                    return (200, Ok());
                }
                case "toggle-note":
                {
                    string id = Field("id");
                    bool found = await OnUiAsync(() =>
                    {
                        var note = LocalDataManager.ActiveNotes.FirstOrDefault(n => n.Id == id);
                        if (note == null) return false;
                        var window = Application.Current.Windows.OfType<StickyNoteWindow>().FirstOrDefault(w => w.GetModel() == note);
                        if (window != null) window.Close(); // Notes save as they're edited
                        else HotkeyManager.ShowNote(note);
                        return true;
                    });
                    return found ? (200, Ok()) : Error(404, "That note no longer exists");
                }
            }
            return Error(404, "Unknown action");
        }

        private static async Task<object> GetListsAsync()
        {
            if (!Sync.TaskSync.IsEnabled)
                return LocalDataManager.GetLocalLists().Select(l => new { id = l.Id, title = l.Title }).ToList();

            var backend = Sync.TaskSync.Current;
            if (backend == null) return new List<object>();
            var lists = await backend.GetListsAsync();
            return lists.Where(l => !StickyNoteSync.IsNotesList(l.Id, l.Title))
                        .Select(l => new { id = l.Id, title = l.Title }).ToList();
        }

        private static Task<T> OnUiAsync<T>(Func<T> work) => Application.Current.Dispatcher.InvokeAsync(work).Task;
        private static Task OnUiAsync(Action work) => Application.Current.Dispatcher.InvokeAsync(work).Task;
    }
}
