using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol;

namespace ParkingMcp;

/// <summary>地点。Label は住所検索などで当たった名前、Source はどこで座標にしたか。</summary>
public sealed record Place(double Lat, double Lon, string Label, string Source);

/// <summary>市区町村コード（例: 40133）と町字（例: 舞鶴三丁目）。</summary>
public sealed record Municipality(string MuniCode, string Town);

/// <summary>
/// 住所・施設名を緯度経度にする。住所は国土地理院の住所検索、施設名は OpenStreetMap の Nominatim
/// （利用規約で 1 秒に 1 回まで・用途の分かる User-Agent が必要）を使う。
/// </summary>
public sealed partial class Geocoder(Web web)
{
    private static readonly TimeSpan Ttl = TimeSpan.FromDays(7);

    private static readonly string[] Prefectures =
    [
        "北海道", "青森県", "岩手県", "宮城県", "秋田県", "山形県", "福島県", "茨城県", "栃木県", "群馬県", "埼玉県", "千葉県", "東京都", "神奈川県",
        "新潟県", "富山県", "石川県", "福井県", "山梨県", "長野県", "岐阜県", "静岡県", "愛知県", "三重県", "滋賀県", "京都府", "大阪府", "兵庫県",
        "奈良県", "和歌山県", "鳥取県", "島根県", "岡山県", "広島県", "山口県", "徳島県", "香川県", "愛媛県", "高知県", "福岡県", "佐賀県", "長崎県",
        "熊本県", "大分県", "宮崎県", "鹿児島県", "沖縄県",
    ];

    /// <summary>都道府県コード（1〜47）から名前。</summary>
    public static string PrefectureName(int code) => code is >= 1 and <= 47 ? Prefectures[code - 1] : "";

    public async Task<Place> GeocodeAsync(string place, CancellationToken ct)
    {
        place = place.Trim();
        if (place.Length == 0) throw new McpException("場所（住所・施設名・緯度,経度）を指定してください。");

        var m = LatLon().Match(place);
        if (m.Success)
            return new Place(double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
                double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), place, "緯度経度");

