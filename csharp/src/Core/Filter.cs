using System.Globalization;

namespace Forwarder.Core;

/// <summary>Какие посты пересылать: типы, даты (по часам компьютера, включительно), слова (без учёта регистра).</summary>
public sealed record Filter(HashSet<string> Types, DateOnly? From = null, DateOnly? To = null,
    IReadOnlyList<string>? Include = null, IReadOnlyList<string>? Exclude = null)
{
    private static readonly string[] DateFormats = ["yyyy-MM-dd", "dd.MM.yyyy", "d.M.yyyy", "dd.MM.yy"];

    public IReadOnlyList<string> Include { get; init; } = Include ?? [];
    public IReadOnlyList<string> Exclude { get; init; } = Exclude ?? [];

    public bool AllTypes => MsgTypes.All.All(t => Types.Contains(t.Code));
    public bool HasWords => Include.Count > 0 || Exclude.Count > 0;
    public bool HasDates => From != null || To != null;
    public bool IsEmpty => AllTypes && !HasWords && !HasDates;

    private static DateOnly Day(DateTime utc) => DateOnly.FromDateTime(DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToLocalTime());
    public bool TooOld(DateTime utc) => From is { } d && Day(utc) < d;
    public bool TooNew(DateTime utc) => To is { } d && Day(utc) > d;

    /// <summary>Начало первого дня в UTC, чтобы сразу перейти к нужному месту истории.</summary>
    public DateTime? FromUtc() =>
        From?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime().AddSeconds(-1);

    public bool TextOk(string text)
    {
        bool Has(string w) => text.Contains(w, StringComparison.CurrentCultureIgnoreCase);
        return (Include.Count == 0 || Include.Any(Has)) && !Exclude.Any(Has);
    }

    public string Describe()
    {
        var parts = new List<string>();
        if (!AllTypes) parts.Add("типы: " + MsgTypes.Label(Types));
        parts.AddRange(DescribeRest());
        return parts.Count == 0 ? "все сообщения" : string.Join("; ", parts);
    }

    /// <summary>Описание без типов.</summary>
    public List<string> DescribeRest()
    {
        var parts = new List<string>();
        if (HasDates) parts.Add($"даты {From?.ToString("dd.MM.yyyy") ?? "…"} – {To?.ToString("dd.MM.yyyy") ?? "…"}");
        if (Include.Count > 0) parts.Add("со словами: " + string.Join(", ", Include));
        if (Exclude.Count > 0) parts.Add("без слов: " + string.Join(", ", Exclude));
        return parts;
    }

    public static bool TryDate(string? value, out DateOnly? date)
    {
        date = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (!DateOnly.TryParseExact(value.Trim(), DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return false;
        date = d;
        return true;
    }

    /// <summary>«скидка, акция,  промокод» → список слов.</summary>
    public static List<string> Words(string? value) =>
        [.. (value ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)];
}
