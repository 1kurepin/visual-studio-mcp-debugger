# Local ReSharper compatibility build

Version: **0.10.3.1**. Based on upstream **v0.10.3**, commit
`505ab4b02ffcb0189a5860a570cc835410a3c01d`.

This local build removes the host's custom OLE message filter. Automation still
switches to Visual Studio's UI thread through `JoinableTaskFactory`, preserving
the shell's own filter and command routing. The change addresses ReSharper search
popups receiving typed text while Backspace and Ctrl+V modify source code.

Build with `build.ps1`. The resulting `VsDbgMcp.Host.vsix` keeps the original
extension identity and upgrades an installed 0.10.3 rather than installing a second
copy. Restart Visual Studio after installation and reconnect MCP clients so the
host and staged shim match.

Run the [ReSharper regression checks](tests/live/resharper.md) after installing.
Successful automated tests and packaging alone do not confirm the keyboard fix.
Marketplace updates may replace this local change; review upstream releases
before updating it.

This branch preserves the compatibility change against 0.10.3. Upstream later moved its custom filter to a separate debugger worker thread in commit `cc48573`.
