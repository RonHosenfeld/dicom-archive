using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Channels;
using DicomTestKit.Net;
using FellowOakDicom;
using FellowOakDicom.Network;
using Microsoft.Extensions.Logging;

namespace DicomTestKit.QueryRetrieve;

public sealed record TestPacsOptions
{
    public string AeTitle { get; init; } = "TEST_PACS";
    public int Port { get; init; } = 104;
    /// <summary>Where received files are written. Null = log-only (no Q/R retrieve).</summary>
    public string? StoreDir { get; init; }
    /// <summary>Size of the recent-arrivals feed (the HTTP /received buffer).</summary>
    public int FeedSize { get; init; } = 200;
    /// <summary>C-MOVE destinations by AE title.</summary>
    public IReadOnlyDictionary<string, DicomTarget> MoveDestinations { get; init; } =
        new Dictionary<string, DicomTarget>(StringComparer.OrdinalIgnoreCase);
    public int MaxFindResults { get; init; } = 1000;
}

public sealed record ReceivedEvent(long Seq, DateTime Timestamp, string CallingAe, IndexedInstance Instance);

/// <summary>
/// A test PACS: Storage SCP (every storage SOP class and transfer syntax), Verification SCP, and
/// Query/Retrieve SCP (C-FIND Patient/Study Root, C-MOVE, C-GET) over what it has received.
/// With StoreDir set, files are kept on disk and the index is rebuilt from disk at startup.
/// </summary>
public sealed class TestPacs : IDisposable
{
    public TestPacsOptions Options { get; }
    public InstanceIndex Index { get; } = new();
    public DateTime StartedAt { get; } = DateTime.UtcNow;
    public long TotalReceived => Interlocked.Read(ref _seq);
    public long TotalBytes => Interlocked.Read(ref _bytes);
    public event Action<ReceivedEvent>? Received;
    public event Action<string>? Log;

    private readonly LinkedList<ReceivedEvent> _feed = new();
    private readonly Lock _feedGate = new();
    private long _seq, _bytes;
    private IDicomServer? _server;

    public TestPacs(TestPacsOptions options) => Options = options;

    public void Start()
    {
        if (Options.StoreDir is { } dir)
        {
            Directory.CreateDirectory(dir);
            int n = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*.dcm", SearchOption.AllDirectories))
            {
                try
                {
                    var df = DicomFile.Open(f, FileReadOption.SkipLargeTags);
                    Index.Add(new IndexedInstance
                    {
                        Seq = 0, ReceivedAt = File.GetLastWriteTimeUtc(f), CallingAe = "", Bytes = new FileInfo(f).Length,
                        Path = f, Header = InstanceIndex.ExtractHeader(df.Dataset),
                    });
                    n++;
                }
                catch { /* not DICOM; ignore */ }
            }
            if (n > 0) Emit($"Indexed {n} existing instance(s) from {dir}");
        }
        _server = DicomServerFactory.Create<TestPacsService>(Options.Port, userState: this);
        if (_server.Exception is { } ex) throw new InvalidOperationException($"Could not listen on port {Options.Port}: {ex.Message}", ex);
    }

    public void Dispose() => _server?.Dispose();

    internal void Emit(string message) => Log?.Invoke(message);

    internal void OnStored(string callingAe, DicomDataset ds, string? path, long bytes)
    {
        var seq = Interlocked.Increment(ref _seq);
        Interlocked.Add(ref _bytes, bytes);
        var inst = new IndexedInstance
        {
            Seq = seq, ReceivedAt = DateTime.UtcNow, CallingAe = callingAe, Bytes = bytes, Path = path,
            Header = InstanceIndex.ExtractHeader(ds),
        };
        Index.Add(inst);
        var ev = new ReceivedEvent(seq, inst.ReceivedAt, callingAe, inst);
        lock (_feedGate)
        {
            _feed.AddLast(ev);
            while (_feed.Count > Options.FeedSize) _feed.RemoveFirst();
        }
        Received?.Invoke(ev);
    }

    public List<ReceivedEvent> Since(long seq)
    {
        lock (_feedGate) return _feed.Where(e => e.Seq > seq).ToList();
    }

    /// <summary>Clears the feed and counters (and the index when not storing to disk).</summary>
    public void Clear()
    {
        lock (_feedGate) _feed.Clear();
        Interlocked.Exchange(ref _seq, 0);
        Interlocked.Exchange(ref _bytes, 0);
        if (Options.StoreDir is null) Index.Clear();
    }

    internal string? PathFor(DicomDataset ds)
    {
        if (Options.StoreDir is null) return null;
        string Safe(string s) => string.Concat(s.Select(c => char.IsLetterOrDigit(c) || c == '.' ? c : '_'));
        return Path.Combine(Options.StoreDir,
            Safe(ds.GetSingleValueOrDefault(DicomTag.StudyInstanceUID, "unknown")),
            Safe(ds.GetSingleValueOrDefault(DicomTag.SeriesInstanceUID, "unknown")),
            Safe(ds.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, Guid.NewGuid().ToString())) + ".dcm");
    }
}

