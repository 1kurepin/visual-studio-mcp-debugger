using System;
using System.Threading;
using System.Linq;
using VsDbgMcp.Contracts;
using VsDbgMcp.Shim;
using VsDbgMcp.Host;
using Xunit;

namespace VsDbgMcp.Tests
{
    public sealed class ThreadFreezeTests
    {
        static readonly (int Generation, int Pid, int Thread) RequestA = (7, 42, 314);
        const string StopA = "stop-a";
        const string StopC = "stop-c";

        sealed class DebugThread
        {
            public uint Count;
            public bool Attached = true;
            public bool Stopped = true;
            public bool CannotReadCount;
            public int Suspends;
            public int Resumes;
            public Action OnRead;
            public Action OnSuspend;
            public Action OnResume;
            bool _internal;

            public Contracts.OpResult Freeze(ThreadFreezeLeases leases, (int, int, int) target, CancellationToken owner, string stopId = StopA)
            {
                var actuator = new ManagedThreadSuspension(() => Attached, () => Stopped, () =>
                {
                    OnRead?.Invoke();
                    if (CannotReadCount) return null;
                    return new SuspensionCounts(_internal && Count > 0 ? Count - 1 : Count, Count, Count);
                }, () => () =>
                {
                    Suspends++;
                    Count++;
                    _internal = true;
                    OnSuspend?.Invoke();
                }, () => () =>
                {
                    Resumes++;
                    Count--;
                    _internal = false;
                    OnResume?.Invoke();
                });
                return leases.Freeze(target, owner, stopId, actuator);
            }
        }

        [Fact]
        public void Managed_thread_list_reports_internal_and_external_holds_separately_even_in_a_large_group()
        {
            var threads = Enumerable.Range(1, 16).Select(id => new ThreadSummary
            {
                Id = id, Pid = 42, ProcessName = "fixture", SuspendCountObserved = true
            }).ToArray();
            threads[13].ManagedHold = "confirmed";
            threads[14].IsFrozen = true;
            threads[14].ManagedHold = "confirmed";
            threads[15].ManagedHold = "unconfirmed";
            var text = Render.Threads(threads, managed: true);
            Assert.Contains("14(managed hold)", text);
            Assert.DoesNotContain("14(managed hold)(frozen)", text);
            Assert.Contains("15(managed hold)(frozen)", text);
            Assert.Contains("16(managed hold unconfirmed)", text);
            Assert.DoesNotContain("managed hold", Render.Threads(threads));
        }

        [Fact]
        public void Owned_freeze_is_idempotent_and_requires_the_same_connection_and_identity_to_thaw()
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();
            using var other = new CancellationTokenSource();

            Assert.Contains("frozen=true", thread.Freeze(leases, RequestA, owner.Token).Message);
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.False(thread.Freeze(leases, RequestA, other.Token).Ok);
            Assert.False(leases.Thaw(RequestA, other.Token, StopA).Ok);
            Assert.False(leases.Thaw((8, 42, 314), owner.Token, StopA).Ok);
            Assert.False(leases.Thaw((7, 43, 314), owner.Token, StopA).Ok);
            Assert.False(leases.Thaw((7, 42, 315), owner.Token, StopA).Ok);
            Assert.Equal(1, thread.Suspends);
            Assert.Equal(0, thread.Resumes);

            Assert.Contains("frozen=false", leases.Thaw(RequestA, owner.Token, StopA).Message);
            Assert.Equal(1, thread.Resumes);
            Assert.False(leases.Thaw(RequestA, owner.Token, StopA).Ok);
        }

