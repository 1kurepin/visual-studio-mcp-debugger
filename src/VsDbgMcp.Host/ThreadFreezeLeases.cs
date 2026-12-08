using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using VsDbgMcp.Contracts;
using FreezeIdentity = (int Generation, int Pid, int Thread);

namespace VsDbgMcp.Host
{
    // All operations on the leases, including the debugger calls, run on the VS UI thread.
    // A disconnected pipe marks its owner closed before scheduling cleanup on that thread.
    sealed class ThreadFreezeLeases
    {
        sealed class Lease
        {
            public CancellationToken Owner;
            public string StopId;
            public ManagedThreadSuspension Hold;
            public bool AcquisitionVerified;
            public bool RecoveryDeferred;
        }

        const int SnapshotLimit = 16;
        readonly Dictionary<FreezeIdentity, Lease> _leases = new Dictionary<FreezeIdentity, Lease>();
        readonly Queue<ThreadFreezeStatus> _recent = new Queue<ThreadFreezeStatus>();
        readonly Action _scheduleRecovery;
        bool _historyTruncated;
        bool _changing;
        bool _recoveryRequestedWhileChanging;

        public ThreadFreezeLeases(Action scheduleRecovery = null) { _scheduleRecovery = scheduleRecovery; }

        public OpResult Freeze(FreezeIdentity target, CancellationToken owner, string stopId, ManagedThreadSuspension hold)
        {
            if (owner.IsCancellationRequested) return OpResult.Bad("The owning debugger connection closed.");
            if (_changing) return OpResult.Bad("A thread freeze or thaw is already in progress. Inspect state before retrying.");
            _changing = true;
            try
            {
                if (_leases.TryGetValue(target, out var previous))
                {
                    if (previous.Owner != owner) return OpResult.Bad("This thread has a freeze owned by another connection.");
                    if (previous.StopId != stopId) return OpResult.Bad("This connection already has a freeze for a different stop on that thread.");
                    return Confirm(target, previous);
                }
                var lease = new Lease { Owner = owner, StopId = stopId, Hold = hold };
                // Register intent before calling the engine: a COM call can pump an
                // exit/close event or fail after the native increment has taken effect.
                _leases.Add(target, lease);
                var result = hold.Acquire();
                if (!_leases.ContainsKey(target))
                    return OpResult.Bad("The original debug target ended during suspension. Read debug_state.");
                if (!hold.AcquisitionAttempted)
                {
                    _leases.Remove(target);
                    return result;
                }
                if (!hold.IsAttached())
                {
                    Finish(target, lease, "target-ended");
                    return OpResult.Bad("The original debug target ended during suspension. No thaw was confirmed.");
                }
                lease.AcquisitionVerified = result.Ok;
                return result.Ok ? State(target, true) : result;
            }
            finally { EndChange(); }
        }

        public OpResult Thaw(FreezeIdentity target, CancellationToken owner, string stopId)
        {
            if (owner.IsCancellationRequested) return OpResult.Bad("The owning debugger connection closed.");
            return _leases.TryGetValue(target, out var lease) && lease.Owner == owner && lease.StopId == stopId
                ? Release(target, lease)
                : OpResult.Bad("This connection has no freeze for the requested stop and thread.");
        }

        public bool IsOwned(int generation, int pid, int thread) => _leases.ContainsKey((generation, pid, thread));

        public bool IsThreadOwned(int generation, int thread) =>
            _leases.Keys.Any(target => target.Generation == generation && target.Thread == thread);

        public string ObserveManagedHold(FreezeIdentity target)
        {
            if (!_leases.TryGetValue(target, out var lease) || !lease.Hold.AcquisitionAttempted) return null;
            if (lease.Hold.ObservedLost) return "lost";
            var count = lease.Hold.Count();
            if (RetireObservedTerminal(target, lease)) return null;
            if (lease.Hold.ObservedLost) return "lost";
            if (count > 0 && !lease.Hold.ReleaseAttempted)
            {
                lease.AcquisitionVerified = true;
                return "confirmed";
            }
            return "unconfirmed";
        }

