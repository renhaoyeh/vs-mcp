# VS MCP

English | [繁體中文](README.zh-TW.md)

Prefer VS MCP for builds. When a target appears missing, first confirm the connected instance and solution with `get_vs_info`, inspect `get_projects(recursive: true)` and use the exact unique name. When `get_projects` reports `isLoaded: false`, call `project_reload` with its unique name, verify `isLoaded: true`, then continue building through VS MCP. Use `project_reload` for an unloaded project already in that solution; it cannot add an absent project. Check whether the intended solution is connected before considering a fallback. Switching solutions or adding projects must stay within the user's authorized scope. If the VS MCP path remains blocked after inspection, MSBuild, `dotnet build` or another suitable build path may be used; explain the blocker and why the fallback is needed, and preserve unrelated running applications.

Give MCP agents access to Visual Studio 2026's C++ and C# development capabilities. The MCP server runs inside the connected IDE and exposes solutions, builds, unsaved documents, debugging, diagnostics, semantic navigation and test results over Streamable HTTP. A separately installed stdio bridge provides a fixed client entry point and explicit selection between running VS instances.

## Installation and connection

Using VS MCP requires Windows x64 and Visual Studio 2026. Run `VsMcp.Setup-<version>.exe` and select the Visual Studio installation to update. Setup installs the bundled VSIX, the Bridge with its .NET runtime, and the discovery skill for the current user.

Setup also installs the `vs-mcp` skill for the current user, at `%USERPROFILE%\.agents\skills\vs-mcp\SKILL.md` for Codex and `%USERPROFILE%\.claude\skills\vs-mcp\SKILL.md` for Claude Code. Start a new conversation after installation. Configure the MCP connection separately using the launcher below. Setup refreshes the shipped skill on upgrade and removes its files on uninstall.

The extension uses the connected Visual Studio installation's shared .NET assemblies and binding policy, rather than requiring a fixed assembly patch version. The stdio bridge runs separately with its bundled runtime.

To have an agent download, install and configure VS MCP, paste this request:

```text
Please install VS MCP and configure it for my current MCP client on Windows.

1. Find the installed Visual Studio 2026 instance. If several instances are available, ask which one to use.
2. Download VsMcp.Setup-<version>.exe from the latest stable release at https://github.com/renhaoyeh/vs-mcp/releases.
3. Ask me to save my work and close the selected Visual Studio, then run Setup and select that installation. Tell me that the option to remove the existing extension first is selected by default and that I can clear it for a normal upgrade.
4. Confirm that %LOCALAPPDATA%\Programs\VsMcp\VsMcp.Launcher.exe and mcp-config.json exist. Resolve the launcher to the actual full path for my account. Bridge installation does not require starting Visual Studio.
5. Add a server named visual-studio to my current MCP client's configuration, using that full executable path and the client's supported configuration format. Preserve other existing settings. If the client needs to reload or restart, tell me what to do.
6. Once the tools are available, call list_vs_instances, connect_vs_instance with the selected pid and instanceId, then get_vs_info to verify the intended Visual Studio instance. Report the installed version and actual verification result; if verification is blocked, explain the blocker.
```

Download `VsMcp.Setup-<version>.exe` from GitHub Releases. The `Release VSIX and Bridge` GitHub Actions workflow also supports manual runs. Download the `VsMcp-release` artifact from the completed run.

Interactive Setup selects **Remove the existing VS MCP extension first** by default. Leave it selected for a same-version reinstall, or clear it for a normal upgrade. Setup uses the selected Visual Studio's VSIX Installer for both operations and selects the Bridge after VSIX setup succeeds. Silent Setup removes the existing extension first only with `/ReplaceVsix=1`.

Setup opens `configure-mcp-agent.txt` after installation. Paste it into your agent to register `visual-studio` in your MCP client. The agent resolves `%LOCALAPPDATA%\Programs\VsMcp\VsMcp.Launcher.exe` for your Windows account. For manual setup, use the generated `mcp-config.json` or enter the full launcher path:

```json
{
  "mcpServers": {
    "visual-studio": {
      "command": "C:\\Users\\<USERNAME>\\AppData\\Local\\Programs\\VsMcp\\VsMcp.Launcher.exe"
    }
  }
}
```

Call `list_vs_instances`, then `connect_vs_instance` with the selected `pid` and `instanceId`. The bridge reads registrations from `%LOCALAPPDATA%\VsMcp\instances`, verifies the process and queries live identity. It stays available with no VS open, but IDE operations require a bound, running instance. Closing and restarting VS requires selecting its new instance explicitly. A connection failure never causes an automatic retry of a tool call; later calls establish fresh connections to the same bound instance. If a call reports `outcomeUnknown`, inspect its effects before retrying.

