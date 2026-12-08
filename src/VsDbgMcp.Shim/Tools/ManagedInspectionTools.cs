using System;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;
using ModelContextProtocol.Server;
using VsDbgMcp.Shim.Session;

namespace VsDbgMcp.Shim.Tools
{
    sealed class ManagedInspectionTools : ToolBase
    {
        readonly InspectionTools _inspection;
        readonly BreakpointTools _breakpoints;

        public ManagedInspectionTools(SessionManager sessions) : base(sessions)
        {
            _inspection = new InspectionTools(sessions);
            _breakpoints = new BreakpointTools(sessions);
        }

        internal const string FreezeIdentityMessage =
            "Pass the numeric VS instance ID, positive pid, generation and thread, the original stopId from wait, and an explicit boolean frozen.";

        internal static bool IsInstanceId(string instance) =>
            int.TryParse(instance, NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0;

        internal static bool IsStopId(string stopId) => System.Guid.TryParseExact(stopId, "N", out _);

        [McpServerTool(Name = "freeze")]
        [Description("Freeze the thread at the observed stop (frozen=true), or thaw this connection's freeze (false). Use that stop's stopId from wait for both actions. Use debug_state(waitForStopId) to verify Break and the execution identity. Thaw at a synchronized Break. After disconnect, inspect debug_state(stopId) for owned cleanup.")]
        public Task<string> Freeze(
            [Description("Exact numeric Visual Studio instance ID as a string.")] string instance,
            [Description("Debugged worker process ID.")] int pid,
            [Description("Live debugger session generation from debug_state.")] int generation,
            [Description("System thread ID from the stop returned by wait.")] int thread,
            [Description("True to freeze at a stop, false to thaw a freeze owned by this connection.")] bool frozen,
            [Description("Exact stopId from wait for the intended request. Use the same ID when thawing.")] string stopId,
            CancellationToken ct = default)
        {
            if (!IsInstanceId(instance) || pid <= 0 || generation <= 0 || thread <= 0 || !IsStopId(stopId))
                throw new ToolFailure(FreezeIdentityMessage);
            return On(instance, ct, async link =>
            {
                if (!int.TryParse(link.HostVersion, out var version) || version < Names.ManagedFreezeContract)
                    return Reply.Bad("Managed Freeze/Thaw requires the matching VSIX. Install it and restart the intended IDE.");
                var result = await link.ThreadFreeze.SetThreadFreezeAsync(pid, generation, thread, frozen, stopId, ct).ConfigureAwait(false);
                return Render.Op(result, frozen ? "Frozen." : "Thawed.");
            }, "pid=" + pid + " generation=" + generation + " thread=" + thread + " frozen=" + frozen);
        }

        [McpServerTool(Name = "eval")]
        [Description("Evaluate C# in the stopped frame. Start with fields and locals. Allowing function evaluation executes code in the debuggee.")]
        public Task<string> Eval(
            [Description("C# expression.")] string expression,
            [Description("Permit getters and methods to execute in the debuggee.")] bool allowSideEffects = false,
            [Description("Frame index. Omit to use the selected frame.")] int? frame = null,
            [Description("Visual Studio instance ID. Omit to use the session default.")] string instance = null,
            CancellationToken ct = default)
            => _inspection.Eval(expression, allowSideEffects: allowSideEffects, frame: frame, instance: instance, ct: ct);

        [McpServerTool(Name = "vars", ReadOnly = true)]
        [Description("List variables in the stopped frame. Start at depth 1 and expand the references you need.")]
        public Task<string> Vars(
            [Description("locals, args, autos, or watch.")] string scope = "locals",
            [Description("Expansion depth, from 1 to 3.")] int depth = 1,
            [Description("Only include variables whose names contain this text.")] string filter = null,
            [Description("Probe whether different variables share a memory slot. Off by default.")] bool sharedAddresses = false,
            [Description("Visual Studio instance ID. Omit to use the session default.")] string instance = null,
            CancellationToken ct = default)
            => _inspection.Vars(scope, Math.Clamp(depth, 1, 3), filter, sharedAddresses, instance, ct);

        [McpServerTool(Name = "frame", ReadOnly = true)]
        [Description("Read the stopped frame's location, source identity, arguments and locals. The response reports incomplete enumeration. Naming a thread selects it for later calls.")]
        public Task<string> Frame(
            [Description("Thread ID from threads. Omit to keep the current selection.")] int? thread = null,
            [Description("Frame index. Omit to use the selected frame.")] int? frame = null,
            [Description("Maximum variables per scope, from 1 to 100.")] int maxVariables = 20,
            [Description("Visual Studio instance ID. Omit to use the session default.")] string instance = null,
            CancellationToken ct = default)
            => On(instance, ct, async link =>
            {
                if (!SupportsManagedInspection(link))
                    return Reply.Bad("Managed frame needs a newer Visual Studio extension. Update the VSIX and restart this IDE. Use vars in the meantime.");
                var report = await link.Debug.ManagedFrameAsync(thread, frame, Math.Clamp(maxVariables, 1, 100), ct)
                    .ConfigureAwait(false);
                return Render.Frame(report);
            }, thread?.ToString() ?? frame?.ToString());

        [McpServerTool(Name = "expand", ReadOnly = true)]
        [Description("Expand a reference returned by vars or eval using the debugger's managed view.")]
        public Task<string> Expand(
            [Description("Reference from an earlier debugger reply for this stop.")] string reference,
            [Description("Expansion depth, from 1 to 3.")] int depth = 1,
            [Description("Optional element index as shown by the debugger.")] int? index = null,
            [Description("Visual Studio instance ID. Omit to use the session default.")] string instance = null,
            CancellationToken ct = default)
            => On(instance, ct, async link =>
            {
                if (!SupportsManagedInspection(link))
                    return Reply.Bad("Managed expand needs a newer Visual Studio extension. Update the VSIX and restart this IDE.");
                return Render.Vars(await link.Debug.ManagedExpandAsync(reference, Math.Clamp(depth, 1, 3), index, ct)
                    .ConfigureAwait(false));
            }, reference);

        [McpServerTool(Name = "bp_set")]
        [Description("Set a C# source or function breakpoint. With logMessage it becomes a tracepoint. Check its bind state and reuse requestId after a timeout.")]
        public Task<string> Breakpoint(
            [Description("Full source file path for a line breakpoint.")] string file = null,
            [Description("One-based source line.")] int line = 0,
            [Description("Function name for a function breakpoint.")] string function = null,
            [Description("C# condition for the breakpoint.")] string condition = null,
            [Description("Message to log while execution continues.")] string logMessage = null,
            [Description("Keep tracepoint records for trace_read. Requires logMessage.")] bool collect = false,
            [Description("Visual Studio instance ID. Omit to use the session default.")] string instance = null,
            CancellationToken ct = default,
            [Description("Stable request ID for recovering a pending installation.")] string requestId = null)
            => _breakpoints.BpSet(file: file, line: line, function: function, condition: condition,
                logMessage: logMessage, collect: collect, instance: instance, ct: ct, requestId: requestId);

        static bool SupportsManagedInspection(HostLink link)
            => int.TryParse(link.HostVersion, out var version) && version >= Names.ManagedInspectionContract;
    }
}
