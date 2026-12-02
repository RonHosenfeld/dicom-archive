using System.Diagnostics;
using FellowOakDicom;
using FellowOakDicom.Network;
using FellowOakDicom.Network.Client.Advanced.Association;
using FellowOakDicom.Network.Client.Advanced.Connection;
using Microsoft.Extensions.Logging.Abstractions;

namespace DicomTestKit.Net;

/// <summary>Something to send: opened lazily so large sets never sit in memory together.</summary>
public sealed record SendItem(string Label, Func<DicomFile> Open, string? GroupKey = null);

public sealed record SendProgress(int Index, string Label, string SopInstanceUid, ushort Status, string? Error,
    long Bytes, string Worker);

public sealed class SendResult
{
    public int Sent;
    public int Warnings;
    public int Failed;
    public long Bytes;
    public TimeSpan Elapsed;
    public List<string> Errors { get; } = [];
    public Dictionary<string, int> StatusCounts { get; } = new();
    public double MegabytesPerSecond => Elapsed.TotalSeconds > 0 ? Bytes / 1048576.0 / Elapsed.TotalSeconds : 0;

    public void Merge(SendResult other)
    {
        lock (this)
        {
            Sent += other.Sent; Warnings += other.Warnings; Failed += other.Failed; Bytes += other.Bytes;
            Errors.AddRange(other.Errors);
            foreach (var (k, v) in other.StatusCounts) StatusCounts[k] = StatusCounts.GetValueOrDefault(k) + v;
        }
    }
}

