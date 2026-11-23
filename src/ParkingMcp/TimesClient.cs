using System.Globalization;
using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;

namespace ParkingMcp;

/// <summary>
/// タイムズ駐車場検索（times-info.net）の公開ページを読むクライアント。
/// 内部の API は使わず、HTML として配信されている市区町村・町名のページと駐車場の詳細ページだけを読む。
///
/// 詳細ページには駐車場の座標と「近くの駐車場」10 件（その駐車場からの距離つき）が載っているので、
/// 目的地の町名ページに載っている駐車場を起点に、目的地に近そうな駐車場の詳細ページを順にたどる。
/// </summary>
public sealed partial class TimesClient(Web web, Geocoder geocoder, ILogger<TimesClient> logger)
{
    public const string Name = "タイムズ";
    private const string Site = "https://times-info.net";

    private static readonly TimeSpan AreaTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan DetailTtl = TimeSpan.FromHours(12);

    private static readonly string[] PrefSlugs =
    [
        "hokkaido", "aomori", "iwate", "miyagi", "akita", "yamagata", "fukushima", "ibaraki", "tochigi", "gunma", "saitama", "chiba", "tokyo", "kanagawa",
        "niigata", "toyama", "ishikawa", "fukui", "yamanashi", "nagano", "gifu", "shizuoka", "aichi", "mie", "shiga", "kyoto", "osaka", "hyogo",
        "nara", "wakayama", "tottori", "shimane", "okayama", "hiroshima", "yamaguchi", "tokushima", "kagawa", "ehime", "kochi", "fukuoka", "saga", "nagasaki",
        "kumamoto", "oita", "miyazaki", "kagoshima", "okinawa",
    ];

    private readonly HtmlParser _parser = new();

    /// <summary>詳細ページを読んだ結果。Neighbors は (ID, 名前, この駐車場からの距離 m)。</summary>
    private sealed record Detail(ParkingLot Lot, IReadOnlyList<(string Path, int DistM)> Neighbors);

    /// <summary>タイムズの詳細ページの URL か。</summary>
    public static bool IsDetailUrl(string url) => DetailPath().IsMatch(url) && url.Contains("times-info.net", StringComparison.Ordinal);

