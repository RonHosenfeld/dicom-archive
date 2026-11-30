using System.Globalization;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services.QueryRetrieve;

public enum QrLevel { Patient, Study, Series, Image }

/// <summary>
/// Translation of DICOM C-FIND matching (PS3.4 C.2.2.2) into query terms: universal matching (empty or "*"),
/// wildcards (* ?) as ILIKE patterns, UID lists, value lists and date ranges.
/// </summary>
public static class QrMatch
{
    public readonly record struct TextMatch(bool Like, string Pattern, string Exact);

    public static QrLevel? ParseLevel(string? s) => (s ?? "").Trim().ToUpperInvariant() switch
    {
        "PATIENT" => QrLevel.Patient,
        "STUDY" => QrLevel.Study,
        "SERIES" => QrLevel.Series,
        "IMAGE" => QrLevel.Image,
        _ => null,
    };

    public static string LevelString(QrLevel l) => l switch
    {
        QrLevel.Patient => "PATIENT", QrLevel.Study => "STUDY", QrLevel.Series => "SERIES", _ => "IMAGE",
    };

    /// <summary>Null = universal match (no constraint).</summary>
    public static TextMatch? Text(string? v)
    {
        v = v?.Trim();
        if (string.IsNullOrEmpty(v) || v.All(c => c == '*')) return null;
        bool like = v.Contains('*') || v.Contains('?');
        var escaped = v.Replace(@"\", @"\\").Replace("%", @"\%").Replace("_", @"\_");
        var pattern = escaped.Replace('*', '%').Replace('?', '_');
        return new TextMatch(like, pattern, v);
    }

    public static string[]? List(string? v)
    {
        var items = (v ?? "").Split('\\', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return items.Length == 0 ? null : items;
    }

    /// <summary>"20240101", "20240101-20241231", "20240101-", "-20241231". Null = no constraint.</summary>
    public static (DateOnly? From, DateOnly? To)? DateRange(string? v)
    {
        v = v?.Trim();
        if (string.IsNullOrEmpty(v)) return null;
        static DateOnly? D(string s) =>
            DateOnly.TryParseExact(s.Trim().Replace(".", ""), "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
        if (!v.Contains('-'))
            return D(v) is { } single ? (single, single) : throw new FormatException($"Invalid date '{v}'");
        var parts = v.Split('-', 2);
        var from = parts[0].Length > 0 ? D(parts[0]) ?? throw new FormatException($"Invalid date '{parts[0]}'") : (DateOnly?)null;
        var to = parts[1].Length > 0 ? D(parts[1]) ?? throw new FormatException($"Invalid date '{parts[1]}'") : (DateOnly?)null;
        return (from, to);
    }
}

/// <summary>IQueryable helpers applying <see cref="QrMatch"/> terms. Values are parameterised.</summary>
public static class QrQueryableExtensions
{
    private sealed class Box<T>(T value) { public T Value = value; }
    private static Expression Param<T>(T value) =>
        Expression.Field(Expression.Constant(new Box<T>(value)), nameof(Box<T>.Value));

    private static readonly System.Reflection.MethodInfo ILike = typeof(NpgsqlDbFunctionsExtensions)
        .GetMethod(nameof(NpgsqlDbFunctionsExtensions.ILike), [typeof(DbFunctions), typeof(string), typeof(string)])!;

    /// <param name="caseInsensitive">Person names: match regardless of case even without wildcards.</param>
    public static IQueryable<T> WhereText<T>(this IQueryable<T> q, Expression<Func<T, string?>> sel, string? dicomValue,
        bool caseInsensitive = false)
    {
        if (QrMatch.Text(dicomValue) is not { } m) return q;
        Expression body = m.Like || caseInsensitive
            ? Expression.Call(ILike, Expression.Constant(EF.Functions), sel.Body, Param(m.Pattern))
            : Expression.Equal(sel.Body, Param<string?>(m.Exact));
        return q.Where(Expression.Lambda<Func<T, bool>>(body, sel.Parameters));
    }

    public static IQueryable<T> WhereIn<T>(this IQueryable<T> q, Expression<Func<T, string?>> sel, string? dicomValue)
    {
        if (QrMatch.List(dicomValue) is not { } list) return q;
        if (list.Length == 1 && (list[0].Contains('*') || list[0].Contains('?'))) return q.WhereText(sel, list[0]);
        var contains = Expression.Call(typeof(Enumerable), nameof(Enumerable.Contains), [typeof(string)],
            Param(list.Select(x => (string?)x).ToArray()), sel.Body);
        return q.Where(Expression.Lambda<Func<T, bool>>(contains, sel.Parameters));
    }

    public static IQueryable<T> WhereDate<T>(this IQueryable<T> q, Expression<Func<T, DateOnly?>> sel, string? dicomValue)
    {
        if (QrMatch.DateRange(dicomValue) is not { } r) return q;
        Expression body = Expression.Constant(true);
        if (r.From is { } f) body = Expression.AndAlso(body, Expression.GreaterThanOrEqual(sel.Body, Param<DateOnly?>(f)));
        if (r.To is { } t) body = Expression.AndAlso(body, Expression.LessThanOrEqual(sel.Body, Param<DateOnly?>(t)));
        return q.Where(Expression.Lambda<Func<T, bool>>(body, sel.Parameters));
    }
}
