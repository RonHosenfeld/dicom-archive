using System.Text;
using System.Threading.Channels;
using DicomArchive.Server.Data;
using FellowOakDicom;
using FellowOakDicom.Network;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services.QueryRetrieve;

/// <summary>
/// DICOM Query/Retrieve SCP: C-ECHO, C-FIND (Patient Root and Study Root, all levels), C-MOVE to
/// enabled direct-mode destinations (looked up by AE title), and C-GET. Enabled with QR_ENABLED=true.
/// Like the HL7 listener, a bind failure is logged and retried; it never stops the archive.
/// </summary>
public sealed class QrScpService(
    IServiceScopeFactory scopes, QrOptions options, ILoggerFactory loggers) : BackgroundService
{
    private readonly ILogger _logger = loggers.CreateLogger<QrScpService>();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Enabled)
        {
            _logger.LogInformation("Query/Retrieve SCP disabled (set QR_ENABLED=true to serve C-FIND / C-MOVE / C-GET)");
            return;
        }
        while (!stoppingToken.IsCancellationRequested)
        {
            IDicomServer? server = null;
            try
            {
                server = DicomServerFactory.Create<ArchiveQrProvider>(options.Port,
                    logger: loggers.CreateLogger("DicomArchive.QueryRetrieve.Dicom"),
                    userState: new QrState(scopes, options, _logger));
                if (server.Exception is { } bindError) throw bindError;
                _logger.LogInformation("Query/Retrieve SCP {Ae} listening on port {Port}{Allow}", options.AeTitle, options.Port,
                    options.AllowedCallingAes.Count > 0 ? $" (calling AEs: {string.Join(", ", options.AllowedCallingAes)})" : "");
                await Task.Delay(Timeout.Infinite, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogCritical(ex, "Query/Retrieve SCP on port {Port} failed — retrying in 30 s", options.Port);
                try { await Task.Delay(TimeSpan.FromSeconds(30), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
            finally
            {
                server?.Dispose();
            }
        }
    }
}

internal sealed record QrState(IServiceScopeFactory Scopes, QrOptions Options, ILogger Logger);

internal sealed class ArchiveQrProvider(INetworkStream stream, Encoding fallbackEncoding, ILogger log,
    DicomServiceDependencies dependencies)
    : DicomService(stream, fallbackEncoding, log, dependencies), IDicomServiceProvider, IDicomCEchoProvider,
        IDicomCFindProvider, IDicomCMoveProvider, IDicomCGetProvider
{
    private QrState State => (QrState)UserState;

    private static readonly DicomTransferSyntax[] Uncompressed =
        [DicomTransferSyntax.ExplicitVRLittleEndian, DicomTransferSyntax.ImplicitVRLittleEndian];

    private static readonly HashSet<DicomUID> QrModels =
    [
        DicomUID.PatientRootQueryRetrieveInformationModelFind, DicomUID.StudyRootQueryRetrieveInformationModelFind,
        DicomUID.PatientRootQueryRetrieveInformationModelMove, DicomUID.StudyRootQueryRetrieveInformationModelMove,
        DicomUID.PatientRootQueryRetrieveInformationModelGet, DicomUID.StudyRootQueryRetrieveInformationModelGet,
    ];

    public Task OnReceiveAssociationRequestAsync(DicomAssociation association)
    {
        if (!State.Options.IsCallingAeAllowed(association.CallingAE))
        {
            State.Logger.LogWarning("Q/R association from {Calling} rejected (not in QR_ALLOWED_CALLING_AES)", association.CallingAE);
            return SendAssociationRejectAsync(DicomRejectResult.Permanent, DicomRejectSource.ServiceUser,
                DicomRejectReason.CallingAENotRecognized);
        }
        if (!string.Equals(association.CalledAE.Trim(), State.Options.AeTitle, StringComparison.OrdinalIgnoreCase))
        {
            State.Logger.LogWarning("Q/R association for called AE {Called} rejected (this SCP is {Ae})", association.CalledAE, State.Options.AeTitle);
            return SendAssociationRejectAsync(DicomRejectResult.Permanent, DicomRejectSource.ServiceUser,
                DicomRejectReason.CalledAENotRecognized);
        }
        foreach (var pc in association.PresentationContexts)
        {
            if (pc.AbstractSyntax == DicomUID.Verification || QrModels.Contains(pc.AbstractSyntax))
                pc.AcceptTransferSyntaxes(Uncompressed);
            else if (pc.AbstractSyntax.StorageCategory != DicomStorageCategory.None || pc.AbstractSyntax.Type == DicomUidType.Unknown)
                pc.AcceptTransferSyntaxes(pc.GetTransferSyntaxes().ToArray());   // C-GET storage sub-operation contexts
            else
                pc.SetResult(DicomPresentationContextResult.RejectAbstractSyntaxNotSupported);
        }
        return SendAssociationAcceptAsync(association);
    }

    public Task OnReceiveAssociationReleaseRequestAsync() => SendAssociationReleaseResponseAsync();
    public void OnReceiveAbort(DicomAbortSource source, DicomAbortReason reason) { }
    public void OnConnectionClosed(Exception exception) { }

    public Task<DicomCEchoResponse> OnCEchoRequestAsync(DicomCEchoRequest request) =>
        Task.FromResult(new DicomCEchoResponse(request, DicomStatus.Success));

    // ── C-FIND ───────────────────────────────────────────────────────────────

    public async IAsyncEnumerable<DicomCFindResponse> OnCFindRequestAsync(DicomCFindRequest request)
    {
        var level = QrMatch.ParseLevel(request.Dataset.GetSingleValueOrDefault(DicomTag.QueryRetrieveLevel, ""));
        if (level is null)
        {
            yield return new DicomCFindResponse(request, DicomStatus.QueryRetrieveIdentifierDoesNotMatchSOPClass);
            yield break;
        }
        List<DicomDataset>? results = null;
        string? error = null;
        try
        {
            using var scope = State.Scopes.CreateScope();
            results = await scope.ServiceProvider.GetRequiredService<ArchiveQueryService>().FindAsync(level.Value, request.Dataset);
        }
        catch (FormatException ex) { error = ex.Message; }
        catch (Exception ex)
        {
            State.Logger.LogError(ex, "C-FIND failed");
            error = ex.Message;
        }
        if (results is null)
        {
            yield return new DicomCFindResponse(request, DicomStatus.QueryRetrieveUnableToProcess);
            State.Logger.LogWarning("C-FIND {Level} from {Calling} failed: {Error}", level, Association.CallingAE, error);
            yield break;
        }
        State.Logger.LogInformation("C-FIND {Level} from {Calling}: {Count} match(es)", QrMatch.LevelString(level.Value),
            Association.CallingAE, results.Count);
        foreach (var r in results)
            yield return new DicomCFindResponse(request, DicomStatus.Pending) { Dataset = r };
        yield return new DicomCFindResponse(request, DicomStatus.Success);
    }

    // ── Retrieve helpers ─────────────────────────────────────────────────────

    /// <summary>
    /// Records one C-MOVE / C-GET operation in qr_transfer_log (Topology page traffic).
    /// Best effort: a logging failure never affects the retrieve itself.
    /// </summary>
    private async Task LogTransferAsync(string op, string? destAe, int? destinationId, QrLevel level,
        DicomDataset identifier, IReadOnlyCollection<RetrieveItem> items, int completed, int failed, DateTime startedAt)
    {
        try
        {
            using var scope = State.Scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
            var studyUid = identifier.GetSingleValueOrDefault(DicomTag.StudyInstanceUID, "");
            long bytes = items.Sum(i => i.SizeBytes ?? 0);
            if (items.Count > 0) bytes = bytes * completed / items.Count;   // approximate: share of items delivered
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO qr_transfer_log (op, calling_ae, dest_ae, destination_id, level, study_uid,
                                             instances_total, completed, failed, bytes, started_at, finished_at)
                VALUES ({op}, {Association.CallingAE}, {destAe}, {destinationId}, {QrMatch.LevelString(level)},
                        {(string.IsNullOrEmpty(studyUid) ? null : studyUid)}, {items.Count}, {completed}, {failed},
                        {bytes}, {startedAt}, {DateTime.UtcNow})
                """);
        }
        catch (Exception ex)
        {
            State.Logger.LogWarning(ex, "Could not record {Op} transfer in qr_transfer_log", op);
        }
    }

    private async Task<(QrLevel Level, List<RetrieveItem>? Items, DicomStatus? Error)> ResolveAsync(DicomDataset identifier)
    {
        var level = QrMatch.ParseLevel(identifier.GetSingleValueOrDefault(DicomTag.QueryRetrieveLevel, ""));
        if (level is null) return (QrLevel.Study, null, DicomStatus.QueryRetrieveIdentifierDoesNotMatchSOPClass);
        using var scope = State.Scopes.CreateScope();
        var items = await scope.ServiceProvider.GetRequiredService<ArchiveQueryService>().ResolveAsync(level.Value, identifier);
        return items is null
            ? (level.Value, null, DicomStatus.QueryRetrieveIdentifierDoesNotMatchSOPClass)
            : (level.Value, items, null);
    }

    // ── C-MOVE ───────────────────────────────────────────────────────────────

    public async IAsyncEnumerable<DicomCMoveResponse> OnCMoveRequestAsync(DicomCMoveRequest request)
    {
        var (level, items, error) = await ResolveAsync(request.Dataset);
        if (error is not null) { yield return new DicomCMoveResponse(request, error); yield break; }

        AeDestination? dest;
        using (var scope = State.Scopes.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
            var destAe = request.DestinationAE.Trim();
            dest = await db.AeDestinations.AsNoTracking()
                .FirstOrDefaultAsync(d => d.Enabled && d.RoutingMode == "direct" && d.AeTitle.ToUpper() == destAe.ToUpper());
        }
        if (dest is null)
        {
            State.Logger.LogWarning("C-MOVE from {Calling} to unknown destination {Dest} refused — add it under Destinations (direct mode)",
                Association.CallingAE, request.DestinationAE);
            yield return new DicomCMoveResponse(request, DicomStatus.QueryRetrieveMoveDestinationUnknown);
            yield break;
        }

        State.Logger.LogInformation("C-MOVE {Level} from {Calling} -> {Dest} ({Host}:{Port}): {Count} instance(s)",
            QrMatch.LevelString(level), Association.CallingAE, dest.AeTitle, dest.Host, dest.Port, items!.Count);

        var startedAt = DateTime.UtcNow;
        int completed = 0, failed = 0, total = items.Count;
        foreach (var batch in items.Chunk(State.Options.MoveBatchSize))
        {
            var channel = Channel.CreateUnbounded<bool>();
            var sendTask = SendBatchAsync(batch, dest, channel.Writer);
            await foreach (var ok in channel.Reader.ReadAllAsync())
            {
                if (ok) completed++; else failed++;
                yield return new DicomCMoveResponse(request, DicomStatus.Pending)
                {
                    Remaining = total - completed - failed, Completed = completed, Failures = failed, Warnings = 0,
                };
            }
            await sendTask;
        }
        State.Logger.LogInformation("C-MOVE -> {Dest} finished: {Completed} completed, {Failed} failed", dest.AeTitle, completed, failed);
        await LogTransferAsync("move", dest.AeTitle, dest.Id, level, request.Dataset, items, completed, failed, startedAt);
        yield return new DicomCMoveResponse(request, failed > 0 ? DicomStatus.QueryRetrieveSubOpsOneOrMoreFailures : DicomStatus.Success)
        {
            Remaining = 0, Completed = completed, Failures = failed, Warnings = 0,
        };
    }

    private async Task SendBatchAsync(RetrieveItem[] batch, AeDestination dest, ChannelWriter<bool> results)
    {
        using var scope = State.Scopes.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<StorageService>();
        var blobs = new List<LocalBlobFile>();
        try
        {
            var files = new List<DicomFile>();
            foreach (var item in batch)
            {
                try
                {
                    var blob = await storage.GetLocalFileAsync(item.BlobKey);
                    blobs.Add(blob);
                    var file = await DicomFile.OpenAsync(blob.Path, FileReadOption.ReadLargeOnDemand);
                    if (!string.IsNullOrEmpty(dest.CoercionAction) && !string.IsNullOrEmpty(dest.CoercionPrefix))
                        CoercionService.Apply(file.Dataset, dest.CoercionAction, dest.CoercionPrefix);
                    files.Add(file);
                }
                catch (Exception ex)
                {
                    State.Logger.LogError(ex, "C-MOVE: cannot read {Instance}", item.InstanceUid);
                    results.TryWrite(false);
                }
            }
            if (files.Count > 0)
                await DicomSender.CStoreBatchAsync(files, State.Options.AeTitle, dest.AeTitle, dest.Host, dest.Port,
                    (_, ok, _) => results.TryWrite(ok));
        }
        catch (Exception ex)
        {
            State.Logger.LogError(ex, "C-MOVE sub-association to {Dest} failed", dest.AeTitle);
        }
        finally
        {
            foreach (var b in blobs) b.Dispose();
            results.TryComplete();
        }
    }

    // ── C-GET ────────────────────────────────────────────────────────────────

    public async IAsyncEnumerable<DicomCGetResponse> OnCGetRequestAsync(DicomCGetRequest request)
    {
        var (level, items, error) = await ResolveAsync(request.Dataset);
        if (error is not null) { yield return new DicomCGetResponse(request, error); yield break; }
        State.Logger.LogInformation("C-GET {Level} from {Calling}: {Count} instance(s)", QrMatch.LevelString(level),
            Association.CallingAE, items!.Count);

        // fo-dicom transmits each C-STORE sub-operation right away but reads the peer's responses only
        // after this handler returns (DIMSE handling is serialised per association), so a sub-operation
        // counts as completed once sent. Blob handles stay open until the final response.
        using var scope = State.Scopes.CreateScope();
        var storage = scope.ServiceProvider.GetRequiredService<StorageService>();
        var blobs = new List<LocalBlobFile>();
        var startedAt = DateTime.UtcNow;
        int completed = 0, failed = 0, sent = 0;
        try
        {
            foreach (var item in items)
            {
                sent++;
                bool ok;
                try
                {
                    var blob = await storage.GetLocalFileAsync(item.BlobKey);
                    blobs.Add(blob);
                    var file = await DicomFile.OpenAsync(blob.Path, FileReadOption.ReadLargeOnDemand);
                    await SendRequestAsync(new DicomCStoreRequest(file));
                    ok = true;
                }
                catch (Exception ex)
                {
                    State.Logger.LogError(ex, "C-GET sub-operation for {Instance} failed", item.InstanceUid);
                    ok = false;
                }
                if (ok) completed++; else failed++;
                yield return new DicomCGetResponse(request, DicomStatus.Pending)
                {
                    Remaining = items.Count - sent, Completed = completed, Failures = failed, Warnings = 0,
                };
            }
            await LogTransferAsync("get", Association.CallingAE, null, level, request.Dataset, items, completed, failed, startedAt);
            yield return new DicomCGetResponse(request, failed > 0 ? DicomStatus.QueryRetrieveSubOpsOneOrMoreFailures : DicomStatus.Success)
            {
                Remaining = 0, Completed = completed, Failures = failed, Warnings = 0,
            };
        }
        finally
        {
            foreach (var b in blobs) b.Dispose();
        }
    }
}
