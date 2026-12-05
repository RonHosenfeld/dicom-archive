using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Data;

/// <summary>
/// Runs the DDL to create all tables on startup if they don't already exist.
/// Mirrors the schema in agent/database.py — all CREATE TABLE IF NOT EXISTS,
/// so it is safe to run against an existing database.
/// </summary>
public static class SchemaInitializer
{
    private const string Ddl = """
        CREATE TABLE IF NOT EXISTS patients (
            id          SERIAL PRIMARY KEY,
            patient_id  TEXT NOT NULL,
            issuer      TEXT NOT NULL DEFAULT '',
            id_missing  BOOLEAN NOT NULL DEFAULT FALSE,
            name        TEXT,
            birth_date  DATE,
            sex         CHAR(1),
            created_at  TIMESTAMPTZ DEFAULT NOW()
        );

        CREATE TABLE IF NOT EXISTS exams (
            id                  SERIAL PRIMARY KEY,
            patient_id          INTEGER NOT NULL REFERENCES patients(id) ON DELETE CASCADE,
            study_uid           TEXT NOT NULL,
            study_date          DATE,
            study_time          TEXT,
            accession           TEXT,
            description         TEXT,
            modality            TEXT,
            referring_physician TEXT,
            created_at          TIMESTAMPTZ DEFAULT NOW(),
            UNIQUE (study_uid)
        );

        CREATE TABLE IF NOT EXISTS series (
            id            SERIAL PRIMARY KEY,
            exam_id       INTEGER NOT NULL REFERENCES exams(id) ON DELETE CASCADE,
            series_uid    TEXT NOT NULL,
            series_number INTEGER,
            series_date   DATE,
            body_part     TEXT,
            description   TEXT,
            laterality    TEXT,
            view_position TEXT,
            created_at    TIMESTAMPTZ DEFAULT NOW(),
            UNIQUE (series_uid)
        );

        CREATE TABLE IF NOT EXISTS instances (
            id              SERIAL PRIMARY KEY,
            series_id       INTEGER NOT NULL REFERENCES series(id) ON DELETE CASCADE,
            instance_uid    TEXT NOT NULL,
            instance_number INTEGER,
            blob_key        TEXT NOT NULL,
            blob_uri        TEXT,
            size_bytes      BIGINT,
            sha256          TEXT,
            transfer_syntax TEXT,
            rows            INTEGER,
            columns         INTEGER,
            received_at     TIMESTAMPTZ DEFAULT NOW(),
            sending_ae      TEXT,
            receiving_ae    TEXT,
            status          TEXT NOT NULL DEFAULT 'stored',
            UNIQUE (instance_uid)
        );

        CREATE TABLE IF NOT EXISTS ae_destinations (
            id          SERIAL PRIMARY KEY,
            name        TEXT NOT NULL,
            ae_title    TEXT NOT NULL,
            host        TEXT NOT NULL,
            port        INTEGER NOT NULL DEFAULT 104,
            description TEXT,
            enabled     BOOLEAN NOT NULL DEFAULT TRUE,
            created_at  TIMESTAMPTZ DEFAULT NOW(),
            updated_at  TIMESTAMPTZ DEFAULT NOW(),
            UNIQUE (name)
        );

        CREATE TABLE IF NOT EXISTS routing_rules (
            id                  SERIAL PRIMARY KEY,
            name                TEXT NOT NULL,
            priority            INTEGER NOT NULL DEFAULT 100,
            enabled             BOOLEAN NOT NULL DEFAULT TRUE,
            match_modality      TEXT,
            match_ae_title      TEXT,
            match_receiving_ae  TEXT,
            match_body_part     TEXT,
            on_receive          BOOLEAN NOT NULL DEFAULT FALSE,
            description         TEXT,
            created_at          TIMESTAMPTZ DEFAULT NOW(),
            updated_at          TIMESTAMPTZ DEFAULT NOW()
        );

        CREATE TABLE IF NOT EXISTS rule_destinations (
            rule_id        INTEGER NOT NULL REFERENCES routing_rules(id) ON DELETE CASCADE,
            destination_id INTEGER NOT NULL REFERENCES ae_destinations(id) ON DELETE CASCADE,
            PRIMARY KEY (rule_id, destination_id)
        );

        CREATE TABLE IF NOT EXISTS routing_log (
            id             SERIAL PRIMARY KEY,
            instance_id    INTEGER REFERENCES instances(id) ON DELETE SET NULL,
            rule_id        INTEGER REFERENCES routing_rules(id) ON DELETE SET NULL,
            destination_id INTEGER REFERENCES ae_destinations(id) ON DELETE SET NULL,
            status         TEXT NOT NULL DEFAULT 'queued',
            attempts       INTEGER NOT NULL DEFAULT 0,
            last_error     TEXT,
            queued_at      TIMESTAMPTZ DEFAULT NOW(),
            sent_at        TIMESTAMPTZ
        );

        CREATE TABLE IF NOT EXISTS agents (
            id                 SERIAL PRIMARY KEY,
            ae_title           TEXT NOT NULL,
            host               TEXT,
            description        TEXT,
            enabled            BOOLEAN NOT NULL DEFAULT TRUE,
            storage_backend    TEXT,
            version            TEXT,
            first_seen         TIMESTAMPTZ DEFAULT NOW(),
            last_seen          TIMESTAMPTZ DEFAULT NOW(),
            instances_received BIGINT NOT NULL DEFAULT 0,
            UNIQUE (ae_title)
        );

        -- Non-destructive migration: add status column to instances if upgrading
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='instances' AND column_name='status'
          ) THEN
            ALTER TABLE instances ADD COLUMN status TEXT NOT NULL DEFAULT 'stored';
          END IF;
        END $$;

        -- SOP Class UID per instance (IMAGE-level C-FIND, C-GET context negotiation). Null for rows
        -- indexed before this column existed and for bulk imports.
        ALTER TABLE instances ADD COLUMN IF NOT EXISTS sop_class_uid TEXT;

        -- Non-destructive migration: add routing_mode + remote_agent_ae to ae_destinations
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='ae_destinations' AND column_name='routing_mode'
          ) THEN
            ALTER TABLE ae_destinations ADD COLUMN routing_mode TEXT NOT NULL DEFAULT 'direct';
            ALTER TABLE ae_destinations ADD COLUMN remote_agent_ae TEXT;
          END IF;
        END $$;

        -- Non-destructive migration: add service_bus_message_id + study_uid to routing_log
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='routing_log' AND column_name='service_bus_message_id'
          ) THEN
            ALTER TABLE routing_log ADD COLUMN service_bus_message_id TEXT;
            ALTER TABLE routing_log ADD COLUMN study_uid TEXT;
          END IF;
        END $$;

        -- Remote routing log (study-level tracking for Service Bus routing)
        CREATE TABLE IF NOT EXISTS remote_routing_log (
            id                     SERIAL PRIMARY KEY,
            study_uid              TEXT NOT NULL,
            rule_id                INTEGER REFERENCES routing_rules(id) ON DELETE SET NULL,
            destination_id         INTEGER REFERENCES ae_destinations(id) ON DELETE SET NULL,
            remote_agent_ae        TEXT,
            status                 TEXT NOT NULL DEFAULT 'published',
            service_bus_message_id TEXT,
            instance_count         INTEGER NOT NULL DEFAULT 0,
            instances_delivered    INTEGER NOT NULL DEFAULT 0,
            last_error             TEXT,
            published_at           TIMESTAMPTZ DEFAULT NOW(),
            completed_at           TIMESTAMPTZ
        );

        -- Non-destructive migration: add listen_port column to agents
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='agents' AND column_name='listen_port'
          ) THEN
            ALTER TABLE agents ADD COLUMN listen_port INTEGER;
          END IF;
        END $$;

        -- Non-destructive migration: add regex pattern columns to routing_rules
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='routing_rules' AND column_name='match_description_pattern'
          ) THEN
            ALTER TABLE routing_rules ADD COLUMN match_description_pattern TEXT;
            ALTER TABLE routing_rules ADD COLUMN match_referring_pattern TEXT;
          END IF;
        END $$;

        -- ── Patient identity: (patient_id, issuer) replaces patient_id-only uniqueness ──
        ALTER TABLE patients ADD COLUMN IF NOT EXISTS issuer TEXT NOT NULL DEFAULT '';
        ALTER TABLE patients ADD COLUMN IF NOT EXISTS id_missing BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE patients DROP CONSTRAINT IF EXISTS patients_patient_id_key;
        CREATE UNIQUE INDEX IF NOT EXISTS uq_patients_identity ON patients(patient_id, issuer);

        -- Split the legacy catch-all "UNKNOWN" patient: one placeholder patient per study.
        INSERT INTO patients (patient_id, issuer, id_missing, created_at)
        SELECT 'UNKNOWN', 'urn:missing-patient-id:' || e.study_uid, TRUE, NOW()
        FROM exams e JOIN patients p ON p.id = e.patient_id
        WHERE p.patient_id IN ('UNKNOWN', '') AND p.issuer = ''
        ON CONFLICT (patient_id, issuer) DO NOTHING;
        UPDATE exams e SET patient_id = np.id
        FROM patients p, patients np
        WHERE p.id = e.patient_id AND p.patient_id IN ('UNKNOWN', '') AND p.issuer = ''
          AND np.patient_id = 'UNKNOWN' AND np.issuer = 'urn:missing-patient-id:' || e.study_uid;
        DELETE FROM patients p
        WHERE p.patient_id IN ('UNKNOWN', '') AND p.issuer = ''
          AND NOT EXISTS (SELECT 1 FROM exams e WHERE e.patient_id = p.id);

        CREATE TABLE IF NOT EXISTS patient_identity_conflicts (
            id             SERIAL PRIMARY KEY,
            patient_id     INTEGER REFERENCES patients(id) ON DELETE CASCADE,
            study_uid      TEXT NOT NULL,
            instance_uid   TEXT,
            field          TEXT NOT NULL,
            existing_value TEXT,
            incoming_value TEXT,
            sending_ae     TEXT,
            detected_at    TIMESTAMPTZ DEFAULT NOW(),
            resolved       BOOLEAN NOT NULL DEFAULT FALSE
        );
        CREATE UNIQUE INDEX IF NOT EXISTS uq_identity_conflict
            ON patient_identity_conflicts(patient_id, study_uid, field);
        CREATE INDEX IF NOT EXISTS idx_identity_conflicts_open
            ON patient_identity_conflicts(patient_id) WHERE NOT resolved;

        -- ── Modalities: per-series modality + every modality in the study ──
        ALTER TABLE series ADD COLUMN IF NOT EXISTS modality TEXT;
        ALTER TABLE exams ADD COLUMN IF NOT EXISTS modalities TEXT[] NOT NULL DEFAULT ARRAY[]::text[];
        UPDATE exams SET modalities = ARRAY[modality]
        WHERE cardinality(modalities) = 0 AND COALESCE(modality, '') <> '';
        CREATE INDEX IF NOT EXISTS idx_exams_modalities ON exams USING gin (modalities);

        -- Prior lookup: a patient's studies newest-first
        CREATE INDEX IF NOT EXISTS idx_exams_patient_date ON exams(patient_id, study_date DESC);

        -- ── In-place catalog of pre-existing DICOM trees (bulk import) ──
        CREATE TABLE IF NOT EXISTS storage_volumes (
            id          SERIAL PRIMARY KEY,
            name        TEXT NOT NULL UNIQUE,
            root_path   TEXT NOT NULL,
            description TEXT,
            created_at  TIMESTAMPTZ DEFAULT NOW()
        );
        CREATE TABLE IF NOT EXISTS import_jobs (
            id              SERIAL PRIMARY KEY,
            volume_id       INTEGER NOT NULL REFERENCES storage_volumes(id) ON DELETE CASCADE,
            sub_path        TEXT NOT NULL DEFAULT '',
            default_issuer  TEXT NOT NULL DEFAULT '',
            compute_sha256  BOOLEAN NOT NULL DEFAULT FALSE,
            workers         INTEGER NOT NULL DEFAULT 8,
            status          TEXT NOT NULL DEFAULT 'queued',
            files_seen      BIGINT NOT NULL DEFAULT 0,
            files_skipped   BIGINT NOT NULL DEFAULT 0,
            files_indexed   BIGINT NOT NULL DEFAULT 0,
            files_duplicate BIGINT NOT NULL DEFAULT 0,
            files_not_dicom BIGINT NOT NULL DEFAULT 0,
            files_failed    BIGINT NOT NULL DEFAULT 0,
            bytes_indexed   BIGINT NOT NULL DEFAULT 0,
            current_path    TEXT,
            last_error      TEXT,
            created_at      TIMESTAMPTZ DEFAULT NOW(),
            started_at      TIMESTAMPTZ,
            finished_at     TIMESTAMPTZ,
            updated_at      TIMESTAMPTZ
        );
        CREATE TABLE IF NOT EXISTS import_files (
            id           BIGSERIAL PRIMARY KEY,
            volume_id    INTEGER NOT NULL REFERENCES storage_volumes(id) ON DELETE CASCADE,
            job_id       INTEGER REFERENCES import_jobs(id) ON DELETE SET NULL,
            dir_path     TEXT NOT NULL,
            rel_path     TEXT NOT NULL,
            size_bytes   BIGINT,
            mtime        TIMESTAMPTZ,
            status       TEXT NOT NULL,
            instance_uid TEXT,
            error        TEXT,
            processed_at TIMESTAMPTZ DEFAULT NOW(),
            UNIQUE (volume_id, rel_path)
        );
        CREATE INDEX IF NOT EXISTS idx_import_files_dir ON import_files(volume_id, dir_path);
        CREATE INDEX IF NOT EXISTS idx_import_files_job_status ON import_files(job_id, status);

        -- ── Prior routing ──
        ALTER TABLE routing_rules ADD COLUMN IF NOT EXISTS prior_count INTEGER;
        ALTER TABLE routing_rules ADD COLUMN IF NOT EXISTS prior_modalities TEXT[];
        ALTER TABLE routing_rules ADD COLUMN IF NOT EXISTS prior_max_age_years INTEGER;
        ALTER TABLE routing_rules ADD COLUMN IF NOT EXISTS prior_description_pattern TEXT;

        -- First time a rule × destination matched a study: drives study-level actions
        -- (companion-object catch-up, prior requests) exactly once per study.
        CREATE TABLE IF NOT EXISTS study_rule_matches (
            study_uid      TEXT NOT NULL,
            rule_id        INTEGER NOT NULL REFERENCES routing_rules(id) ON DELETE CASCADE,
            destination_id INTEGER NOT NULL REFERENCES ae_destinations(id) ON DELETE CASCADE,
            matched_at     TIMESTAMPTZ DEFAULT NOW(),
            PRIMARY KEY (study_uid, rule_id, destination_id)
        );

        CREATE TABLE IF NOT EXISTS prior_route_requests (
            id                SERIAL PRIMARY KEY,
            trigger_type      TEXT NOT NULL,
            trigger_key       TEXT NOT NULL,
            trigger_study_uid TEXT,
            trigger_accession TEXT,
            patient_id        INTEGER NOT NULL REFERENCES patients(id) ON DELETE CASCADE,
            reference_date    DATE,
            rule_id           INTEGER REFERENCES routing_rules(id) ON DELETE SET NULL,
            destination_id    INTEGER REFERENCES ae_destinations(id) ON DELETE SET NULL,
            status            TEXT NOT NULL DEFAULT 'pending',
            priors_selected   INTEGER NOT NULL DEFAULT 0,
            instances_queued  INTEGER NOT NULL DEFAULT 0,
            detail            TEXT,
            created_at        TIMESTAMPTZ DEFAULT NOW(),
            processed_at      TIMESTAMPTZ
        );
        CREATE UNIQUE INDEX IF NOT EXISTS uq_prior_route_request
            ON prior_route_requests(trigger_key, rule_id, destination_id);
        CREATE INDEX IF NOT EXISTS idx_prior_route_requests_pending
            ON prior_route_requests(created_at) WHERE status = 'pending';

        CREATE TABLE IF NOT EXISTS prior_route_items (
            id                     SERIAL PRIMARY KEY,
            request_id             INTEGER NOT NULL REFERENCES prior_route_requests(id) ON DELETE CASCADE,
            rank                   INTEGER NOT NULL,
            prior_study_uid        TEXT NOT NULL,
            prior_study_date       DATE,
            description            TEXT,
            modalities             TEXT[] NOT NULL DEFAULT ARRAY[]::text[],
            instances_queued       INTEGER NOT NULL DEFAULT 0,
            instances_already_sent INTEGER NOT NULL DEFAULT 0,
            action                 TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_prior_route_items_request ON prior_route_items(request_id);

        -- ── HL7 order interface ──
        ALTER TABLE routing_rules ADD COLUMN IF NOT EXISTS on_order BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE prior_route_requests ADD COLUMN IF NOT EXISTS not_before TIMESTAMPTZ;
        ALTER TABLE prior_route_requests ADD COLUMN IF NOT EXISTS trigger_modality TEXT;

        CREATE TABLE IF NOT EXISTS hl7_messages (
            id                  BIGSERIAL PRIMARY KEY,
            received_at         TIMESTAMPTZ DEFAULT NOW(),
            transport           TEXT NOT NULL,
            remote_address      TEXT,
            sending_application TEXT,
            sending_facility    TEXT,
            message_type        TEXT,
            control_id          TEXT,
            status              TEXT NOT NULL DEFAULT 'received',
            ack_code            TEXT,
            error               TEXT,
            raw                 TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_hl7_messages_control
            ON hl7_messages(sending_facility, control_id) WHERE status IN ('processed', 'ignored');
        CREATE INDEX IF NOT EXISTS idx_hl7_messages_received ON hl7_messages(received_at DESC);

        CREATE TABLE IF NOT EXISTS orders (
            id                    SERIAL PRIMARY KEY,
            order_key             TEXT NOT NULL UNIQUE,
            sending_facility      TEXT,
            accession             TEXT,
            placer_number         TEXT,
            filler_number         TEXT,
            patient_mrn           TEXT NOT NULL,
            patient_issuer        TEXT NOT NULL DEFAULT '',
            patient_name          TEXT,
            birth_date            DATE,
            sex                   TEXT,
            patient_id            INTEGER REFERENCES patients(id) ON DELETE SET NULL,
            procedure_code        TEXT,
            procedure_description TEXT,
            modality              TEXT,
            ordering_provider     TEXT,
            scheduled_at          TIMESTAMPTZ,
            study_uid             TEXT,
            status                TEXT NOT NULL DEFAULT 'scheduled',
            order_control         TEXT,
            detail                TEXT,
            last_message_id       BIGINT,
            created_at            TIMESTAMPTZ DEFAULT NOW(),
            updated_at            TIMESTAMPTZ DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS idx_orders_accession ON orders(accession) WHERE accession IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_orders_patient ON orders(patient_id);
        CREATE INDEX IF NOT EXISTS idx_exams_accession ON exams(accession) WHERE accession IS NOT NULL;

        CREATE TABLE IF NOT EXISTS procedure_modality_map (
            id                  SERIAL PRIMARY KEY,
            procedure_code      TEXT,
            description_pattern TEXT,
            modality            TEXT NOT NULL,
            created_at          TIMESTAMPTZ DEFAULT NOW(),
            CHECK (procedure_code IS NOT NULL OR description_pattern IS NOT NULL)
        );
        CREATE UNIQUE INDEX IF NOT EXISTS uq_procedure_map_code
            ON procedure_modality_map(upper(procedure_code)) WHERE procedure_code IS NOT NULL;

        -- Trigram extension + indexes for fast ILIKE searches
        CREATE EXTENSION IF NOT EXISTS pg_trgm;

        CREATE INDEX IF NOT EXISTS idx_patients_name_trgm
            ON patients USING gin (name gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS idx_patients_pid_trgm
            ON patients USING gin (patient_id gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS idx_exams_accession_trgm
            ON exams USING gin (accession gin_trgm_ops);
        CREATE INDEX IF NOT EXISTS idx_exams_description_trgm
            ON exams USING gin (description gin_trgm_ops);

        -- Routing queue: retry scheduling + send leases (replaces the fixed 3-attempt limit)
        ALTER TABLE routing_log ADD COLUMN IF NOT EXISTS next_attempt_at TIMESTAMPTZ;
        ALTER TABLE routing_log ADD COLUMN IF NOT EXISTS claimed_at TIMESTAMPTZ;
        DROP INDEX IF EXISTS idx_routing_log_queue;
        -- Legacy failures (old 3-attempt rule, no retry schedule) stay terminal after upgrade
        -- rather than being re-sent automatically; they can still be resent from the UI.
        UPDATE routing_log SET status = 'dead'
        WHERE status = 'failed' AND attempts >= 3 AND next_attempt_at IS NULL;
        -- Send order: current exams (priority 100) ahead of priors (200)
        ALTER TABLE routing_log ADD COLUMN IF NOT EXISTS priority INTEGER NOT NULL DEFAULT 100;
        DROP INDEX IF EXISTS idx_routing_log_ready;
        CREATE INDEX IF NOT EXISTS idx_routing_log_ready_prio
            ON routing_log(priority, queued_at)
            WHERE status IN ('queued', 'failed');
        CREATE INDEX IF NOT EXISTS idx_routing_log_sending
            ON routing_log(claimed_at)
            WHERE status = 'sending';

        -- Foreign key indexes (critical for JOIN and CASCADE performance at scale)
        CREATE INDEX IF NOT EXISTS idx_exams_patient_id ON exams(patient_id);
        CREATE INDEX IF NOT EXISTS idx_series_exam_id ON series(exam_id);
        CREATE INDEX IF NOT EXISTS idx_instances_series_id ON instances(series_id);
        CREATE INDEX IF NOT EXISTS idx_routing_log_instance_id ON routing_log(instance_id);
        CREATE INDEX IF NOT EXISTS idx_routing_log_destination_id ON routing_log(destination_id);
        CREATE INDEX IF NOT EXISTS idx_routing_log_rule_id ON routing_log(rule_id);
        CREATE INDEX IF NOT EXISTS idx_remote_routing_log_destination_id ON remote_routing_log(destination_id);
        CREATE INDEX IF NOT EXISTS idx_remote_routing_log_rule_id ON remote_routing_log(rule_id);

        -- Query-pattern indexes (columns used in WHERE/ORDER BY)
        CREATE INDEX IF NOT EXISTS idx_exams_study_date ON exams(study_date DESC);
        CREATE INDEX IF NOT EXISTS idx_exams_modality ON exams(modality);
        CREATE INDEX IF NOT EXISTS idx_instances_received_at ON instances(received_at);
        CREATE INDEX IF NOT EXISTS idx_instances_status ON instances(status);
        CREATE INDEX IF NOT EXISTS idx_routing_log_queued_at ON routing_log(queued_at DESC);
        CREATE INDEX IF NOT EXISTS idx_remote_routing_log_study_uid ON remote_routing_log(study_uid);

        -- Non-destructive migration: add claimed_at column to remote_routing_log
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='remote_routing_log' AND column_name='claimed_at'
          ) THEN
            ALTER TABLE remote_routing_log ADD COLUMN claimed_at TIMESTAMPTZ;
          END IF;
        END $$;

        -- Non-destructive migration: agent staging backlog (reported via heartbeat)
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS staging_backlog INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS staging_oldest_seconds INTEGER NOT NULL DEFAULT 0;

        -- Remote routing: study stability window + late-instance tracking
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS last_instance_at TIMESTAMPTZ;
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS resend_after_ack BOOLEAN NOT NULL DEFAULT FALSE;

        -- One active remote route per study × destination. Older duplicates (created by
        -- the previous racy check-then-insert) are retired before the index is built.
        UPDATE remote_routing_log r SET status = 'superseded'
        WHERE r.status IN ('waiting', 'published', 'claimed')
          AND EXISTS (SELECT 1 FROM remote_routing_log r2
                      WHERE r2.study_uid = r.study_uid
                        AND r2.destination_id IS NOT DISTINCT FROM r.destination_id
                        AND r2.status IN ('waiting', 'published', 'claimed')
                        AND r2.id < r.id);
        CREATE UNIQUE INDEX IF NOT EXISTS uq_remote_routing_active
            ON remote_routing_log(study_uid, destination_id)
            WHERE status IN ('waiting', 'published', 'claimed');
        CREATE INDEX IF NOT EXISTS idx_remote_routing_waiting
            ON remote_routing_log(last_instance_at)
            WHERE status = 'waiting';

        -- Partial index for pending remote routes (used by polling endpoint)
        CREATE INDEX IF NOT EXISTS idx_remote_routing_log_pending
            ON remote_routing_log(remote_agent_ae) WHERE status IN ('published', 'claimed');

        -- Non-destructive migration: add config columns to agents
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='agents' AND column_name='config_instance_concurrency'
          ) THEN
            ALTER TABLE agents ADD COLUMN config_instance_concurrency INTEGER;
          END IF;
        END $$;

        -- Non-destructive migration: add coercion columns to ae_destinations
        DO $$
        BEGIN
          IF NOT EXISTS (
            SELECT 1 FROM information_schema.columns
            WHERE table_name='ae_destinations' AND column_name='coercion_action'
          ) THEN
            ALTER TABLE ae_destinations ADD COLUMN coercion_action TEXT;
            ALTER TABLE ae_destinations ADD COLUMN coercion_prefix TEXT;
          END IF;
        END $$;

        -- Topology page: activity cursor for routing rows (updated in place on claim/success/failure)
        ALTER TABLE routing_log ADD COLUMN IF NOT EXISTS last_activity_at TIMESTAMPTZ;
        CREATE INDEX IF NOT EXISTS idx_routing_log_last_activity
            ON routing_log(last_activity_at DESC) WHERE last_activity_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_routing_log_sent_ok
            ON routing_log(sent_at) WHERE status = 'success';
        CREATE INDEX IF NOT EXISTS idx_routing_log_dead_dest
            ON routing_log(destination_id) WHERE status = 'dead';
        -- Backfill recent rows so the Topology traffic view has history right after upgrade
        UPDATE routing_log SET last_activity_at = COALESCE(sent_at, claimed_at, queued_at)
        WHERE last_activity_at IS NULL AND status <> 'queued'
          AND queued_at >= NOW() - interval '2 days';
        CREATE INDEX IF NOT EXISTS idx_remote_routing_log_completed
            ON remote_routing_log(completed_at) WHERE completed_at IS NOT NULL;
        CREATE INDEX IF NOT EXISTS idx_instances_receiving_ae_received
            ON instances(receiving_ae, received_at);

        -- Topology page: Q/R retrieve traffic (one row per C-MOVE / C-GET operation)
        CREATE TABLE IF NOT EXISTS qr_transfer_log (
            id              SERIAL PRIMARY KEY,
            op              TEXT NOT NULL,          -- 'move' | 'get'
            calling_ae      TEXT,
            dest_ae         TEXT,
            destination_id  INTEGER REFERENCES ae_destinations(id) ON DELETE SET NULL,
            level           TEXT,
            study_uid       TEXT,
            instances_total INTEGER NOT NULL DEFAULT 0,
            completed       INTEGER NOT NULL DEFAULT 0,
            failed          INTEGER NOT NULL DEFAULT 0,
            bytes           BIGINT NOT NULL DEFAULT 0,
            started_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            finished_at     TIMESTAMPTZ NOT NULL DEFAULT NOW()
        );
        CREATE INDEX IF NOT EXISTS idx_qr_transfer_log_finished ON qr_transfer_log(finished_at DESC);

        -- ── Per-location storage (NAS roots / Azure containers) ──
        CREATE TABLE IF NOT EXISTS storage_locations (
            id                  SERIAL PRIMARY KEY,
            name                TEXT NOT NULL UNIQUE,
            kind                TEXT NOT NULL DEFAULT 'local',      -- local | azure
            root_path           TEXT,                               -- local / UNC
            azure_container     TEXT,
            connection_key      TEXT,                               -- name of the server setting with the connection string
            role                TEXT NOT NULL DEFAULT 'archive',    -- archive | cache | relay
            status              TEXT NOT NULL DEFAULT 'active',     -- active | read_only | retired
            capacity_bytes      BIGINT,
            high_watermark_pct  INTEGER NOT NULL DEFAULT 90,
            low_watermark_pct   INTEGER NOT NULL DEFAULT 80,
            is_default          BOOLEAN NOT NULL DEFAULT FALSE,
            config_managed      BOOLEAN NOT NULL DEFAULT FALSE,
            description         TEXT,
            created_at          TIMESTAMPTZ DEFAULT NOW(),
            updated_at          TIMESTAMPTZ
        );
        CREATE UNIQUE INDEX IF NOT EXISTS uq_storage_locations_default
            ON storage_locations((TRUE)) WHERE is_default;
        ALTER TABLE instances ADD COLUMN IF NOT EXISTS storage_location_id INTEGER REFERENCES storage_locations(id);
        CREATE INDEX IF NOT EXISTS idx_instances_storage_location
            ON instances(storage_location_id, received_at);
        -- Keeps the startup backfill of pre-existing rows cheap once it has run.
        CREATE INDEX IF NOT EXISTS idx_instances_unassigned_location
            ON instances(id) WHERE storage_location_id IS NULL AND blob_key NOT LIKE 'volume://%';
        -- A re-send that moves an already-stored instance: the old copy, deleted on confirm.
        ALTER TABLE instances ADD COLUMN IF NOT EXISTS prev_storage_location_id INTEGER;
        ALTER TABLE instances ADD COLUMN IF NOT EXISTS prev_blob_key TEXT;
        -- Cache retention: status 'purged' keeps the index row after the file is removed.
        ALTER TABLE instances ADD COLUMN IF NOT EXISTS purged_at TIMESTAMPTZ;
        CREATE INDEX IF NOT EXISTS idx_instances_cache_scan
            ON instances(storage_location_id, receiving_ae) WHERE status = 'stored';

        -- ── Agent storage policy ──
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS archive_mode TEXT NOT NULL DEFAULT 'permanent';   -- permanent | cache
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS storage_location_id INTEGER REFERENCES storage_locations(id);
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS retention_days INTEGER;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS purge_requires_delivery BOOLEAN NOT NULL DEFAULT TRUE;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS cloud_relay_enabled BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS relay_location_id INTEGER REFERENCES storage_locations(id);
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS policy_updated_at TIMESTAMPTZ;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS staging_free_bytes BIGINT;
        ALTER TABLE agents ADD COLUMN IF NOT EXISTS staging_total_bytes BIGINT;

        -- ── Legal hold: never purged, never deleted by a migration ──
        ALTER TABLE exams ADD COLUMN IF NOT EXISTS legal_hold BOOLEAN NOT NULL DEFAULT FALSE;
        ALTER TABLE exams ADD COLUMN IF NOT EXISTS legal_hold_reason TEXT;
        ALTER TABLE exams ADD COLUMN IF NOT EXISTS legal_hold_at TIMESTAMPTZ;

        -- ── Storage audit trail: policy changes, migrations, purges, legal holds ──
        CREATE TABLE IF NOT EXISTS storage_events (
            id            BIGSERIAL PRIMARY KEY,
            at            TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            event         TEXT NOT NULL,
            actor         TEXT,
            agent_ae      TEXT,
            location_id   INTEGER,
            migration_id  INTEGER,
            study_uid     TEXT,
            instances     INTEGER,
            bytes         BIGINT,
            detail        TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_storage_events_at ON storage_events(at DESC);

        -- ── Storage migrations: copy + verify + repoint, then delete the source after a grace period ──
        CREATE TABLE IF NOT EXISTS storage_migrations (
            id                          SERIAL PRIMARY KEY,
            source_location_id          INTEGER NOT NULL REFERENCES storage_locations(id),
            target_location_id          INTEGER NOT NULL REFERENCES storage_locations(id),
            agent_ae                    TEXT,             -- NULL = every instance in the source location
            delete_source               BOOLEAN NOT NULL DEFAULT TRUE,
            source_delete_grace_minutes INTEGER NOT NULL DEFAULT 60,
            concurrency                 INTEGER NOT NULL DEFAULT 4,
            status                      TEXT NOT NULL DEFAULT 'queued',  -- queued|running|paused|completed|failed|cancelled
            total_instances             BIGINT,
            total_bytes                 BIGINT,
            copied_instances            BIGINT NOT NULL DEFAULT 0,
            copied_bytes                BIGINT NOT NULL DEFAULT 0,
            failed_instances            BIGINT NOT NULL DEFAULT 0,
            source_deleted              BIGINT NOT NULL DEFAULT 0,
            cursor_instance_id          INTEGER NOT NULL DEFAULT 0,
            sweep_done                  BOOLEAN NOT NULL DEFAULT FALSE,
            last_error                  TEXT,
            actor                       TEXT,
            created_at                  TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            started_at                  TIMESTAMPTZ,
            finished_at                 TIMESTAMPTZ,
            updated_at                  TIMESTAMPTZ
        );
        -- Per-instance outcomes that need follow-up: source copies awaiting deletion, failures.
        CREATE TABLE IF NOT EXISTS storage_migration_items (
            id              BIGSERIAL PRIMARY KEY,
            migration_id    INTEGER NOT NULL REFERENCES storage_migrations(id) ON DELETE CASCADE,
            instance_id     INTEGER NOT NULL,
            source_blob_key TEXT NOT NULL,
            status          TEXT NOT NULL,   -- source_pending | source_deleted | source_kept | failed
            error           TEXT,
            moved_at        TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            deleted_at      TIMESTAMPTZ
        );
        CREATE INDEX IF NOT EXISTS idx_storage_migration_items_pending
            ON storage_migration_items(moved_at) WHERE status = 'source_pending';
        CREATE INDEX IF NOT EXISTS idx_storage_migration_items_migration
            ON storage_migration_items(migration_id, status);

        -- ── Cloud relay: remote routes staged in an Azure container for the remote agent ──
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS relay_location_id INTEGER;
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS relay_staged_at TIMESTAMPTZ;
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS relay_attempted_at TIMESTAMPTZ;
        ALTER TABLE remote_routing_log ADD COLUMN IF NOT EXISTS relay_error TEXT;
        CREATE TABLE IF NOT EXISTS relay_items (
            id              BIGSERIAL PRIMARY KEY,
            route_id        INTEGER NOT NULL,
            location_id     INTEGER NOT NULL,
            instance_uid    TEXT NOT NULL,
            blob_key        TEXT NOT NULL,
            sha256          TEXT NOT NULL,
            size_bytes      BIGINT NOT NULL,
            created_at      TIMESTAMPTZ NOT NULL DEFAULT NOW(),
            UNIQUE (route_id, instance_uid)
        );
        """;

    public static async Task RunAsync(IServiceProvider services, ILogger logger)
    {
        try
        {
            var db = services.GetRequiredService<ArchiveDbContext>();
            await db.Database.ExecuteSqlRawAsync(Ddl);
            await DicomArchive.Server.Services.StorageLocationRegistry.SeedAsync(db, logger);
            logger.LogInformation("Schema initializer: all tables verified/created");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Schema initializer failed — database may be unavailable");
            throw; // Fail fast on startup so Aspire shows the error clearly
        }
    }
}
