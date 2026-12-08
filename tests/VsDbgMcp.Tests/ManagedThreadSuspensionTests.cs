using System;
using System.Threading;
using VsDbgMcp.Host;
using Xunit;

namespace VsDbgMcp.Tests
{
    public sealed class ManagedThreadSuspensionTests
    {
        sealed class EngineThread
        {
            public bool Stopped = true, Attached = true, Unreadable;
            public uint Visible, Internal, Debugger;
            public bool CannotPrepare, ThrowDuringPreparation;
            public int Preparations, Reads, Suspends, Resumes;
            public Action DuringRead, DuringSuspend, DuringResume;
            public readonly ManagedThreadSuspension Hold;

            public EngineThread()
            {
                Hold = new ManagedThreadSuspension(() => Attached, () => Stopped, Read, () => Prepare(() =>
                {
                    Suspends++;
                    Internal++;
                    Debugger++;
                    DuringSuspend?.Invoke();
                }), () => Prepare(() =>
                {
                    Resumes++;
                    Internal--;
                    Debugger--;
                    DuringResume?.Invoke();
                }));
            }

            Action Prepare(Action change)
            {
                Preparations++;
                if (ThrowDuringPreparation) throw new InvalidOperationException();
                return CannotPrepare ? null : change;
            }

            SuspensionCounts? Read()
            {
                Reads++;
                if (Unreadable) throw new InvalidOperationException("engine busy");
                var sample = new SuspensionCounts(Visible, Visible + Internal, Debugger);
                DuringRead?.Invoke();
                return sample;
            }
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Release_removes_one_internal_hold_and_preserves_a_later_visible_hold(bool createdByDebugger)
        {
            var engine = new EngineThread();
            var peer = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            Assert.True(engine.Hold.Acquire().Ok);
            Assert.True(peer.Hold.Acquire().Ok);
            engine.Visible++;
            if (createdByDebugger) engine.Debugger++;
            Assert.Equal(1u, engine.Hold.Count());
            Assert.True(engine.Hold.Release().Ok);
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal(0u, engine.Internal);
            Assert.Equal(1u, engine.Visible);
            Assert.Equal(1u, engine.Hold.RemainingCount);
            Assert.True(engine.Hold.Released);
            Assert.False(engine.Hold.ObservedLost);
            Assert.Equal((1, 1), (engine.Suspends, engine.Resumes));
            Assert.Equal(1u, peer.Internal);
            Assert.Equal(0, peer.Resumes);
        }

        [Theory]
        [InlineData(0, 1, 1)]
        [InlineData(1, 0, 1)]
        [InlineData(1, 0, 0)]
        public void A_preexisting_suspension_prevents_admission(int visible, int hidden, int debugger)
        {
            var engine = new EngineThread { Visible = (uint)visible, Internal = (uint)hidden, Debugger = (uint)debugger };
            Assert.True(engine.Hold.Count() > 0);
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.False(engine.Hold.AcquisitionAttempted);
            Assert.Equal((0, 0), (engine.Suspends, engine.Resumes));
        }

