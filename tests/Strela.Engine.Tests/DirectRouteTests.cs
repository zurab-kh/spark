using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using MonoTorrent;
using MonoTorrent.Trackers;
using Strela.Engine.Torrents;

namespace Strela.Engine.Tests;

/// <summary>«Торренты мимо VPN»: which network card is picked, and the UDP tracker that sends through it.</summary>
public sealed class DirectRouteTests
{
    private static DirectRoute.Candidate C(string name, string description, NetworkInterfaceType type, string ip, bool gateway, int index = 7) =>
        new(name, description, type, IPAddress.Parse(ip), index, gateway);

    [Fact]
    public void Pick_TheCardWithARouter_NotTheVpnTunnel()
    {
        // What the user's machine had: Red Shield VPN as WireGuard (0.0.0.0/1 + 128.0.0.0/1, no gateway) and Ethernet.
        var route = DirectRoute.Pick([
            C("redlinkeq6fk2mo", "WireGuard Tunnel", NetworkInterfaceType.Unknown, "10.133.107.51", gateway: false, index: 44),
            C("Ethernet 2", "Realtek PCIe 5GbE Family Controller", NetworkInterfaceType.Ethernet, "192.168.1.4", gateway: true, index: 13),
        ]);

        Assert.Equal(new DirectRoute(IPAddress.Parse("192.168.1.4"), 13, "Ethernet 2"), route);
    }

    [Fact]
    public void Pick_SkipsVpnAdaptersEvenWithAGateway_AndPrefersWiredToWireless()
    {
        var route = DirectRoute.Pick([
            C("OpenVPN TAP", "TAP-Windows Adapter V9", NetworkInterfaceType.Ethernet, "10.8.0.2", gateway: true),
            C("Wi-Fi", "Intel Wi-Fi 6E AX211", NetworkInterfaceType.Wireless80211, "192.168.0.20", gateway: true, index: 5),
            C("Ethernet", "Intel I225-V", NetworkInterfaceType.Ethernet, "192.168.0.21", gateway: true, index: 9),
            C("Loopback", "Loopback", NetworkInterfaceType.Loopback, "127.0.0.1", gateway: true),
        ]);

        Assert.Equal(IPAddress.Parse("192.168.0.21"), route?.Address);
    }

    [Fact]
    public void Pick_None_WhenOnlyTheVpnOrNoRouterIsThere()
    {
        Assert.Null(DirectRoute.Pick([
            C("Wintun", "WireGuard Tunnel", NetworkInterfaceType.Unknown, "10.0.0.2", gateway: true),
            C("Ethernet", "Realtek", NetworkInterfaceType.Ethernet, "169.254.10.10", gateway: true),   // no DHCP answer
            C("vEthernet (Default Switch)", "Hyper-V Virtual Ethernet Adapter", NetworkInterfaceType.Ethernet, "172.20.0.1", gateway: false),
        ]));
    }

    [Fact]
    public async Task UdpTracker_AnnouncesThroughTheRoute_AndReturnsPeers()
    {
        using var tracker = new FakeUdpTracker();
        var connection = new DirectUdpTrackerConnection(tracker.Uri, Loopback());
        var hash = InfoHash.FromMemory(TestData.Random(20, 3));

        var response = await connection.AnnounceAsync(Request(hash), CancellationToken.None);

        Assert.Equal(TrackerState.Ok, response.State);
        Assert.Equal(["ipv4://1.2.3.4:6881/", "ipv4://5.6.7.8:51413/"],
                     response.Peers[hash].Select(p => p.ConnectionUri.ToString()).ToArray());
        Assert.Equal(TimeSpan.FromSeconds(1800), response.UpdateInterval);
        Assert.Equal(new ScrapeInfo(12, 0, 3), response.ScrapeInfo[hash]);
        Assert.Equal(hash.Span.ToArray(), tracker.AnnouncedHash);
        Assert.Equal(51413, tracker.AnnouncedPort);
        Assert.Equal(2, tracker.AnnouncedEvent);   // started
        Assert.Equal(IPAddress.Loopback, tracker.From?.Address);
    }

    [Fact]
    public async Task UdpTracker_Refusal_IsAFailureMessage()
    {
        using var tracker = new FakeUdpTracker { Refuse = "torrent not registered" };
        var connection = new DirectUdpTrackerConnection(tracker.Uri, Loopback());

        var response = await connection.AnnounceAsync(Request(InfoHash.FromMemory(TestData.Random(20, 4))), CancellationToken.None);

        Assert.Equal(TrackerState.InvalidResponse, response.State);
        Assert.Equal("torrent not registered", response.FailureMessage);
    }

