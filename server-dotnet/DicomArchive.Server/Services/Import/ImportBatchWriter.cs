using System.Data;
using DicomArchive.Server.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace DicomArchive.Server.Services.Import;

/// <summary>Per-status counts for one written batch.</summary>
public sealed record BatchResult(long Indexed, long Duplicate, long NotDicom, long Failed, long BytesIndexed);

/// <summary>
/// Writes import results in set-based batches: one binary COPY into a session temp
/// table, then one statement per DICOM level. A batch of 500 files costs ~10 round
/// trips instead of ~2,000 for per-file upserts.
///
/// The rules mirror live ingest (IngestEndpoints.Prepare), adapted for historical data:
///  • patients keyed on (patient_id, issuer); existing demographics win over imported ones
///  • DOB / sex mismatches and studies claimed by two patients → patient_identity_conflicts
///  • exams.modalities is the union of every modality seen; primary modality prefers images
///  • an instance whose SOP Instance UID is already archived elsewhere is recorded as a
///    duplicate and never overwrites the existing copy
///  • routing rules are NOT evaluated — importing history must not flood destinations
/// </summary>
public sealed class ImportBatchWriter : IAsyncDisposable
{
    private readonly AsyncServiceScope _scope;
    private readonly NpgsqlConnection _conn;
    private readonly int _volumeId;
    private readonly string _volumeName;
    private readonly int _jobId;

    private ImportBatchWriter(AsyncServiceScope scope, NpgsqlConnection conn, int volumeId, string volumeName, int jobId)
    {
        _scope = scope;
        _conn = conn;
        _volumeId = volumeId;
        _volumeName = volumeName;
        _jobId = jobId;
    }

    public static async Task<ImportBatchWriter> CreateAsync(
        IServiceScopeFactory scopes, int volumeId, string volumeName, int jobId, CancellationToken ct)
    {
        var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ArchiveDbContext>();
        var conn = (NpgsqlConnection)db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
            await conn.OpenAsync(ct);

        await using (var cmd = new NpgsqlCommand(CreateTempTableSql, conn))
            await cmd.ExecuteNonQueryAsync(ct);

        return new ImportBatchWriter(scope, conn, volumeId, volumeName, jobId);
    }

    public async Task<BatchResult> WriteAsync(IReadOnlyList<ImportRecord> batch, CancellationToken ct)
    {
        await using var tx = await _conn.BeginTransactionAsync(ct);

        await using (var truncate = new NpgsqlCommand("TRUNCATE import_batch", _conn, tx))
            await truncate.ExecuteNonQueryAsync(ct);

        await CopyAsync(batch, ct);

        await using (var cmd = new NpgsqlCommand(UpsertSql, _conn, tx))
        {
            cmd.Parameters.AddWithValue("vol_id", _volumeId);
            cmd.Parameters.AddWithValue("vol_ae", $"IMPORT:{_volumeName}");
            cmd.Parameters.AddWithValue("prefix", StorageVolumeRegistry.MakeKey(_volumeName, ""));
            cmd.Parameters.AddWithValue("job_id", _jobId);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        long indexed = 0, duplicate = 0, notDicom = 0, failed = 0, bytes = 0;
        await using (var counts = new NpgsqlCommand(
            "SELECT file_status, COUNT(*), COALESCE(SUM(size_bytes), 0) FROM import_batch GROUP BY 1", _conn, tx))
        await using (var r = await counts.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var n = r.GetInt64(1);
                switch (r.GetString(0))
                {
                    case "indexed":   indexed = n; bytes = r.GetInt64(2); break;
                    case "duplicate": duplicate = n; break;
                    case "not_dicom": notDicom = n; break;
                    default:          failed += n; break;
                }
            }
        }

        // Outcome counters move in the same transaction as the rows they count, so a crash
        // can never leave the job's totals out of step with import_files.
        await using (var job = new NpgsqlCommand("""
            UPDATE import_jobs SET
                files_indexed   = files_indexed + @i,
                files_duplicate = files_duplicate + @d,
                files_not_dicom = files_not_dicom + @n,
                files_failed    = files_failed + @f,
                bytes_indexed   = bytes_indexed + @b,
                updated_at      = NOW()
            WHERE id = @job
            """, _conn, tx))
        {
            job.Parameters.AddWithValue("i", indexed);
            job.Parameters.AddWithValue("d", duplicate);
            job.Parameters.AddWithValue("n", notDicom);
            job.Parameters.AddWithValue("f", failed);
            job.Parameters.AddWithValue("b", bytes);
            job.Parameters.AddWithValue("job", _jobId);
            await job.ExecuteNonQueryAsync(ct);
        }

        await tx.CommitAsync(ct);
        return new BatchResult(indexed, duplicate, notDicom, failed, bytes);
    }

