using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Management;
using System.Threading;

namespace CodexIdleHibernate
{
    public static class CommandActivity
    {
        static readonly HashSet<string> Shells = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "pwsh.exe", "powershell.exe", "cmd.exe", "bash.exe", "sh.exe", "wsl.exe", "zsh.exe", "fish.exe"
        };
        public sealed class Entry
        {
            public readonly int Id, ParentId;
            public readonly string Name;
            public readonly DateTime Started;
            public Entry(int id, int parentId, string name, DateTime started)
            {
                Id = id; ParentId = parentId; Name = name; Started = started;
            }
        }
        public static List<ChatState> Query(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            int session, ownId;
            using (var current = Process.GetCurrentProcess()) { session = current.SessionId; ownId = current.Id; }
            var entries = new List<Entry>();
            // Read only identity/lineage. A tool command line can contain confidential arguments.
            var query = new ObjectQuery("SELECT ProcessId, ParentProcessId, Name, CreationDate FROM Win32_Process WHERE SessionId = " +
                session.ToString(CultureInfo.InvariantCulture));
            using (var search = new ManagementObjectSearcher(new ManagementScope(@"root\CIMV2"), query,
                new EnumerationOptions { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(5) }))
            using (var rows = search.Get())
            foreach (ManagementObject row in rows)
            using (row)
            {
                token.ThrowIfCancellationRequested();
                var name = (string)row["Name"];
                var created = (string)row["CreationDate"];
                if (String.IsNullOrEmpty(name) || String.IsNullOrEmpty(created))
                    throw new System.IO.IOException("部分后台进程状态无法确认，继续等待。");
                entries.Add(new Entry(Convert.ToInt32(row["ProcessId"]), Convert.ToInt32(row["ParentProcessId"]),
                    name, ManagementDateTimeConverter.ToDateTime(created)));
            }
            if (!entries.Any(entry => entry.Id == ownId))
                throw new System.IO.IOException("未能核实当前 Windows 会话的后台进程，继续等待。");
            return Classify(entries);
        }
        static bool IsCodexEngine(string name)
        {
            return String.Equals(name, "codex.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "codex-x86_64-pc-windows-msvc.exe", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(name, "codex-aarch64-pc-windows-msvc.exe", StringComparison.OrdinalIgnoreCase);
        }
        public static List<ChatState> Classify(IEnumerable<Entry> entries)
        {
            var byId = entries.ToDictionary(x => x.Id);
            var result = new List<ChatState>();
            foreach (var shell in byId.Values.Where(x => Shells.Contains(x.Name)).OrderBy(x => x.Id))
            {
                bool engine = false, nestedShell = false;
                string client = "Codex";
                Entry child = shell, parent;
                var seen = new HashSet<int> { shell.Id };
                while (byId.TryGetValue(child.ParentId, out parent) && parent.Started <= child.Started && seen.Add(parent.Id))
                {
                    if (!engine && Shells.Contains(parent.Name)) nestedShell = true;
                    if (IsCodexEngine(parent.Name)) engine = true;
                    if (engine && ClientProcesses.ClientName(System.IO.Path.GetFileNameWithoutExtension(parent.Name)) == "T3 Code")
                    {
                        client = "T3 Code";
                        break;
                    }
                    child = parent;
                }
                if (!engine || nestedShell) continue;
                string id = shell.Id.ToString(CultureInfo.InvariantCulture);
                result.Add(new ChatState { Id = "command:" + id, Title = "后台命令 · " + shell.Name + " (PID " + id + ")",
                    Host = "local", Client = client, Status = "active" });
            }
            return result;
        }
    }
}
