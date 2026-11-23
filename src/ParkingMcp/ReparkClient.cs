using System.Text.RegularExpressions;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;

namespace ParkingMcp;

/// <summary>
/// 三井のリパーク（www.repark.jp）の時間貸し駐車場検索を読むクライアント。
/// 公開の検索結果ページ（HTML）を読む。結果は検索した地点から近い順で、1 ページ目の 10 件だけを使う。
/// 満空（空車・満車・混雑）は検索結果ページのアイコンの表示そのまま。
/// </summary>
public sealed partial class ReparkClient(Web web, Geocoder geocoder, ILogger<ReparkClient> logger)
{
    public const string Name = "三井のリパーク";
    private const string Site = "https://www.repark.jp";

    // 満空を含むので短めに
    private static readonly TimeSpan ListTtl = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan DetailTtl = TimeSpan.FromMinutes(3);

    private readonly HtmlParser _parser = new();

    public static string DetailUrl(string id) => $"{Site}/parking_user/time/result/detail/?park={id}";

    public static bool IsDetailUrl(string url) => url.Contains("repark.jp", StringComparison.Ordinal) && ParkId().IsMatch(url);

    /// <summary>
    /// 目的地の座標の近くを検索し、radius m 以内を近い順に。
    /// 検索結果の地図ページ（map.html。サイトの「検索候補」から開くページ）に座標を渡すと、その地点から近い順の一覧が HTML で返る。
    /// 一覧には駐車場の座標がないので、距離は駐車場の住所を国土地理院で座標にして測る。
    /// </summary>
    public async Task<(List<ParkingLot> Lots, string? Note)> SearchAsync(string label, Place target, int radius, int limit, CancellationToken ct)
    {
        var url = string.Create(System.Globalization.CultureInfo.InvariantCulture,
            $"{Site}/parking_user/time/map.html?st=1&lat={target.Lat:F7}&lon={target.Lon:F7}&plc={Uri.EscapeDataString(label)}&word={Uri.EscapeDataString(label)}");
        var html = await web.GetAsync(url, ListTtl, ct);
        if (html is null) return ([], "リパークの検索結果を取得できませんでした。");
        var doc = _parser.ParseDocument(html);
        var matched = Text(doc.QuerySelector("h1.page-title"));

        var lots = new List<ParkingLot>();
        foreach (var block in doc.QuerySelectorAll(".result-module"))
        {
            var link = block.QuerySelector(".result-title .name a[href]");
            if (link is null) continue;
            var id = ParkId().Match(link.GetAttribute("href") ?? "");
            if (!id.Success) continue;
            var cells = Cells(block);
            var feeCell = block.QuerySelectorAll("tr").FirstOrDefault(tr => Text(tr.QuerySelector("th")) == "料金")?.QuerySelector("td");
            var maxCell = block.QuerySelector("td.small[colspan]");
            var (max, notes) = MaxLines(maxCell);
            var lot = new ParkingLot
            {
                Operator = Name,
                Id = id.Groups[1].Value,
                Name = Text(link),
                Address = cells.GetValueOrDefault("所在地"),
                Hours = cells.GetValueOrDefault("営業時間"),
                Capacity = cells.GetValueOrDefault("収容台数"),
                VehicleLimits = cells.GetValueOrDefault("車両制限"),
                Fees = ListFees(feeCell),
                FeeNotes = notes,
                Vacancy = Vacancy(block.QuerySelector(".result-title .icon img")?.GetAttribute("alt")),
                Features = ActiveFeatures(block),
                Url = DetailUrl(id.Groups[1].Value),
            };
            lots.Add(max.Count > 0 ? lot with { Fees = MergeMax(lot.Fees!, max) } : lot);
        }

        // 住所から座標にして、目的地からの距離を測る
        var located = new List<ParkingLot>();
        foreach (var lot in lots)
        {
            var p = lot.Address is { } a ? await geocoder.GeocodeAddressAsync(a, ct) : null;
            if (p is null)
            {
                located.Add(lot with { Note = "住所から位置を特定できず、距離は不明" });
                continue;
            }
            var d = Geo.DistanceM(target.Lat, target.Lon, p.Lat, p.Lon);
            located.Add(lot with { Lat = p.Lat, Lon = p.Lon, DistanceM = (int)Math.Round(d), WalkMinutes = Geo.WalkMinutes(d) });
        }
        logger.LogInformation("リパークの検索結果 {Count} 件（{Matched}）", lots.Count, matched);

        var result = located.Where(l => l.DistanceM is null || l.DistanceM <= radius)
            .OrderBy(l => l.DistanceM ?? int.MaxValue).Take(limit).ToList();
        string? note = lots.Count == 0 && !matched.Contains("の検索結果一覧", StringComparison.Ordinal)
            ? "リパークの検索結果ページを読めませんでした（サイトの形式が変わった可能性があります）。" : null;
        return (result, note);
    }

