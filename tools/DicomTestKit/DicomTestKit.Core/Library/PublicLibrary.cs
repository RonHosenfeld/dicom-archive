using System.IO.Compression;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using FellowOakDicom;

namespace DicomTestKit.Library;

/// <summary>A curated slice of a public, de-identified collection on The Cancer Imaging Archive.</summary>
public sealed record CatalogEntry(
    string Id, string Collection, string Title, string Notes,
    string? Modality = null, string? SeriesDescriptionContains = null, string[]? ExcludeModalities = null,
    bool NonCommercial = false, int DefaultStudies = 2, int DefaultMaxStudyMb = 400);

public sealed record CachedStudy(string StudyUid, string PatientId, string? Date, int Series, int Instances, long Bytes, string Path);

public sealed record LibraryMeta
{
    public string Id { get; init; } = "";
    public string Collection { get; init; } = "";
    public string? License { get; init; }
    public string? LicenseUri { get; init; }
    public string? CollectionUri { get; init; }
    public DateTime FetchedAt { get; init; }
    public List<CachedStudy> Studies { get; init; } = [];
}

/// <summary>
/// Downloads small, curated sets of real de-identified studies from TCIA's public NBIA API (no account
/// needed) into a local cache (~/.dicomtestkit/library). Each download is extracted into a fresh temp
/// folder, every file is parsed with fo-dicom and re-saved under UID-derived names, so nothing from the
/// archive's own file names is trusted. Studies are always re-identified when sent.
/// </summary>
public sealed class PublicLibrary(string? root = null)
{
    public const string ApiBase = "https://services.cancerimagingarchive.net/nbia-api/services/v1/";

    public string Root { get; } = root ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dicomtestkit", "library");

    public static readonly IReadOnlyList<CatalogEntry> Catalog =
    [
        new("cmmd", "CMMD", "Chinese Mammography Database: 2D FFDM",
            "Full-field digital mammograms (CC/MLO). Small studies, good for 2D priors.", Modality: "MG", DefaultStudies: 4, DefaultMaxStudyMb: 60),
        new("duke-dbt", "Breast-Cancer-Screening-DBT", "Duke breast cancer screening DBT",
            "Real digital breast tomosynthesis reconstructions (Hologic). Large: 100-600 MB per study.",
            Modality: "MG", NonCommercial: true, DefaultStudies: 1, DefaultMaxStudyMb: 300),
        new("cbis-ddsm", "CBIS-DDSM", "Curated Breast Imaging Subset of DDSM: digitized film",
            "Scanned film mammograms (full images only). Different look from digital MG.",
            Modality: "MG", SeriesDescriptionContains: "full mammogram", DefaultStudies: 3, DefaultMaxStudyMb: 80),
        new("lidc-ct", "LIDC-IDRI", "LIDC-IDRI thoracic CT",
            "Diagnostic and screening chest CT (segmentation and SR objects skipped).",
            Modality: "CT", ExcludeModalities: ["SEG", "SR"], DefaultStudies: 1, DefaultMaxStudyMb: 150),
    ];

    public static CatalogEntry Find(string id) =>
        Catalog.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException($"Unknown library entry '{id}'. Available: {string.Join(", ", Catalog.Select(c => c.Id))}");

    public string EntryDir(string id) => Path.Combine(Root, id);
    private string MetaPath(string id) => Path.Combine(EntryDir(id), "library.json");

