using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Strela.App.Services;

/// <summary>
/// Куки YouTube, которые присылает расширение браузера («YouTube через мой аккаунт»), → файл Netscape для yt-dlp в
/// папке состояния загрузок. Файл не покидает компьютер; движок отдаёт yt-dlp его копию и только когда YouTube
/// без входа видео не отдаёт. Значения кук никогда не пишутся в лог.
/// </summary>
public static class YouTubeCookies
{
    public const string FileName = "youtube-cookies.txt";

    /// <summary>Куки сессии Google: без них YouTube не считает пользователя вошедшим (одного LOGIN_INFO мало).</summary>
    private static readonly HashSet<string> SessionCookies = new(StringComparer.Ordinal)
        { "SAPISID", "__Secure-3PAPISID", "__Secure-1PSID", "__Secure-3PSID", "SID" };

    public sealed record Cookie(string Domain, bool HostOnly, string Path, bool Secure, bool HttpOnly, long Expires, string Name, string Value);

    public static string PathIn(string stateFolder) => System.IO.Path.Combine(stateFolder, FileName);

    /// <summary>Файл, который пишет native host и читает Spark: %LOCALAPPDATA%\Spark\downloads (macOS — свой AppData).</summary>
    public static string DefaultPath() => PathIn(System.IO.Path.Combine(KnownFolders.AppData(), "downloads"));

    /// <summary>
    /// Массив кук в форме chrome.cookies.Cookie. Берутся только куки youtube.com и его поддоменов; куки с табуляцией
    /// или переводом строки (сломали бы формат файла) пропускаются.
    /// </summary>
    public static List<Cookie> Parse(JsonElement array)
    {
        var cookies = new List<Cookie>();
        if (array.ValueKind != JsonValueKind.Array) return cookies;
        foreach (var c in array.EnumerateArray())
        {
            if (c.ValueKind != JsonValueKind.Object) continue;
            var domain = Str(c, "domain");
            var name = Str(c, "name");
            var value = Str(c, "value") ?? "";
            var path = Str(c, "path") ?? "/";
            if (domain is null || name is null || !IsYouTube(domain)) continue;
            if (new[] { domain, name, value, path }.Any(s => s.AsSpan().IndexOfAny('\t', '\r', '\n') >= 0)) continue;
            var expires = c.TryGetProperty("expirationDate", out var e) && e.ValueKind == JsonValueKind.Number
                ? (long)Math.Max(0, e.GetDouble()) : 0;   // 0 = до закрытия браузера
            cookies.Add(new Cookie(domain, Bool(c, "hostOnly"), path, Bool(c, "secure"), Bool(c, "httpOnly"), expires, name, value));
        }
        return cookies;
    }

    public static bool IsSignedIn(IEnumerable<Cookie> cookies) =>
        cookies.Any(c => SessionCookies.Contains(c.Name) && c.Value.Length > 0);

    /// <summary>Формат cookies.txt (Netscape), который читает yt-dlp.</summary>
    public static string ToNetscape(IEnumerable<Cookie> cookies)
    {
        var sb = new StringBuilder("# Netscape HTTP Cookie File\n# Spark: YouTube cookies from the browser extension\n\n");
        foreach (var c in cookies)
        {
            var domain = c.HostOnly ? c.Domain.TrimStart('.') : c.Domain.StartsWith('.') ? c.Domain : "." + c.Domain;
            sb.Append(c.HttpOnly ? "#HttpOnly_" : "").Append(domain).Append('\t')
              .Append(c.HostOnly ? "FALSE" : "TRUE").Append('\t')
              .Append(c.Path).Append('\t')
              .Append(c.Secure ? "TRUE" : "FALSE").Append('\t')
              .Append(c.Expires.ToString(CultureInfo.InvariantCulture)).Append('\t')
              .Append(c.Name).Append('\t')
              .Append(c.Value).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>Записывает файл целиком или не трогает старый (через временный файл); на macOS — только для владельца.</summary>
    public static void Write(string path, IEnumerable<Cookie> cookies)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        var temp = path + ".new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(temp, new UTF8Encoding(false), options))
            writer.Write(ToNetscape(cookies));
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Удаляет файл кук («забыть вход»); false — удалить не удалось (занят).</summary>
    public static bool Delete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Когда расширение последний раз прислало куки; null — файла нет.</summary>
    public static DateTime? SavedAt(string path) => File.Exists(path) ? File.GetLastWriteTime(path) : null;

    private static bool IsYouTube(string domain)
    {
        var d = domain.TrimStart('.');
        return d.Equals("youtube.com", StringComparison.OrdinalIgnoreCase) || d.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}
