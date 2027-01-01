using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexIdleHibernate
{
    static class Tests
    {
        static int passed;
        static void Assert(bool condition, string name)
        {
            if (!condition) throw new Exception("FAIL: " + name);
            passed++; Console.WriteLine("PASS: " + name);
        }
        static async Task Reject(Func<Task> action, string name)
        {
            bool rejected = false;
            try { await action(); } catch (Exception) { rejected = true; }
            Assert(rejected, name);
        }
        static Snapshot State(string state)
        {
            var s = new Snapshot(); s.Chats.Add(new ChatState { Id = "test", Title = "测试", Host = "local", Status = state }); return s;
        }
        static object Row(string id, string status)
        {
            return new Dictionary<string, object> { { "id", id }, { "title", "会话 " + id }, { "status", status }, { "kind", "codex" }, { "hostId", "local" } };
        }
        static IDictionary<string, object> Hosts(params string[] ids)
        {
            return new Dictionary<string, object> { { "currentHostId", "local" }, { "hosts", (ids.Length == 0 ? new[] { "local" } : ids)
                .Select(id => new Dictionary<string, object> { { "hostId", id } }).ToArray() } };
        }
        static IDictionary<string, object> Page(object[] rows, string cursor = null)
        {
            return new Dictionary<string, object> { { "threads", rows }, { "nextCursor", cursor } };
        }
        static Task<Snapshot> Scan(params IDictionary<string, object>[] pages)
        {
            int i = 0;
            return DesktopBridge.QueryPipeAsync((tool, args, ct) => tool == "read_thread" ? Task.FromResult(new Dictionary<string, object>() as IDictionary<string, object>)
                : Task.FromResult(pages[i++]), CancellationToken.None);
        }
        static async Task Run()
        {
            string contextRoot = Path.Combine(Path.GetTempPath(), "codex-idle-context-" + Guid.NewGuid());
            Directory.CreateDirectory(contextRoot);
            try
            {
                Assert(CallerContext.Resolve(contextRoot, "env-thread", null, contextRoot) == "env-thread", "caller context accepts the current process thread");
                Assert(CallerContext.Resolve(contextRoot, null, "env-session", contextRoot) == "env-session", "caller context accepts a session environment");
                File.WriteAllText(Path.Combine(contextRoot, "session_index.jsonl"), "{\"id\":\"first\"}\n{\"id\":\"latest\"}\n{\"id\":");
                Assert(CallerContext.Resolve(contextRoot, null, null, contextRoot) == "latest", "standalone caller context uses last complete local session without personal config");
                File.WriteAllText(Path.Combine(contextRoot, "context.json"), "{\"callerThreadId\":\"configured\"}");
                Assert(CallerContext.Resolve(contextRoot, "env-thread", null, contextRoot) == "configured", "explicit caller configuration takes precedence");
                File.Delete(Path.Combine(contextRoot, "context.json"));
                File.Delete(Path.Combine(contextRoot, "session_index.jsonl"));
                await Reject(() => { CallerContext.Resolve(contextRoot, null, null, contextRoot); return Task.FromResult(true); }, "missing local context fails with setup instructions");
            }
            finally { Directory.Delete(contextRoot, true); }
            Assert(!new Snapshot().AllIdle && !State("future-status").AllIdle && !State("active").AllIdle,
                "empty / unknown / active status cannot hibernate");
            Assert(State("idle").AllIdle && State("notLoaded").AllIdle, "known idle runtime states accepted");
            await ActivityChecks();
            await CommandChecks();
            await T3Checks();
            await CodexQuestionChecks();
            var scan = await Scan(Hosts(), Page(new[] { Row("same", "active") }, "next"), Page(new[] { Row("same", "idle") }));
            Assert(!scan.AllIdle && scan.ActiveCount == 1, "busy observation survives a later idle row in same scan");
            int pageIndex = 0;
            var paged = await DesktopBridge.QueryPipeAsync((tool, args, ct) => {
                if (tool == "list_hosts") return Task.FromResult(Hosts());
                if (tool == "read_thread") throw new TimeoutException("active detail unavailable");
                Assert(tool == "list_threads" && Object.Equals(args["mode"], "history") && Object.Equals(args["source"], "codex") &&
                    Object.Equals(args["hostId"], "local") && Object.Equals(args["limit"], 50) && Object.Equals(args["archived"], false),
                    "Codex asks only for local history, never for online sidebar data");
                pageIndex++;
                if (pageIndex == 1) throw new TimeoutException("transient history timeout");
                if (pageIndex == 2) return Task.FromResult(Page(Enumerable.Range(0, 50).Select(i => Row(i.ToString(), "idle")).ToArray(), "page2"));
                Assert(Object.Equals(args["cursor"], "page2"), "cursor passed to next page");
                return Task.FromResult(Page(new[] { Row("older-active", "active") }));
            }, CancellationToken.None);
            Assert(paged.Chats.Count == 51 && paged.ActiveCount == 1 && pageIndex == 3, "retry recovers the first page; older active work survives detail timeout");
            await Reject(() => Scan(Hosts("local", "ssh")), "remote configured host blocks a local-only decision");
            var broken = Hosts(); broken.Remove("hosts");
            await Reject(() => Scan(broken), "unverified host list blocks decision");
            var remote = (IDictionary<string, object>)Row("remote", "idle"); remote["hostId"] = "ssh";
            await Reject(() => Scan(Hosts(), Page(new object[] { remote })), "remote row blocks local-only utility");
            await Reject(() => Scan(Hosts(), Page(new object[0])), "empty history cannot hibernate");
            await Reject(() => Scan(Hosts(), Page(new[] { Row("a", "idle") }, "repeat"), Page(new object[0], "repeat")),
                "repeated history cursor rejected");
            int timeouts = 0;
            await Reject(() => DesktopBridge.QueryPipeAsync((tool, args, ct) => { timeouts++; throw new TimeoutException(); }, CancellationToken.None),
                "persistent local timeout is reported without an online fallback");
            Assert(timeouts == 2, "exactly one retry per timed-out request");
            Assert(ClientProcesses.IsCodexDesktop("ChatGPT", @"C:\WindowsApps\OpenAI.Codex_1\app\ChatGPT.exe") &&
                !ClientProcesses.IsCodexDesktop("ChatGPT", @"C:\WindowsApps\OpenAI.ChatGPT_1\app\ChatGPT.exe") &&
                !ClientProcesses.IsCodexDesktop("codex", @"C:\tools\codex.exe"), "recognize packaged Codex even when its pipe is missing, without mistaking CLI or ChatGPT");
            await PartialReadChecks();

            var delays = new List<int>(); int reads = 0, actions = 0;
            var states = new[] { State("active"), State("idle"), State("idle") };
            var loop = new MonitorLoop(ct => Task.FromResult(states[reads++]), ct => { actions++; return Task.FromResult(true); }, e => { },
                delay: (ms, ct) => { delays.Add(ms); ct.ThrowIfCancellationRequested(); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 3 && actions == 1 && delays.SequenceEqual(new[] { 60000, 30000 }), "busy to idle: 60-second interval, countdown, fresh recheck, one action");

            delays.Clear(); reads = actions = 0;
            states = new[] { State("idle"), State("active"), State("idle"), State("idle") };
            loop = new MonitorLoop(ct => Task.FromResult(states[reads++]), ct => { actions++; return Task.FromResult(true); }, e => { },
                delay: (ms, ct) => { delays.Add(ms); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 4 && actions == 1 && delays.SequenceEqual(new[] { 30000, 60000, 30000 }), "new activity at final recheck prevents initial hibernation");

            delays.Clear(); reads = actions = 0;
            loop = new MonitorLoop(ct => { reads++; if (reads < 3) throw new IOException("offline"); return Task.FromResult(State("idle")); },
                ct => { actions++; return Task.FromResult(true); }, e => { },
                delay: (ms, ct) => { delays.Add(ms); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(actions == 1 && reads == 4 && delays.SequenceEqual(new[] { 60000, 60000, 30000 }), "query errors wait until two successful idle checks");

            using (var cancel = new CancellationTokenSource())
            {
                actions = 0;
                loop = new MonitorLoop(ct => Task.FromResult(State("idle")), ct => { actions++; return Task.FromResult(true); }, e => { },
                    delay: (ms, ct) => { cancel.Cancel(); ct.ThrowIfCancellationRequested(); return Task.FromResult(true); });
                await Reject(async () => await loop.RunAsync(cancel.Token), "countdown cancellation stops loop");
                Assert(actions == 0, "cancelled countdown performs no action");
            }
            using (var cancel = new CancellationTokenSource())
            {
                reads = actions = 0;
                loop = new MonitorLoop(ct => { reads++; if (reads == 2) cancel.Cancel(); return Task.FromResult(State("idle")); },
                    ct => { ct.ThrowIfCancellationRequested(); actions++; return Task.FromResult(true); }, e => { },
                    delay: (ms, ct) => Task.FromResult(true));
                await Reject(async () => await loop.RunAsync(cancel.Token), "cancel during final query stops loop");
                Assert(actions == 0, "no commit after cancellation at final check");
            }
            actions = 0;
            loop = new MonitorLoop(ct => Task.FromResult(State("idle")), ct => { actions++; throw new IOException("power failure"); }, e => { },
                delay: (ms, ct) => Task.FromResult(true));
            await Reject(async () => await loop.RunAsync(CancellationToken.None), "power failure stops monitoring");
            Assert(actions == 1, "failed power command is never retried automatically");

            await Reject(async () => { await PipeRpc.ReadFrameAsync(new MemoryStream(new byte[] { 10, 0, 0, 0, 1, 2 }), CancellationToken.None); },
                "truncated frame rejected");
            await Reject(async () => { await PipeRpc.ReadFrameAsync(new MemoryStream(new byte[] { 255, 255, 255, 255 }), CancellationToken.None); },
                "oversized frame rejected before allocation");
            await Reject(async () => { await PipeRpc.ReadFrameAsync(new MemoryStream(new byte[] { 1, 0, 0, 0, 123 }), CancellationToken.None); },
                "malformed JSON rejected");
            await Reject(() => { PipeRpc.ToolPayload(Json.Map(Json.Decode("{\"jsonrpc\":\"2.0\",\"id\":\"x\",\"result\":{\"success\":false}}")), "x"); return Task.FromResult(true); },
                "tool failure cannot become an empty successful snapshot");
            await NamedPipeRoundTrip();
            await CancelPendingPipe();
        }
        static async Task PartialReadChecks()
        {
            var t3 = State("idle"); t3.Chats[0].Client = "T3 Code";
            var partial = await ClientBridge.ReadSourcesAsync(new Dictionary<string, Func<CancellationToken, Task<Snapshot>>> {
                { "Codex", ct => { throw new TimeoutException("本地状态超时"); } }, { "T3 Code", ct => Task.FromResult(t3) }
            }, CancellationToken.None);
            Assert(partial.Chats.Single().Client == "T3 Code" && partial.UnavailableSources["Codex"].Contains("超时") && !partial.AllIdle,
                "failed Codex query keeps fresh T3 results without authorizing sleep");
            var codexOnly = await ClientBridge.ReadSourcesAsync(new Dictionary<string, Func<CancellationToken, Task<Snapshot>>> {
                { "Codex", ct => Task.FromResult(State("active")) }, { "T3 Code", ct => { throw new IOException("database unavailable"); } }
            }, CancellationToken.None);
            Assert(codexOnly.ActiveCount == 1 && codexOnly.UnavailableSources.ContainsKey("T3 Code"), "failed T3 query keeps fresh Codex results");
            var states = new[] { partial, State("idle"), partial, State("idle"), State("idle") };
            int reads = 0, actions = 0;
            var delays = new List<int>();
            var loop = new MonitorLoop(ct => Task.FromResult(states[reads++]), ct => { actions++; return Task.FromResult(true); }, e => { },
                delay: (ms, ct) => { delays.Add(ms); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 5 && actions == 1 && delays.SequenceEqual(new[] { 60000, 30000, 60000, 30000 }),
                "partial results block entering countdown and veto a final recheck; a later complete scan recovers by itself");
        }
        static async Task ActivityChecks()
        {
            Assert(SystemInput.IsRecent(1000, 1000) && SystemInput.IsRecent(1000, 60999) && !SystemInput.IsRecent(1000, 61000),
                "the entire previous 60 seconds blocks sleep, with a precise idle boundary");
            Assert(SystemInput.IsRecent(UInt32.MaxValue - 9, 10) && !SystemInput.IsRecent(UInt32.MaxValue - 9, 60000),
                "Windows tick wrap does not misclassify recent or idle input");
            SystemInput.HasRecentInput();
            Assert(true, "real Windows last-input timestamp can be read without hooks");
            int actions = 0, reads = 0, skips = 0, minuteWaits = 0;
            var delays = new List<int>();
            bool active = true;
            var loop = new MonitorLoop(ct => { reads++; return Task.FromResult(State(reads == 1 ? "active" : "idle")); },
                ct => { actions++; return Task.FromResult(true); }, e => { if (e.Stage == "input_skipped") skips++; },
                delay: (ms, ct) => { delays.Add(ms); if (ms == 60000 && ++minuteWaits == 2) active = false; return Task.FromResult(true); }, userActive: () => active);
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 4 && actions == 1 && skips == 1 && delays.SequenceEqual(new[] { 60000, 60000, 30000 }),
                "busy tasks keep running; an idle round with input is skipped and the next quiet round resumes automatically");
            active = false; reads = actions = skips = 0; delays.Clear();
            loop = new MonitorLoop(ct => { reads++; return Task.FromResult(State("idle")); },
                ct => { actions++; return Task.FromResult(true); }, e => { if (e.Stage == "input_skipped") skips++; },
                delay: (ms, ct) => { delays.Add(ms); active = delays.Count == 1; return Task.FromResult(true); }, userActive: () => active);
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 3 && actions == 1 && skips == 1 && delays.SequenceEqual(new[] { 30000, 60000, 30000 }),
                "countdown input cancels this attempt and waits for a new quiet round without confirmation");
            active = false; reads = actions = skips = 0; delays.Clear();
            loop = new MonitorLoop(ct => { if (++reads == 2) active = true; return Task.FromResult(State("idle")); },
                ct => { actions++; return Task.FromResult(true); }, e => { if (e.Stage == "input_skipped") skips++; },
                delay: (ms, ct) => { delays.Add(ms); if (ms == 60000) active = false; return Task.FromResult(true); }, userActive: () => active);
            await loop.RunAsync(CancellationToken.None);
            Assert(reads == 4 && actions == 1 && skips == 1 && delays.SequenceEqual(new[] { 30000, 60000, 30000 }),
                "input during the final query skips power and rechecks automatically next round");
            int commits = 0; reads = actions = skips = 0; delays.Clear();
            loop = new MonitorLoop(ct => { reads++; return Task.FromResult(State("idle")); },
                ct => { if (++commits == 1) return Task.FromResult(false); actions++; return Task.FromResult(true); },
                e => { if (e.Stage == "input_skipped") skips++; }, delay: (ms, ct) => { delays.Add(ms); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(commits == 2 && actions == 1 && skips == 1 && delays.SequenceEqual(new[] { 30000, 60000, 30000 }),
                "last-moment input rejected by the UI returns to monitoring instead of ending or immediately retrying");
            foreach (string interruptedBy in new[] { null, "active", "error" })
            {
                actions = reads = 0; delays.Clear();
                var skipped = new List<string>();
                loop = new MonitorLoop(ct => {
                    if (++reads == 3 && interruptedBy != null)
                    {
                        if (interruptedBy == "error") throw new IOException("query failed");
                        return Task.FromResult(State(interruptedBy));
                    }
                    return Task.FromResult(State("idle"));
                }, ct => { actions++; return Task.FromResult(true); }, e => {
                    if (e.Stage == "input_skipped") skipped.Add(e.Message);
                }, delay: (ms, ct) => {
                    delays.Add(ms);
                    if (delays.Count > 6) throw new InvalidOperationException("monitor failed to stop after input");
                    return Task.FromResult(true);
                }, userActive: () => true);
                var outcome = await loop.RunAsync(CancellationToken.None);
                int expectedReads = interruptedBy == null ? 3 : 6;
                Assert(outcome == MonitorOutcome.InputLimitReached && reads == expectedReads && actions == 0 &&
                    delays.Count == expectedReads - 1 && delays.All(ms => ms == 60000) &&
                    skipped.Last().Contains("3/3") && (interruptedBy == null || skipped[2].Contains("1/3")),
                    interruptedBy == null ? "three idle rounds with input stop without a power request" :
                    "an intervening " + interruptedBy + " round resets the input streak");
            }
        }
        static async Task CommandChecks()
        {
            var start = DateTime.UtcNow;
            var processes = new[] {
                new CommandActivity.Entry(10, 0, "T3 Code (Beta).exe", start),
                new CommandActivity.Entry(11, 10, "codex-x86_64-pc-windows-msvc.exe", start.AddSeconds(1)),
                new CommandActivity.Entry(12, 11, "pwsh.exe", start.AddSeconds(2)),
                new CommandActivity.Entry(13, 12, "cmd.exe", start.AddSeconds(3)),
                new CommandActivity.Entry(14, 11, "conhost.exe", start.AddSeconds(2)),
                new CommandActivity.Entry(20, 0, "explorer.exe", start),
                new CommandActivity.Entry(21, 20, "pwsh.exe", start.AddSeconds(1)),
                new CommandActivity.Entry(30, 0, "codex.exe", start.AddSeconds(5)),
                new CommandActivity.Entry(31, 30, "powershell.exe", start.AddSeconds(1)),
                new CommandActivity.Entry(32, 30, "bash.exe", start.AddSeconds(6))
            };
            var commands = CommandActivity.Classify(processes);
            Assert(commands.Count == 2 && commands.Any(x => x.Client == "T3 Code" && x.Id == "command:12") &&
                commands.Any(x => x.Client == "Codex" && x.Id == "command:32"),
                "detects both engine lineages, without counting manual shells, wrappers twice, helpers or reused parent PIDs");
            var busy = State("awaitingInput");
            busy.Chats.AddRange(commands);
            Assert(!busy.AllIdle && busy.ActiveCount == 2, "running commands block sleep even when every chat is waiting for input");
            Assert(CommandActivity.Classify(processes.Where(x => x.Id != 12 && x.Id != 13 && x.Id != 32)).Count == 0,
                "a fresh scan clears commands after their processes exit");
            var snapshots = new[] { State("idle"), busy, State("idle"), State("idle") };
            var waits = new List<int>();
            int scans = 0, powerAfterScan = 0;
            var loop = new MonitorLoop(ct => Task.FromResult(snapshots[scans++]), ct => {
                powerAfterScan = scans; return Task.FromResult(true);
            }, e => { }, delay: (ms, ct) => { waits.Add(ms); return Task.FromResult(true); });
            await loop.RunAsync(CancellationToken.None);
            Assert(powerAfterScan == 4 && waits.SequenceEqual(new[] { 30000, 60000, 30000 }),
                "a command found in the pre-hibernate scan cancels that attempt until a later quiet round");
        }
        static IDictionary<string, object> CodexDetail(string[] flags, object[] items, string next = null)
        {
            return Json.Map(Json.Decode(Json.Encode(new { schemaVersion = 1,
                thread = new { id = "test", hostId = "local", kind = "codex", status = new { type = "active", activeFlags = flags } },
                turns = new[] { new { id = "turn", status = "inProgress", items = items, nextItemCursor = next } } })));
        }
        static async Task CodexQuestionChecks()
        {
            var userFlag = new[] { "waitingOnUserInput" };
            var complete = new { type = "commandExecution", status = "completed" };
            var busy = new { type = "commandExecution", status = "inProgress" };
            var waitOnly = CodexDetail(userFlag, new object[] { new { type = "agentMessage" }, complete });
            Func<IDictionary<string, object>, Task<bool>> classify = detail => DesktopBridge.IsAwaitingInputAsync("test",
                (args, ct) => Task.FromResult(detail), CancellationToken.None);
            Assert(await classify(waitOnly), "Codex explicitly waiting for user input with no live work is eligible to hibernate");
            Assert(!await classify(CodexDetail(new string[0], new object[] { complete })), "quiet Codex turn without the user-wait flag may still be thinking");
            Assert(!await classify(CodexDetail(new[] { "waitingOnUserInput", "waitingOnApproval" }, new object[] { complete })), "unverified concurrent approval also keeps a Codex turn active");
            Assert(!await classify(CodexDetail(userFlag, new object[] { busy })), "Codex waiting for input with a running command stays active");
            var child = new { type = "collabAgentToolCall", status = "completed", agentsStates = new { child = new { status = "running" } } };
            Assert(!await classify(CodexDetail(userFlag, new object[] { child })), "completed Codex tool call with a live child remains active");
            var first = CodexDetail(userFlag, new object[] { complete }, "previous-items");
            var page = Json.Map(Json.Decode(Json.Encode(new { threadId = "test", turnId = "turn", items = new[] { busy }, nextItemCursor = (string)null })));
            Assert(!await DesktopBridge.IsAwaitingInputAsync("test", (args, ct) => Task.FromResult(args.ContainsKey("itemCursor") ? page : first), CancellationToken.None),
                "running work on an older page of the Codex turn still blocks sleep");
            var merged = await DesktopBridge.QueryPipeAsync((tool, args, ct) => Task.FromResult(tool == "list_hosts" ? Hosts() :
                tool == "read_thread" ? waitOnly : Page(new[] { Row("test", "active") })), CancellationToken.None);
            Assert(merged.AllIdle && merged.Chats.Single().Status == "awaitingInput", "live Codex wait state refines the coarse active list result");
            merged = await DesktopBridge.QueryPipeAsync((tool, args, ct) => {
                if (tool == "read_thread") throw new IOException("detail unavailable");
                return Task.FromResult(tool == "list_hosts" ? Hosts() : Page(new[] { Row("test", "active") }));
            }, CancellationToken.None);
            Assert(!merged.AllIdle && merged.ActiveCount == 1, "unavailable Codex runtime detail does not turn active work into idle");
        }
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr data, IntPtr error);
        [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
        static extern int sqlite3_close(IntPtr db);
        static void Execute(IntPtr db, string sql)
        {
            if (sqlite3_exec(db, Encoding.UTF8.GetBytes(sql + "\0"), IntPtr.Zero, IntPtr.Zero, IntPtr.Zero) != 0)
                throw new Exception("SQLite fixture write failed: " + sql);
        }
        static async Task T3Checks()
        {
            string directory = Path.Combine(Path.GetTempPath(), "codex-idle-t3-" + Guid.NewGuid());
            Directory.CreateDirectory(directory);
            string path = Path.Combine(directory, "state.sqlite");
            IntPtr db;
            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 6, IntPtr.Zero) != 0) throw new Exception("fixture open failed");
            try
            {
                Execute(db, @"
PRAGMA journal_mode=WAL;
CREATE TABLE orchestration_v2_projection_threads(thread_id TEXT PRIMARY KEY, title TEXT, deleted_at TEXT);
CREATE TABLE orchestration_v2_projection_runs(run_id TEXT, thread_id TEXT, status TEXT, completed_at TEXT);
CREATE TABLE orchestration_v2_projection_nodes(node_id TEXT, thread_id TEXT, run_id TEXT, provider_turn_id TEXT, kind TEXT, status TEXT, completed_at TEXT);
CREATE TABLE orchestration_v2_projection_subagents(subagent_id TEXT, thread_id TEXT, status TEXT, child_thread_id TEXT);
CREATE TABLE orchestration_v2_projection_provider_sessions(provider_session_id TEXT, thread_id TEXT, status TEXT);
CREATE TABLE orchestration_v2_projection_provider_threads(provider_thread_id TEXT, thread_id TEXT, status TEXT, payload_json TEXT, provider_session_id TEXT, updated_at TEXT);
CREATE TABLE orchestration_v2_projection_provider_turns(provider_turn_id TEXT, provider_thread_id TEXT, thread_id TEXT, ordinal INTEGER, status TEXT, completed_at TEXT, node_id TEXT);
CREATE TABLE orchestration_v2_projection_runtime_requests(runtime_request_id TEXT, thread_id TEXT, status TEXT, kind TEXT, node_id TEXT, provider_turn_id TEXT, resolved_at TEXT);
CREATE TABLE orchestration_v2_effect_outbox(effect_id TEXT, thread_id TEXT, status TEXT);
INSERT INTO orchestration_v2_projection_threads VALUES('t','中文会话',NULL);
INSERT INTO orchestration_v2_projection_threads VALUES('internal-child','/root/decision_cache_audit',NULL);
INSERT INTO orchestration_v2_projection_runs VALUES('r','t','completed',NULL);
INSERT INTO orchestration_v2_projection_subagents VALUES('internal','t','completed','internal-child');
INSERT INTO orchestration_v2_projection_provider_sessions VALUES('s','t','ready');
");
                Func<Snapshot> read = () => T3Bridge.ReadDatabase(path, CancellationToken.None);
                var idle = read();
                Assert(idle.AllIdle && idle.Chats[0].Title == "中文会话" && idle.Chats[0].Client == "T3 Code", "live WAL fixture reads UTF-8 T3 idle sessions");
                Assert(idle.Chats.Count == 1 && idle.Chats[0].Id == "t",
                    "completed internal subagent thread is hidden from the user conversation list");
                foreach (string state in new[] { "preparing", "queued", "starting", "running", "waiting" })
                {
                    Execute(db, "UPDATE orchestration_v2_projection_runs SET status='" + state + "'");
                    Assert(read().ActiveCount == 1, "T3 " + state + " work blocks hibernation");
                }
                Execute(db, "UPDATE orchestration_v2_projection_runs SET status='future-status'");
                Assert(!read().AllIdle && read().Chats[0].Status.StartsWith("unknown:"), "unknown T3 runtime state blocks sleep");
                Execute(db, "UPDATE orchestration_v2_projection_runs SET status='completed'; INSERT INTO orchestration_v2_projection_subagents VALUES('child','t','running',NULL)");
                Assert(read().ActiveCount == 1, "detached subagent blocks sleep after parent completion");
                Execute(db, "DELETE FROM orchestration_v2_projection_subagents WHERE subagent_id='child'; INSERT INTO orchestration_v2_projection_provider_threads VALUES('p','t','idle','{\"pendingBackgroundTasks\":[{\"kind\":\"command\",\"taskId\":\"b\"}]}','s','2026-12-25T01:00:00Z')");
                Assert(read().ActiveCount == 1, "provider background task blocks sleep while its run is idle");
                Execute(db, "DELETE FROM orchestration_v2_projection_provider_threads; INSERT INTO orchestration_v2_effect_outbox VALUES('e','t','pending')");
                Assert(read().ActiveCount == 1, "queued T3 effect blocks sleep before work starts");
                Execute(db, "DELETE FROM orchestration_v2_effect_outbox; INSERT INTO orchestration_v2_projection_runtime_requests VALUES('ask','t','pending','dynamic_tool_call',NULL,NULL,NULL)");
                Assert(read().ActiveCount == 1, "non-user T3 requests remain active");
                Execute(db, "DELETE FROM orchestration_v2_projection_runtime_requests; UPDATE orchestration_v2_projection_provider_sessions SET thread_id=NULL,status='starting'");
                Assert(read().ActiveCount == 1, "unbound provider startup is included in the decision");
                Execute(db, "UPDATE orchestration_v2_projection_provider_sessions SET status='ready'");
                var combined = read(); combined.Chats.Add(new ChatState { Id = "codex", Client = "Codex", Status = "active" });
                Assert(!combined.AllIdle && combined.ActiveCount == 1, "one busy client blocks sleep while the other is idle");
                using (var reader = new ReadOnlySqlite(path, CancellationToken.None))
                    await Reject(() => { reader.Query("DELETE FROM orchestration_v2_projection_threads"); return Task.FromResult(true); }, "T3 reader cannot modify a database");
                Assert(read().Chats.Count == 1, "read-only rejection preserves session data");
                Execute(db, "BEGIN; UPDATE orchestration_v2_projection_runs SET status='running'");
                Assert(read().AllIdle, "WAL reader sees committed state without blocking the writer");
                Execute(db, "COMMIT");
                Assert(read().ActiveCount == 1, "next T3 snapshot observes the committed active transition");
                Execute(db, @"
UPDATE orchestration_v2_projection_provider_sessions SET thread_id='t',status='waiting';
INSERT INTO orchestration_v2_projection_provider_threads VALUES('p','t','active','{}','s','2026-12-25T01:00:00Z');
INSERT INTO orchestration_v2_projection_provider_turns VALUES('turn','p','t',1,'running',NULL,'root');
INSERT INTO orchestration_v2_projection_nodes VALUES('root','t','r','turn','root_turn','running',NULL);
INSERT INTO orchestration_v2_projection_nodes VALUES('question','t','r','turn','user_input_request','waiting',NULL);
INSERT INTO orchestration_v2_projection_runtime_requests VALUES('ask','t','pending','user_input','question','turn',NULL);
");
                Assert(read().AllIdle && read().Chats.Single().Status == "awaitingInput", "T3 current turn blocked solely on a question is eligible for sleep");
                Execute(db, "UPDATE orchestration_v2_projection_runtime_requests SET node_id='unlinked'");
                Assert(!read().AllIdle, "unlinked T3 requests cannot prove the active turn is only waiting");
                Execute(db, "UPDATE orchestration_v2_projection_runtime_requests SET node_id='question'");
                Execute(db, "INSERT INTO orchestration_v2_projection_nodes VALUES('tool','t','r','turn','tool_call','running',NULL)");
                Assert(!read().AllIdle, "T3 question does not hide a live tool in the same run");
                Execute(db, "DELETE FROM orchestration_v2_projection_nodes WHERE node_id='tool'; INSERT INTO orchestration_v2_projection_subagents VALUES('child','t','running',NULL)");
                Assert(!read().AllIdle, "T3 question does not hide a running child agent");
                Execute(db, "DELETE FROM orchestration_v2_projection_subagents WHERE subagent_id='child'; UPDATE orchestration_v2_projection_provider_threads SET payload_json='{\"pendingBackgroundTasks\":[{\"kind\":\"command\"}]}'");
                Assert(!read().AllIdle, "T3 question does not hide a background command");
                Execute(db, "UPDATE orchestration_v2_projection_provider_threads SET payload_json='{}'; INSERT INTO orchestration_v2_projection_runs VALUES('queued','t','queued',NULL)");
                Assert(!read().AllIdle, "queued work remains active while a T3 question is open");
                Execute(db, "DELETE FROM orchestration_v2_projection_runs WHERE run_id='queued'; INSERT INTO orchestration_v2_projection_provider_turns VALUES('new','p','t',2,'running',NULL,'root')");
                Assert(!read().AllIdle, "an old question does not hide a newer T3 provider turn");
                Execute(db, "DELETE FROM orchestration_v2_projection_provider_turns WHERE provider_turn_id='new'; UPDATE orchestration_v2_projection_runtime_requests SET status='resolved'; UPDATE orchestration_v2_projection_provider_sessions SET status='ready'");
                Assert(!read().AllIdle, "answering the question makes the T3 turn active again");
                Execute(db, "UPDATE orchestration_v2_projection_runs SET completed_at='2026-12-25T01:01:00Z'; UPDATE orchestration_v2_projection_provider_turns SET status='completed', completed_at='2026-12-25T01:01:00Z'");
                Assert(read().AllIdle, "matched run completion and latest terminal turn override stale running flags");
                Execute(db, "INSERT INTO orchestration_v2_projection_nodes VALUES('orphan-running','t','r','turn','tool_call','running',NULL)");
                Assert(read().AllIdle, "a stale running node cannot revive a completed T3 run");
                Execute(db, "DELETE FROM orchestration_v2_projection_nodes WHERE node_id='orphan-running'; UPDATE orchestration_v2_projection_provider_turns SET node_id='other'");
                Assert(!read().AllIdle, "a different turn's completion cannot clear a stale run flag");
                Execute(db, "UPDATE orchestration_v2_projection_provider_turns SET node_id='root'");
                Execute(db, "UPDATE orchestration_v2_projection_provider_threads SET updated_at='2026-12-25T01:02:00Z'");
                Assert(!read().AllIdle, "a provider marked active after the terminal turn cannot be assumed idle");
                Execute(db, "DELETE FROM orchestration_v2_projection_provider_threads");
                using (var cancelled = new CancellationTokenSource())
                {
                    cancelled.Cancel();
                    await Reject(() => { T3Bridge.ReadDatabase(path, cancelled.Token); return Task.FromResult(true); }, "T3 read respects cancellation");
                }
                Execute(db, "DELETE FROM orchestration_v2_projection_threads; DELETE FROM orchestration_v2_projection_runs");
                Assert(!read().AllIdle, "empty T3 database cannot request hibernation");
                Execute(db, "DROP TABLE orchestration_v2_projection_runs");
                await Reject(() => { read(); return Task.FromResult(true); }, "incompatible T3 schema fails instead of becoming idle");
            }
            finally { sqlite3_close(db); Directory.Delete(directory, true); }
        }
        static async Task NamedPipeRoundTrip()
        {
            string name = "codex-idle-test-" + Guid.NewGuid();
            using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            {
                Task accept = server.WaitForConnectionAsync();
                var client = PipeRpc.CallAsync(@"\\.\pipe\" + name, "test-thread", new Dictionary<string, object> { { "limit", 50 } }, CancellationToken.None);
                await accept;
                var request = await PipeRpc.ReadFrameAsync(server, CancellationToken.None);
                var args = Json.Map(Json.Get(request, "params"));
                Assert(Object.Equals(args["tool"], "list_threads") && Object.Equals(args["threadId"], "test-thread"), "native request uses read-only list_threads");
                var response = new { jsonrpc = "2.0", id = request["id"], result = new { success = true,
                    contentItems = new[] { new { type = "inputText", text = Json.Encode(Page(new[] { Row("pipe-test", "idle") })) } } } };
                byte[] body = Encoding.UTF8.GetBytes(Json.Encode(response));
                byte[] frame = BitConverter.GetBytes(body.Length).Concat(body).ToArray();
                for (int i = 0; i < frame.Length; i += 3) await server.WriteAsync(frame, i, Math.Min(3, frame.Length - i));
                var result = await client;
                Assert(Json.Text(Json.Map(Json.List(result, "threads")[0]), "id") == "pipe-test", "partial header/body reads round-trip over real Windows pipe");
            }
        }
        static async Task CancelPendingPipe()
        {
            string name = "codex-idle-test-" + Guid.NewGuid();
            using (var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous))
            using (var cancel = new CancellationTokenSource())
            {
                Task accept = server.WaitForConnectionAsync();
                var client = PipeRpc.CallAsync(@"\\.\pipe\" + name, "test-thread", new Dictionary<string, object>(), cancel.Token);
                await accept; await PipeRpc.ReadFrameAsync(server, CancellationToken.None);
                var watch = System.Diagnostics.Stopwatch.StartNew(); cancel.Cancel();
                await Reject(async () => { await client; }, "cancel interrupts a pending native pipe read");
                Assert(watch.ElapsedMilliseconds < 2000, "cancellation completes without waiting for query timeout");
            }
        }
        static int Main()
        {
            try { Run().GetAwaiter().GetResult(); Console.WriteLine("All " + passed + " checks passed. No power commands executed."); return 0; }
            catch (Exception error) { Console.Error.WriteLine(error); return 1; }
        }
    }
}
