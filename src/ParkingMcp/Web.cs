using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

namespace ParkingMcp;

/// <summary>
/// 外部サイトを読む共通の入口。サイトに負担をかけないよう、
/// 同じホストへは 1 件ずつ・間を空けて問い合わせ、結果はしばらく覚えておく。
/// </summary>
public sealed class Web(IHttpClientFactory httpClientFactory, ILogger<Web> logger)
{
    public const string HttpClientName = "parking";

    // ホストごとの最小間隔。Nominatim は利用規約で 1 秒に 1 回まで
    private static readonly Dictionary<string, TimeSpan> HostInterval = new()
    {
        ["nominatim.openstreetmap.org"] = TimeSpan.FromMilliseconds(1100),
        [new Uri(OsmClient.OverpassUrl).Host] = TimeSpan.FromMilliseconds(1000),
    };
    private static readonly TimeSpan DefaultInterval = TimeSpan.FromMilliseconds(400);

    // ホストごとの待ち時間の上限（既定は HttpClient の 25 秒）。Overpass は混んでいると何十秒も返らないので早めにあきらめる
    private static readonly Dictionary<string, TimeSpan> HostTimeout = new()
    {
        [new Uri(OsmClient.OverpassUrl).Host] = TimeSpan.FromSeconds(15),
    };

    private readonly ConcurrentDictionary<string, (SemaphoreSlim Gate, DateTimeOffset[] Last)> _hosts = new();
    private readonly ConcurrentDictionary<string, (DateTimeOffset Expires, Task<string> Value)> _cache = new();

    /// <summary>GET して本文を返す。404 は null。ttl のあいだ同じ URL の結果を使い回す。</summary>
    public Task<string?> GetAsync(string url, TimeSpan ttl, CancellationToken ct) => GetAsync(url, ttl, null, ct);

    public async Task<string?> GetAsync(string url, TimeSpan ttl, string? postForm, CancellationToken ct)
    {
        var key = postForm is null ? url : $"{url}\n{postForm}";
        var now = DateTimeOffset.UtcNow;
        var entry = _cache.AddOrUpdate(key,
            _ => (now + ttl, FetchAsync(url, postForm)),
            (_, old) => old.Expires > now && !old.Value.IsFaulted ? old : (now + ttl, FetchAsync(url, postForm)));
        var body = await entry.Value.WaitAsync(ct);
        return body.Length == 0 ? null : body;
    }

    private async Task<string> FetchAsync(string url, string? postForm)
    {
        var uri = new Uri(url);
        var host = _hosts.GetOrAdd(uri.Host, _ => (new SemaphoreSlim(1), [DateTimeOffset.MinValue]));
        var interval = HostInterval.GetValueOrDefault(uri.Host, DefaultInterval);
        await host.Gate.WaitAsync();
        try
        {
            var wait = host.Last[0] + interval - DateTimeOffset.UtcNow;
            if (wait > TimeSpan.Zero) await Task.Delay(wait);

            var http = httpClientFactory.CreateClient(HttpClientName);
            using var req = new HttpRequestMessage(postForm is null ? HttpMethod.Get : HttpMethod.Post, uri);
            if (postForm is not null)
                req.Content = new StringContent(postForm, System.Text.Encoding.UTF8, "application/x-www-form-urlencoded");
            using var cts = new CancellationTokenSource(HostTimeout.GetValueOrDefault(uri.Host, TimeSpan.FromSeconds(25)));
            using var res = await http.SendAsync(req, cts.Token);
            host.Last[0] = DateTimeOffset.UtcNow;
            if (res.StatusCode == System.Net.HttpStatusCode.NotFound) return "";
            if (!res.IsSuccessStatusCode)
            {
                logger.LogWarning("{Url} が HTTP {Status} を返しました", url, (int)res.StatusCode);
                throw new McpException($"{uri.Host} から取得できませんでした（HTTP {(int)res.StatusCode}）。");
            }
            return await res.Content.ReadAsStringAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            host.Last[0] = DateTimeOffset.UtcNow;
            throw new McpException($"{uri.Host} の応答が遅いため打ち切りました（混雑していると思われます）。");
        }
        catch (HttpRequestException e)
        {
            host.Last[0] = DateTimeOffset.UtcNow;
            throw new McpException($"{uri.Host} に接続できませんでした: {e.Message}");
        }
        finally
        {
            host.Gate.Release();
        }
    }
}

public static class Geo
{
    /// <summary>2 点間の距離（m）。</summary>
    public static double DistanceM(double lat1, double lon1, double lat2, double lon2)
    {
        const double R = 6371008.8;
        double ToRad(double d) => d * Math.PI / 180;
        var dLat = ToRad(lat2 - lat1);
        var dLon = ToRad(lon2 - lon1);
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(ToRad(lat1)) * Math.Cos(ToRad(lat2)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * R * Math.Asin(Math.Sqrt(a));
    }

    /// <summary>徒歩の目安（分）。道のりは直線の 1.3 倍、分速 80 m。</summary>
    public static int WalkMinutes(double meters) => Math.Max(1, (int)Math.Ceiling(meters * 1.3 / 80));
}
