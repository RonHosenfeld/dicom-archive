using System.Diagnostics;
using System.Threading.Channels;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Services.Import;

/// <summary>
/// Catalogs pre-existing DICOM files in place (no copy, no agent, no routing).
///
///   walker (1) ──FileWork──▶ header parsers (N) ──ImportRecord──▶ batch writer (1) ──▶ Postgres
///      │                                                              │
///      └─ skips files whose size+mtime match import_files ◀───────────┘ (checkpoint)
///
/// Jobs are claimed with SKIP LOCKED and heartbeat via updated_at, so a job left
/// 'running' by a crashed or restarted server is resumed; already-processed files
/// are skipped. Operators pause / cancel by changing the job status (API).
/// </summary>
public sealed class ImportService(
    IServiceScopeFactory scopes,
    ILogger<ImportService> logger) : BackgroundService
{
    private const int BatchSize = 500;
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ControlInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan IdlePoll = TimeSpan.FromSeconds(5);

    private static readonly EnumerationOptions DirOptions = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        ReturnSpecialDirectories = false,
        // Hidden/system entries and symlinks (loop risk) are not followed.
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        logger.LogInformation("Import service started");
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var jobId = await ClaimJobAsync(stoppingToken);
                if (jobId is null)
                {
                    await Task.Delay(IdlePoll, stoppingToken);
                    continue;
                }
                await RunJobAsync(jobId.Value, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Import service error");
                await Task.Delay(IdlePoll, stoppingToken);
            }
        }
    }

    private async Task<int?> ClaimJobAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        var ids = await db.Database.SqlQueryRaw<int>("""
            UPDATE import_jobs
            SET status = 'running', started_at = COALESCE(started_at, NOW()), updated_at = NOW(), last_error = NULL
            WHERE id = (
                SELECT id FROM import_jobs
                WHERE status = 'queued'
                   OR (status = 'running' AND (updated_at IS NULL OR updated_at < NOW() - INTERVAL '2 minutes'))
                ORDER BY id
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING id AS "Value"
            """).ToListAsync(ct);
        return ids.Count > 0 ? ids[0] : null;
    }

    private async Task RunJobAsync(int jobId, CancellationToken stoppingToken)
    {
        ImportJob job;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
            job = await db.ImportJobs.Include(j => j.Volume).AsNoTracking().FirstAsync(j => j.Id == jobId, stoppingToken);
        }

        var root = Path.GetFullPath(job.Volume.RootPath);
        var start = Path.GetFullPath(Path.Combine(root, job.SubPath ?? ""));
        logger.LogInformation("Import job {Job}: cataloging {Start} (volume {Volume}, {Workers} workers, sha256={Sha})",
            job.Id, start, job.Volume.Name, job.Workers, job.ComputeSha256);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var ct = cts.Token;
        var progress = new Progress();
        var sw = Stopwatch.StartNew();

        try
        {
            if (!start.StartsWith(root, StringComparison.Ordinal) || !Directory.Exists(start))
                throw new DirectoryNotFoundException($"Import path not found inside volume: {start}");

            var files = Channel.CreateBounded<FileWork>(new BoundedChannelOptions(10_000)
                { SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
            var parsed = Channel.CreateBounded<ImportRecord>(new BoundedChannelOptions(5_000)
                { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

            var walker = Task.Run(async () =>
            {
                try { await WalkAsync(job, root, start, files.Writer, progress, ct); files.Writer.TryComplete(); }
                catch (Exception ex) { files.Writer.TryComplete(ex); }
            }, ct);

            var parsers = Enumerable.Range(0, Math.Clamp(job.Workers, 1, 64)).Select(_ => Task.Run(async () =>
            {
                await foreach (var work in files.Reader.ReadAllAsync(ct))
                {
                    ImportRecord rec;
                    try { rec = await DicomHeaderParser.ParseAsync(work, job.DefaultIssuer, job.ComputeSha256, ct); }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { rec = new ImportRecord(work).Reject("failed", ex.Message); }
                    await parsed.Writer.WriteAsync(rec, ct);
                }
            }, ct)).ToArray();

            _ = Task.WhenAll(parsers).ContinueWith(t =>
                parsed.Writer.TryComplete(t.Exception?.InnerException), TaskScheduler.Default);

            await WriteAsync(job, parsed.Reader, progress, cts, ct);

            await walker; // surface walker failures
            await Task.WhenAll(parsers);
            await FinishAsync(job.Id, "completed", null, progress);
            logger.LogInformation(
                "Import job {Job} completed in {Elapsed}: {Indexed} indexed, {Dup} duplicate, {NotDicom} not DICOM, {Failed} failed, {Skipped} unchanged",
                job.Id, sw.Elapsed, progress.Indexed, progress.Duplicate, progress.NotDicom, progress.Failed, progress.Skipped);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Server shutting down: leave 'running'; the stale heartbeat lets it resume on restart.
            await PersistProgressAsync(job.Id, progress, null, CancellationToken.None);
            logger.LogInformation("Import job {Job} interrupted by shutdown; will resume", job.Id);
        }
        catch (OperationCanceledException)
        {
            // Paused or cancelled by an operator: status was already set by the API.
            await PersistProgressAsync(job.Id, progress, null, CancellationToken.None);
            logger.LogInformation("Import job {Job} stopped by operator", job.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Import job {Job} failed", job.Id);
            await FinishAsync(job.Id, "failed", ex.Message, progress);
        }
    }

    // ── Walker ────────────────────────────────────────────────────────────────

    private async Task WalkAsync(ImportJob job, string root, string start,
        ChannelWriter<FileWork> output, Progress progress, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();

        // Depth-first, sorted: a resumed crawl revisits directories in the same order.
        var stack = new Stack<string>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var dir = stack.Pop();
            var relDir = RelPath(root, dir);
            progress.CurrentPath = relDir;

            List<FileInfo> entries;
            try
            {
                foreach (var sub in Directory.EnumerateDirectories(dir, "*", DirOptions).OrderDescending(StringComparer.Ordinal))
                    stack.Push(sub);
                entries = new DirectoryInfo(dir).EnumerateFiles("*", DirOptions).OrderBy(f => f.Name, StringComparer.Ordinal).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Import job {Job}: cannot list {Dir}: {Error}", job.Id, dir, ex.Message);
                continue;
            }
            if (entries.Count == 0) continue;

            // Checkpoint lookup for this directory only — memory stays bounded on huge trees.
            var known = await db.ImportFiles.AsNoTracking()
                .Where(f => f.VolumeId == job.VolumeId && f.DirPath == relDir)
                .Select(f => new { f.RelPath, f.SizeBytes, f.Mtime, f.Status, f.JobId })
                .ToDictionaryAsync(f => f.RelPath, StringComparer.Ordinal, ct);

            foreach (var fi in entries)
            {
                Interlocked.Increment(ref progress.Seen);
                long size;
                DateTime mtime;
                try
                {
                    size = fi.Length;
                    mtime = TruncateToMicroseconds(fi.LastWriteTimeUtc);
                }
                catch (IOException) { continue; } // vanished between listing and stat

                var rel = RelPath(root, fi.FullName);
                // Unchanged files are skipped. Failures are retried by a *new* job, but not
                // when this same job resumes after a pause or restart.
                if (known.TryGetValue(rel, out var k) && k.SizeBytes == size && k.Mtime == mtime &&
                    (k.Status != "failed" || k.JobId == job.Id))
                {
                    Interlocked.Increment(ref progress.Skipped);
                    continue;
                }
                await output.WriteAsync(new FileWork(fi.FullName, rel, relDir, size, mtime), ct);
            }
        }
    }

    // ── Writer ────────────────────────────────────────────────────────────────

    private async Task WriteAsync(ImportJob job, ChannelReader<ImportRecord> input, Progress progress,
        CancellationTokenSource cts, CancellationToken ct)
    {
        await using var writer = await ImportBatchWriter.CreateAsync(scopes, job.VolumeId, job.Volume.Name, job.Id, ct);
        var batch = new List<ImportRecord>(BatchSize);
        var sinceFlush = Stopwatch.StartNew();
        var sinceControl = Stopwatch.StartNew();

        async Task FlushAsync()
        {
            if (batch.Count == 0) return;
            var r = await writer.WriteAsync(batch, CancellationToken.None); // never abandon a half-written batch
            progress.Add(r);
            batch.Clear();
            sinceFlush.Restart();
        }

        try
        {
            while (true)
            {
                bool more;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    wait.CancelAfter(FlushInterval);
                    try { more = await input.WaitToReadAsync(wait.Token); }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { more = true; } // timeout tick
                }
                if (!more) break;

                while (batch.Count < BatchSize && input.TryRead(out var rec))
                    batch.Add(rec);

                if (batch.Count >= BatchSize || (batch.Count > 0 && sinceFlush.Elapsed >= FlushInterval))
                    await FlushAsync();

                if (sinceControl.Elapsed >= ControlInterval)
                {
                    sinceControl.Restart();
                    var status = await PersistProgressAsync(job.Id, progress, progress.CurrentPath, ct);
                    if (status != "running")
                    {
                        logger.LogInformation("Import job {Job} is now '{Status}' — stopping", job.Id, status);
                        cts.Cancel();
                    }
                }
            }
        }
        finally
        {
            // Results already parsed are written even when pausing or shutting down.
            await FlushAsync();
        }
    }

    // ── Job bookkeeping ──────────────────────────────────────────────────────

    /// <summary>
    /// Adds walker counter deltas (seen / unchanged) to the job row, heartbeats it, and
    /// returns its current status. Outcome counters are written by ImportBatchWriter
    /// inside each batch transaction.
    /// </summary>
    private async Task<string> PersistProgressAsync(int jobId, Progress p, string? currentPath, CancellationToken ct)
    {
        var d = p.TakeDelta();
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        var status = await db.Database.SqlQueryRaw<string>("""
            UPDATE import_jobs SET
                files_seen    = files_seen + {0},
                files_skipped = files_skipped + {1},
                current_path  = COALESCE({2}, current_path),
                updated_at    = NOW()
            WHERE id = {3}
            RETURNING status AS "Value"
            """, d.Seen, d.Skipped, (object?)currentPath ?? DBNull.Value, jobId).ToListAsync(ct);
        return status.FirstOrDefault() ?? "missing";
    }

    private async Task FinishAsync(int jobId, string status, string? error, Progress p)
    {
        await PersistProgressAsync(jobId, p, null, CancellationToken.None);
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        // Only a job still 'running' changes state — never overwrite an operator's pause/cancel.
        await db.ImportJobs.Where(j => j.Id == jobId && j.Status == "running")
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, status)
                .SetProperty(j => j.LastError, error)
                .SetProperty(j => j.FinishedAt, DateTime.UtcNow)
                .SetProperty(j => j.CurrentPath, (string?)null));
    }

    private static string RelPath(string root, string path)
    {
        var rel = Path.GetRelativePath(root, path).Replace('\\', '/');
        return rel == "." ? "" : rel;
    }

    private static DateTime TruncateToMicroseconds(DateTime utc) =>
        new(utc.Ticks - utc.Ticks % 10, DateTimeKind.Utc); // PostgreSQL timestamptz precision

    /// <summary>Thread-safe counters with delta extraction for incremental persistence.</summary>
    private sealed class Progress
    {
        public long Seen, Skipped, Indexed, Duplicate, NotDicom, Failed, Bytes;
        private long _pSeen, _pSkipped;
        public volatile string? CurrentPath;

        public void Add(BatchResult r)
        {
            Interlocked.Add(ref Indexed, r.Indexed);
            Interlocked.Add(ref Duplicate, r.Duplicate);
            Interlocked.Add(ref NotDicom, r.NotDicom);
            Interlocked.Add(ref Failed, r.Failed);
            Interlocked.Add(ref Bytes, r.BytesIndexed);
        }

        /// <summary>Walker counters not yet persisted (outcome counters are persisted per batch).</summary>
        public (long Seen, long Skipped) TakeDelta()
        {
            lock (this)
            {
                long Take(ref long cur, ref long prev) { var v = Interlocked.Read(ref cur); var d = v - prev; prev = v; return d; }
                return (Take(ref Seen, ref _pSeen), Take(ref Skipped, ref _pSkipped));
            }
        }
    }
}
