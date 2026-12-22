using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Longhouse.Core;

namespace Longhouse.Butter;

/// <summary>High-level co-op connection state suitable for UI/MCM display.</summary>
public enum CoopConnectionState
{
    Solo = 0,
    Hosting = 1,
    Connecting = 2,
    ConnectedToHost = 3
}

/// <summary>Host discovered via LAN UDP broadcast beacon.</summary>
public sealed record DiscoveredCoopHost(string Address, int TcpPort, string HostName, DateTimeOffset SeenUtc);

/// <summary>
/// Generic length-prefixed TCP transport for co-op host/guest synchronization between
/// game instances running Longhouse. One instance per process acts either as a listening
/// host (accepting guests) or as a connected guest of a single host; mods define their
/// own application protocol on top of the raw <see cref="byte"/> payloads.
/// </summary>
public interface ICoopTransportService : IDisposable
{
    /// <summary>Current high-level connection state.</summary>
    CoopConnectionState State { get; }

    /// <summary>True while this instance is listening for incoming guest connections.</summary>
    bool IsListening { get; }

    /// <summary>True while this instance is connected to a host as a guest.</summary>
    bool IsConnectedToHost { get; }

    /// <summary>Number of guest peers currently connected to this host.</summary>
    int ConnectedPeerCount { get; }

    /// <summary>Local TCP port bound by <see cref="StartListening"/> (0 when not listening).</summary>
    int LocalPort { get; }

    /// <summary>Raised on the host when a guest connects. Argument is the peer id.</summary>
    event Action<int>? PeerConnected;

    /// <summary>Raised on the host when a guest disconnects. Argument is the peer id.</summary>
    event Action<int>? PeerDisconnected;

    /// <summary>Raised on a guest when the connection to the host is established.</summary>
    event Action? ConnectedToHost;

    /// <summary>Raised on a guest when the host connection is lost. Argument is the reason.</summary>
    event Action<string>? HostDisconnected;

    /// <summary>
    /// Raised when a message arrives. On the host the argument is the sender peer id;
    /// on a guest it is always <c>0</c> (the host). Handlers run on socket threads.
    /// </summary>
    event Action<int, byte[]>? MessageReceived;

    /// <summary>
    /// Starts listening for guest connections on the given port (0 = OS-assigned ephemeral port).
    /// Returns false when the port is already in use or listening failed.
    /// </summary>
    bool StartListening(int port);

    /// <summary>Stops listening and drops all connected guests.</summary>
    void StopListening();

    /// <summary>Connects to a host as a guest. Returns false on failure/timeout.</summary>
    Task<bool> ConnectToHostAsync(string host, int port, CancellationToken cancellationToken = default);

    /// <summary>Disconnects from the host (guest side).</summary>
    void DisconnectFromHost();

    /// <summary>Sends a payload to the connected host (guest side).</summary>
    bool SendToHost(byte[] payload);

    /// <summary>Sends a payload to a specific guest peer (host side).</summary>
    bool SendToPeer(int peerId, byte[] payload);

    /// <summary>Sends a payload to all guest peers except <paramref name="excludePeerId"/> (-1 = none).</summary>
    bool Broadcast(byte[] payload, int excludePeerId = -1);

    /// <summary>Starts periodic UDP broadcast beacons on LAN so guests can auto-discover this host.</summary>
    bool StartLanBeacon(int discoveryPort = CoopTransportService.DefaultDiscoveryPort, string? hostName = null);

    /// <summary>Stops the LAN UDP discovery beacon.</summary>
    void StopLanBeacon();

