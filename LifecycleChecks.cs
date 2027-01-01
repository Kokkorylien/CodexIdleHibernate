using System;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace CodexIdleHibernate
{
    // Controlled session/input states, always dry-run. Real providers are checked separately with --check.
    static class LifecycleChecks
    {
        [DllImport("user32.dll")]
        static extern IntPtr SendMessage(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam);

        static readonly StringBuilder results = new StringBuilder();
        static T Field<T>(MainWindow window, string name)
        {
            return (T)typeof(MainWindow).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance).GetValue(window);
        }
        static object Invoke(MainWindow window, string name, params object[] arguments)
        {
            return typeof(MainWindow).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance).Invoke(window, arguments);
        }
        static void Check(bool condition, string name)
        {
            if (!condition) throw new Exception(name);
            results.AppendLine("PASS: " + name);
        }
        static async Task Until(Func<bool> ready)
        {
            var watch = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                if (watch.ElapsedMilliseconds > 5000) throw new TimeoutException("UI did not reach expected state");
                await Task.Delay(10);
            }
        }
        [STAThread]
        static int Main()
        {
            int code = 1;
            bool inputActive = true;
            string runtimeState = "idle";
            bool queryFails = false;
            int recoveryReads = 0;
            TaskCompletionSource<bool> retry = null;
            Application.EnableVisualStyles();
            var window = new MainWindow(false, true, ct => {
                if (queryFails) throw new TimeoutException("读取 Codex 会话状态超时。");
                var snapshot = new Snapshot();
                if (retry != null && Interlocked.Increment(ref recoveryReads) == 1)
                    snapshot.UnavailableSources.Add("Codex", "Codex list_threads（等待响应）超时。");
                snapshot.Chats.Add(new ChatState { Id = "ui-fixture", Title = "测试会话", Client = "T3 Code",
                    Status = snapshot.UnavailableSources.Count == 0 ? runtimeState : "idle" });
                return Task.FromResult(snapshot);
            }, () => inputActive, async (ms, ct) => {
                var gate = retry;
                if (gate != null && recoveryReads == 1)
                {
                    await Task.WhenAny(gate.Task, Task.Delay(Timeout.Infinite, ct));
                    ct.ThrowIfCancellationRequested();
                }
                else await Task.Delay(ms, ct);
            });
            window.Shown += async (s, e) => {
                try
                {
                    IntPtr handle = window.Handle;
                    Task monitoring = (Task)Invoke(window, "ArmAsync");
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    var run = Field<CancellationTokenSource>(window, "session");
                    var tray = Field<NotifyIcon>(window, "tray");
                    Check(run != null && Field<CheckBox>(window, "dryRun").Checked, "monitoring uses dry-run mode");
                    Check(Field<Label>(window, "status").Text.Contains("键鼠操作"), "an idle round with input shows that sleep was skipped");
                    Check(!monitoring.IsCompleted && !run.IsCancellationRequested && Field<DateTime?>(window, "deadline").HasValue,
                        "input keeps monitoring armed with a next-check deadline");
                    Check(!Field<Button>(window, "start").Enabled && Field<Button>(window, "stop").Enabled,
                        "skipped round needs no manual confirmation");
                    Check(String.IsNullOrEmpty(tray.BalloonTipText), "input does not issue a confirmation notification");
                    window.Close();
                    Check(!window.Visible && !window.IsDisposed && tray.Visible, "X hides the window and keeps the tray icon");
                    Check(!run.IsCancellationRequested, "hidden window keeps the current monitoring session");
                    Check(!Field<System.Windows.Forms.Timer>(window, "clock").Enabled, "hidden window stops the display-only timer");
                    ((ToolStripMenuItem)tray.ContextMenuStrip.Items[0]).PerformClick();
                    Check(window.Visible && window.Handle == handle, "tray Show restores the same window");
                    Check(Field<System.Windows.Forms.Timer>(window, "clock").Enabled, "restoring resumes the display timer");
                    bool committed = await (Task<bool>)Invoke(window, "CommitAsync", run, true, run.Token);
                    Check(!committed && !run.IsCancellationRequested && Field<CancellationTokenSource>(window, "session") == run,
                        "final UI input check refuses power while preserving monitoring");
                    using (var bitmap = new Bitmap(window.Width, window.Height))
                    {
                        window.DrawToBitmap(bitmap, new Rectangle(Point.Empty, bitmap.Size));
                        bitmap.Save(Path.Combine(Program.Root, "activity-window.png"));
                    }
                    Invoke(window, "Cancel"); await monitoring;
                    Check(Field<CancellationTokenSource>(window, "session") == null && Field<Button>(window, "start").Text == "开始监测",
                        "explicit cancellation stops monitoring and offers a normal restart");
                    inputActive = false; runtimeState = "active";
                    Field<ToolStripMenuItem>(window, "trayStart").PerformClick();
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    run = Field<CancellationTokenSource>(window, "session");
                    Check(run != null && !run.IsCancellationRequested && Field<Label>(window, "status").Text.Contains("正在运行"),
                        "a busy session still blocks sleep when input is idle");
                    window.Close();
                    SendMessage(handle, 0x0218, new IntPtr(0x0012), IntPtr.Zero); // WM_POWERBROADCAST / automatic resume
                    await Until(() => Field<CancellationTokenSource>(window, "session") == null);
                    Check(run.IsCancellationRequested && !window.Visible && tray.Visible &&
                        Field<Label>(window, "status").Text.Contains("已恢复") && Field<ToolStripMenuItem>(window, "trayStart").Enabled,
                        "Windows resume stops monitoring even in the tray and leaves restart manual");
                    ((ToolStripMenuItem)tray.ContextMenuStrip.Items[0]).PerformClick();
                    runtimeState = "idle";
                    monitoring = (Task)Invoke(window, "ArmAsync");
                    await Until(() => Field<string>(window, "phase") == "countdown");
                    SendMessage(handle, 0x0218, new IntPtr(0x0004), IntPtr.Zero); // suspend before the countdown can expire
                    await monitoring;
                    Check(!Field<DateTime?>(window, "deadline").HasValue && Field<Button>(window, "start").Enabled &&
                        Field<Label>(window, "status").Text.Contains("监测已停止"),
                        "Windows suspend cancels an armed countdown before wake");
                    SendMessage(handle, 0x0218, new IntPtr(0x0007), IntPtr.Zero); // additional user resume notification
                    Check(Field<CancellationTokenSource>(window, "session") == null &&
                        Field<Label>(window, "timing").Text.Contains("开始监测"),
                        "a second resume notification does not restart monitoring or clear restart guidance");
                    runtimeState = "active";
                    Field<ToolStripMenuItem>(window, "trayStart").PerformClick();
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    run = Field<CancellationTokenSource>(window, "session");
                    var rows = Field<DataGridView>(window, "chats").Rows;
                    Check(rows.Count == 1 && (string)rows[0].Cells[0].Value == "运行中", "successful scan displays the active session");
                    Invoke(window, "Cancel");
                    await Until(() => Field<CancellationTokenSource>(window, "session") == null);
                    queryFails = true;
                    Field<ToolStripMenuItem>(window, "trayStart").PerformClick();
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    run = Field<CancellationTokenSource>(window, "session");
                    var message = Field<Label>(window, "status").Text;
                    Check(rows.Count == 0 && message.Contains("超时") && message.Contains("不会休眠") && !run.IsCancellationRequested,
                        "timed-out scan clears the previous active row and keeps waiting without sleeping");
                    Invoke(window, "Cancel");
                    await Until(() => Field<CancellationTokenSource>(window, "session") == null);
                    retry = new TaskCompletionSource<bool>(); queryFails = false;
                    Field<ToolStripMenuItem>(window, "trayStart").PerformClick();
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    run = Field<CancellationTokenSource>(window, "session");
                    Check(rows.Count == 2 && (string)rows[0].Cells[2].Value == "T3 Code" && (string)rows[0].Cells[0].Value == "空闲" &&
                        (string)rows[1].Cells[0].Value == "未确认" && (string)rows[1].Cells[2].Value == "Codex",
                        "a partial timeout keeps fresh T3 results and displays which source was not verified");
                    window.Close();
                    retry.SetResult(true);
                    await Until(() => rows.Count == 1 && (string)rows[0].Cells[0].Value == "运行中");
                    Check(!window.Visible && Field<CancellationTokenSource>(window, "session") == run && recoveryReads == 2,
                        "the next round recovers while the window stays hidden without user action");
                    Invoke(window, "Cancel");
                    await Until(() => Field<CancellationTokenSource>(window, "session") == null);
                    ((ToolStripMenuItem)tray.ContextMenuStrip.Items[0]).PerformClick();
                    Check(window.Visible && Field<CancellationTokenSource>(window, "session") == null && recoveryReads == 2,
                        "restoring the window does not query or rearm a stopped monitor");
                    retry = null;
                    Field<ToolStripMenuItem>(window, "trayStart").PerformClick();
                    await Until(() => Field<string>(window, "phase") == "waiting");
                    run = Field<CancellationTokenSource>(window, "session");
                    ((ToolStripMenuItem)tray.ContextMenuStrip.Items[tray.ContextMenuStrip.Items.Count - 1]).PerformClick();
                    Check(window.IsDisposed && !tray.Visible && run.IsCancellationRequested, "tray Exit cancels monitoring and removes the icon");
                    results.AppendLine("No power commands executed; dry-run was forced. Core checks separately cover automatic continuation and countdown/final-query input.");
                    code = 0;
                }
                catch (Exception error) { results.AppendLine("FAIL: " + error); Application.Exit(); }
                finally { File.WriteAllText(Path.Combine(Program.Root, "lifecycle-checks.txt"), results.ToString()); }
            };
            Application.Run(window);
            return code;
        }
    }
}