    /// <summary>目的地から radius m 以内のタイムズを近い順に。詳細ページは最大 maxPages 件まで読む。</summary>
    public async Task<(List<ParkingLot> Lots, string? Note)> SearchAsync(Place target, int radius, int limit, CancellationToken ct)
    {
        var muni = await geocoder.ReverseAsync(target.Lat, target.Lon, ct);
        if (muni is null) return ([], "目的地の市区町村が分からず、タイムズを探せませんでした。");

        var prefCode = int.Parse(muni.MuniCode[..2], CultureInfo.InvariantCulture);
        if (prefCode is < 1 or > 47) return ([], null);
        var cityPath = $"/P{prefCode:00}-{PrefSlugs[prefCode - 1]}/C{muni.MuniCode[2..]}/";

        // 1. 市区町村のページから、目的地の町名のページを探す
        var cityHtml = await web.GetAsync(Site + cityPath, AreaTtl, ct);
        if (cityHtml is null) return ([], "この市区町村にはタイムズの掲載がありませんでした。");
        var cityDoc = _parser.ParseDocument(cityHtml);
        var areas = cityDoc.QuerySelectorAll("a[href]")
            .Select(a => (Href: a.GetAttribute("href")!, Text: a.TextContent.Trim()))
            .Where(a => AreaHref().IsMatch(a.Href) && a.Href.StartsWith(cityPath, StringComparison.Ordinal) && a.Text.Length > 0)
            .DistinctBy(a => a.Href)
            .ToList();
        var town = TownName(muni.Town);
        var area = areas.FirstOrDefault(a => a.Text == town);
        if (area.Href is null && town.Length > 0)
            area = areas.Where(a => town.StartsWith(a.Text, StringComparison.Ordinal) || a.Text.StartsWith(town, StringComparison.Ordinal))
                .OrderByDescending(a => a.Text.Length).FirstOrDefault();

        // 2. 町名のページ（なければ市区町村のページ）に載っている駐車場を起点にする
        var seeds = new List<string>();
        if (area.Href is not null && await web.GetAsync(Site + area.Href, AreaTtl, ct) is { } areaHtml)
            seeds.AddRange(DetailPaths(areaHtml));
        if (seeds.Count == 0) seeds.AddRange(DetailPaths(cityHtml));
        if (seeds.Count == 0) return ([], "目的地の近くにタイムズが見つかりませんでした。");

        // 3. 目的地に近そうな駐車場から順に詳細ページを読む（最良優先）。
        //    読んだ駐車場 p の座標が分かると、p の「近くの駐車場」n までの距離 d(p,n) から
        //    目的地との距離の下限 |d(t,p) - d(p,n)| が分かるので、下限の小さいものから読む。
        var maxPages = Math.Clamp(limit + 6, 8, 16);
        // 候補ごとの目的地からの距離の下限と上限。起点は分からないので 0〜∞
        var bounds = seeds.Distinct().Take(4).ToDictionary(path => path, _ => (Lo: 0.0, Hi: double.PositiveInfinity));
        var found = new Dictionary<string, ParkingLot>();
        var read = 0;
        while (read < maxPages)
        {
            // 下限が半径内のもののうち、推定距離（下限と上限の中間）が近いものから読む
            var next = bounds.Where(kv => !found.ContainsKey(kv.Key) && kv.Value.Lo <= radius)
                .OrderBy(kv => double.IsInfinity(kv.Value.Hi) ? kv.Value.Lo : (kv.Value.Lo + kv.Value.Hi) / 2)
                .Select(kv => kv.Key).FirstOrDefault();
            if (next is null) break;
            read++;
            var detail = await DetailAsync(Site + next, ct);
            if (detail?.Lot.Lat is not double lat || detail.Lot.Lon is not double lon)
            {
                bounds.Remove(next);
                continue;
            }
            var d = Geo.DistanceM(target.Lat, target.Lon, lat, lon);
            found[next] = detail.Lot with { DistanceM = (int)Math.Round(d), WalkMinutes = Geo.WalkMinutes(d) };
            foreach (var n in detail.Neighbors)
            {
                if (n.Path == next) continue;
                var (lo, hi) = (Math.Abs(d - n.DistM), d + n.DistM);
                bounds[n.Path] = bounds.TryGetValue(n.Path, out var old) ? (Math.Max(old.Lo, lo), Math.Min(old.Hi, hi)) : (lo, hi);
            }
            // 近い順に limit 件そろい、まだ読んでいない候補の下限がそれより遠ければ打ち切る
            var within = found.Values.Where(l => l.DistanceM <= radius).OrderBy(l => l.DistanceM).ToList();
            if (within.Count >= limit)
            {
                var kth = within[limit - 1].DistanceM!.Value;
                if (bounds.Where(kv => !found.ContainsKey(kv.Key)).All(kv => kv.Value.Lo >= kth)) break;
            }
        }
        logger.LogInformation("タイムズの詳細ページを {Count} 件読みました: {Found}", read,
            string.Join(", ", found.Values.OrderBy(l => l.DistanceM).Select(l => $"{l.Name} {l.DistanceM}m")));

        var lots = found.Values.Where(l => l.DistanceM <= radius).OrderBy(l => l.DistanceM).Take(limit).ToList();
        string? note = null;
        if (lots.Count < limit && bounds.Any(kv => !found.ContainsKey(kv.Key) && kv.Value.Lo <= radius))
            note = "タイムズは読むページの数を絞っているため、半径の端に近い駐車場は漏れていることがあります。";
        return (lots, note);
    }

    /// <summary>詳細ページの URL から 1 件の詳細。</summary>
    public async Task<ParkingLot?> GetAsync(string url, CancellationToken ct) => (await DetailAsync(url, ct))?.Lot;

