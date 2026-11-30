using System.Text.Json;
using System.Text.Json.Serialization;

namespace DicomTestKit.Net;

public sealed record DicomTarget(string Name, string AeTitle, string Host, int Port)
{
    public override string ToString() => $"{AeTitle}@{Host}:{Port}";
}

/// <summary>
/// Named DICOM peers. Built-in defaults match the Aspire dev environment; a dicomtestkit.json file
/// (current dir, then ~/.dicomtestkit/config.json, or --config) adds or overrides entries:
/// <code>{ "callingAe": "DTK_SCU", "listenAe": "DTK_SCP", "listenPort": 11199,
///   "targets": { "lab-pacs": { "ae": "PACS", "host": "10.0.0.5", "port": 104 } } }</code>
/// </summary>
public sealed class TargetConfig
{
    public string CallingAe { get; set; } = "DTK_SCU";
    public string ListenAe { get; set; } = "DTK_SCP";
    public int ListenPort { get; set; } = 11199;
    public string Hl7Host { get; set; } = "localhost";
    public int Hl7Port { get; set; } = 2575;
    public Dictionary<string, TargetEntry> Targets { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public sealed class TargetEntry
    {
        [JsonPropertyName("ae")] public string Ae { get; set; } = "";
        [JsonPropertyName("host")] public string Host { get; set; } = "localhost";
        [JsonPropertyName("port")] public int Port { get; set; } = 104;
    }

    public static IReadOnlyDictionary<string, DicomTarget> BuiltIn { get; } = new Dictionary<string, DicomTarget>(StringComparer.OrdinalIgnoreCase)
    {
        ["archive"] = new("archive", "ARCHIVE_SCP", "localhost", 11112),
        ["archive-qr"] = new("archive-qr", "ARCHIVE_QR", "localhost", 11120),
        ["remote-1"] = new("remote-1", "REMOTE_AGENT_1", "localhost", 11113),
        ["remote-2"] = new("remote-2", "REMOTE_AGENT_2", "localhost", 11114),
        ["remote-3"] = new("remote-3", "REMOTE_AGENT_3", "localhost", 11115),
        ["test-pacs-1"] = new("test-pacs-1", "TEST_PACS_1", "localhost", 10104),
        ["test-pacs-2"] = new("test-pacs-2", "TEST_PACS_2", "localhost", 10105),
        ["test-pacs-3"] = new("test-pacs-3", "TEST_PACS_3", "localhost", 10106),
    };

    public string? LoadedFrom { get; private set; }

    public static TargetConfig Load(string? explicitPath = null)
    {
        var candidates = explicitPath is not null
            ? [explicitPath]
            : new[]
            {
                Path.Combine(Environment.CurrentDirectory, "dicomtestkit.json"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dicomtestkit", "config.json"),
            };
        foreach (var path in candidates)
        {
            if (!File.Exists(path))
            {
                if (explicitPath is not null) throw new FileNotFoundException($"Config file not found: {path}");
                continue;
            }
            var cfg = JsonSerializer.Deserialize<TargetConfig>(File.ReadAllText(path), new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                ReadCommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true,
            }) ?? new TargetConfig();
            cfg.Targets = new Dictionary<string, TargetEntry>(cfg.Targets, StringComparer.OrdinalIgnoreCase);
            cfg.LoadedFrom = path;
            return cfg;
        }
        return new TargetConfig();
    }

    public IEnumerable<DicomTarget> All()
    {
        var merged = new Dictionary<string, DicomTarget>(BuiltIn.ToDictionary(), StringComparer.OrdinalIgnoreCase);
        foreach (var (name, t) in Targets) merged[name] = new DicomTarget(name, t.Ae, t.Host, t.Port);
        return merged.Values.OrderBy(t => t.Name);
    }

    /// <summary>Resolve "name" or "AE@host:port" (port defaults to 104, host to localhost).</summary>
    public DicomTarget Resolve(string spec)
    {
        if (Targets.TryGetValue(spec, out var e)) return new DicomTarget(spec, e.Ae, e.Host, e.Port);
        if (BuiltIn.TryGetValue(spec, out var b)) return b;
        var at = spec.IndexOf('@');
        if (at > 0)
        {
            var ae = spec[..at];
            var rest = spec[(at + 1)..];
            var colon = rest.LastIndexOf(':');
            var host = colon >= 0 ? rest[..colon] : rest;
            var port = colon >= 0 ? int.Parse(rest[(colon + 1)..]) : 104;
            return new DicomTarget(spec, ae, host.Length == 0 ? "localhost" : host, port);
        }
        throw new ArgumentException(
            $"Unknown target '{spec}'. Use a name ({string.Join(", ", All().Select(t => t.Name))}) or AE@host:port.");
    }
}