    [Fact]
    public async Task UdpTracker_Silent_IsOffline()
    {
        using var silent = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        silent.Bind(new IPEndPoint(IPAddress.Loopback, 0));   // takes the packets, never answers
        var uri = new Uri($"udp://127.0.0.1:{((IPEndPoint)silent.LocalEndPoint!).Port}/announce");
        var old = DirectUdpTrackerConnection.AttemptTimeout;
        DirectUdpTrackerConnection.AttemptTimeout = TimeSpan.FromMilliseconds(100);
        try
        {
            var response = await new DirectUdpTrackerConnection(uri, Loopback())
                .AnnounceAsync(Request(InfoHash.FromMemory(TestData.Random(20, 5))), CancellationToken.None);
            Assert.Equal(TrackerState.Offline, response.State);
        }
        finally
        {
            DirectUdpTrackerConnection.AttemptTimeout = old;
        }
    }

    internal static DirectRoute Loopback() =>
        new(IPAddress.Loopback, NetworkInterface.LoopbackInterfaceIndex, "loopback");

    private static AnnounceRequest Request(InfoHash hash) =>
        new AnnounceRequest(InfoHashes.FromV1(hash))
            .WithPeerId(TestData.Random(20, 9))
            .WithBytesLeft(1000)
            .WithClientEvent(TorrentEvent.Started)
            .WithReportedEndPointFunc(_ => ("", 51413));

    /// <summary>BEP 15 on 127.0.0.1: connect, then an announce answered with two peers (or an error).</summary>
    private sealed class FakeUdpTracker : IDisposable
    {
        private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        private readonly CancellationTokenSource _stop = new();

        public FakeUdpTracker()
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            Uri = new Uri($"udp://localhost:{((IPEndPoint)_socket.LocalEndPoint!).Port}/announce");
            _ = ServeAsync();
        }

        public Uri Uri { get; }
        public string? Refuse { get; init; }
        public byte[]? AnnouncedHash { get; private set; }
        public int AnnouncedPort { get; private set; }
        public int AnnouncedEvent { get; private set; }
        public IPEndPoint? From { get; private set; }

        private async Task ServeAsync()
        {
            var buffer = new byte[2048];
            const long connectionId = 0x1122334455667788;
            while (!_stop.IsCancellationRequested)
            {
                SocketReceiveFromResult r;
                try
                {
                    r = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), _stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException)
                {
                    return;
                }
                var action = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(8));
                var transaction = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(12));
                byte[] reply;
                if (action == 0 && r.ReceivedBytes == 16 && BinaryPrimitives.ReadInt64BigEndian(buffer) == 0x41727101980)
                {
                    reply = new byte[16];
                    BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(4), transaction);
                    BinaryPrimitives.WriteInt64BigEndian(reply.AsSpan(8), connectionId);
                }
                else if (action == 1 && r.ReceivedBytes == 98 && BinaryPrimitives.ReadInt64BigEndian(buffer) == connectionId)
                {
                    From = (IPEndPoint)r.RemoteEndPoint;
                    AnnouncedHash = buffer.AsSpan(16, 20).ToArray();
                    AnnouncedEvent = BinaryPrimitives.ReadInt32BigEndian(buffer.AsSpan(80));
                    AnnouncedPort = BinaryPrimitives.ReadUInt16BigEndian(buffer.AsSpan(96));
                    if (Refuse is { } message)
                    {
                        var text = System.Text.Encoding.UTF8.GetBytes(message);
                        reply = new byte[8 + text.Length];
                        BinaryPrimitives.WriteInt32BigEndian(reply, 3);
                        BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(4), transaction);
                        text.CopyTo(reply, 8);
                    }
                    else
                    {
                        reply = new byte[20 + 12];
                        BinaryPrimitives.WriteInt32BigEndian(reply, 1);
                        BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(4), transaction);
                        BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(8), 1800);   // interval
                        BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(12), 3);     // leechers
                        BinaryPrimitives.WriteInt32BigEndian(reply.AsSpan(16), 12);    // seeders
                        byte[] peers = [1, 2, 3, 4, 0x1A, 0xE1, 5, 6, 7, 8, 0xC8, 0xD5];   // :6881, :51413
                        peers.CopyTo(reply, 20);
                    }
                }
                else
                {
                    continue;
                }
                await _socket.SendToAsync(reply, SocketFlags.None, r.RemoteEndPoint);
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _socket.Dispose();
            _stop.Dispose();
        }
    }
}