/// <summary>
/// C-STORE / C-ECHO SCU built on fo-dicom's advanced client: each instance is opened, sent and released
/// before the next is touched, and presentation contexts are negotiated from what is actually sent.
/// When an item needs a SOP class / transfer syntax the open association lacks, the association is
/// released and a new one proposes everything seen so far.
/// </summary>
public sealed class StoreScu(DicomTarget target, string callingAe)
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(10);

    private static readonly DicomTransferSyntax[] Uncompressed =
        [DicomTransferSyntax.ExplicitVRLittleEndian, DicomTransferSyntax.ImplicitVRLittleEndian];

    public static async Task<(bool Ok, string Message, TimeSpan Elapsed)> EchoAsync(
        DicomTarget target, string callingAe, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            using var connection = await OpenConnectionAsync(target, TimeSpan.FromSeconds(10), ct);
            var req = new AdvancedDicomClientAssociationRequest { CallingAE = callingAe, CalledAE = target.AeTitle };
            req.PresentationContexts.Add(DicomUID.Verification, Uncompressed);
            using var assoc = await connection.OpenAssociationAsync(req, ct);
            var resp = await assoc.SendCEchoRequestAsync(new DicomCEchoRequest(), ct);
            await assoc.ReleaseAsync(ct);
            return (resp.Status == DicomStatus.Success, $"C-ECHO {resp.Status}", sw.Elapsed);
        }
        catch (Exception ex)
        {
            return (false, Describe(ex), sw.Elapsed);
        }
    }

    internal static Task<IAdvancedDicomClientConnection> OpenConnectionAsync(DicomTarget t, TimeSpan timeout,
        CancellationToken ct, AdvancedDicomClientConnectionRequestHandlers? handlers = null) =>
        AdvancedDicomClientConnectionFactory.OpenConnectionAsync(new AdvancedDicomClientConnectionRequest
        {
            NetworkStreamCreationOptions = new NetworkStreamCreationOptions
            {
                Host = t.Host, Port = t.Port, NoDelay = true, ConnectionTimeout = timeout,
            },
            Logger = NullLogger.Instance,
            FallbackEncoding = DicomEncoding.Default,
            DicomServiceOptions = new DicomServiceOptions { LogDataPDUs = false, LogDimseDatasets = false },
            RequestHandlers = handlers ?? new AdvancedDicomClientConnectionRequestHandlers(),
        }, ct);

    private static readonly bool Debug = Environment.GetEnvironmentVariable("DTK_DEBUG") is { Length: > 0 };

    public static string Describe(Exception ex) => Debug ? ex.ToString() : ex switch
    {
        DicomAssociationRejectedException r => $"Association rejected ({r.RejectReason}, {r.RejectSource})",
        DicomAssociationAbortedException a => $"Association aborted ({a.AbortReason})",
        System.Net.Sockets.SocketException s => $"Connection failed: {s.Message}",
        OperationCanceledException => "Cancelled",
        _ => ex.InnerException is not null && ex is AggregateException ? Describe(ex.InnerException) : ex.Message,
    };

    /// <summary>Send items in order on as few associations as possible.</summary>
    /// <param name="preNegotiate">(SOP class, transfer syntax) pairs to propose up front, e.g. from a folder scan.</param>
    public async Task<SendResult> SendAsync(IEnumerable<SendItem> items, IProgress<SendProgress>? progress = null,
        string workerName = "", IEnumerable<(string Sop, string Ts)>? preNegotiate = null, CancellationToken ct = default)
    {
        var result = new SendResult();
        var sw = Stopwatch.StartNew();
        var wanted = new HashSet<(string Sop, string Ts)>(preNegotiate?.Take(60) ?? []);
        IAdvancedDicomClientConnection? connection = null;
        IAdvancedDicomClientAssociation? assoc = null;
        var accepted = new HashSet<(string, string)>();
        int index = 0;

        async Task CloseAsync()
        {
            if (assoc is not null)
            {
                try { await assoc.ReleaseAsync(ct); } catch { /* peer may already be gone */ }
                assoc.Dispose(); assoc = null;
            }
            connection?.Dispose(); connection = null;
            accepted.Clear();
        }

        async Task OpenAsync()
        {
            await CloseAsync();
            connection = await OpenConnectionAsync(target, ConnectTimeout, ct);
            var req = new AdvancedDicomClientAssociationRequest { CallingAE = callingAe, CalledAE = target.AeTitle };
            foreach (var sop in wanted.Select(w => w.Sop).Distinct())
            {
                var uid = DicomUID.Parse(sop);
                req.PresentationContexts.Add(uid, Uncompressed);
                foreach (var ts in wanted.Where(w => w.Sop == sop).Select(w => w.Ts).Distinct())
                {
                    var syntax = DicomTransferSyntax.Lookup(DicomUID.Parse(ts));
                    if (!Uncompressed.Contains(syntax)) req.PresentationContexts.Add(uid, syntax);
                }
            }
            assoc = await connection.OpenAssociationAsync(req, ct);
            foreach (var pc in assoc.Association.PresentationContexts)
                if (pc.Result == DicomPresentationContextResult.Accept)
                    accepted.Add((pc.AbstractSyntax.UID, pc.AcceptedTransferSyntax.UID.UID));
        }

        try
        {
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                index++;
                DicomFile file;
                try { file = item.Open(); }
                catch (Exception ex)
                {
                    Fail(result, progress, index, item.Label, "", $"Open failed: {ex.Message}", workerName);
                    continue;
                }

                var sop = file.Dataset.GetSingleValueOrDefault(DicomTag.SOPClassUID, DicomUID.SecondaryCaptureImageStorage).UID;
                var iuid = file.Dataset.GetSingleValueOrDefault(DicomTag.SOPInstanceUID, "");
                var ts = file.Dataset.InternalTransferSyntax.UID.UID;
                bool newContext = wanted.Add((sop, ts));
                if (newContext && wanted.Select(w => w.Sop).Distinct().Count() > 60)
                {
                    wanted.Clear(); wanted.Add((sop, ts));   // stay well under the 128-context limit
                }

                try
                {
                    if (assoc is null || newContext) await OpenAsync();
                    if (!accepted.Any(a => a.Item1 == sop))
                    {
                        Fail(result, progress, index, item.Label, iuid,
                            $"SOP class {DicomUID.Parse(sop).Name} not accepted by {target.AeTitle}", workerName);
                        continue;
                    }

                    long bytes = EstimateBytes(file);
                    var resp = await assoc!.SendCStoreRequestAsync(new DicomCStoreRequest(file), ct);
                    var code = resp.Status.Code;
                    var key = $"0x{code:X4} {resp.Status.Description}";
                    lock (result) result.StatusCounts[key] = result.StatusCounts.GetValueOrDefault(key) + 1;
                    if (resp.Status.State == DicomState.Success || resp.Status.State == DicomState.Warning)
                    {
                        if (resp.Status.State == DicomState.Warning) result.Warnings++;
                        result.Sent++; result.Bytes += bytes;
                        progress?.Report(new SendProgress(index, item.Label, iuid, code, null, bytes, workerName));
                    }
                    else
                    {
                        Fail(result, progress, index, item.Label, iuid, $"Status {key}", workerName, code);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    Fail(result, progress, index, item.Label, iuid, Describe(ex), workerName);
                    await CloseAsync();   // association state unknown; reconnect for the next item
                }
            }
        }
        finally
        {
            await CloseAsync();
            result.Elapsed = sw.Elapsed;
        }
        return result;
    }

    private static void Fail(SendResult r, IProgress<SendProgress>? p, int index, string label, string iuid,
        string error, string worker, ushort status = 0xFFFF)
    {
        r.Failed++;
        lock (r.Errors) r.Errors.Add($"{label}: {error}");
        p?.Report(new SendProgress(index, label, iuid, status, error, 0, worker));
    }

    private static long EstimateBytes(DicomFile f)
    {
        long n = 0;
        foreach (var item in f.Dataset)
        {
            try
            {
                if (item is DicomElement e) n += e.Buffer.Size;
                else if (item is DicomSequence s) n += s.Items.Count * 64;
            }
            catch { /* estimate only */ }
        }
        return n;
    }

    /// <summary>
    /// Send groups (e.g. one per study) over up to <paramref name="parallel"/> concurrent associations.
    /// Each group is sent in order on one worker.
    /// </summary>
    public static async Task<SendResult> SendParallelAsync(DicomTarget target, string callingAe,
        IReadOnlyList<IReadOnlyList<SendItem>> groups, int parallel, IProgress<SendProgress>? progress = null,
        IEnumerable<(string Sop, string Ts)>? preNegotiate = null, CancellationToken ct = default)
    {
        var total = new SendResult();
        var sw = Stopwatch.StartNew();
        var queue = new System.Collections.Concurrent.ConcurrentQueue<IReadOnlyList<SendItem>>(groups);
        var workers = Enumerable.Range(1, Math.Max(1, Math.Min(parallel, groups.Count))).Select(async w =>
        {
            var scu = new StoreScu(target, callingAe);
            while (queue.TryDequeue(out var group))
                total.Merge(await scu.SendAsync(group, progress, parallel > 1 ? $"w{w}" : "", preNegotiate, ct));
        });
        await Task.WhenAll(workers);
        total.Elapsed = sw.Elapsed;
        return total;
    }
}