    private async Task CopyAsync(IReadOnlyList<ImportRecord> batch, CancellationToken ct)
    {
        await using var w = await _conn.BeginBinaryImportAsync("""
            COPY import_batch (file_status, error, rel_path, dir_path, size_bytes, mtime, sha256,
                patient_id, issuer, id_missing, patient_name, birth_date, sex,
                study_uid, study_date, accession, study_description, referring,
                series_uid, series_number, series_description, modality, body_part, laterality, view_position,
                instance_uid, instance_number, transfer_syntax, rows, columns)
            FROM STDIN (FORMAT BINARY)
            """, ct);

        foreach (var r in batch)
        {
            var parsed = r.Status == "parsed";
            await w.StartRowAsync(ct);
            await Text(w, r.Status, ct);
            await Text(w, r.Error, ct);
            await Text(w, r.File.RelPath, ct);
            await Text(w, r.File.DirPath, ct);
            await w.WriteAsync(r.File.Size, NpgsqlDbType.Bigint, ct);
            await w.WriteAsync(r.File.MtimeUtc, NpgsqlDbType.TimestampTz, ct);
            await Text(w, r.Sha256, ct);
            await Text(w, parsed ? r.PatientId : null, ct);
            await Text(w, parsed ? r.Issuer : null, ct);
            await w.WriteAsync(r.IdMissing, NpgsqlDbType.Boolean, ct);
            await Text(w, r.PatientName, ct);
            await Date(w, r.BirthDate, ct);
            await Text(w, r.Sex, ct);
            await Text(w, r.StudyUid, ct);
            await Date(w, r.StudyDate, ct);
            await Text(w, r.Accession, ct);
            await Text(w, r.StudyDescription, ct);
            await Text(w, r.ReferringPhysician, ct);
            await Text(w, r.SeriesUid, ct);
            await Int(w, r.SeriesNumber, ct);
            await Text(w, r.SeriesDescription, ct);
            await Text(w, r.Modality, ct);
            await Text(w, r.BodyPart, ct);
            await Text(w, r.Laterality, ct);
            await Text(w, r.ViewPosition, ct);
            await Text(w, r.InstanceUid, ct);
            await Int(w, r.InstanceNumber, ct);
            await Text(w, r.TransferSyntax, ct);
            await Int(w, r.Rows, ct);
            await Int(w, r.Columns, ct);
        }
        await w.CompleteAsync(ct);
    }

    private static Task Text(NpgsqlBinaryImporter w, string? v, CancellationToken ct) =>
        v is null ? w.WriteNullAsync(ct) : w.WriteAsync(v, NpgsqlDbType.Text, ct);

    private static Task Int(NpgsqlBinaryImporter w, int? v, CancellationToken ct) =>
        v is null ? w.WriteNullAsync(ct) : w.WriteAsync(v.Value, NpgsqlDbType.Integer, ct);

    private static Task Date(NpgsqlBinaryImporter w, DateOnly? v, CancellationToken ct) =>
        v is null ? w.WriteNullAsync(ct) : w.WriteAsync(v.Value, NpgsqlDbType.Date, ct);

    public ValueTask DisposeAsync() => _scope.DisposeAsync();

    // ── SQL ───────────────────────────────────────────────────────────────────

    private const string CreateTempTableSql = """
        CREATE TEMP TABLE IF NOT EXISTS import_batch (
            file_status TEXT, error TEXT, rel_path TEXT, dir_path TEXT, size_bytes BIGINT,
            mtime TIMESTAMPTZ, sha256 TEXT,
            patient_id TEXT, issuer TEXT, id_missing BOOLEAN, patient_name TEXT, birth_date DATE, sex TEXT,
            study_uid TEXT, study_date DATE, accession TEXT, study_description TEXT, referring TEXT,
            series_uid TEXT, series_number INTEGER, series_description TEXT, modality TEXT,
            body_part TEXT, laterality TEXT, view_position TEXT,
            instance_uid TEXT, instance_number INTEGER, transfer_syntax TEXT, rows INTEGER, columns INTEGER
        )
        """;