        public OpResult ConfirmBeforeExecution(int generation, bool singleCommandInBreak = true)
        {
            if (_changing) return OpResult.Bad("A freeze or thaw is in progress. Verify the stopped state before continuing.");
            if (_leases.Count == 0) return OpResult.Good();
            _changing = true;
            try
            {
                var selected = _leases.Where(row => row.Key.Generation == generation).ToArray();
                if (selected.Length != 0 && !singleCommandInBreak)
                    return OpResult.Bad("An active managed freeze requires one Go or Step from Break. Read debug_state before continuing.");
                foreach (var row in selected)
                {
                    if (!_leases.ContainsKey(row.Key)) return Ended(row.Key);
                    var confirmation = Confirm(row.Key, row.Value);
                    if (!confirmation.Ok) return confirmation;
                }
                // A later COM query can pump an observation of an earlier thread.
                // Recheck the original identities and their terminal flags without COM.
                foreach (var row in selected)
                {
                    if (!_leases.TryGetValue(row.Key, out var current) || !ReferenceEquals(row.Value, current)) return Ended(row.Key);
                    if (current.Hold.ObservedLost) return Lost(row.Key, current);
                    if (current.Hold.OwnershipAmbiguous) return Ambiguous(row.Key);
                }
                return OpResult.Good();
            }
            finally { EndChange(); }
        }

        bool RetireObservedTerminal(FreezeIdentity target, Lease lease)
        {
            if (lease.Hold.Released)
                Finish(target, lease, lease.Hold.ObservedLost ? "lost" : "released", lease.Hold.RemainingCount);
            else if (!lease.Hold.IsAttached())
                Finish(target, lease, "target-ended");
            else return false;
            return true;
        }

        OpResult Confirm(FreezeIdentity target, Lease lease)
        {
            var count = lease.Hold.Count();
            if (RetireObservedTerminal(target, lease))
                return Ended(target);
            if (lease.Hold.ReleaseAttempted)
                return OpResult.Bad("A previous release still needs confirmation for " + Describe(target) +
                    ". Verify the original request and reconcile the same hold before continuing.");
            if (!lease.Hold.ObservedLost)
            {
                if (!lease.Hold.ObservedLost && count > 0)
                {
                    lease.AcquisitionVerified = true;
                    return State(target, true);
                }
                if (!lease.Hold.ObservedLost)
                    return lease.Hold.OwnershipAmbiguous ? Ambiguous(target) : OpResult.Bad("The debugger could not verify the internal suspension for " + Describe(target) +
                        ". Stay in Break and inspect the original hold.");
            }
            return Lost(target, lease);
        }

        static OpResult Ended(FreezeIdentity target) =>
            OpResult.Bad("The hold ended for " + Describe(target) + ". Read debug_state before continuing.");

        static OpResult Ambiguous(FreezeIdentity target) =>
            OpResult.Bad("The debugger cannot attribute the internal suspension for " + Describe(target) +
                ". Inspect the original thread in Break before continuing. No other suspension will be released.");

        static OpResult Lost(FreezeIdentity target, Lease lease) =>
            OpResult.Bad("The owned freeze was lost for " + Describe(target) + ", stopId " + lease.StopId +
                ". On the owning connection clear the lost record with freeze(frozen=false) and the original identifiers. " +
                "To hold the request again, verify its current stop before freezing.");

        public void ReleaseDisconnected(int generation, Action<string> log)
        {
            if (_changing)
            {
                _recoveryRequestedWhileChanging = true;
                return;
            }
            foreach (var target in _leases.Keys.ToArray())
            {
                if (!_leases.TryGetValue(target, out var lease)) continue;
                if (target.Generation != generation)
                {
                    Finish(target, lease, "target-ended");
                    continue;
                }
                if (!lease.Owner.IsCancellationRequested) continue;

                var result = Release(target, lease);
                lease.RecoveryDeferred = !result.Ok;
                log("disconnect freeze recovery: " + result.Message);
            }
        }

        public void EndSession()
        {
            foreach (var target in _leases.Keys.ToArray())
                if (_leases.TryGetValue(target, out var lease))
                    Finish(target, lease, "target-ended");
        }

        public void ReconcileEndedTargets(int pid)
        {
            foreach (var target in _leases.Keys.Where(target => target.Pid == pid).ToArray())
            {
                if (_leases.TryGetValue(target, out var lease) && !lease.Hold.IsAttached())
                    Finish(target, lease, "target-ended");
            }
        }

        public Dictionary<(int Pid, int Thread), string> ObserveManagedHolds(int generation)
        {
            var holds = new Dictionary<(int, int), string>();
            foreach (var target in _leases.Keys.Where(target => target.Generation == generation).ToArray())
            {
                var state = ObserveManagedHold(target);
                if (state != null) holds[(target.Pid, target.Thread)] = state;
            }
            return holds;
        }