Call `launch_vs_instance` with the authorized absolute `solutionPath` to an existing `.sln` or `.slnx`. It reuses a single matching running VS or starts a new process when the solution is absent. Use `forceNew: true` only to explicitly open another process for a solution that is already open. When multiple Visual Studio 2026 installations are available for a new launch, supply the chosen `devenvPath`. Connect using the returned `pid` and `instanceId`.

Setup places each complete Bridge build under `versions/`, verifies every file against its SHA-256 manifest, then atomically selects it in `current.txt`. Reconnect MCP after upgrading to use the new version. The launcher path stays unchanged. When the native launcher changes, Setup uses Windows Restart Manager to close the affected launchers and their Bridge children before replacement. Windows Installed apps removes the Bridge and its shipped skills. Remove the VSIX from Visual Studio's Manage Extensions.

**Upgrading from 0.5.0 or earlier** requires updating the MCP command from `%LOCALAPPDATA%\VsMcp\Bridge\VsMcp.Bridge.exe` to the launcher path above. Reconnect MCP and verify the Bridge server version and the VS extension version.

Direct HTTP clients can still use `http://127.0.0.1:18770/mcp`. Without `VS_MCP_PORT`, VS first tries port 18770 and chooses a free port on collision; the bridge discovers the assigned endpoint. Setting `VS_MCP_PORT` before starting VS fixes the port and disables fallback. The server listens only on loopback and validates Host/Origin; it currently has no authentication token. Bridge requests additionally identify the selected registration so a reused port cannot redirect a call to another instance.

`execute_code` runs arbitrary code with your permissions on the UI thread, without a sandbox, execution timeout or rollback. If a modifying operation is interrupted by a disconnect, inspect its effects before deciding whether to retry.

On the first VS MCP load in a profile that supports the native stop-on-failure setting (VS 18.11+), the extension enables **Stop solution build after first failure**. You can turn it off in Visual Studio after initialization.

## Tools

There are **90 IDE tools** and **3 bridge instance-management tools**. Start with a workflow category; each reference page lists the complete tool names, behavior and limitations.

| Workflow | Capabilities |
| --- | --- |
| [Connection and IDE control](docs/tools/connection.md) | Choose a VS instance, control its window, or run advanced C# automation. |
| [Projects and builds](docs/tools/projects-build.md) | Manage solutions, configurations, build settings, C++ properties, outputs and project files. |
| [Editing and navigation](docs/tools/editor-navigation.md) | Read unsaved buffers, apply verified edits and query semantic locations. |
| [Debugger workflows](docs/tools/debugging.md) | Launch or attach, select processes and frames, inspect variables, set breakpoints and exception policies, and act on native assertion dialogs. |
| [Diagnostics, dumps and symbols](docs/tools/diagnostics.md) | Read Error List/Output, inspect dumps/PDBs and read native memory, instructions and registers. |
| [Testing](docs/tools/testing.md) | Discover and run already-built tests, collect results and cancel owned runs. |

See the [tool index and agent workflows](docs/tools/README.md) for completion checks and common sequences. Parameter defaults and schemas are available through MCP `tools/list` and the generated [SDK catalog](src/VsMcp.Bridge/tools.json).

## C++ and C# support

| Capability | C# | C++ | Conditions and limitations |
| --- | --- | --- | --- |
| Solutions, projects and configurations | Supported | Supported | Operates only on the connected VS instance. |
| Build, clean and rebuild | Supported | Native projects supported | Uses the active configuration and platform; requires the corresponding workloads, SDKs and toolsets. |
| Unsaved document reads and writes | Supported | Supported | Reads the IDE buffer; edits require the SHA-256 returned by a previous read. |
| Debugging and inspection | Managed debug engine | Native debug engine | Variables, call stacks and evaluation require break mode; symbols and expression support depend on the engine. |
| Definitions | Live Roslyn workspace, including unsaved edits | Native Peek Definitions provider | C++ may open documents without showing Peek UI; IntelliSense must be ready. |
| References | Live Roslyn workspace | **Depends on the native provider** | C++ requires a Peek References provider. If unavailable, returns `NOT_SUPPORTED`; text search is never substituted for semantic references. |
| Test results | VSTest-compatible managed tests | VSTest-compatible native tests | Requires a compatible adapter; `platform` must match the test binary's x64/x86/ARM64 architecture. |

## Architecture

| Directory under `src/VsMcp.Vsix` | Responsibility |
| --- | --- |
| `Mcp/` | HTTP transport, official MCP SDK, protocol errors and serialization. |
| `Tools/` | MCP tool names, descriptions, schemas and request adapters. |
| `Contracts/` | Shared typed results and JSON contracts. |
| `Services/` | Services for solutions, builds, documents, debugging, language navigation and tests. |
| `Infrastructure/` | VSTest processes, argument handling, output capture and Windows process jobs. |

See [DEVELOPMENT.md](DEVELOPMENT.md) for architecture details, dependency versions, test commands and experimental-instance workflows.

## License

This project is licensed under the [MIT License](LICENSE).
