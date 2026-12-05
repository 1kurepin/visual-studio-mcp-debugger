using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using VsDbgMcp.Shim.Discovery;

namespace VsDbgMcp.Shim.Session
{
    /// <summary>
    /// Raised when routing cannot decide. The message is written for the agent to act
    /// on directly: it names the candidates and the value to pass next time.
    /// </summary>
    public sealed class RoutingException : Exception
    {
        public RoutingException(string message) : base(message) { }
    }

    /// <summary>
    /// Holds the connections to every running Visual Studio and decides which one a
    /// call belongs to. Connections to all instances are kept open, so wait() can
    /// race across windows; routing only decides the default target.
    /// </summary>
    public sealed class SessionManager : IDisposable
    {
        static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

        readonly InstanceStore _store;
        readonly Dictionary<int, HostLink> _links = new Dictionary<int, HostLink>();
        readonly SemaphoreSlim _refreshGate = new SemaphoreSlim(1, 1);
        DateTime _lastRefresh = DateTime.MinValue;
        string _sticky;

        public SessionManager(string cwd, InstanceStore store = null)
        {
            Cwd = PathUtil.Normalize(cwd) ?? Environment.CurrentDirectory;
            _store = store ?? new InstanceStore();
            Captures = store == null ? new Profiling.Captures(System.IO.Path.Combine(Names.InstanceDir, "profiles", "aggregates")) : new Profiling.Captures();
        }

        public string Cwd { get; }
        public EventBus Events { get; } = new EventBus();

        /// <summary>What happened while the model was not looking.</summary>
        public EventLog Log { get; } = new EventLog();

        /// <summary>
        /// How many windows are connected. The digest names the instance only when
        /// there is more than one, because with one it is noise on every line.
        /// </summary>
        public int ConnectedCount
        {
            get { lock (_links) return _links.Values.Count(l => l.IsConnected); }
        }

        /// <summary>The profiles taken in this session, so one can be read against another.</summary>
        public Profiling.Captures Captures { get; }

        public string StickyInstanceId => _sticky;

        public async Task<IReadOnlyList<HostLink>> RefreshAsync(bool force, CancellationToken ct)
        {
            await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Every read of the map takes the lock, not only the writes. Dispose at
                // shutdown is not held off by the refresh gate, so an unlocked
                // enumeration here throws the moment a session is torn down mid-refresh.
                var current = Links();
                if (!force && DateTime.UtcNow - _lastRefresh < RefreshInterval && current.Count > 0)
                    return current;

                _lastRefresh = DateTime.UtcNow;
                var records = _store.Discover();
                var seen = new HashSet<int>();

                foreach (var record in records)
                {
                    seen.Add(record.Pid);
                    await ConnectDiscoveredAsync(record, ct).ConfigureAwait(false);
                }

                List<int> vanished;
                lock (_links)
                    vanished = _links.Where(entry => !seen.Contains(entry.Key) && !entry.Value.IsConnected)
                        .Select(entry => entry.Key).ToList();

                foreach (var pid in vanished)
                {
                    HostLink link;
                    lock (_links)
                    {
                        if (!_links.TryGetValue(pid, out link)) continue;
                        _links.Remove(pid);
                    }

                    link.ReportGone();
                    link.Dispose();
                }

                return Links();
            }
            finally
            {
                _refreshGate.Release();
            }
        }

        /// <summary>Every link there is, as a list nothing else can change underneath.</summary>
        List<HostLink> Links()
        {
            lock (_links) return _links.Values.ToList();
        }

        public async Task<IReadOnlyList<HostLink>> AllAsync(CancellationToken ct) =>
            await RefreshAsync(false, ct).ConfigureAwait(false);

