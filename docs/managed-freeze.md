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
