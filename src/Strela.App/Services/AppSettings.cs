using Strela.Engine;
using Strela.Engine.Video;

namespace Strela.App.Services;

public sealed record AppSettings
{
    public const int MaxConnectionsPerFile = 32;

    public string DownloadFolder { get; init; } = "";   // "" = системная «Загрузки»
    public int ConnectionsPerFile { get; init; } = 0;   // 0 = авто, иначе 1..32
    public int MaxActiveDownloads { get; init; } = 3;   // 1..10
    public bool WatchClipboard { get; init; } = true;
    public bool Notifications { get; init; } = true;
    public bool StartWithWindows { get; init; } = false;
    public bool InterceptBrowserDownloads { get; init; } = true;   // расширение Chrome/Edge передаёт загрузки в Spark
    /// <summary>Spark — обработчик magnet: и .torrent в HKCU (при выключении ключи удаляются).</summary>
    public bool HandleTorrents { get; init; } = true;
    /// <summary>Качество видео YouTube для новых загрузок.</summary>
    public VideoQuality VideoQuality { get; init; } = VideoQuality.Best;
    /// <summary>
    /// «YouTube через мой аккаунт»: расширение браузера передаёт куки YouTube, и когда YouTube без входа видео не
    /// отдаёт («не робот», возраст), yt-dlp качает от имени аккаунта. Выключено — файл кук удаляется.
    /// </summary>
    public bool UseYouTubeAccount { get; init; }
    /// <summary>
    /// «Торренты мимо VPN»: торренты идут через сетевую карту, а не туннель VPN (как в qBittorrent) — для VPN,
    /// который режет BitTorrent. Пиры и трекеры видят настоящий IP, поэтому по умолчанию выключено.
    /// </summary>
    public bool TorrentBypassVpn { get; init; }
    /// <summary>Версия формата файла; 0 — файл старой версии (до автоподбора соединений). Пишется при сохранении.</summary>
    public int SettingsVersion { get; init; }

    public const int CurrentSettingsVersion = 2;

    public AppSettings Clamped() => this with
    {
        DownloadFolder = DownloadFolder ?? "",
        ConnectionsPerFile = Math.Clamp(ConnectionsPerFile, 0, MaxConnectionsPerFile),
        MaxActiveDownloads = Math.Clamp(MaxActiveDownloads, 1, 10),
        VideoQuality = Enum.IsDefined(VideoQuality) ? VideoQuality : VideoQuality.Best,
    };

    public EngineOptions ToEngineOptions(string stateFolder)
    {
        var s = Clamped();
        return new EngineOptions
        {
            DownloadFolder = string.IsNullOrWhiteSpace(s.DownloadFolder) ? KnownFolders.Downloads() : s.DownloadFolder,
            StateFolder = stateFolder,
            ConnectionsPerFile = s.ConnectionsPerFile,
            MaxActiveDownloads = s.MaxActiveDownloads,
            VideoQuality = s.VideoQuality,
            YouTubeCookiesFile = s.UseYouTubeAccount ? YouTubeCookies.PathIn(stateFolder) : null,
            TorrentBypassVpn = s.TorrentBypassVpn,
        };
    }
}
