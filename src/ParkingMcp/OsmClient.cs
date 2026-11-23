using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ParkingMcp;

/// <summary>
/// OpenStreetMap（Overpass API）の駐車場（amenity=parking）。タイムズ・リパーク以外の事業者や公営の駐車場を補う。
/// 名前・運営者・料金・営業時間はタグが付いているものだけ（日本では付いていないことが多い）。
/// データは © OpenStreetMap contributors（ODbL）。
/// </summary>
public sealed partial class OsmClient(Web web)
{
    public const string Name = "OpenStreetMap";

    /// <summary>Overpass API の接続先。既定の overpass-api.de が混んでいるときは環境変数 OVERPASS_URL で変える。</summary>
    public static readonly string OverpassUrl =
        Environment.GetEnvironmentVariable("OVERPASS_URL") is { Length: > 0 } u ? u : "https://overpass-api.de/api/interpreter";
    private static readonly TimeSpan Ttl = TimeSpan.FromHours(24);

    /// <param name="exclude">タイムズ・リパークなど、ほかで調べた事業者の駐車場を除くための名前のパターン</param>
    /// <returns>名前か運営者の分かる駐車場と、名前の分からない駐車場の数</returns>
    public async Task<(List<ParkingLot> Lots, int Unnamed)> SearchAsync(Place target, int radius, int limit, Regex? exclude, CancellationToken ct)
    {
        var q = string.Create(CultureInfo.InvariantCulture,
            $"[out:json][timeout:20];nwr(around:{radius},{target.Lat:F6},{target.Lon:F6})[\"amenity\"=\"parking\"];out center tags;");
        var body = await web.GetAsync(OverpassUrl, Ttl, "data=" + Uri.EscapeDataString(q), ct);
        if (body is null) return ([], 0);
        using var doc = JsonDocument.Parse(body);

        var lots = new List<ParkingLot>();
        var unnamed = 0;
        foreach (var e in doc.RootElement.GetProperty("elements").EnumerateArray())
        {
            var tags = e.TryGetProperty("tags", out var t) && t.ValueKind == JsonValueKind.Object
                ? t.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString() ?? "")
                : [];
            var access = tags.GetValueOrDefault("access");
            if (access is "private" or "no" or "permit") continue;

            var (lat, lon) = e.TryGetProperty("center", out var c)
                ? (c.GetProperty("lat").GetDouble(), c.GetProperty("lon").GetDouble())
                : (e.GetProperty("lat").GetDouble(), e.GetProperty("lon").GetDouble());

            var name = tags.GetValueOrDefault("name") ?? tags.GetValueOrDefault("name:ja");
            var op = tags.GetValueOrDefault("operator") ?? tags.GetValueOrDefault("brand");
            if (name is null && op is null) { unnamed++; continue; }
            if (exclude is not null && exclude.IsMatch($"{name} {op} {tags.GetValueOrDefault("brand")}")) continue;

            var d = Geo.DistanceM(target.Lat, target.Lon, lat, lon);
            var fee = tags.GetValueOrDefault("fee") switch { "yes" => "有料", "no" => "無料", _ => null };
            var charge = tags.GetValueOrDefault("charge");
            var notes = new List<string>();
            if (access == "customers") notes.Add("利用者（買い物客など）専用");
            if (tags.GetValueOrDefault("parking") is { } kind) notes.Add(kind switch
            {
                "multi-storey" => "立体駐車場",
                "underground" => "地下駐車場",
                "surface" => "平面駐車場",
                "rooftop" => "屋上駐車場",
                _ => kind,
            });
            if (tags.GetValueOrDefault("maxheight") is { } mh) notes.Add($"高さ制限 {mh}m");

            lots.Add(new ParkingLot
            {
                Operator = op ?? Name,
                Id = $"{e.GetProperty("type").GetString()}/{e.GetProperty("id").GetInt64()}",
                Name = name ?? op!,
                Lat = lat,
                Lon = lon,
                DistanceM = (int)Math.Round(d),
                WalkMinutes = Geo.WalkMinutes(d),
                Hours = tags.GetValueOrDefault("opening_hours"),
                Capacity = tags.GetValueOrDefault("capacity") is { } cap ? $"{cap}台" : null,
                Fees = charge is not null || fee is not null ? [new Fee("", [charge ?? fee!], [])] : null,
                Note = notes.Count > 0 ? string.Join("・", notes) : null,
                Url = $"https://www.openstreetmap.org/{e.GetProperty("type").GetString()}/{e.GetProperty("id").GetInt64()}",
            });
        }
        return (lots.OrderBy(l => l.DistanceM).Take(limit).ToList(), unnamed);
    }
}
