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
        [Description("Restart background monitoring after stopping it. With no arguments, automatically Ignore all recognized assertions in local debuggees, as on VS MCP startup. Supply an exact executable path to restrict monitoring. Set autoIgnoreAll to false for observation only unless a text rule is supplied. Follows later F5 and attach sessions until stopped or VS closes.")]
        public async Task<CallToolResult> MonitorStartAsync(
            [Description("Absolute executable path. Omit to monitor all local debuggees. Required for a text rule.")] string expectedPath = null,
            [Description("With an exact executable path, automatically Ignore only when every supplied fragment occurs in the same dialog.")] string[] ignoreTextContains = null,
            [Description("Ignore every recognized assertion in scope. Defaults to true with no executable path, false with an exact path. Set false for observation only; true is mutually exclusive with ignoreTextContains.")] bool? autoIgnoreAll = null,
            CancellationToken cancellationToken = default)
        {
            if (expectedPath != null && (!Uri.TryCreate(expectedPath, UriKind.Absolute, out var uri) || !uri.IsFile || !Path.IsPathRooted(expectedPath)))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Supply an absolute executable path.");
            var fragments = ignoreTextContains ?? Array.Empty<string>();
            if (fragments.Any(string.IsNullOrWhiteSpace) || (autoIgnoreAll == true && fragments.Length != 0))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Use non-empty text fragments or autoIgnoreAll.");
            if (expectedPath == null && fragments.Length != 0)
                throw new McpToolException(ToolErrorCode.InvalidArgument, "A text rule requires an exact executable path.");

            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var instance = _vs.Instance();
            var path = expectedPath == null ? null : Path.GetFullPath(expectedPath);
            lock (_monitorGate)
            {
                if (_disposed) throw Error("The Visual Studio tool provider is closing.", instance);
                if (_monitor != null && !_monitor.Worker.IsCompleted)
                    throw Error("An assertion monitor is already active. Stop it before changing its target or rule.", instance);
                var monitor = StartMonitor(path, fragments, autoIgnoreAll ?? (path == null));
                return ToolJson.Result(MonitorStatus(instance, monitor, null));
            }
        }

        public void StartDefaultMonitor()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            lock (_monitorGate)
                StartMonitor(null, Array.Empty<string>(), true);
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
        [Description("Read the monitor's state and up to its latest 32 in-memory events. A debugSessionEnded event summarizes observed assertions and Ignore outcomes when Visual Studio returns to design mode. Pass the last event ID to read only newer events. With afterEventId and waitSeconds, wait for a new event or the monitor to stop. The monitor continues independently of this request.")]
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
            var summary = new AssertionSessionSummary();
            int? generation = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    (int Generation, bool IsDesignMode, List<(int Pid, string Path, JObject Instance)> Targets) scan;
                    try
                    {
                        scan = await GetMonitoredDebuggeesAsync(monitor.Path, token).ConfigureAwait(false);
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
                    token.ThrowIfCancellationRequested();
                    if (scan.IsDesignMode || (generation.HasValue && generation.Value != scan.Generation))
                    {
                        foreach (var observation in previous.Values) Publish(monitor, "closed", observation);
                        previous.Clear();
                        attempted.Clear();
                        if (summary.AssertionCount > 0)
                        {
                            Publish(monitor, "debugSessionEnded", summary.Describe());
                            summary = new AssertionSessionSummary();
                        }
                    }
                    generation = scan.Generation;
                    var visible = new Dictionary<string, JObject>();
                    var incomplete = new HashSet<int>();
                    foreach (var target in scan.Targets)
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
                            var snapshotId = (string)dialog["snapshotId"];
                            if (previous.TryGetValue(key, out var prior) && snapshotId != null &&
                                (string)prior["dialog"]["snapshotId"] is string priorSnapshot && priorSnapshot != snapshotId)
                            {
                                // A replacement can reuse the same HWND between scans.
                                Publish(monitor, "closed", prior);
                                attempted.Remove(key);
                                prior = null;
                            }
                            if (prior == null)
                            {
                                summary.Opened(observation);
                                Publish(monitor, "opened", observation);
                            }
                            else if (!JToken.DeepEquals(prior, observation))
                                Publish(monitor, "updated", observation);

                            if (snapshotId == null || !dialog["buttons"].Values<string>().Contains("ignore") ||
                                !MatchesIgnoreRule(monitor, dialog["text"].Values<string>()) || !attempted.Add(key)) continue;
                            var action = new JObject { ["processId"] = pid, ["windowHandle"] = handle, ["button"] = "ignore" };
                            try
                            {
                                var result = await InvokeButtonAsync(pid, handle, snapshotId, AssertionButton.Ignore, token, scan.Generation).ConfigureAwait(false);
                                action["status"] = (string)result["status"];
                            }
                            catch (Exception error) when (error is McpToolException || error is COMException)
                            {
                                action["error"] = error.Message;
                            }
                            summary.RecordIgnore(action);
                            Publish(monitor, "autoIgnore", action);
                            if ((string)action["status"] == "dialogClosed")
                            {
                                // A close confirmed by the action need not be seen in the next window enumeration.
                                visible.Remove(key);
                                previous.Remove(key);
                                Publish(monitor, "closed", observation);
                            }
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

        private async Task<(int Generation, bool IsDesignMode, List<(int Pid, string Path, JObject Instance)> Targets)>
            GetMonitoredDebuggeesAsync(string path, CancellationToken token)
        {
            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(token);
            var candidates = new List<(int Pid, string Path, JObject Instance)>();
            var debugger = _vs.Dte.Debugger;
            var runner = _vs.Debug();
            var generation = runner.SessionGeneration;
            var isDesignMode = debugger.CurrentMode == EnvDTE.dbgDebugMode.dbgDesignMode;
            if (isDesignMode || runner.IsDumpSession) return (generation, isDesignMode, candidates);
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
            return (generation, false, candidates);
        }

        private static bool MatchesIgnoreRule(AssertionMonitor monitor, IEnumerable<string> text) =>
            monitor.IgnoreAll || (monitor.IgnoreText.Length != 0 &&
                monitor.IgnoreText.All(fragment => text.Any(line => line.IndexOf(fragment, StringComparison.Ordinal) >= 0)));

        private sealed class AssertionSessionSummary
        {
            private const int SampleLimit = 8;
            private readonly JArray _samples = new JArray();
            private int _ignoreClosed;
            private int _ignoreUnverified;
            private int _ignoreErrors;
            public int AssertionCount { get; private set; }

            public void Opened(JObject observation)
            {
                AssertionCount++;
                if (_samples.Count < SampleLimit) _samples.Add(observation.DeepClone());
            }

            public void RecordIgnore(JObject action)
            {
                if ((string)action["status"] == "dialogClosed") _ignoreClosed++;
                else if (action["error"] != null) _ignoreErrors++;
                else _ignoreUnverified++;
            }

            public JObject Describe() => new JObject
            {
                ["assertionCount"] = AssertionCount,
                ["ignoreClosedCount"] = _ignoreClosed,
                ["ignoreUnverifiedCount"] = _ignoreUnverified,
                ["ignoreErrorCount"] = _ignoreErrors,
                ["noAutoIgnoreCount"] = AssertionCount - _ignoreClosed - _ignoreUnverified - _ignoreErrors,
                ["sampledAssertions"] = _samples.DeepClone(),
                ["omittedSampleCount"] = AssertionCount - _samples.Count,
            };
        }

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
