using System;
using System.Threading;
using System.Threading.Tasks;
using VsDbgMcp.Contracts;

namespace VsDbgMcp.Host
{
    // Keep operational reads independent of model-facing queries. At most one of
    // each may be queued when the VS UI thread cannot service them yet.
    sealed class DebugStateQueries
    {
        readonly object _gate = new object();
        Task<StateObservation> _plain;
        Task<StateObservation> _detailed;
        string _filter;

        public Task<StateObservation> ReadAsync(Func<Task<StateObservation>> query, bool detailed, string stopId)
        {
            lock (_gate)
            {
                if (!detailed) return CoalesceAsync(ref _plain, query);
                if (_detailed != null && !_detailed.IsCompleted && _filter != stopId)
                    return Task.FromException<StateObservation>(new InvalidOperationException(
                        "Another detailed VS state query is still pending. Try again after it completes."));
                _filter = stopId;
                return CoalesceAsync(ref _detailed, query);
            }
        }

        static Task<StateObservation> CoalesceAsync(ref Task<StateObservation> pending, Func<Task<StateObservation>> query)
        {
            if (pending == null || pending.IsCompleted)
            {
                pending = Task.Run(query);
                _ = pending.ContinueWith(t => { var ignored = t.Exception; },
                    CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            }
            return pending;
        }
    }
}