    private async Task<Detail?> DetailAsync(string url, CancellationToken ct)
    {
        var m = DetailPath().Match(url);
        if (!m.Success) return null;
        var html = await web.GetAsync(Site + m.Value, DetailTtl, ct);
        if (html is null) return null;
        try
        {
            return ParseDetail(m.Groups[1].Value, Site + m.Value, html);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "タイムズの詳細ページを読めませんでした（{Url}）", url);
            return null;
        }
    }

    private Detail ParseDetail(string id, string url, string html)
    {
        var doc = _parser.ParseDocument(html);

        var title = doc.Title ?? "";
        var tm = TitleName().Match(title);
        var name = tm.Success ? tm.Groups[1].Value.Trim() : title.Split('（')[0].Trim();

        string? Row(string th) => doc.QuerySelectorAll("tr.p-basicInfo_table_tr")
            .FirstOrDefault(tr => Text(tr.QuerySelector("th")).StartsWith(th, StringComparison.Ordinal))
            ?.QuerySelector("td") is { } td ? Text(td) : null;

        var address = Text(doc.QuerySelector(".p-basicInfo_table_td_address_txt"));
        var hoursText = Row("入出庫") ?? "";
        var caution = hoursText.IndexOf("入出庫時間にご注意ください", StringComparison.Ordinal);
        var hours = caution >= 0 ? hoursText[..caution].Trim() : hoursText;
        var hoursNote = caution >= 0 ? hoursText[(caution + "入出庫時間にご注意ください".Length)..].Trim() : null;

        var features = new List<string>();
        var payments = new List<string>();
        foreach (var block in doc.QuerySelectorAll(".p-basicInfo_table_td_feature"))
        {
            var cat = Text(block.QuerySelector(".p-basicInfo_table_td_feature_cat"));
            var items = block.QuerySelectorAll(".p-basicInfo_table_td_feature_list_txt.is-active").Select(Text).Where(t => t.Length > 0);
            (cat == "支払い" ? payments : features).AddRange(items);
        }

        var fees = new List<Fee>();
        foreach (var li in doc.QuerySelectorAll("#d_page_price li.js-price_items_list"))
        {
            var days = Text(li.QuerySelector("h4"));
            var max = Lines(li.QuerySelector("p.js-align2"));
            var normal = Lines(li.QuerySelector("p.js-align3"));
            if (normal.Count == 0 && max.Count == 0) continue;
            fees.Add(new Fee(days, normal, max));
        }

        double? lat = double.TryParse(doc.QuerySelector("#centerLat-hidden")?.GetAttribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var la) ? la : null;
        double? lon = double.TryParse(doc.QuerySelector("#centerLon-hidden")?.GetAttribute("value"), NumberStyles.Float, CultureInfo.InvariantCulture, out var lo) ? lo : null;

        var neighbors = new List<(string, int)>();
        foreach (var a in doc.QuerySelectorAll("#areaBukListItems a[href]"))
        {
            var m = DetailPath().Match(a.GetAttribute("href") ?? "");
            if (!m.Success) continue;
            var dist = int.TryParse(Text(a.QuerySelector(".s_dist")), out var dd) ? dd : 0;
            neighbors.Add((m.Value, dist));
        }

        var notes = new List<string>();
        if (hoursNote is { Length: > 0 }) notes.Add(hoursNote);
        if (html.Contains("予約制駐車場", StringComparison.Ordinal) && name.Contains("予約", StringComparison.Ordinal))
            notes.Add("予約制の駐車場（事前予約が必要）");

        var lot = new ParkingLot
        {
            Operator = Name,
            Id = id,
            Name = name,
            Address = address.Length > 0 ? address : null,
            Lat = lat,
            Lon = lon,
            Hours = hours.Length > 0 ? hours : null,
            Capacity = Row("台数"),
            VehicleLimits = Row("車両制限") is { } v ? Regex.Replace(v, @"、\s+", "、") : null,
            Fees = fees,
            FeeNotes = ["料金は予告なく変わることがあります。現地の看板で確認してください。"],
            Features = features,
            Payments = payments,
            Note = notes.Count > 0 ? string.Join(" ", notes) : null,
            Url = url,
        };
        return new Detail(lot, neighbors);
    }

    private static IEnumerable<string> DetailPaths(string html) =>
        DetailPath().Matches(html).Select(m => m.Value).Distinct();

    /// <summary>「舞鶴三丁目」→「舞鶴」、「大字下山田」→「下山田」</summary>
    private static string TownName(string town)
    {
        var t = town.StartsWith("大字", StringComparison.Ordinal) ? town[2..] : town;
        return ChomeSuffix().Replace(t, "");
    }

    private static string Text(IElement? e) => e is null ? "" : Regex.Replace(e.TextContent, @"\s+", " ").Trim();

    private static List<string> Lines(IElement? e) => e is null
        ? []
        : Regex.Split(Regex.Replace(e.InnerHtml, "<!--.*?-->", "", RegexOptions.Singleline), @"<br\s*/?>", RegexOptions.IgnoreCase)
            .Select(s => Regex.Replace(Regex.Replace(s, "<[^>]+>", ""), @"\s+", " ").Trim())
            .Select(s => System.Net.WebUtility.HtmlDecode(s) ?? "")
            .Where(s => s.Length > 0)
            .ToList();

    // 詳細ページのパス（例: /P40-fukuoka/C133/park-detail-BUK0063691/）。短い /park-detail-.../ は 404 になる
    [GeneratedRegex(@"/P\d{2}-[a-z]+/C\d{3}/park-detail-(BUK\d+)/")]
    private static partial Regex DetailPath();

    [GeneratedRegex(@"^/P\d{2}-[a-z]+/C\d{3}/A\d{3}/$")]
    private static partial Regex AreaHref();

    [GeneratedRegex(@"^(.*)（[^（]*）の時間貸")]
    private static partial Regex TitleName();

    [GeneratedRegex(@"[一二三四五六七八九十〇0-9０-９]+丁目$|[0-9０-９]+$")]
    private static partial Regex ChomeSuffix();
}
