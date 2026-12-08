# Managed Freeze/Thaw

Build the fork and use its 0.10.13.1 VSIX and shim with `--profile managed`.
The feature requires host contract 17, a local debug session with one process,
and Visual Studio's Concord debugger. Keep the same MCP connection open across
Freeze, Go, and Thaw.

1. Use `wait` to get the intended stop. Pass its `stopId` to
   `debug_state(waitForStopId=...)` along with the exact numeric Visual Studio
   ID as `instance`. Proceed when `stopVerification` is `matched`.
2. Call `freeze` with that `instance`, the stopped process `pid`, the session
   `generation`, the stopped `thread`, the `stopId`, and `frozen: true`.
   In Break, `threads` shows `(managed hold)` for a confirmed hold.
3. Pass the snapshot's `execution` object as `expected` to `go` to continue the
   other threads. You can also use `step` with `expected` and `count: 1`.
4. At a synchronized Break, call `freeze` with `frozen: false` and the original
   Freeze arguments. Inspect the result, verify the current stop before Go,
   and confirm that the original work finishes.

After a client disconnects, the host releases the hold at a synchronized Break.
An observer can call `debug_state(stopId=...)` with the original ID. The
`threadFreezes` response reports `recovering` or `awaiting-break` while cleanup
is pending, and `released` once the host confirms release. An unconfirmed or
ambiguous state requires inspection before continuing. An absent entry in
truncated history leaves the outcome unknown.

A separate `(frozen)` marker indicates a user-visible suspension. Managed
Thaw and disconnect recovery release the one suspension owned by the original
connection and preserve other suspensions. The full profile's existing
`freeze` command retains its original argument shape.

## Live IIS smoke test

Use an idle local .NET Framework test application in a dedicated IIS pool
with one application and one worker. Select a read-only GET endpoint that
returns HTTP 200 and a consistent public body marker. Choose a source line
with matching PDBs that the GET reaches. The worker must handle a second
request while the first request's thread is held.

Open the matching solution in an elevated experimental Visual Studio profile
with a fresh `VSDBGMCP_DATA_DIR`, the fork's VSIX, and an empty breakpoint list.
Run the matching shim from the same Windows account and elevation. Replace the
illustrative paths, IDs and endpoint below with those from the test setup.

```powershell
python tests/live/managed_iis_freeze.py --shim .\artifacts\shim\vsdbgmcp.exe `
  --data C:\test\debugger-registry --solution C:\test\Site\Site.sln `
  --source C:\test\Site\Status.aspx.cs --line 24 --module App_Web_status.aspx `
  --ide 1234 --worker 5678 --pool TestPool `
  --url http://localhost:8080/Status.aspx --marker "Status page" `
  --output C:\test\managed-freeze-results.jsonl
```

The script runs explicit Thaw and disconnect recovery in sequence. For each
case it verifies that the parallel GET finishes while the original is pending
and that the original finishes before it sends Detach. The output records
both request outcomes, the release and the post-Detach health check.
