# Debugger workflows

[繁體中文](debugging.zh-TW.md) · [Tool index](README.md) · [Project README](../../README.md)

Launch/attach, select processes and frames, inspect variables, set breakpoints and exception policies.

This page lists **36 tools**.

## Lifecycle and processes

| Category | MCP tools | Behavior and results |
| --- | --- | --- |
| Debug lifecycle and status | `start_debugging`, `start_without_debugging`, `without_debugging_reconcile`, `stop_debugging`, `get_debug_status` | Start or stop debugging the current startup project; return debugger mode, process IDs/paths and request status without changing startup projects or configuration. |
| Attach debugger | `debugger_attach` | Attach to a local PID after checking its absolute executable path; optional debugger engine. Requires an idle IDE. |
| Debug processes | `debugger_processes`, `debugger_select_process`, `debugger_detach_process` | List local and debugged processes, select one attached process in a paused context, or detach one exact PID/path while keeping the process alive. |
| Debug execution control | `debugger_break`, `debugger_continue`, `debugger_step_into`, `debugger_step_over`, `debugger_step_out` | Break, continue and step after checking the current debugger mode. |

## Frames, variables and evaluation

| Category | MCP tools | Behavior and results |
| --- | --- | --- |
| Debug context | `debugger_list_threads`, `debugger_select_thread`, `debugger_select_frame` | List threads in the current debug program and select a thread or stack frame while paused; verify selection by reading it back. |
| Debug data | `debugger_get_locals`, `debugger_get_callstack`, `debugger_evaluate` | Read bounded results for the current frame's locals, the current thread's call stack and expression evaluation while paused. |
| Variable expansion | `debugger_variables` | Read bounded expression children in the selected frame, or arguments from an indexed frame without selecting it. Requires an exact paused context/process/thread. Evaluation and getters may execute debuggee code; the timeout applies to root expression evaluation, not the entire traversal. |

## Breakpoints and exception policy

| Category | MCP tools | Behavior and results |
| --- | --- | --- |
| Breakpoints | `debugger_add_breakpoint`, `debugger_list_breakpoints`, `breakpoint_enable`, `debugger_remove_breakpoint` | Add file/line breakpoints with optional conditions; list, enable, disable and remove them. Binding depends on loaded symbols. |
| Advanced breakpoints | `debugger_breakpoint_add`, `debugger_breakpoint_list`, `debugger_breakpoint_update`, `debugger_breakpoint_remove` | Add file, function, data or address breakpoints with conditions/hit counts; inspect binding and update/remove one exact handle. Availability depends on the debugger engine. |
| Exception policy | `debugger_exception_policy_get`, `debugger_exception_policy_set` | Discover bounded exception groups/settings without assuming localized names; read or explicitly update one exact exception's break-when-thrown/user-unhandled policy. |

## Native assertion dialogs

1. Get the PID from `get_debug_status.processes` and call `debugger_list_assert_dialogs(processId)`. It reads visible standard English Visual C++ CRT assertion dialogs of a local process that the connected IDE is currently debugging. The result includes dialog text, available buttons, a window handle and a snapshot ID when the contents can be verified. `scanIncomplete` means the scan could not read some controls or reached its limits.
2. Call `debugger_invoke_assert_button(processId, windowHandle, snapshotId, button)` with the returned handle and ID and an explicit `abort`, `retry` or `ignore`. The tool rereads the dialog before posting a single action. `dialogClosed` confirms that the window is no longer visible. `dispatchedUnverified` means the request was queued and the window stayed visible.
3. After `retry`, check `get_debug_status` for break mode before reading the stack. `abort` may terminate the program. After an interruption, check debugger state and list the dialogs again before taking another action.

Use this workflow for local live debugging, including F5 and local attachment. Custom dialogs, localized controls, remote debugging, dumps and Ctrl+F5 are outside its scope.

### Background monitoring

When the extension loads, VS MCP monitors local live debuggees and automatically presses Ignore on recognized Visual C++ CRT Assert dialogs whose contents and Ignore button it can verify. This includes F5 and local attachment, including a later attach to an executable started outside debugging. When Visual Studio returns to design mode, it records one summary for a session in which it observed assertions. The summary counts all observed dialogs and Ignore outcomes and retains up to eight samples. The latest 32 events are kept in memory.

Use `debugger_assert_monitor_status(afterEventId, waitSeconds)` to wait for new events for up to 30 seconds. Use the returned `lastEventId` as the next cursor. Opened, updated and closed events include the PID and dialog contents. The `debugSessionEnded` event contains the summary counts and samples.

To change the rule, stop the current monitor with `debugger_assert_monitor_stop(monitorId)` and call `debugger_assert_monitor_start`. Set `autoIgnoreAll: false` to observe without clicking. Supply an exact `expectedPath` to limit monitoring to one executable and optionally pass `ignoreTextContains` or set `autoIgnoreAll: true`. Call `debugger_assert_monitor_start()` to restore the startup default. A monitor restart starts a new set of recorded events. An Ignore already queued to Windows can still take effect after stopping.

## Usage and limitations

`start_without_debugging` posts Ctrl+F5 using the current configuration and startup projects. It supports projects exposing one EXE through the active Built output group (managed DLLs require an EXE apphost). It returns `started`, PIDs and paths only after observing all expected executables as new descendants of this VS; this does not prove application readiness. Otherwise it returns `unconfirmed`. Observation continues up to 120 seconds independently of caller cancellation. Read `get_debug_status.withoutDebuggingRequest` for results. Builds, tests, debugging and unresolved launches prevent duplicate requests. Unconfirmed requests keep blocking launches. Use `without_debugging_reconcile(requestId)` to take a fresh process snapshot even after background observation expires. After inspecting VS, explicitly passing `abandonTracking: true` and `acknowledgeLaunchMayStillOccur: true` marks an unresolved request `abandoned` and releases tracking. This does not cancel a queued command, prove launch failure or terminate processes; a late launch is still possible. Stale request IDs cannot change newer requests, and active builds/tests/debugging prevent abandonment. Short-lived processes and detached launchers may be missed; external programs, browsers and dotnet-hosted DLL launches are unsupported. `stop_debugging` does not terminate these processes.

`debugger_attach(processId, expectedPath, engine?)` checks the local executable path before attaching through the connected debugger. Inspect `get_debug_status` after an interrupted attach before retrying.

`debugger_list_threads` and `debugger_get_callstack` return a `contextId` and `processId`; call stacks also return `threadId` and one-based `frameIndex`. Pass those values to `debugger_select_thread` or `debugger_select_frame`. Tokens expire on continue, step, debugger mode changes or a different debug program. Switching threads requires a fresh call stack before choosing a frame. Selections do not resume execution, move the instruction pointer, freeze threads or switch debug processes/programs. Locals and evaluation use the selected frame; thread/frame availability depends on the engine.
