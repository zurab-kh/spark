using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace Strela.Engine.Torrents;

/// <summary>
/// The computer's own network connection (Ethernet or Wi-Fi with a router behind it), used to send torrent traffic
/// past a VPN — «Торренты мимо VPN». A VPN takes the default route; a socket bound to the address of the real
/// network card leaves through that card instead (Windows sends by the source address; macOS needs IP_BOUND_IF).
/// qBittorrent gets the same effect by listening and connecting on every interface separately.
/// The price: peers and trackers see the real IP, not the VPN's.
/// </summary>
internal sealed record DirectRoute(IPAddress Address, int InterfaceIndex, string InterfaceName)
{
    private const int IpProtoIp = 0;
    private const int MacIpBoundIf = 25;   // <netinet/in.h> IP_BOUND_IF
    private const int WindowsSioUdpConnReset = -1744830452;

    private static readonly Regex VpnName = new(
        "vpn|wireguard|wintun|tap-|tap |tun\\b|utun|tunnel|openvpn|tailscale|zerotier|hamachi|nordlynx|proton|outline|amnezia|ppp|ipsec",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A network interface as <see cref="Pick"/> sees it; separate from the OS for tests.</summary>
    internal sealed record Candidate(
        string Name, string Description, NetworkInterfaceType Type, IPAddress Address, int Index, bool HasGateway);

    /// <summary>The real network connection right now, or null (none is up, or only VPN adapters have a gateway).</summary>
    public static DirectRoute? Find() => Pick(Candidates());

    /// <summary>
    /// An interface that is up, has an IPv4 gateway (a VPN tunnel has none: it takes 0.0.0.0/1 + 128.0.0.0/1) and
    /// is not named like a VPN adapter; wired before wireless before the rest.
    /// </summary>
    internal static DirectRoute? Pick(IEnumerable<Candidate> candidates) => candidates
        .Where(c => c.HasGateway
                    && c.Type is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                    && !VpnName.IsMatch(c.Name) && !VpnName.IsMatch(c.Description)
                    && c.Address.AddressFamily == AddressFamily.InterNetwork
                    && !IPAddress.IsLoopback(c.Address) && !IsLinkLocal(c.Address))
        .OrderBy(c => c.Type switch
        {
            NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.Ethernet3Megabit => 0,
            NetworkInterfaceType.Wireless80211 => 1,
            _ => 2,
        })
        .Select(c => new DirectRoute(c.Address, c.Index, c.Name))
        .FirstOrDefault();

    private static bool IsLinkLocal(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    private static IEnumerable<Candidate> Candidates()
    {
        NetworkInterface[] all;
        try
        {
            all = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }
        foreach (var ni in all)
        {
            if (ni.OperationalStatus != OperationalStatus.Up)
                continue;
            IPInterfaceProperties props;
            int index;
            try
            {
                props = ni.GetIPProperties();
                index = props.GetIPv4Properties()?.Index ?? -1;
            }
            catch (NetworkInformationException)
            {
                continue;
            }
            catch (PlatformNotSupportedException)
            {
                continue;
            }
            var gateway = props.GatewayAddresses.Any(g =>
                g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var u in props.UnicastAddresses)
            {
                if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                    yield return new Candidate(ni.Name, ni.Description, ni.NetworkInterfaceType, u.Address, index, gateway);
            }
        }
    }

    /// <summary>Ties an IPv4 socket to this connection: bound to its address (port <paramref name="port"/>).</summary>
    public void Bind(Socket socket, int port = 0)
    {
        if (OperatingSystem.IsMacOS() && InterfaceIndex > 0)
            socket.SetRawSocketOption(IpProtoIp, MacIpBoundIf, BitConverter.GetBytes(InterfaceIndex));
        socket.Bind(new IPEndPoint(Address, port));
    }

    /// <summary>A UDP socket on this connection; on Windows an ICMP «port unreachable» does not break its receive.</summary>
    public Socket Udp(int port = 0)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            if (OperatingSystem.IsWindows())
                socket.IOControl(WindowsSioUdpConnReset, [0, 0, 0, 0], null);
            Bind(socket, port);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <summary>A TCP socket on this connection, not yet connected.</summary>
    public Socket Tcp()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            Bind(socket);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public override string ToString() => $"{InterfaceName} ({Address})";
}
