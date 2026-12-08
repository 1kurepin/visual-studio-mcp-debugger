# Visual Studio MCP Debugger

Connect an AI coding agent to the Visual Studio debugger over MCP. Set breakpoints, wait for debugger events, and inspect call stacks and values in C# and C++. One agent can work with several Visual Studio windows.

## Changes in this fork

- **Compact C#/.NET profile.** Start the shim with `--profile managed` to expose 29 tools for day-to-day .NET debugging. Use `frame` for bounded reads of arguments and locals, and `expand` to inspect a value on demand.
- **Connection recovery.** The shim keeps its authenticated pipe while Visual Studio republishes its discovery record. If the pipe drops, the next call can reconnect to the same selected instance when it is discoverable again. Check the debugger state or a known operation ID before retrying an interrupted action.
- **Managed Freeze/Thaw.** Hold a stopped .NET thread while other threads continue. The host can release that client's hold at the next synchronized break after a disconnect. [Managed Freeze/Thaw guide](docs/managed-freeze.md)

See the [initial profile and reconnect diff](https://github.com/1kurepin/visual-studio-mcp-debugger/compare/e29625ec064bdcb16b21fe58964d0ce60aab3e62...18efd472ee32f3148ad9745eee9845d60e22a1a9) and the [ReSharper regression checklist](tests/live/resharper.md) for the earlier OLE command-routing fix.

## Install

1. Build the fork with the .NET 10 SDK and Visual Studio 2022 or 2026 with the Visual Studio extension development workload.

   ```powershell
   .\build.ps1
   ```

2. Open the `.vsix` printed by the build and restart Visual Studio. The extension installs the matching shim at `%LOCALAPPDATA%\vsdbgmcp\bin\vsdbgmcp.exe`.
3. Configure your MCP client to launch that executable with `--profile managed`, then reconnect the client. For Claude Code, run this in PowerShell.

   ```powershell
   claude mcp add -s user vsdbg -- "$env:LOCALAPPDATA\vsdbgmcp\bin\vsdbgmcp.exe" --profile managed
   ```

   Omit `--profile managed` for the full tool catalog. Run the client and Visual Studio at the same elevation.

## Example

In a C# console app, set a breakpoint on the second line and run to it in Visual Studio.

```csharp
int total = 42;
Console.WriteLine(total);
```

Ask your agent to call `instances`, pass the Visual Studio ID to `use`, and call `frame` with `{"maxVariables": 5}` to read `total`.

If the pipe disconnects while Visual Studio is still open, call `status` when the selected instance is discoverable again.

[Full tool and troubleshooting guide](https://github.com/1kurepin/visual-studio-mcp-debugger/blob/0c3f9ef104344232f030386e243b4d5bc9af9aff/README.md) · [Architecture and routing](docs/design.md) · [Shim updates](docs/shim-updates.md) · [MIT license](LICENSE)
