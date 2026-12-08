using System;
using System.Threading.Tasks;
using VsDbgMcp.Contracts;
using VsDbgMcp.Host;
using Xunit;

namespace VsDbgMcp.Tests
{
    public sealed class DebugStateQueryTests
    {
        [Fact]
        public async Task A_detailed_query_and_its_conflict_cannot_fault_a_pending_operation_observation()
        {
            var requests = new DebugStateQueries();
            var detailSource = new TaskCompletionSource<StateObservation>();
            var plainSource = new TaskCompletionSource<StateObservation>();
            var detailed = requests.ReadAsync(() => detailSource.Task, true, "one");
            var plain = requests.ReadAsync(() => plainSource.Task, false, null);

            Assert.Same(detailed, requests.ReadAsync(() => throw new Exception("extra detailed query"), true, "one"));
            Assert.Same(plain, requests.ReadAsync(() => throw new Exception("extra plain query"), false, null));
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                requests.ReadAsync(() => throw new Exception("extra detailed query"), true, "two"));

            plainSource.SetResult(new StateObservation { Mode = "run" });
            Assert.Equal("run", (await plain).Mode);
            detailSource.SetResult(new StateObservation { Mode = "break" });
            Assert.Equal("break", (await detailed).Mode);
        }
    }
}
