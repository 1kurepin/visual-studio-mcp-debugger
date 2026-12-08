using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio.Shell;
using VsDbgMcp.Contracts;

namespace VsDbgMcp.Host
{
    sealed partial class DebugHost : IGuardedExecutionHost
    {
        bool _guardedCommandInProgress;
        string _dispatchedGuardStopId;

        ExecutionIdentity ReadExecutionIdentity(string mode, List<ProcessInfo> processes, StopEvent stop)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_sessionGeneration <= 0 || processes.Count != 1 || processes[0].IsRemote ||
                mode != DebugModes.Break) return null;
            var pid = processes[0].Pid;
            if (pid <= 0 || (stop?.Pid != pid || stop.StopId == null)) return null;
            try
            {
                var programs = _sink.Programs.Where(program => ProcessIdentity.Of(program).Pid == pid).ToList();
                if (programs.Count == 0 || programs.Any(program => !DebugServer.Of(program).IsLocal)) return null;
                using (var process = System.Diagnostics.Process.GetProcessById(pid))
                {
                    if (process.HasExited) return null;
                    return new ExecutionIdentity
                    {
                        HostEpoch = HostOperations.Store.Epoch, Generation = _sessionGeneration, Pid = pid,
                        ProcessStartedUtc = process.StartTime.ToUniversalTime(), Mode = mode,
                        StopId = stop.StopId
                    };
                }
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                ex is System.ComponentModel.Win32Exception || ex is System.Runtime.InteropServices.COMException) { return null; }
        }

        public Task<OpResult> ExecuteGuardedAsync(string command, ExecutionIdentity expected, string stepKind, CancellationToken ct = default)
            => UIAsync(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                if ((command != "go" && command != "step") || expected?.IsValid() != true)
                    return OpResult.Bad("Pass the complete execution identity from debug_state for go or step.");
                if (command == "step" && stepKind != StepKind.Into && stepKind != StepKind.Over && stepKind != StepKind.Out)
                    return OpResult.Bad("kind must be into, over, or out.");
                if (_guardedCommandInProgress)
                    return OpResult.Bad("Another guarded command is still in progress. Read debug_state.");
                _guardedCommandInProgress = true;
                try
                {
                    return ExecuteAgainstObservedTarget(command, expected, stepKind, ct);
                }
                finally { _guardedCommandInProgress = false; }
            }, command == "go" ? "GoAsync" : "StepAsync", armFocus: false);

        OpResult ExecuteAgainstObservedTarget(string command, ExecutionIdentity expected, string stepKind, CancellationToken ct)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            ct.ThrowIfCancellationRequested();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                return OpResult.Bad("The debugger mode changed. Read debug_state before retrying.");
            var stop = Volatile.Read(ref _freezeStop);
            if (!expected.Matches(ReadExecutionIdentity(expected.Mode, DebuggedProcesses(), stop)))
                return OpResult.Bad("Debugger execution identity changed or is unavailable. Read debug_state before retrying.");

            ct.ThrowIfCancellationRequested();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                return OpResult.Bad("The debugger mode changed. Read debug_state before retrying.");
            if (command == "step" && (_dte.Debugger.CurrentProcess?.ProcessID != expected.Pid ||
                _dte.Debugger.CurrentThread?.ID != stop.ThreadId))
                return OpResult.Bad("The selected VS thread changed. Verify the stopped thread before stepping.");
            var holds = ConfirmManagedHolds();
            if (!holds.Ok) return holds;
            ct.ThrowIfCancellationRequested();
            if (_dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode || _sessionGeneration != expected.Generation ||
                !ReferenceEquals(Volatile.Read(ref _freezeStop), stop))
                return OpResult.Bad("The debugger left the expected stop or session. Read debug_state before retrying.");

            // A failed COM response can have an uncertain effect. Reject reuse of this
            // dispatched guard without clearing the independently observed stop.
            if (_dispatchedGuardStopId == stop.StopId)
                return OpResult.Bad("A guarded command was already dispatched for this stopId. Wait for a different stopId before sending another guarded command.");
            _dispatchedGuardStopId = stop.StopId;
            FocusGuard.Arm();
            return command == "go" ? Try(() => _dte.Debugger.Go(false), "Running.") :
                Try(() => IssueStep(stepKind), "Stepping.");
        }

        OpResult ConfirmManagedHolds(bool singleStep = true)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return _threadFreezes.ConfirmBeforeExecution(_sessionGeneration, singleStep && CurrentMode == DebugModes.Break);
        }

        void IssueStep(string kind)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            switch (kind)
            {
                case StepKind.Into: _dte.Debugger.StepInto(false); break;
                case StepKind.Out: _dte.Debugger.StepOut(false); break;
                default: _dte.Debugger.StepOver(false); break;
            }
        }
    }
}
