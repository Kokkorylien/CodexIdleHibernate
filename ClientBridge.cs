using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexIdleHibernate
{
    public static class ClientProcesses
    {
        public static string ClientName(string processName)
        {
            if (String.Equals(processName, "codex", StringComparison.OrdinalIgnoreCase)) return "Codex";
            if (String.Equals(processName, "T3 Code", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(processName, "T3 Code (Beta)", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(processName, "t3code", StringComparison.OrdinalIgnoreCase)) return "T3 Code";
            return null;
        }
        public static string NameOf(int pid)
        {
            using (var process = Process.GetProcessById(pid)) return process.ProcessName;
        }
        public static bool IsCodexDesktop(string name, string path)
        {
            if (String.Equals(name, "ChatGPT", StringComparison.OrdinalIgnoreCase))
                return path.IndexOf(@"\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0;
            return ClientName(name) == "Codex" &&
                (path.IndexOf(@"\OpenAI\Codex\", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 path.IndexOf(@"\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) >= 0);
        }
        public static HashSet<string> Running()
        {
            var clients = new HashSet<string>();
            foreach (var process in Process.GetProcesses())
            using (process)
            {
                try
                {
                    string name = process.ProcessName;
                    string client = ClientName(name);
                    if (client == "Codex" || String.Equals(name, "ChatGPT", StringComparison.OrdinalIgnoreCase))
                    {
                        // The CLI is also named codex.exe; only the desktop owns this pipe.
                        if (!IsCodexDesktop(name, process.MainModule.FileName)) continue;
                        client = "Codex";
                    }
                    if (client != null) clients.Add(client);
                }
                catch (InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception) { }
            }
            return clients;
        }
    }

    public sealed class ClientBridge
    {
        readonly Func<string> callerId;
        public ClientBridge(Func<string> callerId) { this.callerId = callerId; }
        public async Task<Snapshot> QueryAsync(CancellationToken token)
        {
            var running = ClientProcesses.Running();
            string[] pipes = null;
            string pipeError = null;
            try { pipes = DesktopBridge.DiscoverPipes(); }
            catch (Exception error) { pipeError = "无法枚举 Codex 本地连接：" + error.GetType().Name + "。"; }
            var queries = new Dictionary<string, Func<CancellationToken, Task<Snapshot>>>();
            if (pipeError != null || pipes.Length != 0 || running.Contains("Codex"))
                queries.Add("Codex", ct => {
                    if (pipeError != null) throw new IOException(pipeError);
                    if (pipes.Length == 0) throw new IOException("Codex 已打开，但本地状态连接不可用。");
                    return new DesktopBridge(callerId()).QueryAsync(pipes, ct);
                });
            if (running.Contains("T3 Code"))
                queries.Add("T3 Code", ct => Task.Run(() => T3Bridge.Query(T3Bridge.DefaultDirectory, ct), ct));
            if (queries.Count == 0) throw new IOException("请打开 Codex 或 T3 Code，未连接客户端时不会休眠。");
            var result = await ReadSourcesAsync(queries, token).ConfigureAwait(false);
            try { result.Chats.AddRange(CommandActivity.Query(token)); }
            catch (Exception error)
            {
                token.ThrowIfCancellationRequested();
                result.UnavailableSources["后台命令"] = error.Message;
            }
            // A newly opened client or replaced connection must participate in a new complete scan.
            foreach (string client in ClientProcesses.Running().Except(running))
                result.UnavailableSources[client] = "检测到新打开的客户端，下一轮重新检查。";
            if (pipes != null)
            {
                try
                {
                    if (!DesktopBridge.DiscoverPipes().SequenceEqual(pipes))
                        result.UnavailableSources["Codex"] = "本地实时连接已变化，下一轮重新检查。";
                }
                catch (Exception error)
                {
                    result.UnavailableSources["Codex"] = "无法复查 Codex 本地连接：" + error.GetType().Name + "。";
                }
            }
            token.ThrowIfCancellationRequested();
            return result;
        }
        public static async Task<Snapshot> ReadSourcesAsync(
            IDictionary<string, Func<CancellationToken, Task<Snapshot>>> queries, CancellationToken token)
        {
            var readings = await Task.WhenAll(queries.Select(async source => {
                try { return new { source = source.Key, snapshot = await source.Value(token).ConfigureAwait(false), error = (string)null }; }
                catch (Exception error)
                {
                    token.ThrowIfCancellationRequested();
                    return new { source = source.Key, snapshot = (Snapshot)null, error = error.Message };
                }
            })).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            var result = new Snapshot();
            foreach (var reading in readings)
            {
                if (reading.snapshot == null) result.UnavailableSources.Add(reading.source, reading.error);
                else result.Chats.AddRange(reading.snapshot.Chats);
            }
            return result;
        }
    }

    // Windows supplies SQLite; open the live WAL database read-only, without copying it or adding a runtime.
    public sealed class ReadOnlySqlite : IDisposable
    {
        IntPtr database;
        readonly Native.Progress progress;
        readonly CancellationToken token;
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        static byte[] Utf8(string text) { return Encoding.UTF8.GetBytes(text + "\0"); }
        static string TextAt(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero) return null;
            int length = 0; while (Marshal.ReadByte(pointer, length) != 0) length++;
            var bytes = new byte[length]; Marshal.Copy(pointer, bytes, 0, length);
            return Encoding.UTF8.GetString(bytes);
        }
        public ReadOnlySqlite(string path, CancellationToken token)
        {
            this.token = token;
            int code = Native.sqlite3_open_v2(Utf8(path), out database, 1, IntPtr.Zero); // SQLITE_OPEN_READONLY
            if (code != 0) { string message = Error(); Dispose(); throw new IOException(message); }
            Native.sqlite3_busy_timeout(database, 1000);
            progress = ignored => token.IsCancellationRequested || elapsed.ElapsedMilliseconds > 5000 ? 1 : 0;
            Native.sqlite3_progress_handler(database, 1000, progress, IntPtr.Zero);
        }
        string Error() { return "读取 T3 Code 会话失败：" + TextAt(Native.sqlite3_errmsg(database)); }
        public List<string[]> Query(string sql)
        {
            token.ThrowIfCancellationRequested();
            IntPtr statement;
            if (Native.sqlite3_prepare_v2(database, Utf8(sql), -1, out statement, IntPtr.Zero) != 0)
                throw new IOException(Error());
            try
            {
                var rows = new List<string[]>();
                int code;
                while ((code = Native.sqlite3_step(statement)) == 100)
                {
                    token.ThrowIfCancellationRequested();
                    var values = new string[Native.sqlite3_column_count(statement)];
                    for (int i = 0; i < values.Length; i++) values[i] = TextAt(Native.sqlite3_column_text(statement, i));
                    rows.Add(values);
                }
                token.ThrowIfCancellationRequested();
                if (code != 101) throw new IOException(Error());
                return rows;
            }
            finally { Native.sqlite3_finalize(statement); }
        }
        public void Dispose()
        {
            if (database != IntPtr.Zero) { Native.sqlite3_close(database); database = IntPtr.Zero; }
        }
        static class Native
        {
            [UnmanagedFunctionPointer(CallingConvention.Cdecl)] public delegate int Progress(IntPtr context);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_close(IntPtr db);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr sqlite3_errmsg(IntPtr db);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_busy_timeout(IntPtr db, int ms);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern void sqlite3_progress_handler(IntPtr db, int steps, Progress progress, IntPtr context);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int bytes, out IntPtr statement, IntPtr tail);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_step(IntPtr statement);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_column_count(IntPtr statement);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern IntPtr sqlite3_column_text(IntPtr statement, int column);
            [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)] public static extern int sqlite3_finalize(IntPtr statement);
        }
    }

    public static class T3Bridge
    {
        public static string DefaultDirectory { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".t3", "userdata"); } }
        public static Snapshot Query(string directory, CancellationToken token)
        {
            var runtime = Json.Map(Json.Decode(File.ReadAllText(Path.Combine(directory, "server-runtime.json"))));
            int pid = Convert.ToInt32(Json.Get(runtime, "pid"));
            string name = ClientProcesses.NameOf(pid);
            if (ClientProcesses.ClientName(name) != "T3 Code" && name != "node")
                throw new IOException("T3 Code 本地服务不可用，继续等待。");
            var snapshot = ReadDatabase(Path.Combine(directory, "statev2.sqlite"), token);
            if (ClientProcesses.NameOf(pid) != name) throw new IOException("T3 Code 本地服务已变化，继续等待。");
            return snapshot;
        }
        public static string Normalize(string source, string status)
        {
            string idle, active;
            switch (source)
            {
                case "run": idle = "completed interrupted failed cancelled rolled_back"; active = "preparing queued starting running waiting"; break;
                case "subagent":
                case "node": idle = "idle completed failed cancelled interrupted rolled_back"; active = "pending queued starting running waiting"; break;
                case "session": idle = "ready stopped error"; active = "starting running waiting"; break;
                case "provider": idle = "not_loaded idle archived closed error"; active = "active"; break;
                case "request": idle = "resolved expired cancelled"; active = "pending"; break;
                case "input": return "awaitingInput";
                case "effect": idle = "succeeded failed cancelled"; active = "pending running"; break;
                default: return "unknown:" + source + ":" + status;
            }
            if (active.Split(' ').Contains(status)) return "active";
            if (idle.Split(' ').Contains(status)) return "idle";
            return "unknown:" + source + ":" + status;
        }
        public static Snapshot ReadDatabase(string path, CancellationToken token)
        {
            using (var db = new ReadOnlySqlite(path, token))
            {
                db.Query("BEGIN");
                var chats = new Dictionary<string, ChatState>();
                foreach (var row in db.Query(@"
SELECT thread.thread_id, thread.title
FROM orchestration_v2_projection_threads AS thread
WHERE thread.deleted_at IS NULL
  AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_subagents AS child
      WHERE child.child_thread_id = thread.thread_id)"))
                    chats.Add(row[0], new ChatState { Id = row[0], Title = row[1], Host = "local", Client = "T3 Code", Status = "idle" });
                // Only an unanswered question tied to this run's current provider turn can explain its
                // running/waiting flag. Other execution, effects and background tasks still win.
                var signals = db.Query(@"
WITH questions AS (
 SELECT request.thread_id, request.runtime_request_id, request.provider_turn_id, node.run_id, node.node_id
 FROM orchestration_v2_projection_runtime_requests AS request
 JOIN orchestration_v2_projection_nodes AS node ON node.node_id = request.node_id AND node.thread_id = request.thread_id
   AND node.kind = 'user_input_request' AND node.provider_turn_id = request.provider_turn_id
 WHERE request.kind = 'user_input' AND request.status = 'pending' AND request.resolved_at IS NULL
), blocked AS (
 SELECT DISTINCT q.thread_id, q.run_id, turn.provider_thread_id, turn.provider_turn_id
 FROM questions AS q
 JOIN orchestration_v2_projection_runs AS run ON run.run_id = q.run_id AND run.thread_id = q.thread_id
 JOIN orchestration_v2_projection_provider_turns AS turn ON turn.provider_turn_id = q.provider_turn_id
 WHERE run.status IN ('running','waiting') AND run.completed_at IS NULL
   AND turn.thread_id = q.thread_id AND turn.completed_at IS NULL AND turn.status IN ('running','waiting')
   AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_provider_turns AS newer
       WHERE newer.provider_thread_id = turn.provider_thread_id AND newer.ordinal > turn.ordinal)
   AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_nodes AS work
       WHERE work.thread_id = q.thread_id AND work.run_id = q.run_id AND work.completed_at IS NULL
         AND work.kind <> 'root_turn' AND work.status NOT IN ('idle','completed','interrupted','failed','cancelled','rolled_back')
         AND NOT EXISTS (SELECT 1 FROM questions AS pending WHERE pending.node_id = work.node_id))
)
SELECT run.thread_id, run.status, 'run', run.run_id FROM orchestration_v2_projection_runs AS run
 WHERE run.status NOT IN ('completed','interrupted','failed','cancelled','rolled_back')
   AND NOT (run.status IN ('running','waiting') AND run.completed_at IS NOT NULL AND EXISTS (
       SELECT 1 FROM orchestration_v2_projection_nodes AS root
       JOIN orchestration_v2_projection_provider_turns AS turn ON turn.node_id = root.node_id
       WHERE root.run_id = run.run_id AND root.thread_id = run.thread_id AND root.kind = 'root_turn'
         AND turn.thread_id = run.thread_id AND turn.status IN ('completed','interrupted','failed','cancelled')
         AND turn.completed_at IS NOT NULL AND turn.completed_at <= run.completed_at
         AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_provider_turns AS newer
             WHERE newer.node_id = turn.node_id AND newer.provider_thread_id = turn.provider_thread_id AND newer.ordinal > turn.ordinal)))
   AND NOT EXISTS (SELECT 1 FROM blocked WHERE blocked.run_id = run.run_id)
UNION ALL SELECT thread_id, status, 'subagent', subagent_id FROM orchestration_v2_projection_subagents
 WHERE status NOT IN ('idle','completed','failed','cancelled','interrupted')
UNION ALL SELECT s.thread_id, s.status, 'session', s.provider_session_id FROM orchestration_v2_projection_provider_sessions AS s
 WHERE s.status NOT IN ('ready','stopped','error') AND NOT (s.status = 'waiting' AND EXISTS (
   SELECT 1 FROM blocked AS b JOIN orchestration_v2_projection_provider_threads AS p ON p.provider_thread_id = b.provider_thread_id
   WHERE p.provider_session_id = s.provider_session_id AND b.thread_id = s.thread_id))
UNION ALL SELECT p.thread_id, p.status, 'provider', p.provider_thread_id FROM orchestration_v2_projection_provider_threads AS p
 WHERE p.status NOT IN ('not_loaded','idle','archived','closed','error') AND NOT (p.status = 'active' AND (
   EXISTS (SELECT 1 FROM blocked AS b WHERE b.provider_thread_id = p.provider_thread_id) OR EXISTS (
      SELECT 1 FROM orchestration_v2_projection_provider_turns AS last
      WHERE last.provider_thread_id = p.provider_thread_id AND last.status IN ('completed','interrupted','failed','cancelled')
        AND last.completed_at >= p.updated_at
        AND NOT EXISTS (SELECT 1 FROM orchestration_v2_projection_provider_turns AS newer
          WHERE newer.provider_thread_id = last.provider_thread_id AND newer.ordinal > last.ordinal))))
UNION ALL SELECT thread_id, 'pending', 'effect', provider_thread_id FROM orchestration_v2_projection_provider_threads
 WHERE json_array_length(json_extract(payload_json, '$.pendingBackgroundTasks')) > 0
UNION ALL SELECT request.thread_id, request.status, 'request', request.runtime_request_id FROM orchestration_v2_projection_runtime_requests AS request
 WHERE request.status NOT IN ('resolved','expired','cancelled')
   AND NOT EXISTS (SELECT 1 FROM questions WHERE questions.runtime_request_id = request.runtime_request_id)
UNION ALL SELECT thread_id, 'pending', 'input', runtime_request_id FROM questions
UNION ALL SELECT thread_id, status, 'effect', effect_id FROM orchestration_v2_effect_outbox
 WHERE status NOT IN ('succeeded','failed','cancelled')
");
                foreach (var row in signals)
                {
                    string key = row[0] ?? "runtime:" + row[3];
                    ChatState chat;
                    if (!chats.TryGetValue(key, out chat))
                        chats.Add(key, chat = new ChatState { Id = key, Title = "后台任务 · " + row[2], Host = "local", Client = "T3 Code", Status = "idle" });
                    string state = Normalize(row[2], row[1]);
                    if (state.StartsWith("unknown:", StringComparison.Ordinal) ||
                        (chat.IsIdle && (state != "idle" || chat.Status == "idle"))) chat.Status = state;
                }
                db.Query("COMMIT");
                var result = new Snapshot(); result.Chats.AddRange(chats.Values);
                return result;
            }
        }
    }
}
