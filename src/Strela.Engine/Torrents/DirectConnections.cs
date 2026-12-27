using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Connections;
using MonoTorrent.Connections.Dht;
using MonoTorrent.Connections.Tracker;
using MonoTorrent.Trackers;
using ReusableTasks;

namespace Strela.Engine.Torrents;

/// <summary>
/// MonoTorrent factories whose every socket goes through <see cref="DirectRoute"/>: peers, DHT, HTTP and UDP
/// trackers, web seeds. IPv6 is left alone (the route is IPv4; the engine then listens on IPv4 only).
/// </summary>
internal static class DirectConnections
{
    public static Factories Factories(DirectRoute route) => MonoTorrent.Factories.Default
        .WithSocketConnectorCreator(() => new DirectSocketConnector(route))
        .WithDhtListenerCreator(endPoint => new DirectDhtListener(route, endPoint.Port))
        .WithHttpClientCreator(family => HttpClient(route, family))
        .WithTrackerCreator("udp", uri => new Tracker(new DirectUdpTrackerConnection(uri, route)));

    private static HttpClient HttpClient(DirectRoute route, AddressFamily family)
    {
        var reference = MonoTorrent.Factories.Default.CreateHttpClient(family);
        if (family != AddressFamily.InterNetwork)
            return reference;
        var handler = new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectCallback = async (context, ct) =>
            {
                var socket = route.Tcp();
                try
                {
                    await socket.ConnectAsync(context.DnsEndPoint, ct).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch
                {
                    socket.Dispose();
                    throw;
                }
            },
        };
        var client = new HttpClient(handler) { Timeout = reference.Timeout };
        foreach (var ua in reference.DefaultRequestHeaders.UserAgent)
            client.DefaultRequestHeaders.UserAgent.Add(ua);
        reference.Dispose();
        return client;
    }
}

/// <summary>Outgoing peer connections from the address of the real network card.</summary>
internal sealed class DirectSocketConnector(DirectRoute route) : ISocketConnector
{
    public async ReusableTask<Socket> ConnectAsync(Uri uri, CancellationToken token)
    {
        var endPoint = new IPEndPoint(IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port);
        var socket = endPoint.AddressFamily == AddressFamily.InterNetwork
            ? route.Tcp()
            : new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endPoint, token).ConfigureAwait(false);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}

/// <summary>The DHT socket on the real network card (MonoTorrent's own listener cannot be tied to an interface).</summary>
internal sealed class DirectDhtListener(DirectRoute route, int port) : IDhtListener
{
    private Socket? _socket;
    private CancellationTokenSource? _stop;

    public event Action<ReadOnlyMemory<byte>, IPEndPoint>? MessageReceived;
    public event EventHandler<EventArgs>? StatusChanged;

    public IPEndPoint? LocalEndPoint { get; private set; }
    public ListenerStatus Status { get; private set; } = ListenerStatus.NotListening;

    public void Start()
    {
        if (Status == ListenerStatus.Listening)
            return;
        try
        {
            _socket = route.Udp(port);
        }
        catch (SocketException)
        {
            SetStatus(ListenerStatus.PortNotFree);
            return;
        }
        LocalEndPoint = (IPEndPoint?)_socket.LocalEndPoint;
        _stop = new CancellationTokenSource();
        SetStatus(ListenerStatus.Listening);
        _ = ReceiveAsync(_socket, _stop.Token);
    }

    public void Stop()
    {
        _stop?.Cancel();
        _socket?.Dispose();
        _socket = null;
        _stop?.Dispose();
        _stop = null;
        SetStatus(ListenerStatus.NotListening);
    }

    public Task SendAsync(ReadOnlyMemory<byte> buffer, IPEndPoint endpoint)
    {
        if (_socket is not { } socket)
            return Task.CompletedTask;
        return SendCoreAsync(socket, buffer, endpoint);
    }

