using System;
using VsDbgMcp.Contracts;

namespace VsDbgMcp.Host
{
    struct SuspensionCounts
    {
        public uint Visible { get; set; }
        public uint Total { get; set; }
        public uint Debugger { get; set; }

        public SuspensionCounts(uint visible, uint total, uint debugger)
        {
            Visible = visible;
            Total = total;
            Debugger = debugger;
        }

        public bool IsConsistent => Visible <= Total && Debugger <= Total && Total - Visible <= Debugger;
        public bool HasOneInternalHold => Total - Visible == 1;
    }

    // One instance follows one exact thread on the VS UI thread. Concord's internal
    // suspension is hidden from the visible count, even while the request is held.
    sealed class ManagedThreadSuspension
    {
        readonly Func<bool> _isAttached;
        readonly Func<bool> _isStopped;
        readonly Func<SuspensionCounts?> _read;
        readonly Func<Action> _prepareSuspend;
        readonly Func<Action> _prepareResume;
        bool _insideNativeCall;
        bool _acquisitionVerified;
        SuspensionCounts _beforeRelease;

        public ManagedThreadSuspension(Func<bool> isAttached, Func<bool> isStopped, Func<SuspensionCounts?> read,
            Func<Action> prepareSuspend, Func<Action> prepareResume)
        {
            _isAttached = isAttached;
            _isStopped = isStopped;
            _read = read;
            _prepareSuspend = prepareSuspend;
            _prepareResume = prepareResume;
        }

        public bool AcquisitionAttempted { get; private set; }
        public bool ReleaseAttempted { get; private set; }
        public bool Released { get; private set; }
        public uint? RemainingCount { get; private set; }
        public bool ObservedLost { get; private set; }
        public bool OwnershipAmbiguous { get; private set; }

        public bool IsAttached() => _isAttached();
        public bool IsStopped() => _isStopped();

        public void ObserveLost()
        {
            if (!AcquisitionAttempted || _insideNativeCall || Released) return;
            if (ReleaseAttempted) MarkReleased(0);
            else ObservedLost = true;
        }

        public uint? Count() => _insideNativeCall ? null : Classify(Read());

        uint? Classify(SuspensionCounts? sample)
        {
            // A query can pump an inner observation on the UI thread. A later
            // positive result must never undo a previously observed loss.
            if (Released || ObservedLost) return 0;
            if (!sample.HasValue) return null;
            var counts = sample.Value;
            if (!AcquisitionAttempted) return counts.Total;
            if (ReleaseAttempted)
            {
                if (counts.Total == 0 ||
                    (counts.Visible == _beforeRelease.Visible && counts.Total == _beforeRelease.Total - 1 &&
                     counts.Debugger == _beforeRelease.Debugger - 1))
                {
                    MarkReleased(counts.Total);
                    return 0;
                }
                return null;
            }
            if (counts.Total == 0)
            {
                ObserveLost();
                return 0;
            }
            // The first positive sample must prove the exact increment from zero.
            // After a conflicting sample a later sole hidden hold may be foreign.
            if (!counts.HasOneInternalHold || (!_acquisitionVerified && counts.Visible != 0))
            {
                OwnershipAmbiguous = true;
                return null;
            }
            if (OwnershipAmbiguous) return null;
            _acquisitionVerified = true;
            return 1;
        }

        public OpResult Acquire()
        {
            if (_insideNativeCall || ReleaseAttempted || Released || ObservedLost)
                return OpResult.Bad("This thread freeze is no longer available for acquisition.");
            if (!AcquisitionAttempted)
            {
                var before = Read();
                if (!before.HasValue) return Unavailable();
                if (before.Value.Total != 0)
                    return OpResult.Bad("The thread is already suspended. Its existing suspension was left in place.");
                // Sampling can pump a stop or a disconnect. Prepare resolves the
                // exact thread and rechecks the owner and stop after that sample.
                var suspend = Prepare(_prepareSuspend);
                if (suspend == null) return Unavailable();
                AcquisitionAttempted = true;
                if (!Dispatch(suspend))
                {
                    // A failed native call and a foreign debugger hold can produce
                    // the very same positive tuple as a successful call.
                    OwnershipAmbiguous = true;
                    return Ambiguous();
                }
            }
            if (Count() == 1) return OpResult.Good();
            return OwnershipAmbiguous ? Ambiguous() : Unconfirmed("suspension");
        }

        public OpResult Release()
        {
            if (_insideNativeCall) return Unavailable();
            if (Released) return OpResult.Good();
            var before = Read();
            var count = Classify(before);
            if (Released) return OpResult.Good();
            if (ObservedLost || !AcquisitionAttempted)
            {
                MarkReleased(before?.Total);
                return OpResult.Good();
            }
            if (ReleaseAttempted) return Unconfirmed("release");
            if (count != 1) return OwnershipAmbiguous ? Ambiguous() : Unavailable();
            var resume = Prepare(_prepareResume);
            if (resume == null) return Unavailable();
            if (ObservedLost)
            {
                MarkReleased(null);
                return OpResult.Good();
            }
            if (OwnershipAmbiguous) return Ambiguous();
            _beforeRelease = before.Value;
            ReleaseAttempted = true;
            if (!Dispatch(resume)) return Unconfirmed("release");
            Count();
            return Released ? OpResult.Good() : Unconfirmed("release");
        }

        void MarkReleased(uint? remaining)
        {
            Released = true;
            RemainingCount = remaining;
        }

        bool CanInspect()
        {
            try { return IsStopped() && IsAttached(); }
            catch (Exception) { return false; }
        }

        Action Prepare(Func<Action> prepare)
        {
            if (!CanInspect()) return null;
            try { return prepare(); }
            catch (Exception) { return null; }
        }

        SuspensionCounts? Read()
        {
            if (!CanInspect()) return null;
            try
            {
                var result = _read();
                return result.HasValue && result.Value.IsConsistent && CanInspect() ? result : null;
            }
            catch (Exception) { return null; }
        }

        bool Dispatch(Action change)
        {
            _insideNativeCall = true;
            try { change(); return true; }
            catch (Exception) { return false; }
            finally { _insideNativeCall = false; }
        }

        static OpResult Unavailable() =>
            OpResult.Bad("Cannot verify the exact thread suspension. Inspect the target in synchronized Break.");

        static OpResult Ambiguous() =>
            OpResult.Bad("Ownership of the internal suspension is ambiguous. Inspect the thread in " +
                "Visual Studio. This connection can clear the record after observing a zero total suspension count.");

        static OpResult Unconfirmed(string action) =>
            OpResult.Bad("The debugger has not confirmed the " + action +
                ". Inspect the same thread in synchronized Break. The native command will not be repeated.");
    }
}
