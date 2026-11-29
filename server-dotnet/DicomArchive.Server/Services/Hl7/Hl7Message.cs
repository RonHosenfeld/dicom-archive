using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace DicomArchive.Server.Services.Hl7;

/// <summary>A message that cannot be parsed as HL7 v2 (answered with ACK code AE).</summary>
public sealed class Hl7FormatException(string message) : Exception(message);

/// <summary>Delimiters declared in MSH-1 / MSH-2 (defaults: | ^ ~ \ &amp;).</summary>
public sealed record Hl7Encoding(char Field, char Component, char Repetition, char Escape, char SubComponent)
{
    public static readonly Hl7Encoding Default = new('|', '^', '~', '\\', '&');

    /// <summary>The encoding characters as they appear in MSH-2.</summary>
    public string EncodingCharacters => $"{Component}{Repetition}{Escape}{SubComponent}";
}

/// <summary>
/// Minimal, dependency-free HL7 v2 parser: segments, fields, repetitions, components,
/// sub-components and escape sequences, with delimiters taken from the message's own MSH.
/// Accepts \r, \n or \r\n segment terminators (interface engines vary).
///
///   msg.Get("PID-3[2].4.1")   → PID, field 3, second repetition, component 4, sub-component 1
///   msg["OBR"]!.Field(4).Component(2)
/// </summary>
public sealed partial class Hl7Message
{
    [GeneratedRegex(@"^[A-Z][A-Z0-9]{2}$")]
    private static partial Regex SegmentIdRegex();

    [GeneratedRegex(@"^(?<seg>[A-Z][A-Z0-9]{2})-(?<field>\d+)(\[(?<rep>\d+)\])?(\.(?<comp>\d+))?(\.(?<sub>\d+))?$")]
    private static partial Regex PathRegex();

    public Hl7Encoding Encoding { get; }
    public IReadOnlyList<Hl7Segment> Segments { get; }

    private Hl7Message(Hl7Encoding encoding, List<Hl7Segment> segments)
    {
        Encoding = encoding;
        Segments = segments;
    }

    public static Hl7Message Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.TrimStart('﻿', '\v', ' ', '\r', '\n', '\t').TrimEnd('\x1c', '\r', '\n', ' ', '\0');

        if (text.Length < 8 || !text.StartsWith("MSH", StringComparison.Ordinal))
            throw new Hl7FormatException("Message must start with an MSH segment");

        var fieldSep = text[3];
        var encEnd = text.IndexOf(fieldSep, 4);
        var encChars = encEnd < 0 ? text[4..] : text[4..encEnd];
        if (encChars.Length < 2 || char.IsLetterOrDigit(fieldSep))
            throw new Hl7FormatException("MSH-1/MSH-2 do not declare valid encoding characters");

        // MSH-2 carries component, repetition, escape, sub-component (v2.7 adds truncation).
        var d = Hl7Encoding.Default;
        var encoding = new Hl7Encoding(
            fieldSep,
            encChars[0],
            encChars.Length > 1 ? encChars[1] : d.Repetition,
            encChars.Length > 2 ? encChars[2] : d.Escape,
            encChars.Length > 3 ? encChars[3] : d.SubComponent);

