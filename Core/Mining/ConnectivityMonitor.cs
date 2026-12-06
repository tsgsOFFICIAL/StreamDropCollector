using System.Net.NetworkInformation;
using System.Net.Sockets;
using Core.Logging;

namespace Core.Mining
{
    /// <summary>
    /// Watches whether the machine can reach Kick/Twitch and raises <see cref="ConnectionLost"/> and
    /// <see cref="ConnectionRestored"/> when that changes. Shared by every account.
    /// </summary>
    /// <remarks>
    /// The OS availability event is only a hint (wifi can drop while an adapter still reports "up", and the other way
    /// around), so every change triggers an actual TCP probe, and a slow poll catches the cases with no event.
    /// </remarks>
    public sealed class ConnectivityMonitor : IDisposable
    {
        private static readonly Lazy<ConnectivityMonitor> _instance = new(() => new ConnectivityMonitor());

        /// <summary>Gets the process-wide monitor, starting it on first use.</summary>
        public static ConnectivityMonitor Instance => _instance.Value;

        private static readonly (string Host, int Port)[] ProbeTargets =
        [
            ("kick.com", 443),
            ("www.twitch.tv", 443),
            ("one.one.one.one", 443)
        ];

        private const int PollIntervalMs = 5000;
        private const int ProbeTimeoutMs = 3000;
        private const int FailuresBeforeLost = 2;

        private readonly System.Threading.Timer _timer;
        private readonly SemaphoreSlim _probeLock = new(1, 1);
        private volatile bool _isOnline = true;
        private int _consecutiveFailures;

        /// <summary>Raised (on a thread-pool thread) once the connection has been confirmed down.</summary>
        public event Action? ConnectionLost;

        /// <summary>Raised (on a thread-pool thread) once the connection is reachable again after a loss.</summary>
        public event Action? ConnectionRestored;

        /// <summary>Gets whether the connection was last seen as reachable.</summary>
        public bool IsOnline => _isOnline;

        private ConnectivityMonitor()
        {
            NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
            _timer = new System.Threading.Timer(_ => _ = CheckAsync(), null, PollIntervalMs, PollIntervalMs);
        }

        private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e) => _ = CheckAsync();

        private void OnNetworkAddressChanged(object? sender, EventArgs e) => _ = CheckAsync();

        private async Task CheckAsync()
        {
            // A probe already running covers this trigger; overlapping probes would only double-count failures.
            if (!await _probeLock.WaitAsync(0).ConfigureAwait(false))
                return;

            try
            {
                bool reachable = await ProbeAsync().ConfigureAwait(false);

                if (reachable)
                {
                    _consecutiveFailures = 0;
                    if (!_isOnline)
                    {
                        _isOnline = true;
                        AppLogger.Info("Connectivity", "Connection restored.");
                        Raise(ConnectionRestored);
                    }
                    return;
                }

                _consecutiveFailures++;
                if (_isOnline && _consecutiveFailures >= FailuresBeforeLost)
                {
                    _isOnline = false;
                    AppLogger.Warn("Connectivity", "Connection lost.");
                    Raise(ConnectionLost);
                }
            }
            catch (Exception ex)
            {
                AppLogger.Error("Connectivity", "Connectivity check failed.", ex);
            }
            finally
            {
                _probeLock.Release();
            }
        }

        private static void Raise(Action? handlers)
        {
            if (handlers == null)
                return;

            foreach (Action handler in handlers.GetInvocationList().Cast<Action>())
            {
                try
                {
                    handler();
                }
                catch (Exception ex)
                {
                    AppLogger.Error("Connectivity", "Connectivity handler threw.", ex);
                }
            }
        }

        /// <summary>Returns true when a TCP connection to any probe target succeeds.</summary>
        private static async Task<bool> ProbeAsync()
        {
            Task<bool>[] probes = [.. ProbeTargets.Select(t => CanConnectAsync(t.Host, t.Port))];

            while (probes.Length > 0)
            {
                Task<bool> done = await Task.WhenAny(probes).ConfigureAwait(false);
                if (await done.ConfigureAwait(false))
                    return true;

                probes = [.. probes.Where(p => p != done)];
            }

            return false;
        }

        private static async Task<bool> CanConnectAsync(string host, int port)
        {
            try
            {
                using CancellationTokenSource cts = new(ProbeTimeoutMs);
                using TcpClient client = new();
                await client.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
            _timer.Dispose();
        }
    }
}
