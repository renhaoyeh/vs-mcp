using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Newtonsoft.Json.Linq;
using VsMcp.Mcp;
using VsMcp.Services.Debugging;
using VsMcp.Services.VisualStudio;

namespace VsMcp.Tools
{
    internal sealed partial class AssertionDialogTools
    {
        private readonly object _monitorGate = new object();
        private AssertionMonitor _monitor;
        private long _lastEventId;
        private bool _disposed;

        private sealed class AssertionMonitor
        {
            public string Path;
            public string[] IgnoreText;
            public bool IgnoreAll;
            public string Id = Guid.NewGuid().ToString("N");
            public CancellationTokenSource Stop = new CancellationTokenSource();
            public Task Worker;
            public Queue<JObject> Events = new Queue<JObject>();
            public int DroppedEvents;
            public long LastEventId;
            public string Error;
            public TaskCompletionSource<bool> Changed = NewSignal();
        }

        [McpServerTool(Name = "debugger_assert_monitor_start", Title = "Start background assertion monitoring", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
        [Description("Restart background monitoring after stopping it. Omit expectedPath for observation of all local debuggees, which VS MCP starts automatically when it loads. Supply an exact executable path to restrict monitoring and optionally enable Ignore by text or for all recognized assertions of that executable. Follows later F5 and attach sessions until stopped or VS closes.")]
        public async Task<CallToolResult> MonitorStartAsync(
            [Description("Absolute executable path. Omit to observe all local debuggees. Required to enable automatic Ignore.")] string expectedPath = null,
            [Description("Every supplied fragment must occur in the same dialog for automatic Ignore. Omit for observation only.")] string[] ignoreTextContains = null,
            [Description("Explicitly Ignore every recognized assertion for this executable. Mutually exclusive with ignoreTextContains.")] bool autoIgnoreAll = false,
            CancellationToken cancellationToken = default)
        {
            if (expectedPath != null && (!Uri.TryCreate(expectedPath, UriKind.Absolute, out var uri) || !uri.IsFile || !Path.IsPathRooted(expectedPath)))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Supply an absolute executable path.");
            var fragments = ignoreTextContains ?? Array.Empty<string>();
            if (fragments.Any(string.IsNullOrWhiteSpace) || (autoIgnoreAll && fragments.Length != 0))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Use non-empty text fragments or autoIgnoreAll.");
            if (expectedPath == null && (autoIgnoreAll || fragments.Length != 0))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Automatic Ignore requires an exact executable path.");

            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var instance = _vs.Instance();
            var path = expectedPath == null ? null : Path.GetFullPath(expectedPath);
            lock (_monitorGate)
            {
                if (_disposed) throw Error("The Visual Studio tool provider is closing.", instance);
                if (_monitor != null && !_monitor.Worker.IsCompleted)
                    throw Error("An assertion monitor is already active. Stop it before changing its target or rule.", instance);
                var monitor = StartMonitor(path, fragments, autoIgnoreAll);
                return ToolJson.Result(MonitorStatus(instance, monitor, null));
            }
        }

        public void StartDefaultMonitor()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            lock (_monitorGate)
                StartMonitor(null, Array.Empty<string>(), false);
        }

        // Call under _monitorGate, after any previous worker has completed.
        private AssertionMonitor StartMonitor(string path, string[] fragments, bool ignoreAll)
        {
            var monitor = new AssertionMonitor { Path = path, IgnoreText = fragments.ToArray(), IgnoreAll = ignoreAll, LastEventId = _lastEventId };
            _monitor = monitor;
            monitor.Worker = Task.Run(() => ObserveAssertionsAsync(monitor), CancellationToken.None);
            return monitor;
        }

        [McpServerTool(Name = "debugger_assert_monitor_status", Title = "Read background assertion events", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
        [Description("Read the monitor's state and up to its latest 32 in-memory events. Pass the last event ID to read only newer events. With afterEventId and waitSeconds, wait for a new event or the monitor to stop. The monitor continues independently of this request.")]
        public async Task<CallToolResult> MonitorStatusAsync(
            [Description("Return only events with an ID greater than this value.")] long? afterEventId = null,
            [Description("With afterEventId, wait this many seconds for an event, between 0 and 30.")] int waitSeconds = 0,
            CancellationToken cancellationToken = default)
        {
            if (waitSeconds < 0 || waitSeconds > 30 || afterEventId < 0)
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Use a non-negative event ID and waitSeconds between 0 and 30.");
            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var instance = _vs.Instance();
            Task changed;
            lock (_monitorGate)
            {
                var monitor = _monitor;
                if (waitSeconds == 0 || !afterEventId.HasValue || monitor == null || monitor.Worker.IsCompleted ||
                    monitor.Stop.IsCancellationRequested || monitor.Events.Any(item => (long)item["id"] > afterEventId.Value))
                    return ToolJson.Result(MonitorStatus(instance, monitor, afterEventId));
                changed = monitor.Changed.Task;
            }
            await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(waitSeconds), cancellationToken)).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_monitorGate) return ToolJson.Result(MonitorStatus(instance, _monitor, afterEventId));
        }