    private const string UpsertSql = """
        -- 1. Patients (existing demographics win over historical ones)
        INSERT INTO patients (patient_id, issuer, name, birth_date, sex, id_missing, created_at)
        SELECT DISTINCT ON (patient_id, issuer)
               patient_id, issuer, patient_name, birth_date, sex, id_missing, NOW()
        FROM import_batch WHERE file_status = 'parsed'
        ORDER BY patient_id, issuer, (birth_date IS NULL), (patient_name IS NULL)
        ON CONFLICT (patient_id, issuer) DO UPDATE
            SET name       = COALESCE(patients.name, EXCLUDED.name),
                birth_date = COALESCE(patients.birth_date, EXCLUDED.birth_date),
                sex        = COALESCE(patients.sex, EXCLUDED.sex);

        -- 2. Demographic conflicts against the (now settled) patient record
        INSERT INTO patient_identity_conflicts
            (patient_id, study_uid, instance_uid, field, existing_value, incoming_value, sending_ae)
        SELECT DISTINCT ON (p.id, b.study_uid)
               p.id, b.study_uid, b.instance_uid, 'birth_date', p.birth_date::text, b.birth_date::text, @vol_ae
        FROM import_batch b JOIN patients p ON p.patient_id = b.patient_id AND p.issuer = b.issuer
        WHERE b.file_status = 'parsed' AND NOT b.id_missing
          AND b.birth_date IS NOT NULL AND p.birth_date IS NOT NULL AND b.birth_date <> p.birth_date
        ON CONFLICT (patient_id, study_uid, field) DO NOTHING;

        INSERT INTO patient_identity_conflicts
            (patient_id, study_uid, instance_uid, field, existing_value, incoming_value, sending_ae)
        SELECT DISTINCT ON (p.id, b.study_uid)
               p.id, b.study_uid, b.instance_uid, 'sex', trim(p.sex), b.sex, @vol_ae
        FROM import_batch b JOIN patients p ON p.patient_id = b.patient_id AND p.issuer = b.issuer
        WHERE b.file_status = 'parsed' AND NOT b.id_missing
          AND b.sex IS NOT NULL AND p.sex IS NOT NULL AND upper(trim(p.sex)) <> upper(b.sex)
        ON CONFLICT (patient_id, study_uid, field) DO NOTHING;

        -- 3. Exams (primary modality prefers image objects; modalities = union)
        INSERT INTO exams (patient_id, study_uid, study_date, accession, description,
                           modality, modalities, referring_physician, created_at)
        SELECT DISTINCT ON (b.study_uid)
               p.id, b.study_uid, b.study_date, b.accession, b.study_description,
               NULLIF(b.modality, ''),
               ARRAY(SELECT DISTINCT b2.modality FROM import_batch b2
                     WHERE b2.study_uid = b.study_uid AND b2.file_status = 'parsed'
                       AND COALESCE(b2.modality, '') <> '' ORDER BY 1),
               b.referring, NOW()
        FROM import_batch b JOIN patients p ON p.patient_id = b.patient_id AND p.issuer = b.issuer
        WHERE b.file_status = 'parsed'
        ORDER BY b.study_uid, (b.modality IS NULL OR b.modality IN ('SR','KO','PR','DOC','OT')), b.modality
        ON CONFLICT (study_uid) DO UPDATE
            SET study_date          = COALESCE(exams.study_date, EXCLUDED.study_date),
                accession           = COALESCE(exams.accession, EXCLUDED.accession),
                description         = COALESCE(exams.description, EXCLUDED.description),
                referring_physician = COALESCE(exams.referring_physician, EXCLUDED.referring_physician),
                modality            = CASE
                    WHEN EXCLUDED.modality IS NULL THEN exams.modality
                    WHEN exams.modality IS NULL THEN EXCLUDED.modality
                    WHEN exams.modality IN ('SR','KO','PR','DOC','OT')
                         AND EXCLUDED.modality NOT IN ('SR','KO','PR','DOC','OT') THEN EXCLUDED.modality
                    ELSE exams.modality END,
                modalities          = ARRAY(SELECT DISTINCT m
                                            FROM unnest(exams.modalities || EXCLUDED.modalities) AS m
                                            ORDER BY m);

        -- 4. A study whose files claim a different patient than the one it is filed under
        INSERT INTO patient_identity_conflicts
            (patient_id, study_uid, instance_uid, field, existing_value, incoming_value, sending_ae)
        SELECT DISTINCT ON (e.patient_id, b.study_uid)
               e.patient_id, b.study_uid, b.instance_uid, 'study_patient',
               'patients.id=' || e.patient_id,
               'patients.id=' || p.id || ' (' || b.patient_id || '^' || b.issuer || ')', @vol_ae
        FROM import_batch b
        JOIN patients p ON p.patient_id = b.patient_id AND p.issuer = b.issuer
        JOIN exams e ON e.study_uid = b.study_uid
        WHERE b.file_status = 'parsed' AND e.patient_id <> p.id
        ON CONFLICT (patient_id, study_uid, field) DO NOTHING;

        -- 5. Series
        INSERT INTO series (exam_id, series_uid, series_number, body_part, modality,
                            description, laterality, view_position, created_at)
        SELECT DISTINCT ON (b.series_uid)
               e.id, b.series_uid, b.series_number, b.body_part, NULLIF(b.modality, ''),
               b.series_description, b.laterality, b.view_position, NOW()
        FROM import_batch b JOIN exams e ON e.study_uid = b.study_uid
        WHERE b.file_status = 'parsed'
        ORDER BY b.series_uid
        ON CONFLICT (series_uid) DO UPDATE
            SET body_part     = COALESCE(series.body_part, EXCLUDED.body_part),
                modality      = COALESCE(series.modality, EXCLUDED.modality),
                series_number = COALESCE(series.series_number, EXCLUDED.series_number),
                description   = COALESCE(series.description, EXCLUDED.description),
                laterality    = COALESCE(series.laterality, EXCLUDED.laterality),
                view_position = COALESCE(series.view_position, EXCLUDED.view_position);

        -- 6. Instances: new UIDs are indexed in place; a UID already archived at another
        --    location is a duplicate (the existing copy is kept). Re-scanning the same
        --    file refreshes its size / hash.
        WITH ins AS (
            INSERT INTO instances (series_id, instance_uid, instance_number, blob_key, size_bytes, sha256,
                                   transfer_syntax, rows, columns, received_at, receiving_ae, status)
            SELECT DISTINCT ON (b.instance_uid)
                   s.id, b.instance_uid, b.instance_number, @prefix || b.rel_path, b.size_bytes, b.sha256,
                   b.transfer_syntax, b.rows, b.columns, NOW(), @vol_ae, 'stored'
            FROM import_batch b JOIN series s ON s.series_uid = b.series_uid
            WHERE b.file_status = 'parsed'
            ORDER BY b.instance_uid, b.rel_path
            ON CONFLICT (instance_uid) DO UPDATE
                SET size_bytes      = EXCLUDED.size_bytes,
                    sha256          = COALESCE(EXCLUDED.sha256, instances.sha256),
                    transfer_syntax = COALESCE(EXCLUDED.transfer_syntax, instances.transfer_syntax)
                WHERE instances.blob_key = EXCLUDED.blob_key
            RETURNING blob_key)
        UPDATE import_batch b SET file_status = 'indexed'
        FROM ins WHERE ins.blob_key = @prefix || b.rel_path;

        UPDATE import_batch b
        SET file_status = 'duplicate',
            error = 'SOP Instance UID already archived at ' || i.blob_key
        FROM instances i
        WHERE b.file_status = 'parsed' AND i.instance_uid = b.instance_uid;

        UPDATE import_batch SET file_status = 'failed', error = 'not written (no matching series)'
        WHERE file_status = 'parsed';

        -- 7. Per-file checkpoint / audit trail
        INSERT INTO import_files (volume_id, job_id, dir_path, rel_path, size_bytes, mtime,
                                  status, instance_uid, error, processed_at)
        SELECT @vol_id, @job_id, dir_path, rel_path, size_bytes, mtime, file_status, instance_uid, error, NOW()
        FROM import_batch
        ON CONFLICT (volume_id, rel_path) DO UPDATE
            SET job_id       = EXCLUDED.job_id,
                dir_path     = EXCLUDED.dir_path,
                size_bytes   = EXCLUDED.size_bytes,
                mtime        = EXCLUDED.mtime,
                status       = EXCLUDED.status,
                instance_uid = EXCLUDED.instance_uid,
                error        = EXCLUDED.error,
                processed_at = EXCLUDED.processed_at;
        """;
}