        [Fact]
        public void An_accepted_acquire_can_be_observed_later_without_issuing_another_suspend()
        {
            var engine = new EngineThread();
            uint? whileDispatching = 99;
            engine.DuringSuspend = () =>
            {
                whileDispatching = engine.Hold.Count();
                engine.Unreadable = true;
            };
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.Null(whileDispatching);
            Assert.True(engine.Hold.AcquisitionAttempted);
            Assert.False(engine.Hold.ObservedLost);
            engine.Unreadable = false;
            Assert.True(engine.Hold.Acquire().Ok);
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal((1, 1), (engine.Suspends, engine.Resumes));
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(2, 0)]
        [InlineData(1, 1)]
        public void A_contradictory_first_sample_never_transfers_ownership_to_a_later_single_hidden_hold(
            int hidden, int visible)
        {
            var engine = new EngineThread();
            var leases = new ThreadFreezeLeases();
            using var owner = new CancellationTokenSource();
            var target = (Generation: 1, Pid: 20, Thread: 30);
            engine.DuringSuspend = () =>
            {
                engine.Internal = (uint)hidden;
                engine.Visible = (uint)visible;
                engine.Debugger = engine.Visible + engine.Internal;
            };
            Assert.False(leases.Freeze(target, owner.Token, "stop", engine.Hold).Ok);
            Assert.True(engine.Hold.OwnershipAmbiguous);
            engine.Internal = 1;
            engine.Visible = 0;
            engine.Debugger = 1;
            Assert.False(leases.ConfirmBeforeExecution(target.Generation).Ok);
            Assert.False(leases.Thaw(target, owner.Token, "stop").Ok);
            owner.Cancel();
            leases.ReleaseDisconnected(target.Generation, _ => { });
            Assert.True(leases.IsOwned(target.Generation, target.Pid, target.Thread));
            Assert.False(engine.Hold.ReleaseAttempted);
            Assert.Equal(0, engine.Resumes);
            engine.Internal = 0;
            engine.Debugger = 0;
            leases.ReleaseDisconnected(target.Generation, _ => { });
            Assert.False(leases.IsOwned(target.Generation, target.Pid, target.Thread));
            Assert.True(engine.Hold.Released);
            Assert.Equal(0, engine.Resumes);
        }

        [Fact]
        public void A_native_suspend_exception_cannot_establish_ownership_from_a_later_positive_count()
        {
            var engine = new EngineThread();
            engine.DuringSuspend = () => throw new InvalidOperationException();
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.True(engine.Hold.AcquisitionAttempted);
            Assert.Null(engine.Hold.Count());
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.ReleaseAttempted);
            engine.Debugger = 0;
            engine.Internal = 0;
            Assert.True(engine.Hold.Release().Ok);
            Assert.True(engine.Hold.ObservedLost);
            Assert.Equal((1, 0), (engine.Suspends, engine.Resumes));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void A_preparation_failure_is_retryable_for_both_actions(bool throws)
        {
            var engine = new EngineThread { CannotPrepare = true, ThrowDuringPreparation = throws };
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.False(engine.Hold.AcquisitionAttempted);
            engine.ThrowDuringPreparation = engine.CannotPrepare = false;
            Assert.True(engine.Hold.Acquire().Ok);
            engine.CannotPrepare = true;
            engine.ThrowDuringPreparation = throws;
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.ReleaseAttempted);
            engine.ThrowDuringPreparation = engine.CannotPrepare = false;
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal((1, 1), (engine.Suspends, engine.Resumes));
        }

        [Fact]
        public void A_counter_read_that_invalidates_the_selected_stop_blocks_native_suspend()
        {
            var engine = new EngineThread();
            engine.DuringRead = () => engine.CannotPrepare = true;
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.False(engine.Hold.AcquisitionAttempted);
            Assert.Equal(0, engine.Suspends);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void An_ambiguous_release_can_be_observed_later_without_issuing_another_resume(bool throwFromChange)
        {
            var engine = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            engine.Visible++;
            engine.Debugger++;
            uint? whileDispatching = 99;
            engine.DuringResume = () =>
            {
                whileDispatching = engine.Hold.Count();
                if (throwFromChange) throw new InvalidOperationException();
                engine.Unreadable = true;
            };
            Assert.False(engine.Hold.Release().Ok);
            Assert.Null(whileDispatching);
            Assert.True(engine.Hold.ReleaseAttempted);
            Assert.False(engine.Hold.Released);
            engine.Unreadable = false;
            Assert.True(engine.Hold.Release().Ok);
            Assert.True(engine.Hold.Released);
            Assert.Equal(1u, engine.Hold.RemainingCount);
            Assert.Equal((1, 1), (engine.Suspends, engine.Resumes));
        }

        [Fact]
        public void A_release_with_unexpected_visible_or_debugger_delta_is_never_reissued()
        {
            var engine = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            engine.DuringResume = () => { engine.Visible++; engine.Debugger++; };
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.Released);
            Assert.Null(engine.Hold.Count());
            engine.Visible--;
            engine.Debugger--;
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal(0u, engine.Hold.RemainingCount);
            Assert.Equal(1, engine.Resumes);
        }

