using System.Globalization;
using System.Text.RegularExpressions;

namespace DicomTestKit.Scenarios;

public static class DateExpr
{
    /// <summary>Accepts today, yyyy-MM-dd, yyyyMMdd, or a relative offset like -2y, -6m, -30d, -1y3m.</summary>
    public static DateOnly Parse(string s, DateOnly? relativeTo = null)
    {
        var today = relativeTo ?? DateOnly.FromDateTime(DateTime.Today);
        s = s.Trim().ToLowerInvariant();
        if (s is "" or "today" or "0") return today;
        if (DateOnly.TryParseExact(s, ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            return d;
        var m = Regex.Match(s, @"^([+-])((?:\d+[ymwd])+)$");
        if (!m.Success) throw new FormatException($"Invalid date '{s}' (use today, 2024-05-01, or -1y / -6m / -30d)");
        int sign = m.Groups[1].Value == "-" ? -1 : 1;
        var result = today;
        foreach (Match part in Regex.Matches(m.Groups[2].Value, @"(\d+)([ymwd])"))
        {
            int n = int.Parse(part.Groups[1].Value) * sign;
            result = part.Groups[2].Value switch
            {
                "y" => result.AddYears(n),
                "m" => result.AddMonths(n),
                "w" => result.AddDays(7 * n),
                _ => result.AddDays(n),
            };
        }
        return result;
    }

}
