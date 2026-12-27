using System.Net;
using Strela.Engine.Video;

namespace Strela.Engine;

public sealed record EngineOptions
{
    public required string DownloadFolder { get; init; }
    public required string StateFolder { get; init; }
    /// <summary>Connections per file: 1..32 fixed, 0 = auto (start with 16, +50% while it pays off, up to 32).</summary>
    public int ConnectionsPerFile { get; init; } = 0;
    /// <summary>Auto mode: how often throughput is measured and connections may be added.</summary>
    public TimeSpan AutoTuneInterval { get; init; } = TimeSpan.FromSeconds(1.5);
    public int MaxActiveDownloads { get; init; } = 3;
    public long MinSegmentBytes { get; init; } = 1 << 20;
    public int BufferBytes { get; init; } = 512 * 1024;
    public TimeSpan StateSaveInterval { get; init; } = TimeSpan.FromSeconds(2);
    public TimeSpan SlowCheckInterval { get; init; } = TimeSpan.FromSeconds(2);
    public double SlowThreshold { get; init; } = 0.25;
    public TimeSpan SlowGrace { get; init; } = TimeSpan.FromSeconds(6);
    public TimeSpan StallTimeout { get; init; } = TimeSpan.FromSeconds(30);   // нет байтов → соединение мёртвое
    /// <summary>Network errors without a single new byte for this long end a download that has progress in Error.</summary>
    public TimeSpan GiveUpAfter { get; init; } = TimeSpan.FromMinutes(15);
    /// <summary>The same for a download with nothing downloaded yet: a dead or mistyped link fails quickly.</summary>
    public TimeSpan GiveUpBeforeFirstByte { get; init; } = TimeSpan.FromMinutes(2);

    // ---- torrents (read when the shared torrent engine starts: the first torrent of the session) ----

    /// <summary>TCP/UDP port for incoming peers and DHT. Busy → a random free port.</summary>
    public int TorrentPort { get; init; } = 51413;
    public int TorrentMaxConnectionsPerTorrent { get; init; } = 200;
    public bool TorrentDht { get; init; } = true;
    public bool TorrentLocalPeerDiscovery { get; init; } = true;
    /// <summary>UPnP / NAT-PMP port mapping.</summary>
    public bool TorrentPortForwarding { get; init; } = true;
    /// <summary>
    /// «Торренты мимо VPN»: peers, DHT and trackers through the computer's own network card, not the VPN tunnel
    /// (as qBittorrent does). For a VPN that drops BitTorrent; peers and trackers then see the real IP.
    /// </summary>
    public bool TorrentBypassVpn { get; init; }
    /// <summary>No tracker, DHT node or peer answered for this long: the status says the network blocks torrents.</summary>
    internal TimeSpan TorrentBlockedAfter { get; init; } = TimeSpan.FromSeconds(45);
    /// <summary>A magnet link that gets no metadata in this time ends in Error.</summary>
    public TimeSpan TorrentMetadataTimeout { get; init; } = TimeSpan.FromMinutes(5);

    // ---- video (YouTube through yt-dlp) ----

    public VideoQuality VideoQuality { get; init; } = VideoQuality.Best;
    /// <summary>yt-dlp, ffmpeg and deno, downloaded on the first YouTube link. null = "tools" in the state folder.</summary>
    public string? ToolsFolder { get; init; }
    /// <summary>
    /// YouTube cookies in the Netscape format (the browser extension keeps them fresh). When YouTube refuses to give a
    /// video without a sign-in, yt-dlp retries with them. null = never use the user's account.
    /// </summary>
    public string? YouTubeCookiesFile { get; init; }

    /// <summary>Tests: use these tools, download nothing.</summary>
    internal VideoToolPaths? VideoToolsOverride { get; init; }
    /// <summary>Tests: runs yt-dlp instead of a real process.</summary>
    internal ToolRunner? VideoRunner { get; init; }

    /// <summary>Tests: listen on this address only (null = every interface, IPv4 and IPv6).</summary>
    internal IPAddress? TorrentListenAddress { get; init; }
    /// <summary>Tests: the «network card» of <see cref="TorrentBypassVpn"/> (null = find the real one).</summary>
    internal Torrents.DirectRoute? TorrentDirectRouteOverride { get; init; }
    /// <summary>Tests: peers added by hand to every torrent (no trackers or DHT in a local swarm).</summary>
    internal IReadOnlyList<IPEndPoint> TorrentExtraPeers { get; init; } = [];
    /// <summary>Tests: upload limit of the whole torrent engine, bytes/s (0 = none).</summary>
    internal int TorrentMaxUploadRate { get; init; }
    /// <summary>Tests: download limit of the whole torrent engine, bytes/s (0 = none).</summary>
    internal int TorrentMaxDownloadRate { get; init; }
}