        /// <summary>
        /// Picks the instance for a call: an explicit argument wins, then a sticky
        /// default set by use(), then the working directory.
        /// </summary>
        public async Task<HostLink> ResolveAsync(string instance, CancellationToken ct)
        {
            var selector = string.IsNullOrWhiteSpace(instance) ? _sticky : instance.Trim();
            if (selector != null) return await ResolvePinnedAsync(selector, ct).ConfigureAwait(false);

            var links = await RefreshAsync(false, ct).ConfigureAwait(false);
            var route = Router.ByDirectory(links.Select(link => link.Record).ToList(), Cwd);
            var selected = links.FirstOrDefault(link => link.Record.Pid == route.Instance?.Pid);

            if (links.Count == 0 || selected?.IsConnected == false)
            {
                links = await RefreshAsync(true, ct).ConfigureAwait(false);
                route = Router.ByDirectory(links.Select(link => link.Record).ToList(), Cwd);
                selected = links.FirstOrDefault(link => link.Record.Pid == route.Instance?.Pid);
            }

            if (selected == null) throw new RoutingException(Router.Explain(route, Cwd));
            return RequireConnection(selected);
        }

        async Task<HostLink> ResolvePinnedAsync(string selector, CancellationToken ct)
        {
            await _refreshGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (int.TryParse(selector, out var pid))
                {
                    lock (_links)
                        if (_links.TryGetValue(pid, out var connected) && connected.IsConnected)
                            return connected;
                }

                // A broken pipe needs a fresh record. Select before connecting so
                // a pinned call never handshakes with unrelated windows.
                var route = Router.SelectExplicit(_store.Discover(), selector);
                if (route.Outcome != RouteOutcome.Resolved)
                    throw new RoutingException(Router.Explain(route, Cwd));
                return RequireConnection(await ConnectDiscoveredAsync(route.Instance, ct).ConfigureAwait(false));
            }
            finally { _refreshGate.Release(); }
        }

        // Called with the refresh gate held and a record from the current discovery.
        async Task<HostLink> ConnectDiscoveredAsync(InstanceRecord record, CancellationToken ct)
        {
            HostLink link;
            lock (_links) _links.TryGetValue(record.Pid, out link);
            if (link == null || link.Record.Pipe != record.Pipe || link.Record.Token != record.Token)
            {
                link?.Dispose();
                link = new HostLink(record, Events, Log);
                lock (_links) _links[record.Pid] = link;
            }
            else link.UpdateRecord(record);

            if (!link.IsConnected) await link.ConnectAsync(ct).ConfigureAwait(false);
            return link;
        }

        static HostLink RequireConnection(HostLink link)
        {
            if (!link.IsConnected)
            {
                // Read once: another call can connect the same link in the meantime.
                var failure = link.LastFailure;
                throw new RoutingException(
                    "Found " + link.Id + " but could not connect to it" +
                    (failure == null ? ". Retry." : ": " + failure.Reason + "\n" + failure.NextStep));
            }

            return link;
        }

        /// <summary>
        /// Keeps connections to every window open, looking for new ones every couple of
        /// seconds, until the token is cancelled. A call refreshes on its way through,
        /// so the server never needs this; something that only listens does.
        /// </summary>
        public async Task KeepConnectedAsync(CancellationToken ct, Func<IReadOnlyList<HostLink>, Task> after = null)
        {
            while (!ct.IsCancellationRequested)
            {
                IReadOnlyList<HostLink> links = new List<HostLink>();

                try { links = await RefreshAsync(true, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch { /* one window that will not answer is no reason to stop watching. */ }

                if (after != null) await after(links).ConfigureAwait(false);

                await Task.Delay(RefreshInterval, ct).ConfigureAwait(false);
            }
        }

        /// <summary>Sets the default target for this session. Empty clears it.</summary>
        public async Task<string> UseAsync(string instance, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(instance))
            {
                _sticky = null;
                return "Default cleared. Routing falls back to the working directory.";
            }

            var link = await ResolvePinnedAsync(instance.Trim(), ct).ConfigureAwait(false);
            _sticky = link.Id;
            return "Default instance is now " + _sticky + ".";
        }

        public void Dispose()
        {
            List<HostLink> links;
            lock (_links)
            {
                links = _links.Values.ToList();
                _links.Clear();
            }

            foreach (var link in links) link.Dispose();
        }
    }
}
