using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE80;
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
    internal sealed partial class AssertionDialogTools : IDisposable
    {
        private readonly VsContext _vs;
        private readonly SemaphoreSlim _invoke = new SemaphoreSlim(1);
        private readonly Dictionary<string, (int Pid, AssertionDialogs.Snapshot Dialog)> _dispatched =
            new Dictionary<string, (int, AssertionDialogs.Snapshot)>();

        public AssertionDialogTools(VsContext vs) { _vs = vs; }

        [McpServerTool(Name = "debugger_list_assert_dialogs", Title = "Read native assertion dialogs", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = true)]
        [Description("Read visible standard English Visual C++ CRT assertion dialogs for one local process currently debugged by the connected VS. Returns instance, process ID, executable path, window handles, text, available buttons and snapshot IDs. scanIncomplete means some dialog text could not be read. Use get_debug_status to find the PID. Custom dialogs, remote debugging, dump sessions and Ctrl+F5 are outside this tool's scope.")]
        public async Task<CallToolResult> ListAsync(
            [Description("Local debuggee PID from get_debug_status.processes.")] int processId,
            CancellationToken cancellationToken = default)
        {
            await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
            var instance = _vs.Instance();
            var debugPath = RequireLocalDebuggee(processId, instance);
            await TaskScheduler.Default;
            using (var process = OpenProcess(processId, debugPath, instance))
            {
                var started = process.StartTime.ToUniversalTime().Ticks;
                var dialogs = AssertionDialogs.List(processId, cancellationToken, out var scanIncomplete);
                if (process.HasExited) throw Error("The selected debuggee exited during the scan.", instance);
                return ToolJson.Result(new JObject
                {
                    ["instance"] = instance,
                    ["processId"] = processId,
                    ["executablePath"] = debugPath,
                    ["dialogs"] = new JArray(dialogs.Select(dialog => dialog.Describe(processId, started))),
                    ["scanIncomplete"] = scanIncomplete,
                });
            }
        }

        [McpServerTool(Name = "debugger_invoke_assert_button", Title = "Invoke a native assertion button", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = true)]
        [Description("Queue exactly one explicit Abort, Retry or Ignore on a previously read Visual C++ assertion dialog in the connected VS's local debuggee. Rechecks the process and exact visible dialog snapshot before posting. Abort may terminate the debuggee. dialogClosed means the window is no longer visible; dispatchedUnverified means the click was queued but closing was not observed. After interruption, inspect get_debug_status and list dialogs before taking another action.")]
        public async Task<CallToolResult> InvokeAsync(
            [Description("Debuggee PID returned by debugger_list_assert_dialogs.")] int processId,
            [Description("Exact windowHandle returned by debugger_list_assert_dialogs.")] string windowHandle,
            [Description("Non-null snapshotId returned for the exact window and contents.")] string snapshotId,
            [Description("The requested assertion button: abort, retry, or ignore.")] AssertionButton button,
            CancellationToken cancellationToken = default)
            => ToolJson.Result(await InvokeButtonAsync(processId, windowHandle, snapshotId, button, cancellationToken));

        private async Task<JObject> InvokeButtonAsync(int processId, string windowHandle, string snapshotId,
            AssertionButton button, CancellationToken cancellationToken, int? expectedSessionGeneration = null)
        {
            if (!AssertionDialogs.TryParseHandle(windowHandle, out var window) ||
                string.IsNullOrEmpty(snapshotId) || !Enum.IsDefined(typeof(AssertionButton), button))
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Supply a listed windowHandle, snapshotId and supported button.");

            await _invoke.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                var instance = _vs.Instance();
                var debugPath = RequireLocalDebuggee(processId, instance);
                await TaskScheduler.Default;
                using (var process = OpenProcess(processId, debugPath, instance))
                {
                    var started = process.StartTime.ToUniversalTime().Ticks;
                    foreach (var action in _dispatched.Where(item => !AssertionDialogs.IsVisible(item.Value.Dialog, item.Value.Pid)).ToArray())
                        _dispatched.Remove(action.Key);
                    if (_dispatched.ContainsKey(snapshotId))
                        throw Error("A button was already dispatched for this snapshot. Inspect the debugger and the dialog.", instance);

                    ReadMatchingSnapshot(window, processId, started, snapshotId, button, 500, instance);

                    await _vs.JoinableTaskFactory.SwitchToMainThreadAsync(cancellationToken);
                    if (expectedSessionGeneration.HasValue && _vs.Debug().SessionGeneration != expectedSessionGeneration.Value)
                        throw Error("The debug session ended before the automatic Ignore could be sent.", instance);
                    if (!VsContext.Same(debugPath, RequireLocalDebuggee(processId, instance)))
                        throw Error("The selected debuggee changed.", instance);
                    // Recheck the text and queue on the UI thread without yielding to a detach.
                    // Use a short, non-pumping native read budget for this last check only.
                    var snapshot = ReadMatchingSnapshot(window, processId, started, snapshotId, button, 80, instance);
                    var control = snapshot.Buttons[button];
                    try
                    {
                        // Keep Stop and the final queue operation ordered.
                        lock (_monitorGate)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            if (_disposed) throw Error("The Visual Studio tool provider is closing.", instance);
                            if (process.HasExited || !AssertionDialogs.CanPost(snapshot, processId, button, control))
                                throw Error("The selected debuggee or assertion button is no longer available.", instance);
                            AssertionDialogs.Post(snapshot, control, button);
                            _dispatched.Add(snapshotId, (processId, snapshot));
                        }
                        var status = await AssertionDialogs.WaitForCloseAsync(snapshot, processId).ConfigureAwait(false);
                        if (status == "dialogClosed") _dispatched.Remove(snapshotId);
                        return new JObject
                        {
                            ["instance"] = instance, ["processId"] = processId, ["executablePath"] = debugPath,
                            ["windowHandle"] = snapshot.Handle, ["button"] = button.ToString().ToLowerInvariant(),
                            ["status"] = status,
                        };
                    }
                    catch (Win32Exception error) { throw Error("Could not post the assertion action: " + error.Message, instance); }
                }
            }
            finally { _invoke.Release(); }
        }

        private static AssertionDialogs.Snapshot ReadMatchingSnapshot(IntPtr window, int pid, long started,
            string snapshotId, AssertionButton button, int budgetMilliseconds, JObject instance)
        {
            var snapshot = AssertionDialogs.Read(window, pid, Stopwatch.StartNew(), budgetMilliseconds);
            if (snapshot == null || snapshot.Incomplete || !AssertionDialogs.IsAssertion(snapshot) ||
                !snapshot.Buttons.ContainsKey(button) || snapshot.Fingerprint(pid, started) != snapshotId)
                throw Error("The assertion or button could not be verified. Read the dialogs again.", instance);
            return snapshot;
        }

        private string RequireLocalDebuggee(int pid, JObject instance)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (pid <= 0 || pid == (int)instance["pid"])
                throw new McpToolException(ToolErrorCode.InvalidArgument, "Choose a local debuggee PID.", instance);
            var debugger = _vs.Dte.Debugger;
            var debugged = debugger.DebuggedProcesses.Cast<EnvDTE.Process>().OfType<Process2>()
                .Where(process =>
                {
                    ThreadHelper.ThrowIfNotOnUIThread();
                    return process.ProcessID == pid;
                }).ToArray();
            if (debugged.Length != 1 || _vs.Debug().IsDumpSession)
                throw Error("The PID is not a live debuggee of the connected Visual Studio instance.", instance);

            var target = debugged[0];
            var transport = target.Transport?.ID;
            var qualifier = target.TransportQualifier ?? "";
            var locals = debugger.LocalProcesses.Cast<EnvDTE.Process>().OfType<Process2>();
            if (!locals.Any(process =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                return process.ProcessID == pid && process.Transport?.ID == transport &&
                    VsContext.Same(process.TransportQualifier ?? "", qualifier);
            }))
                throw Error("The debugger has not identified the PID as a local process.", instance);
            return target.Name;
        }

        private static Process OpenProcess(int pid, string debugPath, JObject instance)
        {
            Process process = null;
            try
            {
                process = Process.GetProcessById(pid);
                // Keep this process object bound to the original OS process through the button check.
                var handle = process.SafeHandle;
                if (handle.IsInvalid || process.HasExited || !VsContext.Same(process.MainModule?.FileName, debugPath))
                    throw Error("The process exited or its executable path no longer matches the debuggee.", instance);
                return process;
            }
            catch (Exception error)
            {
                process?.Dispose();
                if (error is Win32Exception || error is ArgumentException || error is InvalidOperationException)
                    throw Error("Could not verify the local debuggee: " + error.Message, instance);
                throw;
            }
        }

        private static McpToolException Error(string message, JObject instance) =>
            new McpToolException(ToolErrorCode.ExecutionError, message, new JObject { ["instance"] = instance.DeepClone() });
    }
}