    /// <summary>Listens for LAN host beacons for the given timeout and returns unique discovered hosts.</summary>
    Task<IReadOnlyList<DiscoveredCoopHost>> DiscoverHostsAsync(
        int discoveryPort = CoopTransportService.DefaultDiscoveryPort,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="ICoopTransportService"/> implementation over raw TCP streams.
/// Framing: little-endian <see cref="int"/> payload length followed by the payload bytes.
/// Events are raised on background socket threads; consumers that touch game objects
/// must marshal through <see cref="IGameThreadDispatcher"/>.
/// </summary>
public sealed class CoopTransportService : ICoopTransportService
{
    public const int DefaultDiscoveryPort = 47891;
    public const int MaxPayloadBytes = 8 * 1024 * 1024;
    public const int MaxPreHandshakePayloadBytes = 256 * 1024;
    private const int PerPeerSendQueueCapacity = 128;
    private const int PeerWriteTimeoutMs = 5000;
    private const string BeaconMagic = "LONGHOUSE_COOP_BEACON_V1";

    private readonly ILogger? _logger;
    private readonly object _stateLock = new();
    private readonly ConcurrentDictionary<int, PeerConnection> _peers = new();
    private int _nextPeerId;
    private TcpListener? _listener;
    private TcpClient? _hostConnection;
    private PeerConnection? _hostPeer;
    private CancellationTokenSource? _stopCts;
    private CancellationTokenSource? _beaconCts;
    private int _localPort;
    private volatile bool _connecting;
    private volatile bool _disposed;

    public CoopTransportService(ILogger? logger = null)
    {
        _logger = logger;
    }

    public CoopConnectionState State
    {
        get
        {
            if (IsListening) return CoopConnectionState.Hosting;
            if (IsConnectedToHost) return CoopConnectionState.ConnectedToHost;
            if (_connecting) return CoopConnectionState.Connecting;
            return CoopConnectionState.Solo;
        }
    }

    public event Action<int>? PeerConnected;
    public event Action<int>? PeerDisconnected;
    public event Action? ConnectedToHost;
    public event Action<string>? HostDisconnected;
    public event Action<int, byte[]>? MessageReceived;

    public bool IsListening
    {
        get
        {
            lock (_stateLock)
            {
                return _listener != null;
            }
        }
    }

    public bool IsConnectedToHost => _hostPeer is { IsAlive: true };

    public int ConnectedPeerCount => _peers.Count;

    public int LocalPort
    {
        get
        {
            lock (_stateLock)
            {
                return _localPort;
            }
        }
    }

    public bool StartListening(int port)
    {
        if (_disposed)
        {
            return false;
        }

        lock (_stateLock)
        {
            if (_listener != null)
            {
                return true;
            }

            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                _listener = listener;
                _localPort = ((IPEndPoint)listener.LocalEndpoint).Port;
                _stopCts ??= new CancellationTokenSource();
                CancellationToken ct = _stopCts.Token;
                _ = Task.Run(() => AcceptLoopAsync(listener, ct));
                _logger?.Info($"[CoopTransport] Listening for guests on port {_localPort}.");
                return true;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                _logger?.Warn($"[CoopTransport] Failed to listen on port {port}: {ex.Message}");
                _listener = null;
                _localPort = 0;
                return false;
            }
        }
    }

    public void StopListening()
    {
        TcpListener? listener;
        lock (_stateLock)
        {
            listener = _listener;
            _listener = null;
            _localPort = 0;
        }

        try
        {
            listener?.Stop();
        }
        catch (Exception)
        {
            // Best-effort shutdown.
        }

        foreach (var peer in _peers.Values)
        {
            peer.Close();
        }

        StopLanBeacon();
        _peers.Clear();
    }

    public async Task<bool> ConnectToHostAsync(string host, int port, CancellationToken cancellationToken = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(host) || port <= 0)
        {
            return false;
        }

        DisconnectFromHost();
        _connecting = true;
        var client = new TcpClient();
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            await client.ConnectAsync(host, port, timeoutCts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException or ObjectDisposedException)
        {
            _connecting = false;
            _logger?.Warn($"[CoopTransport] Failed to connect to host {host}:{port}: {ex.Message}");
            client.Dispose();
            return false;
        }

        var peer = new PeerConnection(0, client, _logger);
        lock (_stateLock)
        {
            _hostConnection = client;
            _hostPeer = peer;
            _stopCts ??= new CancellationTokenSource();
        }

        _connecting = false;

        _ = Task.Run(() => ReadLoopAsync(peer, isHostSide: false));
        _logger?.Info($"[CoopTransport] Connected to host {host}:{port}.");
        ConnectedToHost?.Invoke();
        return true;
    }

    public void DisconnectFromHost()
    {
        PeerConnection? peer;
        TcpClient? client;
        lock (_stateLock)
        {
            peer = _hostPeer;
            client = _hostConnection;
            _hostPeer = null;
            _hostConnection = null;
        }

        peer?.Close();
        client?.Dispose();
    }

    public bool SendToHost(byte[] payload)
        => _hostPeer?.TrySend(payload) ?? false;

    public bool SendToPeer(int peerId, byte[] payload)
        => _peers.TryGetValue(peerId, out var peer) && peer.TrySend(payload);

