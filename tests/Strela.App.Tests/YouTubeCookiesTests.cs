using System.Text.Json;
using Strela.App.Services;
using Strela.Engine;

namespace Strela.App.Tests;

public sealed class YouTubeCookiesTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "spark-tests", "yt-cookies-" + Guid.NewGuid().ToString("N"));

    private string CookiesPath => Path.Combine(_dir, YouTubeCookies.FileName);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string SignedIn = """
        [{"domain":".youtube.com","hostOnly":false,"path":"/","secure":true,"httpOnly":false,"expirationDate":1900000000.5,"name":"SAPISID","value":"abc"},
         {"domain":"www.youtube.com","hostOnly":true,"path":"/","secure":true,"httpOnly":true,"expirationDate":0,"name":"YSC","value":"x y"},
         {"domain":".google.com","path":"/","name":"SID","value":"not ours"},
         {"domain":".youtube.com","path":"/","name":"BAD","value":"a\tb"}]
        """;

    private NativeMessagingHost Host(bool on) =>
        new(() => true, NullLog.Instance, "Spark.Test.none", () => false, TimeSpan.Zero, TimeSpan.FromMilliseconds(50),
            youTubeAccount: () => on, youTubeCookiesPath: CookiesPath);

    private static string Message(string cookies) => $$"""{"type":"youtube-cookies","v":2,"cookies":{{cookies}}}""";

    [Fact]
    public void Netscape_File_HasOnlyYouTubeCookies_InYtDlpFormat()
    {
        using var doc = JsonDocument.Parse(SignedIn);
        var cookies = YouTubeCookies.Parse(doc.RootElement);
        Assert.Equal(["SAPISID", "YSC"], cookies.Select(c => c.Name));
        Assert.True(YouTubeCookies.IsSignedIn(cookies));

        var lines = YouTubeCookies.ToNetscape(cookies).Split('\n');
        Assert.Equal("# Netscape HTTP Cookie File", lines[0]);
        Assert.Contains(".youtube.com\tTRUE\t/\tTRUE\t1900000000\tSAPISID\tabc", lines);
        Assert.Contains("#HttpOnly_www.youtube.com\tFALSE\t/\tTRUE\t0\tYSC\tx y", lines);
    }

    [Fact]
    public async Task Host_SavesCookies_WhenSignedIn_AndPingTellsTheExtension()
    {
        var host = Host(on: true);
        var reply = JsonDocument.Parse(await host.HandleAsync(Message(SignedIn))).RootElement;
        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.True(reply.GetProperty("signedIn").GetBoolean());
        Assert.Contains("\tSAPISID\tabc", await File.ReadAllTextAsync(CookiesPath));

        var ping = JsonDocument.Parse(await host.HandleAsync("""{"type":"ping"}""")).RootElement;
        Assert.True(ping.GetProperty("youtubeLogin").GetBoolean());
    }

    [Fact]
    public async Task Host_ForgetsCookies_WhenSignedOut()
    {
        var host = Host(on: true);
        await host.HandleAsync(Message(SignedIn));
        var reply = JsonDocument.Parse(await host.HandleAsync(Message("""[{"domain":".youtube.com","path":"/","name":"YSC","value":"a"}]"""))).RootElement;
        Assert.True(reply.GetProperty("ok").GetBoolean());
        Assert.False(reply.GetProperty("signedIn").GetBoolean());
        Assert.False(File.Exists(CookiesPath));
    }

    [Fact]
    public async Task Host_RefusesAndDeletes_WhenTheSettingIsOff()
    {
        Directory.CreateDirectory(_dir);
        await File.WriteAllTextAsync(CookiesPath, "old");
        var host = Host(on: false);
        var reply = JsonDocument.Parse(await host.HandleAsync(Message(SignedIn))).RootElement;
        Assert.False(reply.GetProperty("ok").GetBoolean());
        Assert.Equal(NativeMessagingHost.YouTubeLoginOff, reply.GetProperty("error").GetString());
        Assert.False(File.Exists(CookiesPath));

        var ping = JsonDocument.Parse(await host.HandleAsync("""{"type":"ping"}""")).RootElement;
        Assert.False(ping.GetProperty("youtubeLogin").GetBoolean());
    }

    [Fact]
    public void EngineGetsTheFile_OnlyWithTheSettingOn()
    {
        Assert.Null(new AppSettings().ToEngineOptions(_dir).YouTubeCookiesFile);
        Assert.Equal(CookiesPath, new AppSettings { UseYouTubeAccount = true }.ToEngineOptions(_dir).YouTubeCookiesFile);
    }
}
