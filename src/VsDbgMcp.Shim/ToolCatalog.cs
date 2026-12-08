using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using ModelContextProtocol.Server;
using VsDbgMcp.Shim.Session;
using VsDbgMcp.Shim.Tools;

namespace VsDbgMcp.Shim
{
    static class ToolCatalog
    {
        internal static readonly Type[] FullTypes =
        {
            typeof(SessionTools), typeof(LifecycleTools), typeof(ExecutionTools),
            typeof(BreakpointTools), typeof(InspectionTools), typeof(ProfileTools),
            typeof(EvidenceTools), typeof(IoTools), typeof(BuildTools), typeof(OperationTools)
        };

        static readonly HashSet<string> ManagedNames = new HashSet<string>(StringComparer.Ordinal)
        {
            "instances", "use", "status", "debug_state", "attach", "detach", "pause", "go", "step", "wait",
            "bp_set", "bp_list", "bp_remove", "bp_enable", "trace_read", "stack", "select", "threads", "freeze",
            "eval", "vars", "frame", "expand", "watch_set", "modules", "symbols", "output",
            "operation_status", "operations"
        };

        static readonly Dictionary<string, string> ManagedDescriptions = new Dictionary<string, string>
        {
            ["status"] = "Read debugger mode, selected frame, exception, processes and watches. Use debug_state for a bounded state-only read.",
            ["modules"] = "List loaded assemblies and symbol/source freshness. Filter by assembly name before investigating an unbound breakpoint.",
            ["symbols"] = "Read symbol load diagnostics for one assembly. Set load=true to attempt to load its symbols.",
            ["select"] = "Select a thread and frame for the next inspection. Select again after execution resumes.",
            ["threads"] = "List threads and group their stacks by location. Limit depth for large worker pools.",
            ["watch_set"] = "Replace the expressions evaluated within the debugger's shared watch budget at stops and on status reads. Pass an empty list to clear them.",
            ["output"] = "Read a bounded tail of a Visual Studio output pane. Filter on text to focus the result."
        };

        public static IEnumerable<McpServerTool> CreateManaged(SessionManager sessions)
        {
            var managed = new ManagedInspectionTools(sessions);
            var replacements = typeof(ManagedInspectionTools).GetMethods()
                .Where(method => method.IsDefined(typeof(McpServerToolAttribute)))
                .ToDictionary(method => method.GetCustomAttribute<McpServerToolAttribute>().Name, StringComparer.Ordinal);

            foreach (var type in FullTypes)
            {
                var target = type == typeof(InspectionTools) ? new InspectionTools(sessions, managed: true) : Activator.CreateInstance(type, sessions);
                foreach (var method in type.GetMethods())
                {
                    var name = method.GetCustomAttribute<McpServerToolAttribute>()?.Name;
                    if (!ManagedNames.Contains(name)) continue;

                    var tool = replacements.TryGetValue(name, out var replacement)
                        ? McpServerTool.Create(replacement, managed)
                        : McpServerTool.Create(method, target);
                    if (ManagedDescriptions.TryGetValue(name, out var description))
                        tool.ProtocolTool.Description = description;
                    yield return tool;
                }
            }
        }
    }
}