    private static async Task SendCoreAsync(Socket socket, ReadOnlyMemory<byte> buffer, IPEndPoint endpoint)
    {
        try
        {
            await socket.SendToAsync(buffer, SocketFlags.None, endpoint).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
        {
            // a dead node or a stopped listener: the DHT engine times the query out on its own
        }
    }

    private async Task ReceiveAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new byte[65536];
        EndPoint any = new IPEndPoint(IPAddress.Any, 0);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var r = await socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                MessageReceived?.Invoke(buffer.AsSpan(0, r.ReceivedBytes).ToArray(), (IPEndPoint)r.RemoteEndPoint);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                return;
            }
            catch (SocketException)
            {
                // ICMP from a dead node (macOS); keep listening
            }
        }
    }

    private void SetStatus(ListenerStatus status)
    {
        Status = status;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// A UDP tracker (BEP 15) from the address of the real network card; MonoTorrent's own one opens its socket
/// internally. Announce only: connect, announce, compact IPv4 peers.
/// </summary>
internal sealed class DirectUdpTrackerConnection(Uri uri, DirectRoute route) : ITrackerConnection
{
    private const long ProtocolId = 0x41727101980;
    private const int ActionConnect = 0, ActionAnnounce = 1, ActionError = 3;
    private const int Attempts = 3;
    internal static TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

    public bool CanScrape => false;
    public Uri Uri => uri;

    public async ReusableTask<AnnounceResponse> AnnounceAsync(AnnounceRequest request, CancellationToken token)
    {
        if (request.InfoHashes.V1 is not { } hash)
            return Failed(TrackerState.InvalidResponse, "UDP tracker needs a v1 info hash");
        try
        {
            using var socket = route.Udp();
            var addresses = await Dns.GetHostAddressesAsync(uri.Host, AddressFamily.InterNetwork, token).ConfigureAwait(false);
            if (addresses.Length == 0)
                return Failed(TrackerState.Offline, "no IPv4 address");
            await socket.ConnectAsync(new IPEndPoint(addresses[0], uri.Port), token).ConfigureAwait(false);

            var connect = new byte[16];
            BinaryPrimitives.WriteInt64BigEndian(connect, ProtocolId);
            BinaryPrimitives.WriteInt32BigEndian(connect.AsSpan(8), ActionConnect);
            var reply = await ExchangeAsync(socket, connect, ActionConnect, 8, token).ConfigureAwait(false);
            var connectionId = BinaryPrimitives.ReadInt64BigEndian(reply);

            var announce = new byte[98];
            BinaryPrimitives.WriteInt64BigEndian(announce, connectionId);
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(8), ActionAnnounce);
            hash.Span.CopyTo(announce.AsSpan(16, 20));
            request.PeerId.Span[..Math.Min(20, request.PeerId.Length)].CopyTo(announce.AsSpan(36, 20));
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(56), request.BytesDownloaded);
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(64), Math.Max(0, request.BytesLeft));
            BinaryPrimitives.WriteInt64BigEndian(announce.AsSpan(72), request.BytesUploaded);
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(80), request.ClientEvent switch
            {
                TorrentEvent.Completed => 1,
                TorrentEvent.Started => 2,
                TorrentEvent.Stopped => 3,
                _ => 0,
            });
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(88), request.Key);
            BinaryPrimitives.WriteInt32BigEndian(announce.AsSpan(92), -1);   // as many peers as the tracker gives
            BinaryPrimitives.WriteUInt16BigEndian(announce.AsSpan(96), (ushort)ReportedPort(request));
            reply = await ExchangeAsync(socket, announce, ActionAnnounce, 12, token).ConfigureAwait(false);

            var interval = BinaryPrimitives.ReadInt32BigEndian(reply);
            var leechers = BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(4));
            var seeders = BinaryPrimitives.ReadInt32BigEndian(reply.AsSpan(8));
            var peers = PeerInfo.FromCompact(reply.AsSpan(12, (reply.Length - 12) / 6 * 6), AddressFamily.InterNetwork);
            return new AnnounceResponse(
                TrackerState.Ok,
                new Dictionary<InfoHash, IList<PeerInfo>> { [hash] = peers },
                minUpdateInterval: null,
                updateInterval: TimeSpan.FromSeconds(Math.Clamp(interval, 60, 3600)),
                scrapeInfo: new Dictionary<InfoHash, ScrapeInfo> { [hash] = new ScrapeInfo(seeders, 0, leechers) },
                warningMessage: "",
                failureMessage: "");
        }
        catch (TrackerRefusedException ex)
        {
            return Failed(TrackerState.InvalidResponse, ex.Message);
        }
        catch (Exception ex) when (ex is SocketException or TimeoutException
                                   || (ex is OperationCanceledException && !token.IsCancellationRequested))
        {
            return Failed(TrackerState.Offline, ex.Message);
        }
    }

    public ReusableTask<ScrapeResponse> ScrapeAsync(ScrapeRequest requestParameters, CancellationToken token) =>
        ReusableTask.FromResult(new ScrapeResponse(TrackerState.InvalidResponse, [], "", "scrape not supported"));

    private static int ReportedPort(AnnounceRequest request)
    {
        try
        {
            return Math.Clamp(request.GetReportedAddress("ipv4").Item2, 0, 65535);
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or NullReferenceException)
        {
            return 0;
        }
    }

    /// <summary>Sends, waits for the answer with the same transaction id (resending on timeout); its payload.</summary>
    private static async Task<byte[]> ExchangeAsync(Socket socket, byte[] packet, int action, int minPayload, CancellationToken token)
    {
        var transaction = Random.Shared.Next();
        BinaryPrimitives.WriteInt32BigEndian(packet.AsSpan(12), transaction);
        var buffer = new byte[8192];
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            await socket.SendAsync(packet, SocketFlags.None, token).ConfigureAwait(false);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
            wait.CancelAfter(AttemptTimeout);
            try
            {
                while (true)
                {
                    var n = await socket.ReceiveAsync(buffer, SocketFlags.None, wait.Token).ConfigureAwait(false);
                    if (n < 8 || BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(4)) != transaction)
                        continue;
                    var replyAction = BinaryPrimitives.ReadInt32BigEndian(buffer);
                    if (replyAction == ActionError)
                        throw new TrackerRefusedException(System.Text.Encoding.UTF8.GetString(buffer, 8, n - 8));
                    if (replyAction != action || n - 8 < minPayload)
                        throw new TrackerRefusedException("unexpected UDP tracker answer");
                    return buffer.AsSpan(8, n - 8).ToArray();
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                // no answer in time: send again
            }
        }
        throw new TimeoutException("UDP tracker did not answer");
    }

    private static AnnounceResponse Failed(TrackerState state, string message) =>
        new(state, [], null, null, [], "", message);

    private sealed class TrackerRefusedException(string message) : Exception(message);
}
