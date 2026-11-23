namespace ParkingMcp;

/// <summary>料金の 1 区分（例: 曜日「月～金」、通常料金「08:00-20:00 30分 300円」、最大料金「駐車後24時間 最大料金1400円」）。</summary>
public sealed record Fee(string Days, IReadOnlyList<string> Normal, IReadOnlyList<string> Max);

/// <summary>1 つの駐車場。分からない項目は null。</summary>
public sealed record ParkingLot
{
    public required string Operator { get; init; }
    public required string Id { get; init; }
    public required string Name { get; init; }
    public string? Address { get; init; }
    public double? Lat { get; init; }
    public double? Lon { get; init; }
    public int? DistanceM { get; init; }
    public int? WalkMinutes { get; init; }
    /// <summary>入出庫・営業時間（例: 24時間、06:00～23:00）</summary>
    public string? Hours { get; init; }
    public string? Capacity { get; init; }
    public string? VehicleLimits { get; init; }
    public IReadOnlyList<Fee>? Fees { get; init; }
    /// <summary>料金表の注記（最大料金の適用条件など）</summary>
    public IReadOnlyList<string>? FeeNotes { get; init; }
    /// <summary>満空（空車・満車・混雑）。取れないときは null</summary>
    public string? Vacancy { get; init; }
    public IReadOnlyList<string>? Features { get; init; }
    public IReadOnlyList<string>? Payments { get; init; }
    public string? Note { get; init; }
    public string? Url { get; init; }
}
