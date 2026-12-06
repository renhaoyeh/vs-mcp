#nullable enable
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ModelContextProtocol.Client;
using Xunit;

namespace VsMcp.BridgeTests;

public sealed class InstallationTests
{
    [Fact]
    public async Task Setup_installs_without_VS_or_external_runtime_and_reinstalls_while_in_use()
    {
        using var install = new Installation();
        await install.Setup();
        var expectedVersion = typeof(VsMcp.Bridge.Program).Assembly.GetName().Version!.ToString(3);
        var selected = File.ReadAllText(install.Pointer);
        Assert.StartsWith(expectedVersion + "-", selected);
        using var config = JsonDocument.Parse(File.ReadAllText(Path.Combine(install.Root, "mcp-config.json")));
        Assert.Equal(install.Launcher, config.RootElement.GetProperty("mcpServers").GetProperty("visual-studio").GetProperty("command").GetString());
        var prompt = File.ReadAllText(Path.Combine(install.Root, "configure-mcp-agent.txt"));
        Assert.Contains("Add or update only the visual-studio entry.", prompt);
        Assert.Contains("Name: visual-studio", prompt);
        Assert.Contains("Transport: stdio", prompt);
        Assert.Contains(@"Command: %LOCALAPPDATA%\Programs\VsMcp\VsMcp.Launcher.exe", prompt);
        Assert.Contains("Arguments: none", prompt);
        Assert.Contains("Expand %LOCALAPPDATA% before saving the command.", prompt);
        Assert.Contains("use the command from the mcp-config.json", prompt);
        Assert.DoesNotContain(install.Launcher, prompt);
        Assert.DoesNotContain("list_vs_instances", prompt);
        Assert.DoesNotContain("connect_vs_instance", prompt);
        Assert.DoesNotContain("get_vs_info", prompt);
        var trace = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = install.Launcher,
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["DOTNET_ROOT"] = Path.Combine(install.Root, "no-dotnet"),
                ["DOTNET_ROOT_X64"] = Path.Combine(install.Root, "no-dotnet"),
                ["DOTNET_HOST_TRACE"] = "1",
            },
            StandardErrorLines = trace.Enqueue,
        }));
        Assert.Equal(expectedVersion, client.ServerInfo?.Version);
        Assert.Equal(93, (await client.ListToolsAsync()).Count);
        Assert.Contains(trace, line => line.Contains(Path.Combine(install.Root, "versions", selected.Trim(), "coreclr.dll"), StringComparison.OrdinalIgnoreCase));
        await install.Setup();
        Assert.Equal(selected, File.ReadAllText(install.Pointer));
        Assert.Equal(93, (await client.ListToolsAsync()).Count);
        // A separately compiled fixture selects a different immutable directory with the same valid payload.
        var original = Path.Combine(install.Root, "versions", selected.Trim(), "VsMcp.Bridge.exe");
        var originalHash = System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(original));
        await install.Setup(upgrade: true);
        Assert.NotEqual(selected, File.ReadAllText(install.Pointer));
        Assert.Equal(originalHash, System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(original)));
        Assert.Equal(93, (await client.ListToolsAsync()).Count); // Existing connection is still usable.
        await using var next = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions { Command = install.Launcher }));
        Assert.Equal(93, (await next.ListToolsAsync()).Count);
    }

    [Fact]
    public async Task Setup_replaces_running_changed_launcher_without_stopping_other_installations()
    {
        using var install = new Installation();
        using var other = new Installation();
        await install.Setup();
        await other.Setup();
        // A PE overlay keeps this launcher executable while simulating an older binary.
        var originalLauncher = File.ReadAllBytes(install.Launcher);
        using (var overlay = new FileStream(install.Launcher, FileMode.Append)) overlay.WriteByte(0);
        var start = new ProcessStartInfo(install.Launcher)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        };
        using var launcher = Process.Start(start)!;
        await using var otherClient = await McpClient.CreateAsync(new StdioClientTransport(
            new StdioClientTransportOptions { Command = other.Launcher }));
        try
        {
            Assert.False(launcher.HasExited);
            await install.Setup();
            await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(originalLauncher, File.ReadAllBytes(install.Launcher));
            Assert.Equal(93, (await otherClient.ListToolsAsync()).Count);
            await using var next = await McpClient.CreateAsync(new StdioClientTransport(
                new StdioClientTransportOptions { Command = install.Launcher }));
            Assert.Equal(93, (await next.ListToolsAsync()).Count);
        }
        finally
        {
            if (!launcher.HasExited) { launcher.Kill(); await launcher.WaitForExitAsync(); }
        }
    }

    [Fact]
    public async Task Terminating_launcher_closes_only_its_Bridge_child()
    {
        using var install = new Installation();
        await install.Setup();
        using var launcher = Process.Start(new ProcessStartInfo(install.Launcher)
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true,
        })!;
        // Identify our child by its unique installation path without interacting with other clients.
        Process? child = null;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (child == null)
            {
                foreach (var candidate in Process.GetProcessesByName("VsMcp.Bridge"))
                {
                    try
                    {
                        if (candidate.MainModule?.FileName?.StartsWith(install.Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) == true)
                        { child = candidate; break; }
                    }
                    catch (System.ComponentModel.Win32Exception) { }
                    if (candidate != child) candidate.Dispose();
                }
                if (child == null) await Task.Delay(50, timeout.Token);
            }
            launcher.Kill();
            await launcher.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        }
        finally
        {
            if (!launcher.HasExited) { launcher.Kill(); await launcher.WaitForExitAsync(); }
            child?.Dispose();
        }
    }

    [Fact]
    public async Task Incomplete_or_corrupt_payload_never_replaces_previous_selection()
    {
        using var install = new Installation();
        await install.Setup();
        var version = File.ReadAllText(install.Pointer).Trim();
        File.WriteAllText(Path.Combine(install.Root, "versions", version, "VsMcp.Bridge.dll"), "corrupt");
        // A previous selection must survive even if the staged new version fails verification.
        File.WriteAllText(install.Pointer, "previous-version\r\n");
        await install.Setup(expectSuccess: false);
        Assert.Equal("previous-version\r\n", File.ReadAllText(install.Pointer));
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("..\\outside")]
    [InlineData("missing-version")]
    [InlineData("")]
    public async Task Launcher_rejects_invalid_or_missing_payload_without_stdout(string selection)
    {
        using var install = new Installation();
        await install.Setup();
        File.WriteAllText(install.Pointer, selection);
        var start = new ProcessStartInfo(install.Launcher) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.NotEqual(0, process.ExitCode);
        Assert.Empty(await stdout);
        Assert.Contains("Run Bridge Setup", await stderr);
    }

    [Fact]
    public async Task Setup_refreshes_skills_and_uninstall_removes_only_shipped_files()
    {
        using var install = new Installation();
        await install.Setup();
        var codexRoot = Path.Combine(install.Root, "test-user", ".agents", "skills", "vs-mcp");
        var claudeRoot = Path.Combine(install.Root, "test-user", ".claude", "skills", "vs-mcp");
        // Claude Code reads only <skills>\<name>\SKILL.md, so neither client gets a nested layout.
        var codexSkill = Path.Combine(codexRoot, "SKILL.md");
        var claudeSkill = Path.Combine(claudeRoot, "SKILL.md");
        var installedSkill = File.ReadAllText(codexSkill);
        Assert.Contains("name: vs-mcp", installedSkill);
        Assert.Equal(installedSkill, File.ReadAllText(claudeSkill));
        var legacy = new[] { codexRoot, claudeRoot }
            .SelectMany(root => new[] { Path.Combine(root, "visual-studio", "SKILL.md"), Path.Combine(root, ".claude-plugin", "plugin.json") })
            .ToArray();
        Assert.All(legacy, path => Assert.False(File.Exists(path)));
        var userFile = Path.Combine(codexRoot, "user-file.md");
        var siblingSkill = Path.Combine(Path.GetDirectoryName(claudeRoot)!, "example-skill", "SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(siblingSkill)!);
        File.WriteAllText(userFile, "User notes");
        File.WriteAllText(siblingSkill, "Unrelated skill");
        File.WriteAllText(codexSkill, "Previous skill version");
        File.WriteAllText(claudeSkill, "Previous skill version");
        // Simulate the nested 0.6.3/0.6.4 layout that Claude Code never loaded.
        foreach (var path in legacy)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "Previous skill version");
        }
        var version = File.ReadAllText(install.Pointer).Trim();
        await install.Setup(upgrade: true);
        Assert.Equal(installedSkill, File.ReadAllText(codexSkill));
        Assert.Equal(installedSkill, File.ReadAllText(claudeSkill));
        Assert.All(legacy, path => Assert.False(Directory.Exists(Path.GetDirectoryName(path))));
        var upgradedVersion = File.ReadAllText(install.Pointer).Trim();
        var start = new ProcessStartInfo(Path.Combine(install.Root, "unins000.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/NORESTART" }) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(1)); }
        catch { process.Kill(entireProcessTree: true); throw; }
        Assert.Equal(0, process.ExitCode);
        Assert.False(File.Exists(install.Launcher));
        Assert.False(File.Exists(install.Pointer));
        Assert.False(File.Exists(Path.Combine(install.Root, "configure-mcp-agent.txt")));
        Assert.False(File.Exists(Path.Combine(install.Root, "versions", version, "VsMcp.Bridge.exe")));
        Assert.False(File.Exists(Path.Combine(install.Root, "versions", upgradedVersion, "VsMcp.Bridge.exe")));
        Assert.False(File.Exists(codexSkill));
        Assert.False(File.Exists(claudeSkill));
        Assert.Equal("User notes", File.ReadAllText(userFile));
        Assert.Equal("Unrelated skill", File.ReadAllText(siblingSkill));
    }

    private sealed class Installation : IDisposable
    {
        public string Root { get; } = Path.Combine(Path.GetTempPath(), "vs-mcp-install-tests-" + Guid.NewGuid().ToString("N"), "folder with spaces-測試");
        public string Launcher => Path.Combine(Root, "VsMcp.Launcher.exe");
        public string Pointer => Path.Combine(Root, "current.txt");

        public async Task Setup(bool expectSuccess = true, bool upgrade = false)
        {
            var setup = Path.GetFullPath(typeof(InstallationTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .Single(attribute => attribute.Key == (upgrade ? "BridgeUpgradeSetup" : "BridgeSetup")).Value!);
            Assert.True(File.Exists(setup), "Build Bridge Setup first: eng/Build-BridgeSetup.ps1 -IncludeUpgradeTestFixture");
            Directory.CreateDirectory(Root);
            var start = new ProcessStartInfo(setup) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/VERYSILENT", "/SUPPRESSMSGBOXES", "/SP-", "/NORESTART", "/TestInstall=1", "/DIR=" + Root, "/LOG=" + Path.Combine(Root, "setup.log") }) start.ArgumentList.Add(arg);
            using var process = Process.Start(start)!;
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
            catch { process.Kill(entireProcessTree: true); throw; }
            var log = File.Exists(Path.Combine(Root, "setup.log")) ? string.Join('\n', File.ReadLines(Path.Combine(Root, "setup.log")).TakeLast(35)) : "No installer log";
            Assert.True(expectSuccess ? process.ExitCode == 0 : process.ExitCode != 0, $"Setup exited {process.ExitCode}: {log}");
        }

        public void Dispose()
        {
            // Only this test's random temporary root; never invoke a user's installed uninstaller.
            var owned = Path.GetFullPath(Path.GetDirectoryName(Root)!);
            var temp = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar);
            if (!string.Equals(Path.GetDirectoryName(owned), temp, StringComparison.OrdinalIgnoreCase)
                || !Path.GetFileName(owned).StartsWith("vs-mcp-install-tests-", StringComparison.Ordinal))
                throw new InvalidOperationException("Refusing cleanup outside the owned temporary installation.");
            if (Directory.Exists(owned)) Directory.Delete(owned, recursive: true);
        }
    }
}