        if (LooksLikeAddress(place))
        {
            var p = await GsiAsync(place, ct);
            if (p is not null) return p;
        }
        // 施設名は Nominatim だけ。国土地理院の住所検索は施設名だと似た地名（「福岡大学」→ 岩手県二戸市福岡）を返すので使わない
        var n = await NominatimAsync(place, ct);
        if (n is not null) return n;
        throw new McpException($"「{place}」の場所が分かりませんでした。施設名は当たらないことが多いので、住所（都道府県から）か「緯度,経度」で指定してください。");
    }

    /// <summary>駐車場の住所を座標にする（国土地理院）。見つからなければ null。</summary>
    public Task<Place?> GeocodeAddressAsync(string address, CancellationToken ct) => GsiAsync(address, ct);

    /// <summary>座標から市区町村コードと町字（国土地理院の逆ジオコーダ）。</summary>
    public async Task<Municipality?> ReverseAsync(double lat, double lon, CancellationToken ct)
    {
        var url = string.Create(CultureInfo.InvariantCulture,
            $"https://mreversegeocoder.gsi.go.jp/reverse-geocoder/LonLatToAddress?lat={lat:F6}&lon={lon:F6}");
        var body = await web.GetAsync(url, Ttl, ct);
        if (body is null) return null;
        using var doc = JsonDocument.Parse(body);
        if (!doc.RootElement.TryGetProperty("results", out var r) || r.ValueKind != JsonValueKind.Object) return null;
        var code = r.TryGetProperty("muniCd", out var c) ? c.GetString() ?? "" : "";
        var town = r.TryGetProperty("lv01Nm", out var t) ? t.GetString() ?? "" : "";
        // 先頭の 0 が落ちていることがある（例: 1101 → 01101）
        if (code.Length == 4) code = "0" + code;
        return code.Length == 5 ? new Municipality(code, town == "－" ? "" : town) : null;
    }

    private async Task<Place?> GsiAsync(string address, CancellationToken ct)
    {
        var q = Normalize(address);
        var body = await web.GetAsync($"https://msearch.gsi.go.jp/address-search/AddressSearch?q={Uri.EscapeDataString(q)}", Ttl, ct);
        if (body is null) return null;
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        // 都道府県から書かれた住所なら、同じ都道府県の結果だけを使う
        var pref = Prefectures.FirstOrDefault(p => q.StartsWith(p, StringComparison.Ordinal));
        foreach (var f in doc.RootElement.EnumerateArray())
        {
            var title = f.GetProperty("properties").GetProperty("title").GetString() ?? "";
            if (pref is not null && !title.StartsWith(pref, StringComparison.Ordinal)) continue;
            var coords = f.GetProperty("geometry").GetProperty("coordinates");
            return new Place(coords[1].GetDouble(), coords[0].GetDouble(), title, "国土地理院 住所検索");
        }
        return null;
    }

    private async Task<Place?> NominatimAsync(string query, CancellationToken ct)
    {
        var url = $"https://nominatim.openstreetmap.org/search?format=jsonv2&limit=10&countrycodes=jp&accept-language=ja&q={Uri.EscapeDataString(query)}";
        var body = await web.GetAsync(url, Ttl, ct);
        if (body is null) return null;
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        // Nominatim は日本語の語の区切りが苦手で、まったく別の場所を返すことがある（「福岡大学」→ 岡山県の洞窟など）。
        // 名前が検索語（の最初の語）を含むか、検索語が名前を含むものだけを採用する
        var key = Squash(query.Split([' ', '　'], StringSplitOptions.RemoveEmptyEntries)[0]);
        foreach (var r in doc.RootElement.EnumerateArray())
        {
            var name = Squash(r.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "");
            if (name.Length < 2 || !(name.Contains(key, StringComparison.Ordinal) || key.Contains(name, StringComparison.Ordinal))) continue;
            return new Place(
                double.Parse(r.GetProperty("lat").GetString()!, CultureInfo.InvariantCulture),
                double.Parse(r.GetProperty("lon").GetString()!, CultureInfo.InvariantCulture),
                r.TryGetProperty("display_name", out var d) ? d.GetString() ?? query : query,
                "OpenStreetMap Nominatim");
        }
        return null;

        static string Squash(string s) => Regex.Replace(s.Normalize(NormalizationForm.FormKC), @"\s+", "");
    }

    private static bool LooksLikeAddress(string s) =>
        Prefectures.Any(p => s.StartsWith(p, StringComparison.Ordinal)) || AddressPattern().IsMatch(Normalize(s));

    /// <summary>全角の英数字・ハイフンを半角に、「〒123-4567」を取り除く。</summary>
    public static string Normalize(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s.Normalize(NormalizationForm.FormKC))
            sb.Append(ch is 'ー' or '−' or '‐' or '―' or '－' ? '-' : ch);
        var r = Postal().Replace(sb.ToString(), "").Trim();
        // 「一丁目」の「ー」を戻してしまわないよう、数字の間のハイフンだけを残す
        return HyphenAfterKana().Replace(r, m => m.Value.Replace('-', 'ー'));
    }

    [GeneratedRegex(@"^\s*(-?\d{1,2}\.\d+)\s*[,、 ]\s*(-?\d{1,3}\.\d+)\s*$")]
    private static partial Regex LatLon();

    [GeneratedRegex(@"[市区町村郡].*\d")]
    private static partial Regex AddressPattern();

    [GeneratedRegex(@"〒?\s*\d{3}-\d{4}")]
    private static partial Regex Postal();

    // カタカナの直後のハイフンは長音（例: センター）
    [GeneratedRegex(@"[\p{IsKatakana}]-+")]
    private static partial Regex HyphenAfterKana();
}