        [Theory]
        [InlineData("execution")]
        [InlineData("repeat")]
        [InlineData("threads")]
        public void An_observed_zero_blocks_execution_and_cannot_transfer_ownership_to_a_later_manual_hold(string observation)
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            var other = new DebugThread();
            using var owner = new CancellationTokenSource();
            using var peer = new CancellationTokenSource();
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(other.Freeze(leases, (7, 42, 315), peer.Token, StopC).Ok);
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);

            thread.Count = 0;
            if (observation == "repeat")
                Assert.False(thread.Freeze(leases, RequestA, owner.Token).Ok);
            else if (observation == "threads")
                leases.ObserveManagedHold(RequestA);
            else
                Assert.False(leases.ConfirmBeforeExecution(7).Ok);

            thread.Count = 1; // A user now holds this thread independently.
            var refusal = leases.ConfirmBeforeExecution(7);
            Assert.False(refusal.Ok);
            Assert.Contains(StopA, refusal.Message);
            Assert.Equal("lost", Assert.Single(leases.Snapshot(StopA).Active).State);
            Assert.False(leases.Thaw(RequestA, peer.Token, StopA).Ok);
            if (observation == "execution")
                Assert.True(leases.Thaw(RequestA, owner.Token, StopA).Ok);
            else
            {
                owner.Cancel();
                leases.ReleaseDisconnected(7, _ => { });
            }
            Assert.Equal("lost", Assert.Single(leases.Snapshot(StopA).Recent).State);
            Assert.Equal(0, thread.Resumes + other.Resumes);
            Assert.Equal(1u, thread.Count);
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);
        }

        [Fact]
        public void Zero_seen_during_a_reentrant_engine_read_is_preserved_if_the_outer_read_sees_a_later_hold()
        {
            var leases = new ThreadFreezeLeases();
            using var owner = new CancellationTokenSource();
            var thread = new DebugThread();
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            thread.OnRead = () =>
            {
                thread.OnRead = null;
                thread.Count = 0;
                leases.ObserveManagedHold(RequestA);
                thread.Count = 1;
            };
            Assert.False(leases.ConfirmBeforeExecution(7, singleCommandInBreak: false).Ok);
            Assert.False(leases.ConfirmBeforeExecution(7).Ok);
            Assert.True(leases.Thaw(RequestA, owner.Token, StopA).Ok);
            Assert.Equal(1u, Assert.Single(leases.Snapshot().Recent).RemainingSuspendCount);
        }

        [Fact]
        public void Loss_of_a_previously_checked_peer_during_another_engine_query_blocks_dispatch()
        {
            var leases = new ThreadFreezeLeases();
            var peer = (Generation: 7, Pid: 42, Thread: 315);
            using var owner = new CancellationTokenSource();
            using var other = new CancellationTokenSource();
            var first = new DebugThread();
            var second = new DebugThread();
            Assert.True(first.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(second.Freeze(leases, peer, other.Token, StopC).Ok);
            DebugThread firstChecked = null;
            void Observe(DebugThread thread)
            {
                if (firstChecked == null) { firstChecked = thread; return; }
                firstChecked.OnRead = null;
                firstChecked.Count = 0;
                leases.ObserveManagedHold(firstChecked == first ? RequestA : peer);
            }
            first.OnRead = () => Observe(first);
            second.OnRead = () => Observe(second);
            Assert.False(leases.ConfirmBeforeExecution(7).Ok);
        }

        [Fact]
        public void Unavailable_count_refuses_execution_until_confirmed_and_does_not_report_loss()
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            thread.CannotReadCount = true;
            Assert.Equal("unconfirmed", leases.ObserveManagedHold(RequestA));
            Assert.False(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal("tracked", Assert.Single(leases.Snapshot().Active).State);
            thread.CannotReadCount = false;
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal(1, thread.Suspends);
            Assert.Equal(0, thread.Resumes);
        }

        [Fact]
        public void A_peer_retired_by_a_nested_observation_blocks_the_current_dispatch()
        {
            var leases = new ThreadFreezeLeases();
            var peer = (Generation: 7, Pid: 42, Thread: 315);
            var first = new DebugThread();
            var second = new DebugThread();
            using var owner = new CancellationTokenSource();
            using var other = new CancellationTokenSource();
            Assert.True(first.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(second.Freeze(leases, peer, other.Token, StopC).Ok);
            DebugThread firstChecked = null;
            void Observe(DebugThread thread)
            {
                if (firstChecked == null) { firstChecked = thread; return; }
                second.OnRead = first.OnRead = null;
                firstChecked.Attached = false;
                Assert.Null(leases.ObserveManagedHold(firstChecked == first ? RequestA : peer));
            }
            first.OnRead = () => Observe(first);
            second.OnRead = () => Observe(second);
            Assert.False(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal("target-ended", Assert.Single(leases.Snapshot().Recent).State);
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal(0, first.Resumes + second.Resumes);
        }

        [Fact]
        public void A_thread_lifetime_ending_during_verification_retires_only_that_target()
        {
            var leases = new ThreadFreezeLeases();
            var first = new DebugThread();
            var other = new DebugThread();
            using var owner = new CancellationTokenSource();
            using var peer = new CancellationTokenSource();
            Assert.True(first.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(other.Freeze(leases, (7, 42, 315), peer.Token).Ok);
            first.OnRead = () => first.Attached = false;
            Assert.False(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal("target-ended", Assert.Single(leases.Snapshot().Recent).State);
            Assert.Equal(315, Assert.Single(leases.Snapshot().Active).Thread);
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal(0, first.Resumes + other.Resumes);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public void Late_release_corroboration_retires_the_lease_without_a_second_native_call(bool readThreads)
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            thread.OnResume = () => thread.CannotReadCount = true;
            Assert.False(leases.Thaw(RequestA, owner.Token, StopA).Ok);
            Assert.Equal("release-unconfirmed", Assert.Single(leases.Snapshot().Active).State);
            thread.CannotReadCount = false;
            if (readThreads) Assert.Null(leases.ObserveManagedHold(RequestA));
            else Assert.False(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Empty(leases.Snapshot().Active);
            Assert.Equal("released", Assert.Single(leases.Snapshot().Recent).State);
            Assert.True(leases.ConfirmBeforeExecution(7).Ok);
            Assert.Equal(1, thread.Resumes);
        }

        [Fact]
        public void A_thaw_from_a_previous_stop_cannot_release_a_reused_request_thread()
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();

            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(leases.Thaw(RequestA, owner.Token, StopA).Ok);
            Assert.True(thread.Freeze(leases, RequestA, owner.Token, StopC).Ok);
            Assert.False(leases.Thaw(RequestA, owner.Token, StopA).Ok);
            Assert.Equal(1, thread.Resumes);
            Assert.True(leases.Thaw(RequestA, owner.Token, StopC).Ok);
            Assert.Equal(2, thread.Resumes);
        }

        [Fact]
        public void Disconnect_waits_for_a_synchronized_stop_and_releases_only_the_closed_owners_lease()
        {
            var leases = new ThreadFreezeLeases();
            var first = new DebugThread();
            var second = new DebugThread();
            var user = new DebugThread { Count = 1 };
            using var owner = new CancellationTokenSource();
            using var other = new CancellationTokenSource();

            Assert.True(first.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(second.Freeze(leases, (7, 42, 315), other.Token).Ok);
            Assert.False(user.Freeze(leases, (7, 42, 316), owner.Token).Ok);
            Assert.All(leases.Snapshot().Active, row => Assert.Equal("tracked", row.State));
            first.Stopped = false;
            owner.Cancel();
            Assert.Equal("recovering", leases.Snapshot().Active[0].State);
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal("awaiting-break", leases.Snapshot().Active[0].State);
            Assert.Empty(leases.Snapshot().Recent);
            Assert.Equal(1u, first.Count);
            Assert.Equal(0, first.Resumes);

            first.Stopped = true;
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(0u, first.Count);
            Assert.Equal(1u, second.Count);
            Assert.Equal(1u, user.Count);
            Assert.Equal(0, second.Resumes + user.Resumes);
            var snapshot = leases.Snapshot();
            Assert.Equal(1, snapshot.ActiveCount);
            Assert.Equal(315, Assert.Single(snapshot.Active).Thread);
            var completed = Assert.Single(snapshot.Recent);
            Assert.Equal((7, 42, 314, StopA, "released"), (completed.Generation, completed.Pid, completed.Thread, completed.StopId, completed.State));
            Assert.Equal(0u, completed.RemainingSuspendCount);
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(1, first.Resumes);
        }

        [Fact]
        public void Recovery_skips_ended_programs_generations_and_already_thawed_threads()
        {
            var leases = new ThreadFreezeLeases();
            var closed = new DebugThread();
            var ended = new DebugThread();
            var stale = new DebugThread();
            using var owner = new CancellationTokenSource();

            Assert.True(closed.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(ended.Freeze(leases, (7, 42, 315), owner.Token).Ok);
            Assert.True(stale.Freeze(leases, (6, 42, 316), owner.Token).Ok);
            closed.Count = 0;
            ended.Attached = false;
            owner.Cancel();
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(0, closed.Resumes + ended.Resumes + stale.Resumes);
            Assert.False(leases.IsOwned(7, 42, 314));
            Assert.False(leases.IsOwned(7, 42, 315));
            Assert.False(leases.IsOwned(6, 42, 316));
            Assert.Contains(leases.Snapshot().Recent, row => row.Thread == 315 && row.State == "target-ended" &&
                !row.RemainingSuspendCount.HasValue);
            Assert.False(closed.Freeze(leases, RequestA, owner.Token).Ok);
        }

        [Fact]
        public void A_second_suspend_count_remains_after_releasing_the_owned_increment()
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            thread.Count++;
            Assert.Contains("suspend count 1", leases.Thaw(RequestA, owner.Token, StopA).Message);
            Assert.Equal(1u, thread.Count);
        }

        [Fact]
        public void Recovery_preserves_the_record_until_the_internal_increment_can_be_verified()
        {
            var leases = new ThreadFreezeLeases();
            var thread = new DebugThread();
            using var owner = new CancellationTokenSource();

            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            thread.CannotReadCount = true;
            owner.Cancel();
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(0, thread.Resumes);
            Assert.True(leases.IsOwned(7, 42, 314));
            thread.CannotReadCount = false;
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(1, thread.Resumes);
            Assert.Equal(0u, thread.Count);
            Assert.False(leases.IsOwned(7, 42, 314));
        }

        [Fact]
        public void Recovery_snapshot_is_bounded_and_ending_the_session_does_not_confirm_thaw()
        {
            var leases = new ThreadFreezeLeases();
            using var owner = new CancellationTokenSource();
            for (var thread = 1; thread <= 20; thread++)
                Assert.True(new DebugThread().Freeze(leases, (7, 42, thread), owner.Token, "stop-" + thread).Ok);

            var active = leases.Snapshot();
            Assert.Equal(20, active.ActiveCount);
            Assert.Equal(16, active.Active.Count);
            Assert.Equal(20, Assert.Single(leases.Snapshot("stop-20").Active).Thread);
            leases.EndSession();
            var ended = leases.Snapshot();
            Assert.Equal(0, ended.ActiveCount);
            Assert.Equal(16, ended.Recent.Count);
            Assert.True(ended.HistoryTruncated);
            Assert.All(ended.Recent, row => Assert.Equal("target-ended", row.State));
            Assert.Equal(20, active.ActiveCount);
        }

        [Fact]
        public void A_disconnect_that_reenters_suspend_schedules_cleanup_after_the_lease_is_tracked()
        {
            var queuedRecovery = 0;
            var leases = new ThreadFreezeLeases(() => queuedRecovery++);
            using var owner = new CancellationTokenSource();
            var thread = new DebugThread();
            thread.OnSuspend = () =>
            {
                owner.Cancel();
                leases.ReleaseDisconnected(7, _ => { });
            };
            Assert.True(thread.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.Equal(1, queuedRecovery);
            Assert.Equal("recovering", Assert.Single(leases.Snapshot().Active).State);
            leases.ReleaseDisconnected(7, _ => { });
            Assert.Equal(0u, thread.Count);
            Assert.Equal("released", Assert.Single(leases.Snapshot().Recent).State);
        }

        [Fact]
        public void Program_exit_reconciles_only_ended_leases_even_if_other_targets_continue()
        {
            var leases = new ThreadFreezeLeases();
            var ended = new DebugThread();
            var active = new DebugThread();
            using var owner = new CancellationTokenSource();
            Assert.True(ended.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.True(active.Freeze(leases, (7, 43, 315), owner.Token).Ok);
            ended.Attached = false;
            leases.ReconcileEndedTargets(42);
            Assert.Equal("target-ended", Assert.Single(leases.Snapshot().Recent).State);
            Assert.Equal(43, Assert.Single(leases.Snapshot().Active).Pid);
            Assert.Equal(0, ended.Resumes + active.Resumes);
        }

        [Fact]
        public void Program_exit_during_suspend_is_reported_without_resuming_another_target()
        {
            var leases = new ThreadFreezeLeases();
            using var owner = new CancellationTokenSource();
            var thread = new DebugThread();
            thread.OnSuspend = () =>
            {
                thread.Attached = false;
                leases.ReconcileEndedTargets(RequestA.Pid);
            };
            Assert.False(thread.Freeze(leases, RequestA, owner.Token).Ok);
            Assert.Equal(0, thread.Resumes);
            Assert.Empty(leases.Snapshot().Active);
            Assert.Equal("target-ended", Assert.Single(leases.Snapshot().Recent).State);
        }
    }
}
