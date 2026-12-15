using System.Text.Json;
using Xunit;

namespace VsMcp.IntegrationTests;

[Collection("Native")]
public sealed class AssertionDialogTests(NativeSession session)
{
    [Fact]
    public async Task Reads_and_invokes_real_crt_assertions()
    {
        var client = session.Client;
        var directory = Path.Combine(session.SolutionDirectory, "NativeDebug");
        var source = Path.Combine(directory, "main.cpp");
        var project = Path.Combine(directory, "NativeDebug.vcxproj");
        var originalSource = File.ReadAllBytes(source);
        var originalProject = File.ReadAllBytes(project);
        string? monitorId = null;
        // Reopen the isolated fixture so its project system picks up the debug CRT setting.
        var solution = Path.Combine(session.SolutionDirectory, "VsMcp.CppTestSolution.sln");
        await client.Call<JsonElement>("solution_close");
        try
        {
            File.WriteAllText(project, File.ReadAllText(project).Replace(
                "<ClCompile><Optimization>", "<ClCompile><RuntimeLibrary>MultiThreadedDebug</RuntimeLibrary><Optimization>"));
            File.WriteAllText(source, """
                #include <crtdbg.h>
                int main() {
                    _CrtSetReportMode(_CRT_ASSERT, _CRTDBG_MODE_WNDW);
                    _ASSERTE(!"retry assertion");
                    _ASSERTE(!"ignore assertion");
                    _ASSERTE(!"abort assertion");
                    return 0;
                }
                """);
            await client.Call<JsonElement>("solution_open", new { path = solution });
            var instance = await client.Call<JsonElement>("get_vs_info");
            await client.Call<JsonElement>("startup_project_set", new { project = "NativeDebug" });
            Assert.Equal(BuildStatus.Succeeded, (await client.Call<BuildOutput>("build_projects", new { projects = new[] { "NativeDebug" } })).Status);
            var executable = Path.Combine(session.SolutionDirectory, "x64", "Debug", "NativeDebug.exe");
            var monitor = await client.Call<JsonElement>("debugger_assert_monitor_status");
            monitorId = monitor.GetProperty("monitorId").GetString();
            Assert.True(monitor.GetProperty("running").GetBoolean());
            Assert.Equal("allLocalDebuggees", monitor.GetProperty("scope").GetString());
            Assert.Equal("all", monitor.GetProperty("autoIgnore").GetString());
            await client.Call<JsonElement>("start_debugging");
            var summary = await WaitForMonitorEvent("debugSessionEnded", null);
            Assert.Equal(3, summary.GetProperty("assertionCount").GetInt32());
            Assert.Equal(3, summary.GetProperty("ignoreClosedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("ignoreUnverifiedCount").GetInt32());
            Assert.Equal(0, summary.GetProperty("ignoreErrorCount").GetInt32());
            var samples = summary.GetProperty("sampledAssertions").EnumerateArray().ToArray();
            Assert.Equal(3, samples.Length);
            Assert.All(samples, sample => Assert.Equal(executable, sample.GetProperty("executablePath").GetString(), ignoreCase: true));
            var afterSummary = await client.Call<JsonElement>("debugger_assert_monitor_status",
                new { afterEventId = summary.GetProperty("id").GetInt64(), waitSeconds = 1 });
            Assert.Empty(afterSummary.GetProperty("events").EnumerateArray());

            await client.Call<JsonElement>("debugger_assert_monitor_stop", new { monitorId });
            monitor = await client.Call<JsonElement>("debugger_assert_monitor_start", new { autoIgnoreAll = false });
            monitorId = monitor.GetProperty("monitorId").GetString();
            Assert.Equal("off", monitor.GetProperty("autoIgnore").GetString());
            await client.Call<JsonElement>("start_debugging");
            var running = await WaitForMode("dbgRunMode");
            var processId = Assert.Single(running.GetProperty("processes").EnumerateArray()).GetProperty("pid").GetInt32();
            var retry = await WaitForDialog("retry assertion", processId);
            var first = await WaitForMonitorEvent("opened", "retry assertion");
            Assert.Equal(executable, first.GetProperty("executablePath").GetString(), ignoreCase: true);
            var windowHandle = retry.GetProperty("windowHandle").GetString();
            Assert.Contains("EXECUTION_ERROR", await client.Fail("debugger_invoke_assert_button",
                new { processId, windowHandle, snapshotId = "stale", button = "abort" }));
            Assert.Equal(windowHandle, (await WaitForDialog("retry assertion", processId)).GetProperty("windowHandle").GetString());

            await Invoke(retry, processId, "retry");
            await WaitForMode("dbgBreakMode");
            var stack = await client.Call<JsonElement>("debugger_get_callstack");
            Assert.NotEmpty(stack.GetProperty("data").GetProperty("frames").EnumerateArray());
            await client.Call<JsonElement>("debugger_assert_monitor_stop", new { monitorId });
            monitor = await client.Call<JsonElement>("debugger_assert_monitor_start",
                new { expectedPath = executable, ignoreTextContains = new[] { "ignore assertion" } });
            var staleId = monitorId;
            monitorId = monitor.GetProperty("monitorId").GetString();
            Assert.Contains("EXECUTION_ERROR", await client.Fail("debugger_assert_monitor_stop", new { monitorId = staleId }));
            await client.Call<JsonElement>("debugger_continue");
            await WaitForMonitorEvent("opened", "ignore assertion");
            var ignored = await WaitForMonitorEvent("autoIgnore", null);
            Assert.Equal(processId, ignored.GetProperty("processId").GetInt32());
            Assert.Equal("dialogClosed", ignored.GetProperty("status").GetString());
            await Invoke(await WaitForDialog("abort assertion", processId), processId, "abort");
            await WaitForMode("dbgDesignMode");

            await client.Call<JsonElement>("start_debugging");
            var next = await WaitForMode("dbgRunMode");
            var nextPid = Assert.Single(next.GetProperty("processes").EnumerateArray()).GetProperty("pid").GetInt32();
            var restarted = await WaitForMonitorEvent("opened", "retry assertion");
            Assert.Equal(nextPid, restarted.GetProperty("processId").GetInt32());
            var stopped = await client.Call<JsonElement>("debugger_assert_monitor_stop", new { monitorId });
            Assert.False(stopped.GetProperty("running").GetBoolean());
            Assert.Single(stopped.GetProperty("events").EnumerateArray(), item => item.GetProperty("event").GetString() == "autoIgnore");
            monitorId = null;
            await Invoke(await WaitForDialog("retry assertion", nextPid), nextPid, "abort");
            await WaitForMode("dbgDesignMode");
            Assert.Contains("INVALID_ARGUMENT", await client.Fail("debugger_assert_monitor_start", new { ignoreTextContains = new[] { "assertion" } }));
            var resumed = await client.Call<JsonElement>("debugger_assert_monitor_start", new { autoIgnoreAll = false });
            monitorId = resumed.GetProperty("monitorId").GetString();
            Assert.Equal("allLocalDebuggees", resumed.GetProperty("scope").GetString());
            Assert.Equal("off", resumed.GetProperty("autoIgnore").GetString());

            var launch = await client.Call<JsonElement>("start_without_debugging", new { waitSeconds = 30 });
            Assert.Equal("started", launch.GetProperty("status").GetString());
            var launched = Assert.Single(launch.GetProperty("processes").EnumerateArray());
            var externalPid = launched.GetProperty("pid").GetInt32();
            using var external = System.Diagnostics.Process.GetProcessById(externalPid);
            try
            {
                var unattached = await client.Call<JsonElement>("debugger_assert_monitor_status",
                    new { afterEventId = resumed.GetProperty("lastEventId").GetInt64(), waitSeconds = 1 });
                Assert.Empty(unattached.GetProperty("events").EnumerateArray());
                var attach = await client.Call<JsonElement>("debugger_attach",
                    new { processId = externalPid, expectedPath = executable, engine = "native" });
                Assert.True(attach.GetProperty("data").GetProperty("attached").GetBoolean());
                if (attach.GetProperty("data").GetProperty("mode").GetString() == "dbgBreakMode")
                    await client.Call<JsonElement>("debugger_continue");
                var attached = await WaitForMonitorEvent("opened", "retry assertion");
                Assert.Equal(externalPid, attached.GetProperty("processId").GetInt32());
                await Invoke(await WaitForDialog("retry assertion", externalPid), externalPid, "abort");
                await WaitForMode("dbgDesignMode");
                var attachSummary = await WaitForMonitorEvent("debugSessionEnded", null);
                Assert.Equal(1, attachSummary.GetProperty("assertionCount").GetInt32());
                Assert.Equal(1, attachSummary.GetProperty("noAutoIgnoreCount").GetInt32());
            }
            finally
            {
                if (!external.HasExited) external.Kill();
            }

            async Task<JsonElement> WaitForMonitorEvent(string kind, string? marker)
            {
                long cursor = 0;
                for (var attempt = 0; attempt < 12; attempt++)
                {
                    var status = await client.Call<JsonElement>("debugger_assert_monitor_status",
                        new { afterEventId = cursor, waitSeconds = 1 });
                    Assert.Equal(monitorId, status.GetProperty("monitorId").GetString());
                    Assert.True(status.GetProperty("running").GetBoolean(), status.ToString());
                    foreach (var item in status.GetProperty("events").EnumerateArray())
                    {
                        if (item.GetProperty("event").GetString() == kind &&
                            (marker == null || item.GetProperty("dialog").GetProperty("text").EnumerateArray()
                                .Any(text => text.GetString()!.Contains(marker)))) return item;
                    }
                    cursor = status.GetProperty("lastEventId").GetInt64();
                }
                throw new InvalidOperationException($"Monitor did not report {kind} for {marker}.");
            }

            async Task<JsonElement> WaitForDialog(string marker, int pid)
            {
                JsonElement last = default;
                for (var attempt = 0; attempt < 45; attempt++)
                {
                    last = await client.Call<JsonElement>("debugger_list_assert_dialogs", new { processId = pid });
                    Assert.Equal(instance.GetProperty("pid").GetInt32(), last.GetProperty("instance").GetProperty("pid").GetInt32());
                    foreach (var dialog in last.GetProperty("dialogs").EnumerateArray())
                    {
                        if (!dialog.GetProperty("text").EnumerateArray().Any(text => text.GetString()!.Contains(marker))) continue;
                        Assert.False(dialog.GetProperty("textIncomplete").GetBoolean());
                        Assert.Equal(new[] { "abort", "retry", "ignore" }, dialog.GetProperty("buttons").EnumerateArray().Select(button => button.GetString()));
                        Assert.False(string.IsNullOrEmpty(dialog.GetProperty("snapshotId").GetString()));
                        return dialog;
                    }
                    await Task.Delay(250);
                }
                throw new InvalidOperationException($"Did not find {marker}. Last response: {last}");
            }

            async Task Invoke(JsonElement dialog, int pid, string button)
            {
                var result = await client.Call<JsonElement>("debugger_invoke_assert_button", new
                {
                    processId = pid, button,
                    windowHandle = dialog.GetProperty("windowHandle").GetString(),
                    snapshotId = dialog.GetProperty("snapshotId").GetString(),
                });
                Assert.Equal("dialogClosed", result.GetProperty("status").GetString());
            }
        }
        finally
        {
            try
            {
                if (monitorId != null)
                    await client.Call<JsonElement>("debugger_assert_monitor_stop", new { monitorId });
                await client.Call<JsonElement>("stop_debugging");
                await WaitForMode("dbgDesignMode");
                await client.Call<JsonElement>("solution_close");
            }
            finally
            {
                File.WriteAllBytes(source, originalSource);
                File.WriteAllBytes(project, originalProject);
            }
            await client.Call<JsonElement>("solution_open", new { path = solution });
        }

        async Task<JsonElement> WaitForMode(string mode)
        {
            JsonElement last = default;
            for (var attempt = 0; attempt < 60; attempt++)
            {
                last = await client.Call<JsonElement>("get_debug_status", new { waitSeconds = 1 });
                if (last.GetProperty("mode").GetString() == mode &&
                    (mode != "dbgRunMode" || last.GetProperty("processes").GetArrayLength() > 0)) return last;
                await Task.Delay(250);
            }
            throw new InvalidOperationException($"Debugger did not enter {mode}. Last response: {last}");
        }
    }
}