        var segments = new List<Hl7Segment>();
        foreach (var line in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var raw = line.TrimEnd();
            if (raw.Length == 0) continue;
            var id = raw.Length >= 3 ? raw[..3] : raw;
            if (!SegmentIdRegex().IsMatch(id) || (raw.Length > 3 && raw[3] != fieldSep))
                throw new Hl7FormatException($"Invalid segment '{(raw.Length > 20 ? raw[..20] + "…" : raw)}'");
            segments.Add(new Hl7Segment(raw, encoding));
        }
        return new Hl7Message(encoding, segments);
    }

    public Hl7Segment? this[string id] => Segments.FirstOrDefault(s => s.Id == id);
    public IEnumerable<Hl7Segment> All(string id) => Segments.Where(s => s.Id == id);

    public string? MessageType        => Get("MSH-9.1");
    public string? TriggerEvent       => Get("MSH-9.2");
    public string? ControlId          => Get("MSH-10");
    public string? ProcessingId       => Get("MSH-11");
    public string? Version            => Get("MSH-12");
    public string? SendingApplication => Get("MSH-3");
    public string? SendingFacility    => Get("MSH-4");

    /// <summary>Value at a path such as "OBR-4.2" or "PID-3[2].4.1", from the first matching segment.</summary>
    public string? Get(string path) => Hl7Path.Get(Segments, path);

    internal static Match ParsePath(string path) => PathRegex().Match(path);
}

/// <summary>Resolves "SEG-field[rep].comp.sub" paths against a set of segments.</summary>
public static class Hl7Path
{
    public static bool IsValid(string path) => Hl7Message.ParsePath(path.Trim()).Success;

    public static string? Get(IEnumerable<Hl7Segment> segments, string path)
    {
        var m = Hl7Message.ParsePath(path.Trim());
        if (!m.Success) throw new ArgumentException($"Invalid HL7 path '{path}' (expected e.g. OBR-18 or PID-3[1].4.1)");

        var seg = segments.FirstOrDefault(s => s.Id == m.Groups["seg"].Value);
        if (seg is null) return null;

        var field = seg.Field(int.Parse(m.Groups["field"].Value));
        if (m.Groups["rep"].Success) field = field.Repetition(int.Parse(m.Groups["rep"].Value));
        var comp = m.Groups["comp"].Success ? int.Parse(m.Groups["comp"].Value) : 1;
        var sub  = m.Groups["sub"].Success ? int.Parse(m.Groups["sub"].Value) : 0;
        return sub > 0 ? field.Component(comp, sub) : field.Component(comp);
    }
}

public sealed class Hl7Segment
{
    private readonly string[] _fields; // _fields[n] = raw field n in HL7 numbering; [0] = segment id
    private readonly Hl7Encoding _enc;

    public string Id { get; }

    internal Hl7Segment(string raw, Hl7Encoding enc)
    {
        _enc = enc;
        var parts = raw.Split(enc.Field);
        Id = parts[0];
        if (Id == "MSH")
        {
            // MSH-1 is the field separator itself, so MSH numbering is shifted by one.
            _fields = new string[parts.Length + 1];
            _fields[0] = "MSH";
            _fields[1] = enc.Field.ToString();
            Array.Copy(parts, 1, _fields, 2, parts.Length - 1);
        }
        else
        {
            _fields = parts;
        }
    }

    /// <summary>Number of the last field present (fields beyond it are empty).</summary>
    public int FieldCount => _fields.Length - 1;

    public Hl7Field Field(int n) =>
        new(n > 0 && n < _fields.Length ? _fields[n] : "", _enc, literal: Id == "MSH" && n is 1 or 2);

    public string? this[int n] => Field(n).Value;
}