    /// <summary>詳細ページ（料金は曜日ごと、最大料金と注記も）。</summary>
    public async Task<ParkingLot?> GetAsync(string idOrUrl, CancellationToken ct)
    {
        var m = ParkId().Match(idOrUrl);
        var id = m.Success ? m.Groups[1].Value : idOrUrl.Trim();
        var html = await web.GetAsync(DetailUrl(id), DetailTtl, ct);
        if (html is null) return null;
        var doc = _parser.ParseDocument(html);
        var cells = Cells(doc.QuerySelector(".single-result-module"));

        var fees = new List<Fee>();
        foreach (var sec in doc.QuerySelectorAll(".section.lv3"))
        {
            var days = Text(sec.QuerySelector("h3"));
            var lines = sec.QuerySelectorAll(".unit-inner-quarter-wide")
                .Select(u => $"{Text(u.QuerySelector(".unit-inner-quarter-charge"))} {string.Join(" ", Lines(u.QuerySelector(".unit-inner-quarter-charge-note")))}".Trim())
                .Where(s => s.Length > 0).ToList();
            if (lines.Count > 0) fees.Add(new Fee(days, lines, []));
        }
        var (max, notes) = MaxLines(doc.QuerySelector(".item.mt20p p"));

        return new ParkingLot
        {
            Operator = Name,
            Id = id,
            Name = cells.GetValueOrDefault("駐車場名") ?? Text(doc.QuerySelector("h1.page-title")),
            Address = cells.GetValueOrDefault("所在地"),
            Hours = cells.GetValueOrDefault("営業時間"),
            Capacity = cells.GetValueOrDefault("収容台数"),
            VehicleLimits = cells.GetValueOrDefault("車両制限"),
            Fees = max.Count > 0 ? MergeMax(fees, max) : fees,
            FeeNotes = notes,
            Vacancy = Vacancy(doc.QuerySelector(".h1-bg02 .icon img")?.GetAttribute("alt")),
            Features = ActiveFeatures(doc.DocumentElement),
            Url = DetailUrl(id),
        };
    }

    /// <summary>th → 直後の td のテキスト。</summary>
    private static Dictionary<string, string> Cells(IElement? root)
    {
        var d = new Dictionary<string, string>();
        if (root is null) return d;
        foreach (var th in root.QuerySelectorAll("th"))
        {
            var key = Text(th);
            if (key.Length == 0 || d.ContainsKey(key)) continue;
            if (th.NextElementSibling is { LocalName: "td" } td && Text(td) is { Length: > 0 } v) d[key] = v;
        }
        return d;
    }

    /// <summary>一覧の料金欄（「月～金　08:00-20:00 　30分/300円」の行）を曜日ごとにまとめる。</summary>
    private static List<Fee> ListFees(IElement? td)
    {
        if (td is null) return [];
        var groups = new List<(string Days, List<string> Lines)>();
        foreach (var p in td.QuerySelectorAll("p"))
        foreach (var line in Lines(p))
        {
            var parts = line.Split([' ', '　'], 2, StringSplitOptions.TrimEntries);
            var (days, rest) = parts.Length == 2 && DaysLike().IsMatch(parts[0]) ? (parts[0], parts[1]) : ("", line);
            rest = Regex.Replace(rest.Replace('　', ' '), @"\s+", " ").Trim();
            var g = groups.FindIndex(x => x.Days == days);
            if (g < 0) groups.Add((days, [rest])); else groups[g].Lines.Add(rest);
        }
        return groups.Select(g => new Fee(g.Days, g.Lines, [])).ToList();
    }

    /// <summary>最大料金の欄。「【月～金】」の見出しで曜日を切り替え、「※」は注記に。</summary>
    private static (List<(string Days, string Line)> Max, List<string> Notes) MaxLines(IElement? e)
    {
        var max = new List<(string, string)>();
        var notes = new List<string>();
        var days = "";
        foreach (var line in Lines(e))
        {
            if (line == "最大料金") continue;
            var h = DaysHeading().Match(line);
            if (h.Success)
            {
                // 「【月～金】」だけの行は以降の見出し、「【全日】20:00～8:00以内 最大料金600円」はその行だけ
                if (h.Groups[2].Value.Trim().Length == 0) { days = h.Groups[1].Value; continue; }
                max.Add((h.Groups[1].Value, h.Groups[2].Value.Trim()));
                continue;
            }
            if (line.StartsWith('※')) notes.Add(line.TrimStart('※'));
            else max.Add((days, line));
        }
        return (max, notes);
    }

    private static List<Fee> MergeMax(IReadOnlyList<Fee> fees, List<(string Days, string Line)> max)
    {
        var result = fees.ToList();
        foreach (var g in max.GroupBy(x => x.Days))
        {
            var i = result.FindIndex(f => f.Days == g.Key);
            var lines = g.Select(x => x.Line).ToList();
            if (i >= 0) result[i] = result[i] with { Max = [.. result[i].Max, .. lines] };
            else result.Add(new Fee(g.Key, [], lines));
        }
        return result;
    }

    // 特長のアイコンは、当てはまるものが「…_o.gif」、当てはまらないものが「….gif」
    private static List<string> ActiveFeatures(IElement root) => root.QuerySelectorAll(".result-feature img[alt]")
        .Where(i => (i.GetAttribute("src") ?? "").EndsWith("_o.gif", StringComparison.Ordinal))
        .Select(i => i.GetAttribute("alt")!.Trim()).Where(a => a.Length > 0).Distinct().ToList();

    private static string? Vacancy(string? alt) => alt?.Trim() is { Length: > 0 } a ? a : null;

    private static string Text(IElement? e) => e is null ? "" : Regex.Replace(e.TextContent, @"[\s　]+", " ").Trim();

    private static List<string> Lines(IElement? e) => e is null
        ? []
        : Regex.Split(e.InnerHtml, @"<br\s*/?>", RegexOptions.IgnoreCase)
            .Select(s => Regex.Replace(System.Net.WebUtility.HtmlDecode(Regex.Replace(s, "<[^>]+>", "")), @"(?<=\S)　(?=\S)", " ").Trim().Trim('　'))
            .Where(s => s.Length > 0)
            .ToList();

    [GeneratedRegex(@"park=(REP\d+)")]
    private static partial Regex ParkId();

    [GeneratedRegex(@"^(全日|平日|[月火水木金土日祝～〜・\-]+)$")]
    private static partial Regex DaysLike();

    [GeneratedRegex(@"^【(.+?)】(.*)$")]
    private static partial Regex DaysHeading();
}