    public bool Broadcast(byte[] payload, int excludePeerId = -1)
    {
        bool any = false;
        foreach (var (peerId, peer) in _peers)
        {
            if (peerId == excludePeerId)
            {
                continue;
            }

            any |= peer.TrySend(payload);
        }

        return any;
    }

    public bool StartLanBeacon(int discoveryPort = DefaultDiscoveryPort, string? hostName = null)
    {
        if (_disposed || !IsListening || discoveryPort <= 0)
        {
            return false;
        }

        StopLanBeacon();
        CancellationTokenSource cts;
        int tcpPort;
        lock (_stateLock)
        {
            tcpPort = _localPort;
            cts = new CancellationTokenSource();
            _beaconCts = cts;
        }

        string safeName = string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName.Trim();
        byte[] payload = System.Text.Encoding.UTF8.GetBytes($"{BeaconMagic}|{tcpPort}|{safeName}");

        _ = Task.Run(async () =>
        {
            try
            {
                using var udp = new UdpClient { EnableBroadcast = true };
                var endpoint = new IPEndPoint(IPAddress.Broadcast, discoveryPort);
                while (!cts.IsCancellationRequested && !_disposed && IsListening)
                {
                    try
                    {
                        await udp.SendAsync(payload, payload.Length, endpoint).ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        // Ignore transient broadcast failures (e.g., no active network interface).
                    }

                    await Task.Delay(1500, cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown.
            }
            catch (Exception ex)
            {
                _logger?.Warn($"[CoopTransport] LAN beacon stopped: {ex.Message}");
            }
        });

        _logger?.Info($"[CoopTransport] LAN discovery beacon started on UDP :{discoveryPort} (TCP :{tcpPort}).");
        return true;
    }

    public void StopLanBeacon()
    {
        CancellationTokenSource? cts;
        lock (_stateLock)
        {
            cts = _beaconCts;
            _beaconCts = null;
        }

        if (cts != null)
        {
            try
            {
                cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
            cts.Dispose();
        }
    }

    public async Task<IReadOnlyList<DiscoveredCoopHost>> DiscoverHostsAsync(
        int discoveryPort = DefaultDiscoveryPort,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(3);
        var discovered = new Dictionary<string, DiscoveredCoopHost>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));

            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(effectiveTimeout);

            while (!cts.IsCancellationRequested)
            {
                UdpReceiveResult packet;
                try
                {
                    packet = await udp.ReceiveAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                string text = System.Text.Encoding.UTF8.GetString(packet.Buffer);
                string[] parts = text.Split('|', 3);
                if (parts.Length < 2 || !string.Equals(parts[0], BeaconMagic, StringComparison.Ordinal))
                {
                    continue;
                }

                if (!int.TryParse(parts[1], out int tcpPort) || tcpPort <= 0 || tcpPort > 65535)
                {
                    continue;
                }

                string address = packet.RemoteEndPoint.Address.ToString();
                string name = parts.Length >= 3 && !string.IsNullOrWhiteSpace(parts[2]) ? parts[2].Trim() : address;
                string key = $"{address}:{tcpPort}";
                discovered[key] = new DiscoveredCoopHost(address, tcpPort, name, DateTimeOffset.UtcNow);
            }
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            _logger?.Warn($"[CoopTransport] LAN discovery failed on UDP :{discoveryPort}: {ex.Message}");
        }

        return discovered.Values.ToList();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancellationTokenSource? stopCts;
        lock (_stateLock)
        {
            stopCts = _stopCts;
            _stopCts = null;
        }

        if (stopCts != null)
        {
            try
            {
                stopCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        StopLanBeacon();
        StopListening();
        DisconnectFromHost();

        if (stopCts != null)
        {
            try
            {
                stopCts.Dispose();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_disposed)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                break;
            }

            int peerId = Interlocked.Increment(ref _nextPeerId);
            var peer = new PeerConnection(peerId, client, _logger);
            _peers[peerId] = peer;
            _logger?.Info($"[CoopTransport] Guest #{peerId} connected from {client.Client.RemoteEndPoint}.");
            PeerConnected?.Invoke(peerId);
            _ = Task.Run(() => ReadLoopAsync(peer, isHostSide: true));
        }
    }

    private async Task ReadLoopAsync(PeerConnection peer, bool isHostSide)
    {
        string disconnectReason = "connection closed";
        try
        {
            NetworkStream stream = peer.Stream;
            var header = new byte[4];
            while (!_disposed && !peer.CloseToken.IsCancellationRequested)
            {
                int read = await ReadExactAsync(stream, header, 0, 4, peer.CloseToken).ConfigureAwait(false);
                if (read < 4)
                {
                    break;
                }

                int length = BitConverter.ToInt32(header, 0);
                int maxAllowed = peer.IsHandshakeComplete ? MaxPayloadBytes : MaxPreHandshakePayloadBytes;
                if (length < 0 || length > maxAllowed)
                {
                    disconnectReason = $"invalid payload length {length} (max {maxAllowed})";
                    break;
                }

                var payload = new byte[length];
                read = await ReadExactAsync(stream, payload, 0, length, peer.CloseToken).ConfigureAwait(false);
                if (read < length)
                {
                    break;
                }

                peer.MarkHandshakeComplete();
                MessageReceived?.Invoke(peer.Id, payload);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            disconnectReason = ex.Message;
        }
        finally
        {
            peer.Close();
            if (isHostSide)
            {
                _peers.TryRemove(peer.Id, out _);
                _logger?.Info($"[CoopTransport] Guest #{peer.Id} disconnected ({disconnectReason}).");
                PeerDisconnected?.Invoke(peer.Id);
            }
            else
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_hostPeer, peer))
                    {
                        _hostPeer = null;
                        _hostConnection = null;
                    }
                }

                _logger?.Info($"[CoopTransport] Host connection lost ({disconnectReason}).");
                HostDisconnected?.Invoke(disconnectReason);
            }
        }
    }

    private static async Task<int> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count, CancellationToken ct)
    {
        int total = 0;
        while (total < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset + total, count - total), ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private sealed class PeerConnection
    {
        private readonly Channel<byte[]> _sendQueue;
        private readonly CancellationTokenSource _closeCts = new();
        private readonly ILogger? _logger;
        private volatile bool _handshakeComplete;
        private int _closed;

        public PeerConnection(int id, TcpClient client, ILogger? logger)
        {
            Id = id;
            Client = client;
            Client.SendTimeout = PeerWriteTimeoutMs;
            Stream = client.GetStream();
            Stream.WriteTimeout = PeerWriteTimeoutMs;
            _logger = logger;
            _sendQueue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(PerPeerSendQueueCapacity)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.Wait
            });
            _ = Task.Run(WriteLoopAsync);
        }

        public int Id { get; }

        public TcpClient Client { get; }

        public NetworkStream Stream { get; }

        public bool IsAlive => Volatile.Read(ref _closed) == 0 && Client.Connected;

        public bool IsHandshakeComplete => _handshakeComplete;

        public CancellationToken CloseToken => _closeCts.Token;

        public void MarkHandshakeComplete() => _handshakeComplete = true;

        public bool TrySend(byte[] payload)
        {
            ArgumentNullException.ThrowIfNull(payload);
            if (Volatile.Read(ref _closed) != 0)
            {
                return false;
            }

            if (payload.Length > MaxPayloadBytes)
            {
                _logger?.Warn($"[CoopTransport] Refusing oversized payload ({payload.Length} bytes, max {MaxPayloadBytes}) for peer #{Id}.");
                return false;
            }

            if (!_sendQueue.Writer.TryWrite(payload))
            {
                _logger?.Warn($"[CoopTransport] Send queue full for peer #{Id}; dropping frame to avoid blocking.");
                return false;
            }

            return true;
        }

        private async Task WriteLoopAsync()
        {
            var header = new byte[4];
            var ct = _closeCts.Token;
            try
            {
                await foreach (byte[] payload in _sendQueue.Reader.ReadAllAsync(ct).ConfigureAwait(false))
                {
                    BitConverter.TryWriteBytes(header, payload.Length);
                    using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    writeCts.CancelAfter(PeerWriteTimeoutMs);
                    await Stream.WriteAsync(header, writeCts.Token).ConfigureAwait(false);
                    if (payload.Length > 0)
                    {
                        await Stream.WriteAsync(payload, writeCts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
            {
                _logger?.Warn($"[CoopTransport] Async send to peer #{Id} failed: {ex.Message}");
                Close();
            }
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            _sendQueue.Writer.TryComplete();
            try
            {
                _closeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }

            try
            {
                Client.Dispose();
            }
            catch (Exception)
            {
                // Best-effort shutdown.
            }
        }
    }
}