/// <summary>One field occurrence. Components / repetitions are split on demand; values are unescaped.</summary>
public readonly struct Hl7Field
{
    private readonly string _raw;
    private readonly Hl7Encoding _enc;
    private readonly bool _literal;

    internal Hl7Field(string raw, Hl7Encoding enc, bool literal = false)
    {
        _raw = raw ?? "";
        _enc = enc;
        _literal = literal;
    }

    public string Raw => _raw;
    public bool IsEmpty => _raw.Length == 0;
    /// <summary>HL7 explicit null ("") — "delete the existing value".</summary>
    public bool IsExplicitNull => _raw == "\"\"";

    public IReadOnlyList<Hl7Field> Repetitions
    {
        get
        {
            if (_literal || _raw.Length == 0) return [this];
            var enc = _enc;
            return _raw.Split(enc.Repetition).Select(r => new Hl7Field(r, enc)).ToList();
        }
    }

    /// <summary>1-based repetition; an empty field if absent.</summary>
    public Hl7Field Repetition(int r)
    {
        var reps = Repetitions;
        return r >= 1 && r <= reps.Count ? reps[r - 1] : new Hl7Field("", _enc);
    }

    /// <summary>Unescaped component (1-based) of the first repetition; null when empty.</summary>
    public string? Component(int c) => Component(c, 0);

    /// <summary>Unescaped sub-component (1-based) of a component; sub = 0 returns the whole component.</summary>
    public string? Component(int c, int sub)
    {
        if (_literal) return c == 1 ? _raw : null;
        var first = _raw.Split(_enc.Repetition)[0];
        var comps = first.Split(_enc.Component);
        if (c < 1 || c > comps.Length) return null;
        var value = comps[c - 1];
        if (sub > 0)
        {
            var subs = value.Split(_enc.SubComponent);
            if (sub > subs.Length) return null;
            value = subs[sub - 1];
        }
        if (value.Length == 0 || value == "\"\"") return null;
        return Hl7Escape.Decode(value, _enc);
    }

    /// <summary>First component, unescaped.</summary>
    public string? Value => Component(1);

    public override string ToString() => _raw;
}

/// <summary>HL7 escape sequences: \F\ \S\ \T\ \R\ \E\ \.br\ \Xhh..\ (formatting codes are dropped).</summary>
public static class Hl7Escape
{
    public static string Decode(string value, Hl7Encoding enc)
    {
        if (value.IndexOf(enc.Escape) < 0) return value;
        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch != enc.Escape) { sb.Append(ch); continue; }

            var end = value.IndexOf(enc.Escape, i + 1);
            if (end < 0) { sb.Append(value, i, value.Length - i); break; } // unterminated: keep literally
            var code = value[(i + 1)..end];
            switch (code)
            {
                case "F": sb.Append(enc.Field); break;
                case "S": sb.Append(enc.Component); break;
                case "T": sb.Append(enc.SubComponent); break;
                case "R": sb.Append(enc.Repetition); break;
                case "E": sb.Append(enc.Escape); break;
                case ".br": sb.Append('\n'); break;
                default:
                    if (code.Length > 1 && code[0] == 'X' && code.Length % 2 == 1 &&
                        code[1..].All(Uri.IsHexDigit))
                    {
                        for (int h = 1; h < code.Length; h += 2)
                            sb.Append((char)Convert.ToByte(code.Substring(h, 2), 16));
                    }
                    // \H\ \N\ \.sp\ \.in\ \Cxx\ \Mxx\ \Z..\ — formatting / charset hints: dropped
                    break;
            }
            i = end;
        }
        return sb.ToString();
    }

    public static string Encode(string value, Hl7Encoding enc)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            if      (ch == enc.Escape)       sb.Append(enc.Escape).Append('E').Append(enc.Escape);
            else if (ch == enc.Field)        sb.Append(enc.Escape).Append('F').Append(enc.Escape);
            else if (ch == enc.Component)    sb.Append(enc.Escape).Append('S').Append(enc.Escape);
            else if (ch == enc.SubComponent) sb.Append(enc.Escape).Append('T').Append(enc.Escape);
            else if (ch == enc.Repetition)   sb.Append(enc.Escape).Append('R').Append(enc.Escape);
            else if (ch is '\r' or '\n')     sb.Append(' ');
            else sb.Append(ch);
        }
        return sb.ToString();
    }
}

/// <summary>HL7 DT / DTM values: YYYY[MM[DD[HH[MM[SS[.S…]]]]]][+/-ZZZZ].</summary>
public static class Hl7DateTime
{
    public static DateOnly? ParseDate(string? value)
    {
        var dt = Parse(value, TimeZoneInfo.Utc);
        if (dt is null) return null;
        // A date (no time) must not shift across midnight because of a zone conversion.
        var digits = value!.Trim();
        return new DateOnly(int.Parse(digits[..4]), digits.Length >= 6 ? int.Parse(digits[4..6]) : 1,
                            digits.Length >= 8 ? int.Parse(digits[6..8]) : 1);
    }