internal sealed class TestPacsService(INetworkStream stream, Encoding fallbackEncoding, ILogger log,
    DicomServiceDependencies dependencies)
    : DicomService(stream, fallbackEncoding, log, dependencies), IDicomServiceProvider, IDicomCStoreProvider,
        IDicomCEchoProvider, IDicomCFindProvider, IDicomCMoveProvider, IDicomCGetProvider
{
    private TestPacs Pacs => (TestPacs)UserState;

    private static readonly DicomTransferSyntax[] Uncompressed =
        [DicomTransferSyntax.ExplicitVRLittleEndian, DicomTransferSyntax.ImplicitVRLittleEndian];

    private static readonly HashSet<DicomUID> QrClasses =
    [
        DicomUID.PatientRootQueryRetrieveInformationModelFind, DicomUID.StudyRootQueryRetrieveInformationModelFind,
        DicomUID.PatientRootQueryRetrieveInformationModelMove, DicomUID.StudyRootQueryRetrieveInformationModelMove,
        DicomUID.PatientRootQueryRetrieveInformationModelGet, DicomUID.StudyRootQueryRetrieveInformationModelGet,
    ];

    public Task OnReceiveAssociationRequestAsync(DicomAssociation association)
    {
        if (!string.Equals(association.CalledAE, Pacs.Options.AeTitle, StringComparison.OrdinalIgnoreCase))
            Pacs.Emit($"Note: called AE '{association.CalledAE}' != '{Pacs.Options.AeTitle}' (accepted anyway)");
        foreach (var pc in association.PresentationContexts)
        {
            if (pc.AbstractSyntax == DicomUID.Verification || QrClasses.Contains(pc.AbstractSyntax))
                pc.AcceptTransferSyntaxes(Uncompressed);
            else if (pc.AbstractSyntax.StorageCategory != DicomStorageCategory.None
                     || pc.AbstractSyntax.Type == DicomUidType.SOPClass || pc.AbstractSyntax.Type == DicomUidType.Unknown)
                pc.AcceptTransferSyntaxes(pc.GetTransferSyntaxes().ToArray()); // accept whatever is proposed, first preferred
            else
                pc.SetResult(DicomPresentationContextResult.RejectAbstractSyntaxNotSupported);
        }
        return SendAssociationAcceptAsync(association);
    }

    public Task OnReceiveAssociationReleaseRequestAsync() => SendAssociationReleaseResponseAsync();
    public void OnReceiveAbort(DicomAbortSource source, DicomAbortReason reason) { }
    public void OnConnectionClosed(Exception exception) { }

    public Task<DicomCEchoResponse> OnCEchoRequestAsync(DicomCEchoRequest request)
    {
        Pacs.Emit($"C-ECHO from {Association.CallingAE}");
        return Task.FromResult(new DicomCEchoResponse(request, DicomStatus.Success));
    }

    public async Task<DicomCStoreResponse> OnCStoreRequestAsync(DicomCStoreRequest request)
    {
        try
        {
            var path = Pacs.PathFor(request.Dataset);
            long bytes;
            if (path is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await request.File.SaveAsync(path);
                bytes = new FileInfo(path).Length;
            }
            else
            {
                bytes = request.Dataset.OfType<DicomElement>().Sum(e => e.Buffer.Size);
            }
            Pacs.OnStored(Association.CallingAE, request.Dataset, path, bytes);
            return new DicomCStoreResponse(request, DicomStatus.Success);
        }
        catch (Exception ex)
        {
            Pacs.Emit($"C-STORE failed: {ex.Message}");
            return new DicomCStoreResponse(request, DicomStatus.ProcessingFailure);
        }
    }

    public Task OnCStoreRequestExceptionAsync(string tempFileName, Exception e)
    {
        Pacs.Emit($"C-STORE receive error: {e.Message}");
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<DicomCFindResponse> OnCFindRequestAsync(DicomCFindRequest request)
    {
        QrLevel? parsed = null;
        try { parsed = QueryMatcher.ParseLevel(request.Dataset.GetSingleValueOrDefault(DicomTag.QueryRetrieveLevel, "")); }
        catch { /* reported below */ }
        if (parsed is not { } level)
        {
            yield return new DicomCFindResponse(request, DicomStatus.QueryRetrieveIdentifierDoesNotMatchSOPClass);
            yield break;
        }
        var results = Pacs.Index.Find(request.Dataset, level, Pacs.Options.MaxFindResults);
        Pacs.Emit($"C-FIND {QueryMatcher.LevelString(level)} from {Association.CallingAE}: {results.Count} match(es)");
        foreach (var r in results)
        {
            if (request.Dataset.Contains(DicomTag.SpecificCharacterSet)) r.AddOrUpdate(DicomTag.SpecificCharacterSet, "ISO_IR 100");
            yield return new DicomCFindResponse(request, DicomStatus.Pending) { Dataset = r };
        }
        await Task.CompletedTask;
        yield return new DicomCFindResponse(request, DicomStatus.Success);
    }

    private (QrLevel Level, List<IndexedInstance> Items, DicomStatus? Error) ResolveRetrieve(DicomDataset identifier)
    {
        QrLevel level;
        try { level = QueryMatcher.ParseLevel(identifier.GetSingleValueOrDefault(DicomTag.QueryRetrieveLevel, "")); }
        catch { return (QrLevel.Study, [], DicomStatus.QueryRetrieveIdentifierDoesNotMatchSOPClass); }
        if (Pacs.Options.StoreDir is null) return (level, [], DicomStatus.QueryRetrieveUnableToProcess);
        var items = Pacs.Index.Resolve(identifier, level).Where(i => i.Path is not null && File.Exists(i.Path)).ToList();
        return (level, items, null);
    }

    public async IAsyncEnumerable<DicomCMoveResponse> OnCMoveRequestAsync(DicomCMoveRequest request)
    {
        var (level, items, error) = ResolveRetrieve(request.Dataset);
        if (error is not null) { yield return new DicomCMoveResponse(request, error); yield break; }
        if (!Pacs.Options.MoveDestinations.TryGetValue(request.DestinationAE, out var dest))
        {
            Pacs.Emit($"C-MOVE to unknown destination '{request.DestinationAE}' refused");
            yield return new DicomCMoveResponse(request, DicomStatus.QueryRetrieveMoveDestinationUnknown);
            yield break;
        }
        Pacs.Emit($"C-MOVE {QueryMatcher.LevelString(level)} -> {dest}: {items.Count} instance(s)");

        var channel = Channel.CreateUnbounded<SendProgress>();
        var scu = new StoreScu(dest, Pacs.Options.AeTitle);
        var sendTask = Task.Run(async () =>
        {
            try
            {
                return await scu.SendAsync(items.Select(i => new SendItem(i.Sop, () => DicomFile.Open(i.Path!, FileReadOption.ReadLargeOnDemand))),
                    new SyncProgressSink(p => channel.Writer.TryWrite(p)));
            }
            finally { channel.Writer.TryComplete(); }
        });

        int completed = 0, failed = 0;
        await foreach (var p in channel.Reader.ReadAllAsync())
        {
            if (p.Error is null) completed++; else failed++;
            yield return new DicomCMoveResponse(request, DicomStatus.Pending)
            {
                Remaining = items.Count - completed - failed, Completed = completed, Failures = failed, Warnings = 0,
            };
        }
        await sendTask;
        yield return new DicomCMoveResponse(request, failed > 0 ? DicomStatus.QueryRetrieveSubOpsOneOrMoreFailures : DicomStatus.Success)
        {
            Remaining = 0, Completed = completed, Failures = failed, Warnings = 0,
        };
    }

    public async IAsyncEnumerable<DicomCGetResponse> OnCGetRequestAsync(DicomCGetRequest request)
    {
        var (level, items, error) = ResolveRetrieve(request.Dataset);
        if (error is not null) { yield return new DicomCGetResponse(request, error); yield break; }
        Pacs.Emit($"C-GET {QueryMatcher.LevelString(level)} from {Association.CallingAE}: {items.Count} instance(s)");

        // fo-dicom transmits each C-STORE sub-operation immediately, but reads the peer's C-STORE responses
        // only after this handler returns (DIMSE handling is serialised per association). Outcomes therefore
        // cannot be observed here: a sub-operation counts as completed once it was sent without error.
        int completed = 0, failed = 0, sent = 0;
        foreach (var inst in items)
        {
            sent++;
            var store = new DicomCStoreRequest(DicomFile.Open(inst.Path!, FileReadOption.ReadLargeOnDemand));
            bool ok;
            try { await SendRequestAsync(store); ok = true; }
            catch (Exception ex) { ok = false; Pacs.Emit($"C-GET sub-operation failed: {ex.Message}"); }
            if (ok) completed++; else failed++;
            yield return new DicomCGetResponse(request, DicomStatus.Pending)
            {
                Remaining = items.Count - sent, Completed = completed, Failures = failed, Warnings = 0,
            };
        }
        yield return new DicomCGetResponse(request, failed > 0 ? DicomStatus.QueryRetrieveSubOpsOneOrMoreFailures : DicomStatus.Success)
        {
            Remaining = 0, Completed = completed, Failures = failed, Warnings = 0,
        };
    }
}

internal sealed class SyncProgressSink(Action<SendProgress> a) : IProgress<SendProgress>
{
    public void Report(SendProgress value) => a(value);
}
