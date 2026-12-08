using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Debugger.Interop;
using Microsoft.VisualStudio.Debugger;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Threading;
using VsDbgMcp.Contracts;

namespace VsDbgMcp.Host
{
    sealed partial class DebugHost
    {
        readonly ThreadFreezeLeases _threadFreezes;
        StopEvent _freezeStop;

        public void RecordFreezeStop(StopEvent stop)
        {
            stop.StopId = stop.Mode == DebugModes.Break && stop.Pid > 0 && stop.ThreadId > 0
                ? Guid.NewGuid().ToString("N") : null;
            Volatile.Write(ref _freezeStop, stop.StopId != null ? stop : null);
            if (stop.Reason != StopReason.Exited || stop.Pid <= 0) return;
            var pid = stop.Pid;
            _jtf.RunAsync(async () =>
            {
                await _jtf.SwitchToMainThreadAsync(alwaysYield: true);
                _threadFreezes.ReconcileEndedTargets(pid);
            }).FileAndForget("vsdbgmcp/thread-freeze-target-ended");
        }

        sealed class OwnedDebuggerConnection : IThreadFreezeHost
        {
            readonly DebugHost _host;
            readonly CancellationToken _owner;

            public OwnedDebuggerConnection(DebugHost host, CancellationToken owner)
            {
                _host = host;
                _owner = owner;
            }

            public Task<OpResult> SetThreadFreezeAsync(int pid, int generation, int thread, bool frozen, string stopId, CancellationToken ct = default)
                => _host.SetThreadFreezeAsync(_owner, pid, generation, thread, frozen, stopId, ct);
        }

        public (IThreadFreezeHost Host, Action Close) CreateOwnedDebuggerConnection()
        {
            var lifetime = new CancellationTokenSource();
            return (new OwnedDebuggerConnection(this, lifetime.Token), () =>
            {
                lifetime.Cancel();
                lifetime.Dispose();
                QueueFreezeRecovery();
            });
        }

        void QueueFreezeRecovery()
        {
            _jtf.RunAsync(async () =>
            {
                await _jtf.SwitchToMainThreadAsync(alwaysYield: true);
                _threadFreezes.ReleaseDisconnected(_sessionGeneration, _log);
            }).FileAndForget("vsdbgmcp/thread-freeze-recovery");
        }

        Task<OpResult> SetThreadFreezeAsync(CancellationToken owner, int pid, int generation, int threadId, bool frozen,
            string stopId, CancellationToken ct)
            => UIOpAsync(() =>
            {
                ThreadHelper.ThrowIfNotOnUIThread();
                ct.ThrowIfCancellationRequested();
                if (owner.IsCancellationRequested) return OpResult.Bad("The owning debugger connection closed.");
                var mode = _dte.Debugger.CurrentMode;
                if (pid <= 0 || threadId <= 0 || generation <= 0 || generation != _sessionGeneration ||
                    mode == dbgDebugMode.dbgDesignMode)
                    return OpResult.Bad("Debugger identity changed. Read debug_state and verify the target before acting.");

                var target = (generation, pid, threadId);
                if (!frozen) return _threadFreezes.Thaw(target, owner, stopId);
                if (mode != dbgDebugMode.dbgBreakMode)
                    return OpResult.Bad("Freeze requires the debugger to be stopped on the intended request.");

                var stop = Volatile.Read(ref _freezeStop);
                if (stop == null || stop.StopId != stopId || stop.Pid != pid || stop.ThreadId != threadId)
                    return OpResult.Bad("This stopId does not identify the current stop and thread. Use wait and verify the intended request.");

                var processes = DebuggedProcesses();
                if (processes.Count != 1 || processes[0].Pid != pid || processes[0].IsRemote)
                    return OpResult.Bad("Freeze requires the exact local process to be the only debugged process.");
                var matches = AllThreads().Where(thread => ThreadIdOf(thread) == threadId &&
                    ProcessIdentity.Of(thread).Pid == pid).Take(2).ToList();
                if (matches.Count != 1 || matches[0].GetProgram(out var program) != VSConstants.S_OK)
                    return OpResult.Bad("The thread does not identify a unique debug engine thread in that process.");

                if (program == null || !DebugServer.Of(program).IsLocal ||
                    program.GetProcess(out var process) != VSConstants.S_OK || process.GetProcessId(out var processKey) != VSConstants.S_OK)
                    return OpResult.Bad("The original debugger process identity could not be verified.");
                var concordProcess = DkmProcess.FindProcess(processKey);
                if (concordProcess?.LivePart?.Id != pid)
                    return OpResult.Bad("The selected Concord process does not match the live local PID.");
                var concord = concordProcess.FindSystemThread(threadId);
                if (concord == null || concord.Process.UniqueId != processKey)
                    return OpResult.Bad("The selected system thread could not be verified in the original Concord process.");
                var threadKey = concord.UniqueId;

                bool threadEnded = false;
                bool Attached() => !threadEnded && !concord.IsUnloaded && !concordProcess.IsUnloaded &&
                    generation == _sessionGeneration && _reportedMode != DebugModes.Design && _sink.Knows(program);
                bool Stopped()
                {
                    try { return _dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode; }
                    catch (COMException) { return false; }
                }
                DkmThread ExactThread()
                {
                    if (!Attached() || !Stopped())
                        throw new InvalidOperationException("The original debugger thread is not available in Break.");
                    var currentProcess = DkmProcess.FindProcess(processKey);
                    var current = currentProcess?.FindSystemThread(threadId);
                    if (!Stopped()) throw new InvalidOperationException("The debugger left Break.");
                    if (currentProcess?.LivePart?.Id != pid || current?.UniqueId != threadKey)
                    {
                        threadEnded = true;
                        throw new InvalidOperationException("The original debugger process or thread ended.");
                    }
                    if (!Attached()) throw new InvalidOperationException("The original debug session ended.");
                    return current;
                }

                SuspensionCounts? ReadCounts()
                {
                    var current = ExactThread();
                    return new SuspensionCounts(current.GetSuspensionCount(false), current.GetSuspensionCount(true),
                        current.GetDebuggerSuspensionCount());
                }

                Action PrepareSuspend()
                {
                    var current = ExactThread();
                    if (owner.IsCancellationRequested || !ReferenceEquals(stop, Volatile.Read(ref _freezeStop)))
                        return null;
                    return () => current.Suspend(true);
                }

                Action PrepareResume()
                {
                    var current = ExactThread();
                    return () => current.Resume(true);
                }

                // Both mutations use Concord's internal class. A user freeze is
                // visible through AD7 and is never the target of this paired resume.
                var hold = new ManagedThreadSuspension(Attached, Stopped, ReadCounts, PrepareSuspend, PrepareResume);
                return _threadFreezes.Freeze(target, owner, stopId, hold);
            }, "FreezeAsync");

        Dictionary<(int Pid, int Thread), string> ReadManagedHolds()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            return _threadFreezes.ObserveManagedHolds(_sessionGeneration);
        }

        static uint? ReadSuspendCount(IDebugThread2 thread)
        {
            const enum_THREADPROPERTY_FIELDS requested = enum_THREADPROPERTY_FIELDS.TPF_SUSPENDCOUNT;
            var properties = new THREADPROPERTIES[1];
            try
            {
                if (thread.GetThreadProperties(requested, properties) == VSConstants.S_OK &&
                    (properties[0].dwFields & requested) != 0)
                    return properties[0].dwSuspendCount;
            }
            catch (COMException) { }
            return null;
        }

    }
}