        [Fact]
        public void Native_reads_and_changes_require_an_attached_thread_in_synchronized_break()
        {
            var engine = new EngineThread { Stopped = false };
            Assert.Null(engine.Hold.Count());
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.Equal(0, engine.Reads);
            Assert.Equal(0, engine.Preparations);
            Assert.Equal(0, engine.Suspends);
            engine.Stopped = true;
            Assert.True(engine.Hold.Acquire().Ok);
            var readsAtBreak = engine.Reads;
            var preparationsAtBreak = engine.Preparations;
            engine.Stopped = false;
            Assert.Null(engine.Hold.Count());
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.ReleaseAttempted);
            engine.Stopped = true;
            engine.Attached = false;
            Assert.False(engine.Hold.Release().Ok);
            Assert.Equal(readsAtBreak, engine.Reads);
            Assert.Equal(preparationsAtBreak, engine.Preparations);
            Assert.Equal(0, engine.Resumes);
            engine.Attached = true;
            Assert.True(engine.Hold.Release().Ok);
        }

        [Fact]
        public void Physical_zero_seen_by_a_nested_read_blocks_transfer_to_a_new_hold()
        {
            var engine = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            uint? nested = null;
            engine.DuringRead = () =>
            {
                engine.DuringRead = null;
                engine.Internal = 0;
                engine.Debugger = 0;
                nested = engine.Hold.Count();
                // A manual suspension arrives before the outer positive read returns.
                engine.Visible = 1;
                engine.Debugger = 1;
            };
            Assert.Equal(0u, engine.Hold.Count());
            Assert.Equal(0u, nested);
            Assert.True(engine.Hold.ObservedLost);
            Assert.True(engine.Hold.Release().Ok);
            Assert.True(engine.Hold.Released);
            Assert.False(engine.Hold.ReleaseAttempted);
            Assert.Equal(1u, engine.Hold.RemainingCount);
            Assert.Equal(0, engine.Resumes);
        }

        [Theory]
        [InlineData(0, 1)]
        [InlineData(2, 0)]
        public void A_conflicting_hidden_class_cannot_be_replaced_with_someone_elses_single_hold(int hidden, int visible)
        {
            var engine = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            engine.Internal = (uint)hidden;
            engine.Visible = (uint)visible;
            engine.Debugger = engine.Visible + engine.Internal;
            Assert.Null(engine.Hold.Count());
            Assert.Contains("ambiguous", engine.Hold.Release().Message);
            engine.Internal = 1;
            engine.Visible = 0;
            engine.Debugger = 1;
            Assert.Null(engine.Hold.Count());
            Assert.Contains("ambiguous", engine.Hold.Release().Message);
            Assert.False(engine.Hold.ReleaseAttempted);
            Assert.False(engine.Hold.ObservedLost);
            engine.Internal = 0;
            engine.Debugger = 0;
            Assert.True(engine.Hold.Release().Ok);
            Assert.True(engine.Hold.ObservedLost);
            Assert.Equal(0, engine.Resumes);
        }

        [Fact]
        public void Unknown_or_inconsistent_counts_alone_do_not_disqualify_a_verified_hold()
        {
            var engine = new EngineThread();
            Assert.True(engine.Hold.Acquire().Ok);
            engine.Unreadable = true;
            Assert.Null(engine.Hold.Count());
            engine.Unreadable = false;
            engine.Debugger = 0; // A hidden debugger hold cannot exceed all debugger holds.
            Assert.False(engine.Hold.Release().Ok);
            Assert.False(engine.Hold.ReleaseAttempted);
            engine.Debugger = 1;
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal(1, engine.Resumes);
        }

        [Fact]
        public void A_refused_native_suspend_is_not_repeated_or_mistaken_for_a_hold()
        {
            var engine = new EngineThread();
            engine.DuringSuspend = () =>
            {
                engine.Internal = 0;
                engine.Debugger = 0;
                throw new InvalidOperationException();
            };
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.False(engine.Hold.Acquire().Ok);
            Assert.True(engine.Hold.ObservedLost);
            Assert.True(engine.Hold.Release().Ok);
            Assert.Equal((1, 0), (engine.Suspends, engine.Resumes));
        }
    }
}