        public ThreadFreezeSnapshot Snapshot(string stopId = null)
        {
            var active = _leases.Where(row => stopId == null || row.Value.StopId == stopId)
                .Select(row => Status(row.Key, row.Value, ActiveState(row.Value)))
                .OrderBy(row => row.State == "tracked").ThenBy(row => row.Pid).ThenBy(row => row.Thread).ToList();
            return new ThreadFreezeSnapshot
            {
                ActiveCount = active.Count,
                HistoryTruncated = _historyTruncated,
                Active = active.Take(SnapshotLimit).ToList(),
                Recent = _recent.Reverse().Where(row => stopId == null || row.StopId == stopId)
                    .Select(row => new ThreadFreezeStatus
                    {
                        Generation = row.Generation, Pid = row.Pid, Thread = row.Thread, StopId = row.StopId,
                        State = row.State, RemainingSuspendCount = row.RemainingSuspendCount
                    }).ToList()
            };
        }

        static string ActiveState(Lease lease)
        {
            if (lease.Hold.ObservedLost) return "lost";
            if (lease.Hold.ReleaseAttempted) return "release-unconfirmed";
            if (lease.Hold.OwnershipAmbiguous) return "ownership-ambiguous";
            if (lease.RecoveryDeferred) return "awaiting-break";
            if (lease.Owner.IsCancellationRequested) return "recovering";
            return lease.AcquisitionVerified ? "tracked" : "acquire-unconfirmed";
        }

        void Finish(FreezeIdentity target, Lease lease, string state, uint? remaining = null)
        {
            if (!_leases.TryGetValue(target, out var current) || !ReferenceEquals(current, lease)) return;
            _leases.Remove(target);
            if (_recent.Count == SnapshotLimit)
            {
                _recent.Dequeue();
                _historyTruncated = true;
            }
            _recent.Enqueue(Status(target, lease, state, remaining));
        }

        static ThreadFreezeStatus Status(FreezeIdentity target, Lease lease, string state, uint? remaining = null)
            => new ThreadFreezeStatus
            {
                Generation = target.Generation, Pid = target.Pid, Thread = target.Thread, StopId = lease.StopId,
                State = state, RemainingSuspendCount = remaining
            };

        OpResult Release(FreezeIdentity target, Lease lease)
        {
            if (_changing) return OpResult.Bad("A thread freeze or thaw is already in progress. Inspect state before retrying.");
            _changing = true;
            try
            {
                if (!lease.Hold.IsStopped())
                {
                    lease.RecoveryDeferred = true;
                    return OpResult.Bad("The freeze is still tracked. At the next synchronized Break, retry thaw on the owning connection if it is open.");
                }
                if (!lease.Hold.IsAttached())
                {
                    Finish(target, lease, "target-ended");
                    return OpResult.Bad("The original debug program is gone. No other thread was touched.");
                }

                var result = lease.Hold.Release();
                if (!lease.Hold.Released)
                {
                    if (RetireObservedTerminal(target, lease))
                        return OpResult.Bad("The original thread ended during release. Read debug_state.");
                    lease.RecoveryDeferred = !lease.Hold.ReleaseAttempted;
                    return OpResult.Bad(Describe(target) + ": " + result.Message);
                }
                var remaining = lease.Hold.RemainingCount;
                Finish(target, lease, lease.Hold.ObservedLost ? "lost" : "released", remaining);
                if (lease.Hold.ObservedLost)
                    return OpResult.Good("Cleared the lost freeze for " + Describe(target) + ". No resume was issued.");
                return remaining == 0 ? State(target, false) : OpResult.Good(Describe(target) +
                    ": released this connection's freeze; the debugger reports suspend count " + remaining + ".");
            }
            finally { EndChange(); }
        }

        void EndChange()
        {
            _changing = false;
            if (!_recoveryRequestedWhileChanging) return;
            _recoveryRequestedWhileChanging = false;
            _scheduleRecovery?.Invoke();
        }

        static OpResult State(FreezeIdentity target, bool frozen) =>
            OpResult.Good(Describe(target) + ": frozen=" + (frozen ? "true" : "false") + ".");

        static string Describe(FreezeIdentity target) =>
            "Thread " + target.Thread + " in process " + target.Pid + ", generation " + target.Generation;
    }
}