    public LibraryMeta? Load(string id)
    {
        var p = MetaPath(id);
        return File.Exists(p) ? JsonSerializer.Deserialize<LibraryMeta>(File.ReadAllText(p), Json) : null;
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record NbiaSeries(
        string SeriesInstanceUID, string StudyInstanceUID, string? Modality, string? SeriesDate, string? PatientID,
        string? SeriesDescription, int? ImageCount, long? FileSize, string? LicenseName, string? LicenseURI, string? CollectionURI);

    private static HttpClient NewClient()
    {
        var http = new HttpClient { BaseAddress = new Uri(ApiBase), Timeout = TimeSpan.FromMinutes(30) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DicomTestKit/1.0");   // generic client name, no user details
        return http;
    }

    /// <summary>Choose and download studies. Already-cached studies are kept and count toward the total.</summary>
    public async Task<LibraryMeta> FetchAsync(CatalogEntry entry, int studies, int maxStudyMb, int seed,
        Action<string>? log = null, CancellationToken ct = default)
    {
        using var http = NewClient();
        log?.Invoke($"Listing {entry.Collection} series ...");
        var series = await http.GetFromJsonAsync<List<NbiaSeries>>(
            $"getSeries?Collection={Uri.EscapeDataString(entry.Collection)}", ct) ?? [];
        var usable = series.Where(s =>
                (entry.ExcludeModalities is null || !entry.ExcludeModalities.Contains(s.Modality ?? "", StringComparer.OrdinalIgnoreCase))
                && (entry.SeriesDescriptionContains is null ||
                    (s.SeriesDescription ?? "").Contains(entry.SeriesDescriptionContains, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var candidates = usable.GroupBy(s => s.StudyInstanceUID)
            .Where(g => entry.Modality is null || g.Any(s => string.Equals(s.Modality, entry.Modality, StringComparison.OrdinalIgnoreCase)))
            .Select(g => (Study: g.Key, Series: g.ToList(), Bytes: g.Sum(s => s.FileSize ?? 0)))
            .Where(c => c.Bytes > 0 && c.Bytes <= maxStudyMb * 1024L * 1024L)
            .OrderBy(c => c.Study, StringComparer.Ordinal)
            .ToList();
        if (candidates.Count == 0)
            throw new InvalidOperationException($"No {entry.Collection} studies under {maxStudyMb} MB; raise --max-study-mb");

        var meta = Load(entry.Id) ?? new LibraryMeta { Id = entry.Id, Collection = entry.Collection };
        var have = meta.Studies.Select(s => s.StudyUid).ToHashSet();
        var rng = new Random(seed);
        var pick = candidates.Where(c => !have.Contains(c.Study)).OrderBy(_ => rng.Next())
            .Take(Math.Max(0, studies - meta.Studies.Count)).ToList();
        var first = series.FirstOrDefault();
        meta = meta with
        {
            License = first?.LicenseName, LicenseUri = first?.LicenseURI, CollectionUri = first?.CollectionURI,
            FetchedAt = DateTime.UtcNow,
        };
        Directory.CreateDirectory(EntryDir(entry.Id));

        foreach (var (study, studySeries, bytes) in pick)
        {
            log?.Invoke($"Study {study} ({studySeries.Count} series, {bytes / 1048576.0:0.0} MB)");
            var studyDir = Path.Combine(EntryDir(entry.Id), Safe(study));
            int instances = 0; long stored = 0;
            foreach (var s in studySeries)
            {
                ct.ThrowIfCancellationRequested();
                var (n, b) = await DownloadSeriesAsync(http, s.SeriesInstanceUID, studyDir, ct);
                instances += n; stored += b;
                log?.Invoke($"  series {s.Modality} {s.SeriesDescription} -> {n} file(s)");
            }
            meta.Studies.Add(new CachedStudy(study, studySeries[0].PatientID ?? "", studySeries[0].SeriesDate?[..Math.Min(10, studySeries[0].SeriesDate!.Length)],
                studySeries.Count, instances, stored, studyDir));
            File.WriteAllText(MetaPath(entry.Id), JsonSerializer.Serialize(meta, Json));   // progress survives interruption
        }
        File.WriteAllText(MetaPath(entry.Id), JsonSerializer.Serialize(meta, Json));
        return meta;
    }

    private static string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c == '.' ? c : '_'));

    private static async Task<(int Files, long Bytes)> DownloadSeriesAsync(HttpClient http, string seriesUid, string studyDir,
        CancellationToken ct)
    {
        var work = Path.Combine(Path.GetTempPath(), "dicomtestkit-dl-" + Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(work);
        try
        {
            var zip = Path.Combine(work, "series.zip");
            using (var resp = await http.GetAsync($"getImage?SeriesInstanceUID={Uri.EscapeDataString(seriesUid)}",
                       HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                await using var fs = File.Create(zip);
                await resp.Content.CopyToAsync(fs, ct);
            }
            var extracted = Path.Combine(work, "x");
            ZipFile.ExtractToDirectory(zip, extracted);   // throws on entries that escape the folder

            int n = 0; long bytes = 0;
            foreach (var f in Directory.EnumerateFiles(extracted, "*", SearchOption.AllDirectories))
            {
                DicomFile df;
                try { df = await DicomFile.OpenAsync(f); }
                catch { continue; }   // license text, manifests, etc.
                var ds = df.Dataset;
                var sop = ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, "");
                var ser = ds.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, seriesUid);
                if (sop.Length == 0) continue;
                var dest = Path.Combine(studyDir, Safe(ser), Safe(sop) + ".dcm");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                await df.SaveAsync(dest);
                bytes += new FileInfo(dest).Length; n++;
            }
            return (n, bytes);
        }
        finally
        {
            try { Directory.Delete(work, true); } catch { /* best effort */ }
        }
    }

    /// <summary>A cached study chosen deterministically from a key (e.g. patient + exam ordinal).</summary>
    public CachedStudy? Pick(string id, string key)
    {
        var meta = Load(id);
        if (meta is null || meta.Studies.Count == 0) return null;
        var idx = (int)((uint)Synth.Noise.Seed(key) % (uint)meta.Studies.Count);
        return meta.Studies[idx];
    }
}
