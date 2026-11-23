using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ParkingMcp;

/// <summary>訪問先の近くの時間貸し駐車場を調べるツール。</summary>
[McpServerToolType]
public sealed partial class ParkingTools(
    Geocoder geocoder, TimesClient times, ReparkClient repark, OsmClient osm, ILogger<ParkingTools> logger)
{
    private static readonly string[] AllSources = ["times", "repark", "osm"];

    [McpServerTool(Name = "search_parking", ReadOnly = true, Idempotent = true)]
    [Description("""
        住所・施設名・緯度経度の近くにある時間貸し駐車場を、近い順に返す。車で訪問するときの駐車場探しに使う。
        調べる先: タイムズ（料金・入出庫時間・台数・車両制限）、三井のリパーク（料金・営業時間・台数・今の満空）、
        OpenStreetMap（その他の事業者や公営の駐車場。名前・料金はタグがあるものだけ）。
        akippa などの予約制駐車場は調べないので、必要なら links の検索ページを案内する。予約はしない。
        料金は各社サイトの表示どおり（税込）。現地の看板と違うことがある。タイムズの満空は分からない（url のページで確認）。
        タイムズは詳細ページを順にたどるので 10 秒ほどかかることがある。
        """)]
    public async Task<object> SearchParking(
        [Description("場所。住所（例: 福岡県福岡市中央区舞鶴3-9-39）、施設名（例: 福岡大学、マリンメッセ福岡）、または「緯度,経度」")] string place,
        [Description("探す半径 (m、100〜2000)。既定 500")] int radius_m = 500,
        [Description("返す件数 (1〜30)。既定 10。調べる先ごとにもこの件数まで")] int limit = 10,
        [Description("調べる先（times / repark / osm）。省略時はすべて")] string[]? sources = null,
        CancellationToken ct = default)
    {
        radius_m = Math.Clamp(radius_m, 100, 2000);
        limit = Math.Clamp(limit, 1, 30);
        var use = (sources is { Length: > 0 } ? sources : AllSources).Select(s => s.Trim().ToLowerInvariant()).ToHashSet();
        var unknown = use.Except(AllSources).ToList();
        if (unknown.Count > 0) throw new McpException($"sources に分からない値があります: {string.Join(", ", unknown)}（times / repark / osm）");

        var target = await geocoder.GeocodeAsync(place, ct);

        // リパークの検索結果ページに見出しとして出す地点名（検索自体は座標で行う）
        var label = target.Source == "OpenStreetMap Nominatim" ? place : target.Label;

        var tasks = new List<Task<SourceResult>>();
        if (use.Contains("times"))
            tasks.Add(Run(TimesClient.Name, async () => await times.SearchAsync(target, radius_m, limit, ct)));
        if (use.Contains("repark"))
            tasks.Add(Run(ReparkClient.Name, async () => await repark.SearchAsync(label, target, radius_m, limit, ct)));
        if (use.Contains("osm"))
        {
            // ほかで調べた事業者は OSM から除く（同じ駐車場が二重に出ないように）
            var exclude = new List<string>();
            if (use.Contains("times")) exclude.Add("タイムズ|Times|TIMES|パーク24|パーク２４");
            if (use.Contains("repark")) exclude.Add("リパーク|Repark|REPARK|三井不動産リアルティ");
            var re = exclude.Count > 0 ? new Regex(string.Join("|", exclude)) : null;
            tasks.Add(Run(OsmClient.Name, async () =>
            {
                var (lots, unnamed) = await osm.SearchAsync(target, radius_m, limit, re, ct);
                return (lots, unnamed > 0 ? $"名前の登録がない駐車場がほかに {unnamed} か所あります（地図で確認）。" : null);
            }));
        }
        var results = await Task.WhenAll(tasks);

        var all = results.SelectMany(r => r.Lots).OrderBy(l => l.DistanceM ?? int.MaxValue).ToList();
        var ll = string.Create(CultureInfo.InvariantCulture, $"{target.Lat:F6},{target.Lon:F6}");
        return new
        {
            target = new { place, label = target.Label, lat = Math.Round(target.Lat, 6), lon = Math.Round(target.Lon, 6), geocoded_by = target.Source },
            radius_m,
            total = all.Count,
            parkings = all.Take(limit * Math.Max(1, results.Length)).ToList(),
            sources = results.Select(r => new { name = r.Name, count = r.Lots.Count, note = r.Note, error = r.Error }).ToList(),
            links = new
            {
                google_maps = $"https://www.google.com/maps/search/%E9%A7%90%E8%BB%8A%E5%A0%B4/@{ll},17z",
                akippa = "https://www.akippa.com/",
            },
            note = all.Count == 0 ? "半径内に見つかりませんでした。radius_m を広げるか、links の地図で探してください。" : null,
            attribution = use.Contains("osm") ? "OpenStreetMap のデータは © OpenStreetMap contributors（ODbL）" : null,
        };
    }

    [McpServerTool(Name = "get_parking", ReadOnly = true, Idempotent = true)]
    [Description("""
        1 か所の駐車場の詳細（曜日・時間帯ごとの料金、最大料金と適用条件、営業時間、台数、車両制限、支払い方法、リパークは今の満空）。
        search_parking の結果の url（タイムズ・リパークの駐車場ページ）か、リパークの駐車場 ID（REP から始まる）を渡す。
        """)]
    public async Task<object> GetParking(
        [Description("search_parking の url、またはリパークの駐車場 ID（例: REP0018431）")] string url,
        CancellationToken ct = default)
    {
        url = url.Trim();
        ParkingLot? lot;
        if (TimesClient.IsDetailUrl(url)) lot = await times.GetAsync(url, ct);
        else if (ReparkClient.IsDetailUrl(url) || ReparkId().IsMatch(url)) lot = await repark.GetAsync(url, ct);
        else throw new McpException("タイムズかリパークの駐車場ページの URL（search_parking の url）を渡してください。");
        return lot ?? throw new McpException("駐車場のページが見つかりませんでした（閉鎖された可能性があります）。");
    }

    private sealed record SourceResult(string Name, List<ParkingLot> Lots, string? Note, string? Error);

    private async Task<SourceResult> Run(string name, Func<Task<(List<ParkingLot> Lots, string? Note)>> f)
    {
        try
        {
            var (lots, note) = await f();
            return new SourceResult(name, lots, note, null);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogWarning(e, "{Source} の検索に失敗しました", name);
            return new SourceResult(name, [], null, e is McpException ? e.Message : $"取得に失敗しました: {e.Message}");
        }
    }

    [GeneratedRegex(@"^REP\d+$")]
    private static partial Regex ReparkId();
}
