# ReSharper command-routing regression checks

Use a dedicated experimental Visual Studio profile with ReSharper and the built
VS Debugger MCP extension enabled. Keep the normal development profile unchanged.
Record the VS/ReSharper versions, process mode, and extension revision with results.
The automated debugger smoke suite does not establish ReSharper keyboard behavior.

The [0.10.3.1 compatibility patch](https://github.com/1kurepin/visual-studio-mcp-debugger/commit/5e16bde4c4a7a1caafe27678fa0f21ad77e98d31)
removed the OLE message filter from the Visual Studio UI thread. Upstream moved the
filter to the debugger's worker thread in [0.10.5](../../docs/design.md#9-reliability).
The checks below apply to both builds.

The reported configuration was Visual Studio 2026 18.9.2 and ReSharper 2026.2.1.
The failure persisted in ReSharper's In-process mode and followed the VS process
when solutions were exchanged between two windows. Disabling VS Debugger MCP
restored search editing; enabling it again reproduced the failure.

## TC-06: Search popup retains editing commands

1. Open a disposable C# solution and place the caret in a source document with
   known text. Copy a harmless search term to the clipboard.
2. Open ReSharper Search Everywhere with Ctrl+T, type a few characters, use
   Backspace, and paste with Ctrl+V.
3. Close the popup and inspect the source document.

Expected: Backspace and paste edit only the search query; source text is unchanged.

## TC-07: Debugger and build calls preserve command routing

1. Complete TC-06, then connect an MCP client to this exact experimental instance.
2. Build and launch the disposable fixture, stop at a breakpoint, read its stack
   and variables, step, and resume. Run `tests/live/run.ps1` separately for the
   existing automated debugger checks, using its own experimental profile.
3. Repeat TC-06 after debugger calls and after debugging ends.

Expected: Debugger/build operations still work and search editing stays in the popup.

## TC-08: Separate processes and ReSharper modes

1. Repeat TC-06 and TC-07 in two newly started experimental VS processes, loading
   ReSharper navigation before the first MCP call in one and after it in the other.
2. Exchange the disposable solutions between those processes and repeat TC-06.
3. Repeat with ReSharper Out-of-process mode enabled, if that mode is supported.

Expected: Search editing works in both processes, independently of solution and mode.