        [McpServerTool(Name = "debugger_assert_monitor_stop", Title = "Stop background assertion monitoring", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
        [Description("Stop background monitoring and any pending automatic Ignore for the given monitor ID. An Ignore already queued to Windows can still take effect. Returns retained events. A stale ID cannot stop a newer monitor.")]
        public async Task<CallToolResult> MonitorStopAsync(
            [Description("The monitorId returned by the monitor start or status tool.")] string monitorId,
            CancellationToken cancellationToken = default)
        {
            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var instance = _vs.Instance();
            AssertionMonitor monitor;
            lock (_monitorGate)
            {
                monitor = _monitor;
                if (monitor == null || monitor.Id != monitorId) throw Error("The assertion monitor ID is stale or unknown.", instance);
                monitor.Stop.Cancel();
                monitor.Changed.TrySetResult(true);
            }
            await monitor.Worker.ConfigureAwait(false);
            lock (_monitorGate) return ToolJson.Result(MonitorStatus(instance, monitor, null));
        }

        public void Dispose()
        {
            lock (_monitorGate)
            {
                _disposed = true;
                _monitor?.Stop.Cancel();
                _monitor?.Changed.TrySetResult(true);
            }
        }

        private async Task ObserveAssertionsAsync(AssertionMonitor monitor)
        {
            var token = monitor.Stop.Token;
            var previous = new Dictionary<string, JObject>();
            var attempted = new HashSet<string>();
            try
            {
                while (!token.IsCancellationRequested)
                {
                    List<(int Pid, string Path, JObject Instance)> targets;
                    try
                    {
                        targets = await GetMonitoredDebuggeesAsync(monitor.Path, token).ConfigureAwait(false);
                        lock (_monitorGate) monitor.Error = null;
                    }
                    catch (COMException error)
                    {
                        // DTE can temporarily reject calls while the debugger changes mode.
                        lock (_monitorGate) monitor.Error = error.Message;
                        await Task.Delay(250, token).ConfigureAwait(false);
                        continue;
                    }
                    await TaskScheduler.Default;
                    var visible = new Dictionary<string, JObject>();
                    var incomplete = new HashSet<int>();
                    foreach (var target in targets)
                    {
                        var pid = target.Pid;
                        JObject[] dialogs;
                        long started;
                        try
                        {
                            using (var process = OpenProcess(pid, target.Path, target.Instance))
                            {
                                started = process.StartTime.ToUniversalTime().Ticks;
                                dialogs = AssertionDialogs.List(pid, token, out var partial).Select(item => item.Describe(pid, started)).ToArray();
                                if (partial) incomplete.Add(pid);
                                if (process.HasExited) continue;
                            }
                        }
                        catch (Exception error) when (error is McpToolException || error is Win32Exception || error is InvalidOperationException)
                        {
                            // The debuggee may exit between DTE enumeration and reading its windows.
                            incomplete.Add(pid);
                            continue;
                        }

                        foreach (var dialog in dialogs)
                        {
                            var handle = (string)dialog["windowHandle"];
                            var key = $"{pid}:{started}:{handle}";
                            var observation = new JObject { ["processId"] = pid, ["executablePath"] = target.Path, ["dialog"] = dialog };
                            visible[key] = observation;
                            if (!previous.TryGetValue(key, out var prior) || !JToken.DeepEquals(prior, observation))
                                Publish(monitor, prior == null ? "opened" : "updated", observation);

                            var snapshotId = (string)dialog["snapshotId"];
                            if (snapshotId == null || !dialog["buttons"].Values<string>().Contains("ignore") ||
                                !MatchesIgnoreRule(monitor, dialog["text"].Values<string>()) || !attempted.Add(key)) continue;
                            var action = new JObject { ["processId"] = pid, ["windowHandle"] = handle, ["button"] = "ignore" };
                            try
                            {
                                var result = await InvokeButtonAsync(pid, handle, snapshotId, AssertionButton.Ignore, token).ConfigureAwait(false);
                                action["status"] = (string)result["status"];
                            }
                            catch (Exception error) when (error is McpToolException || error is COMException)
                            {
                                action["error"] = error.Message;
                            }
                            Publish(monitor, "autoIgnore", action);
                        }
                    }
                    foreach (var item in previous.Where(item => !visible.ContainsKey(item.Key)))
                    {
                        if (incomplete.Contains((int)item.Value["processId"])) visible.Add(item.Key, item.Value);
                        else Publish(monitor, "closed", item.Value);
                    }
                    attempted.IntersectWith(visible.Keys);
                    previous = visible;
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                lock (_monitorGate) monitor.Error = error.Message;
                Publish(monitor, "monitorError", new JObject { ["error"] = error.Message });
            }
            finally
            {
                lock (_monitorGate)
                {
                    monitor.Stop.Cancel();
                    monitor.Changed.TrySetResult(true);
                }
            }
        }

        private async Task<List<(int Pid, string Path, JObject Instance)>> GetMonitoredDebuggeesAsync(string path, CancellationToken token)
        {
            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var candidates = new List<(int Pid, string Path, JObject Instance)>();
            var debugger = _vs.Dte.Debugger;
            if (debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgDesignMode || _vs.Debug().IsDumpSession) return candidates;
            var instance = _vs.Instance();
            foreach (EnvDTE.Process process in debugger.DebuggedProcesses)
            {
                if (path != null && !VsContext.Same(path, process.Name)) continue;
                var pid = process.ProcessID;
                try
                {
                    var actualPath = RequireLocalDebuggee(pid, instance);
                    if (path == null || VsContext.Same(path, actualPath)) candidates.Add((pid, actualPath, instance));
                }
                catch (McpToolException) { /* a remote, detached or ambiguous process is not eligible */ }
            }
            return candidates;
        }

        private static bool MatchesIgnoreRule(AssertionMonitor monitor, IEnumerable<string> text) =>
            monitor.IgnoreAll || (monitor.IgnoreText.Length != 0 &&
                monitor.IgnoreText.All(fragment => text.Any(line => line.IndexOf(fragment, StringComparison.Ordinal) >= 0)));

        private void Publish(AssertionMonitor monitor, string kind, JObject observation)
        {
            lock (_monitorGate)
            {
                if (monitor.Events.Count == 32)
                {
                    monitor.Events.Dequeue();
                    monitor.DroppedEvents++;
                }
                var entry = (JObject)observation.DeepClone();
                entry["id"] = monitor.LastEventId = ++_lastEventId;
                entry["event"] = kind;
                entry["observedAtUtc"] = DateTime.UtcNow.ToString("O");
                monitor.Events.Enqueue(entry);
                monitor.Changed.TrySetResult(true);
                monitor.Changed = NewSignal();
            }
        }

        private JObject MonitorStatus(JObject instance, AssertionMonitor monitor, long? afterEventId) => new JObject
        {
            ["instance"] = instance,
            ["monitorId"] = monitor?.Id,
            ["running"] = monitor != null && !monitor.Stop.IsCancellationRequested,
            ["scope"] = monitor == null ? null : monitor.Path == null ? "allLocalDebuggees" : "exactExecutable",
            ["executablePath"] = monitor?.Path,
            ["autoIgnore"] = monitor == null ? null : monitor.IgnoreAll ? "all" : monitor.IgnoreText.Length == 0 ? "off" : "matchingText",
            ["ignoreTextContains"] = new JArray(monitor?.IgnoreText ?? Array.Empty<string>()),
            ["lastEventId"] = monitor?.LastEventId ?? _lastEventId,
            ["droppedEvents"] = monitor?.DroppedEvents ?? 0,
            ["error"] = monitor?.Error,
            ["events"] = new JArray(monitor?.Events.Where(item => !afterEventId.HasValue || (long)item["id"] > afterEventId.Value)
                .Select(item => item.DeepClone()) ?? Enumerable.Empty<JToken>()),
        };

        private static TaskCompletionSource<bool> NewSignal() =>
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
