using System;
using System.ComponentModel;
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