    /// <summary>Parses a DTM; values without an explicit offset are interpreted in <paramref name="assumeZone"/>.</summary>
    public static DateTimeOffset? Parse(string? value, TimeZoneInfo assumeZone)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();

        TimeSpan? offset = null;
        var signPos = v.IndexOfAny(['+', '-'], 4);
        if (signPos > 0)
        {
            var z = v[(signPos + 1)..];
            if (z.Length != 4 || !z.All(char.IsAsciiDigit)) return null;
            offset = new TimeSpan(int.Parse(z[..2]), int.Parse(z[2..]), 0) * (v[signPos] == '-' ? -1 : 1);
            v = v[..signPos];
        }

        var frac = 0.0;
        var dot = v.IndexOf('.');
        if (dot >= 0)
        {
            if (!double.TryParse("0" + v[dot..], NumberStyles.Float, CultureInfo.InvariantCulture, out frac)) return null;
            v = v[..dot];
        }
        if (v.Length < 4 || v.Length > 14 || v.Length % 2 != 0 || !v.All(char.IsAsciiDigit)) return null;

        int P(int start, int dflt) => v.Length >= start + 2 ? int.Parse(v.Substring(start, 2)) : dflt;
        try
        {
            var local = new DateTime(int.Parse(v[..4]), P(4, 1), P(6, 1), P(8, 0), P(10, 0), P(12, 0), DateTimeKind.Unspecified)
                .AddTicks((long)(frac * TimeSpan.TicksPerSecond));
            return new DateTimeOffset(local, offset ?? assumeZone.GetUtcOffset(local));
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    public static string Format(DateTimeOffset value) => value.ToString("yyyyMMddHHmmsszzz", CultureInfo.InvariantCulture).Replace(":", "");
}

/// <summary>Builds the ACK returned for every inbound message.</summary>
public static class Hl7Ack
{
    /// <summary>
    /// code: AA (accepted), AE (error in the message — do not resend unchanged),
    /// AR (rejected / system unavailable — sender should retry).
    /// </summary>
    public static string Build(Hl7Message? incoming, string code, string? text = null)
    {
        var e = incoming?.Encoding ?? Hl7Encoding.Default;
        var f = e.Field;
        var msh = incoming?["MSH"];
        string Raw(int n) => msh?.Field(n).Raw ?? "";
        var trigger = incoming?.TriggerEvent ?? "";
        var version = string.IsNullOrEmpty(Raw(12)) ? "2.5.1" : Raw(12);
        var processing = string.IsNullOrEmpty(Raw(11)) ? "P" : Raw(11);

        var sb = new StringBuilder();
        sb.Append($"MSH{f}{e.EncodingCharacters}{f}DICOM_ARCHIVE{f}ARCHIVE{f}{Raw(3)}{f}{Raw(4)}{f}")
          .Append($"{DateTime.UtcNow:yyyyMMddHHmmss}+0000{f}{f}ACK{e.Component}{trigger}{e.Component}ACK{f}")
          .Append($"ACK{Guid.NewGuid():N}"[..20]).Append($"{f}{processing}{f}{version}\r");
        sb.Append($"MSA{f}{code}{f}{Raw(10)}");
        if (!string.IsNullOrEmpty(text)) sb.Append(f).Append(Hl7Escape.Encode(text, e));
        sb.Append('\r');
        if (code != "AA")
            sb.Append($"ERR{f}{f}{f}207{e.Component}Application internal error{e.Component}HL70357{f}E{f}{f}{f}{f}")
              .Append(Hl7Escape.Encode(text ?? "", e)).Append('\r');
        return sb.ToString();
    }
}
