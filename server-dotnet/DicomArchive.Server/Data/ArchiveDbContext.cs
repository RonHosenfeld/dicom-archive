using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Data;

public class ArchiveDbContext(DbContextOptions<ArchiveDbContext> options) : DbContext(options)
{
    public DbSet<Patient> Patients => Set<Patient>();
    public DbSet<Exam> Exams => Set<Exam>();
    public DbSet<PatientIdentityConflict> IdentityConflicts => Set<PatientIdentityConflict>();
    public DbSet<StorageVolume> StorageVolumes => Set<StorageVolume>();
    public DbSet<ImportJob> ImportJobs => Set<ImportJob>();
    public DbSet<ImportFile> ImportFiles => Set<ImportFile>();
    public DbSet<PriorRouteRequest> PriorRouteRequests => Set<PriorRouteRequest>();
    public DbSet<PriorRouteItem> PriorRouteItems => Set<PriorRouteItem>();
    public DbSet<Hl7MessageLog> Hl7Messages => Set<Hl7MessageLog>();
    public DbSet<ImagingOrder> Orders => Set<ImagingOrder>();
    public DbSet<ProcedureModalityMapping> ProcedureModalityMap => Set<ProcedureModalityMapping>();
    public DbSet<Series> Series => Set<Series>();
    public DbSet<Instance> Instances => Set<Instance>();
    public DbSet<AeDestination> AeDestinations => Set<AeDestination>();
    public DbSet<RoutingRule> RoutingRules => Set<RoutingRule>();
    public DbSet<RuleDestination> RuleDestinations => Set<RuleDestination>();
    public DbSet<RoutingLogEntry> RoutingLog => Set<RoutingLogEntry>();
    public DbSet<RemoteRoutingLogEntry> RemoteRoutingLog => Set<RemoteRoutingLogEntry>();
    public DbSet<Agent> Agents => Set<Agent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // ── patients ──
        modelBuilder.Entity<Patient>(e =>
        {
            e.ToTable("patients");
            e.Property(p => p.Id).HasColumnName("id");
            e.Property(p => p.PatientId).HasColumnName("patient_id");
            e.Property(p => p.Issuer).HasColumnName("issuer");
            e.Property(p => p.IdMissing).HasColumnName("id_missing");
            e.Property(p => p.Name).HasColumnName("name");
            e.Property(p => p.BirthDate).HasColumnName("birth_date");
            e.Property(p => p.Sex).HasColumnName("sex");
            e.Property(p => p.CreatedAt).HasColumnName("created_at");
        });

        // ── exams ──
        modelBuilder.Entity<Exam>(e =>
        {
            e.ToTable("exams");
            e.Property(x => x.Id).HasColumnName("id");
            e.Property(x => x.PatientId).HasColumnName("patient_id");
            e.Property(x => x.StudyUid).HasColumnName("study_uid");
            e.Property(x => x.StudyDate).HasColumnName("study_date");
            e.Property(x => x.StudyTime).HasColumnName("study_time");
            e.Property(x => x.Accession).HasColumnName("accession");
            e.Property(x => x.Description).HasColumnName("description");
            e.Property(x => x.Modality).HasColumnName("modality");
            e.Property(x => x.Modalities).HasColumnName("modalities");
            e.Property(x => x.ReferringPhysician).HasColumnName("referring_physician");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");
            e.HasOne(x => x.Patient).WithMany(p => p.Exams).HasForeignKey(x => x.PatientId);
        });

        // ── series ──
        modelBuilder.Entity<Series>(e =>
        {
            e.ToTable("series");
            e.Property(s => s.Id).HasColumnName("id");
            e.Property(s => s.ExamId).HasColumnName("exam_id");
            e.Property(s => s.SeriesUid).HasColumnName("series_uid");
            e.Property(s => s.SeriesNumber).HasColumnName("series_number");
            e.Property(s => s.SeriesDate).HasColumnName("series_date");
            e.Property(s => s.BodyPart).HasColumnName("body_part");
            e.Property(s => s.Description).HasColumnName("description");
            e.Property(s => s.Modality).HasColumnName("modality");
            e.Property(s => s.Laterality).HasColumnName("laterality");
            e.Property(s => s.ViewPosition).HasColumnName("view_position");
            e.Property(s => s.CreatedAt).HasColumnName("created_at");
            e.HasOne(s => s.Exam).WithMany(x => x.SeriesList).HasForeignKey(s => s.ExamId);
        });

        // ── instances ──
        modelBuilder.Entity<Instance>(e =>
        {
            e.ToTable("instances");
            e.Property(i => i.Id).HasColumnName("id");
            e.Property(i => i.SeriesId).HasColumnName("series_id");
            e.Property(i => i.InstanceUid).HasColumnName("instance_uid");
            e.Property(i => i.InstanceNumber).HasColumnName("instance_number");
            e.Property(i => i.BlobKey).HasColumnName("blob_key");
            e.Property(i => i.BlobUri).HasColumnName("blob_uri");
            e.Property(i => i.SizeBytes).HasColumnName("size_bytes");
            e.Property(i => i.Sha256).HasColumnName("sha256");
            e.Property(i => i.TransferSyntax).HasColumnName("transfer_syntax");
            e.Property(i => i.SopClassUid).HasColumnName("sop_class_uid");
            e.Property(i => i.Rows).HasColumnName("rows");
            e.Property(i => i.Columns).HasColumnName("columns");
            e.Property(i => i.ReceivedAt).HasColumnName("received_at");
            e.Property(i => i.SendingAe).HasColumnName("sending_ae");
            e.Property(i => i.ReceivingAe).HasColumnName("receiving_ae");
            e.Property(i => i.Status).HasColumnName("status");
            e.HasOne(i => i.Series).WithMany(s => s.Instances).HasForeignKey(i => i.SeriesId);
        });

        // ── ae_destinations ──
        modelBuilder.Entity<AeDestination>(e =>
        {
            e.ToTable("ae_destinations");
            e.Property(d => d.Id).HasColumnName("id");
            e.Property(d => d.Name).HasColumnName("name");
            e.Property(d => d.AeTitle).HasColumnName("ae_title");
            e.Property(d => d.Host).HasColumnName("host");
            e.Property(d => d.Port).HasColumnName("port");
            e.Property(d => d.Description).HasColumnName("description");
            e.Property(d => d.Enabled).HasColumnName("enabled");
            e.Property(d => d.RoutingMode).HasColumnName("routing_mode");
            e.Property(d => d.RemoteAgentAe).HasColumnName("remote_agent_ae");
            e.Property(d => d.CoercionAction).HasColumnName("coercion_action");
            e.Property(d => d.CoercionPrefix).HasColumnName("coercion_prefix");
            e.Property(d => d.CreatedAt).HasColumnName("created_at");
            e.Property(d => d.UpdatedAt).HasColumnName("updated_at");
        });

        // ── routing_rules ──
        modelBuilder.Entity<RoutingRule>(e =>
        {
            e.ToTable("routing_rules");
            e.Property(r => r.Id).HasColumnName("id");
            e.Property(r => r.Name).HasColumnName("name");
            e.Property(r => r.Priority).HasColumnName("priority");
            e.Property(r => r.Enabled).HasColumnName("enabled");
            e.Property(r => r.MatchModality).HasColumnName("match_modality");
            e.Property(r => r.MatchAeTitle).HasColumnName("match_ae_title");
            e.Property(r => r.MatchReceivingAe).HasColumnName("match_receiving_ae");
            e.Property(r => r.MatchBodyPart).HasColumnName("match_body_part");
            e.Property(r => r.MatchDescriptionPattern).HasColumnName("match_description_pattern");
            e.Property(r => r.MatchReferringPattern).HasColumnName("match_referring_pattern");
            e.Property(r => r.OnReceive).HasColumnName("on_receive");
            e.Property(r => r.OnOrder).HasColumnName("on_order");
            e.Property(r => r.PriorCount).HasColumnName("prior_count");
            e.Property(r => r.PriorModalities).HasColumnName("prior_modalities");
            e.Property(r => r.PriorMaxAgeYears).HasColumnName("prior_max_age_years");
            e.Property(r => r.PriorDescriptionPattern).HasColumnName("prior_description_pattern");
            e.Property(r => r.Description).HasColumnName("description");
            e.Property(r => r.CreatedAt).HasColumnName("created_at");
            e.Property(r => r.UpdatedAt).HasColumnName("updated_at");
        });

        // ── rule_destinations ──
        modelBuilder.Entity<RuleDestination>(e =>
        {
            e.ToTable("rule_destinations");
            e.HasKey(rd => new { rd.RuleId, rd.DestinationId });
            e.Property(rd => rd.RuleId).HasColumnName("rule_id");
            e.Property(rd => rd.DestinationId).HasColumnName("destination_id");
            e.HasOne(rd => rd.Rule).WithMany(r => r.RuleDestinations).HasForeignKey(rd => rd.RuleId);
            e.HasOne(rd => rd.Destination).WithMany().HasForeignKey(rd => rd.DestinationId);
        });

        // ── routing_log ──
        modelBuilder.Entity<RoutingLogEntry>(e =>
        {
            e.ToTable("routing_log");
            e.Property(rl => rl.Id).HasColumnName("id");
            e.Property(rl => rl.InstanceId).HasColumnName("instance_id");
            e.Property(rl => rl.RuleId).HasColumnName("rule_id");
            e.Property(rl => rl.DestinationId).HasColumnName("destination_id");
            e.Property(rl => rl.Status).HasColumnName("status");
            e.Property(rl => rl.Attempts).HasColumnName("attempts");
            e.Property(rl => rl.LastError).HasColumnName("last_error");
            e.Property(rl => rl.QueuedAt).HasColumnName("queued_at");
            e.Property(rl => rl.SentAt).HasColumnName("sent_at");
            e.Property(rl => rl.NextAttemptAt).HasColumnName("next_attempt_at");
            e.Property(rl => rl.ClaimedAt).HasColumnName("claimed_at");
            e.Property(rl => rl.Priority).HasColumnName("priority");
            e.Property(rl => rl.LastActivityAt).HasColumnName("last_activity_at");
            e.HasOne(rl => rl.Instance).WithMany().HasForeignKey(rl => rl.InstanceId);
            e.HasOne(rl => rl.Rule).WithMany().HasForeignKey(rl => rl.RuleId);
            e.HasOne(rl => rl.Destination).WithMany().HasForeignKey(rl => rl.DestinationId);
        });

        // ── remote_routing_log ──
        modelBuilder.Entity<RemoteRoutingLogEntry>(e =>
        {
            e.ToTable("remote_routing_log");
            e.Property(r => r.Id).HasColumnName("id");
            e.Property(r => r.StudyUid).HasColumnName("study_uid");
            e.Property(r => r.RuleId).HasColumnName("rule_id");
            e.Property(r => r.DestinationId).HasColumnName("destination_id");
            e.Property(r => r.RemoteAgentAe).HasColumnName("remote_agent_ae");
            e.Property(r => r.Status).HasColumnName("status");
            e.Property(r => r.ServiceBusMessageId).HasColumnName("service_bus_message_id");
            e.Property(r => r.InstanceCount).HasColumnName("instance_count");
            e.Property(r => r.InstancesDelivered).HasColumnName("instances_delivered");
            e.Property(r => r.LastError).HasColumnName("last_error");
            e.Property(r => r.PublishedAt).HasColumnName("published_at");
            e.Property(r => r.ClaimedAt).HasColumnName("claimed_at");
            e.Property(r => r.CompletedAt).HasColumnName("completed_at");
            e.Property(r => r.LastInstanceAt).HasColumnName("last_instance_at");
            e.Property(r => r.ResendAfterAck).HasColumnName("resend_after_ack");
            e.HasOne(r => r.Rule).WithMany().HasForeignKey(r => r.RuleId);
            e.HasOne(r => r.Destination).WithMany().HasForeignKey(r => r.DestinationId);
        });

        // ── patient_identity_conflicts ──
        modelBuilder.Entity<PatientIdentityConflict>(e =>
        {
            e.ToTable("patient_identity_conflicts");
            e.Property(c => c.Id).HasColumnName("id");
            e.Property(c => c.PatientId).HasColumnName("patient_id");
            e.Property(c => c.StudyUid).HasColumnName("study_uid");
            e.Property(c => c.InstanceUid).HasColumnName("instance_uid");
            e.Property(c => c.Field).HasColumnName("field");
            e.Property(c => c.ExistingValue).HasColumnName("existing_value");
            e.Property(c => c.IncomingValue).HasColumnName("incoming_value");
            e.Property(c => c.SendingAe).HasColumnName("sending_ae");
            e.Property(c => c.DetectedAt).HasColumnName("detected_at");
            e.Property(c => c.Resolved).HasColumnName("resolved");
            e.HasOne(c => c.Patient).WithMany().HasForeignKey(c => c.PatientId);
        });

        // ── storage_volumes / import_jobs / import_files ──
        modelBuilder.Entity<StorageVolume>(e =>
        {
            e.ToTable("storage_volumes");
            e.Property(v => v.Id).HasColumnName("id");
            e.Property(v => v.Name).HasColumnName("name");
            e.Property(v => v.RootPath).HasColumnName("root_path");
            e.Property(v => v.Description).HasColumnName("description");
            e.Property(v => v.CreatedAt).HasColumnName("created_at");
        });
        modelBuilder.Entity<ImportJob>(e =>
        {
            e.ToTable("import_jobs");
            e.Property(j => j.Id).HasColumnName("id");
            e.Property(j => j.VolumeId).HasColumnName("volume_id");
            e.Property(j => j.SubPath).HasColumnName("sub_path");
            e.Property(j => j.DefaultIssuer).HasColumnName("default_issuer");
            e.Property(j => j.ComputeSha256).HasColumnName("compute_sha256");
            e.Property(j => j.Workers).HasColumnName("workers");
            e.Property(j => j.Status).HasColumnName("status");
            e.Property(j => j.FilesSeen).HasColumnName("files_seen");
            e.Property(j => j.FilesSkipped).HasColumnName("files_skipped");
            e.Property(j => j.FilesIndexed).HasColumnName("files_indexed");
            e.Property(j => j.FilesDuplicate).HasColumnName("files_duplicate");
            e.Property(j => j.FilesNotDicom).HasColumnName("files_not_dicom");
            e.Property(j => j.FilesFailed).HasColumnName("files_failed");
            e.Property(j => j.BytesIndexed).HasColumnName("bytes_indexed");
            e.Property(j => j.CurrentPath).HasColumnName("current_path");
            e.Property(j => j.LastError).HasColumnName("last_error");
            e.Property(j => j.CreatedAt).HasColumnName("created_at");
            e.Property(j => j.StartedAt).HasColumnName("started_at");
            e.Property(j => j.FinishedAt).HasColumnName("finished_at");
            e.Property(j => j.UpdatedAt).HasColumnName("updated_at");
            e.HasOne(j => j.Volume).WithMany().HasForeignKey(j => j.VolumeId);
        });
        modelBuilder.Entity<ImportFile>(e =>
        {
            e.ToTable("import_files");
            e.Property(f => f.Id).HasColumnName("id");
            e.Property(f => f.VolumeId).HasColumnName("volume_id");
            e.Property(f => f.JobId).HasColumnName("job_id");
            e.Property(f => f.DirPath).HasColumnName("dir_path");
            e.Property(f => f.RelPath).HasColumnName("rel_path");
            e.Property(f => f.SizeBytes).HasColumnName("size_bytes");
            e.Property(f => f.Mtime).HasColumnName("mtime");
            e.Property(f => f.Status).HasColumnName("status");
            e.Property(f => f.InstanceUid).HasColumnName("instance_uid");
            e.Property(f => f.Error).HasColumnName("error");
            e.Property(f => f.ProcessedAt).HasColumnName("processed_at");
        });

        // ── prior_route_requests / prior_route_items ──
        modelBuilder.Entity<PriorRouteRequest>(e =>
        {
            e.ToTable("prior_route_requests");
            e.Property(r => r.Id).HasColumnName("id");
            e.Property(r => r.TriggerType).HasColumnName("trigger_type");
            e.Property(r => r.TriggerKey).HasColumnName("trigger_key");
            e.Property(r => r.TriggerStudyUid).HasColumnName("trigger_study_uid");
            e.Property(r => r.TriggerAccession).HasColumnName("trigger_accession");
            e.Property(r => r.PatientId).HasColumnName("patient_id");
            e.Property(r => r.ReferenceDate).HasColumnName("reference_date");
            e.Property(r => r.RuleId).HasColumnName("rule_id");
            e.Property(r => r.DestinationId).HasColumnName("destination_id");
            e.Property(r => r.Status).HasColumnName("status");
            e.Property(r => r.PriorsSelected).HasColumnName("priors_selected");
            e.Property(r => r.InstancesQueued).HasColumnName("instances_queued");
            e.Property(r => r.Detail).HasColumnName("detail");
            e.Property(r => r.CreatedAt).HasColumnName("created_at");
            e.Property(r => r.ProcessedAt).HasColumnName("processed_at");
            e.Property(r => r.NotBefore).HasColumnName("not_before");
            e.Property(r => r.TriggerModality).HasColumnName("trigger_modality");
            e.HasOne(r => r.Patient).WithMany().HasForeignKey(r => r.PatientId);
            e.HasOne(r => r.Rule).WithMany().HasForeignKey(r => r.RuleId);
            e.HasOne(r => r.Destination).WithMany().HasForeignKey(r => r.DestinationId);
            e.HasMany(r => r.Items).WithOne().HasForeignKey(i => i.RequestId);
        });
        modelBuilder.Entity<PriorRouteItem>(e =>
        {
            e.ToTable("prior_route_items");
            e.Property(i => i.Id).HasColumnName("id");
            e.Property(i => i.RequestId).HasColumnName("request_id");
            e.Property(i => i.Rank).HasColumnName("rank");
            e.Property(i => i.PriorStudyUid).HasColumnName("prior_study_uid");
            e.Property(i => i.PriorStudyDate).HasColumnName("prior_study_date");
            e.Property(i => i.Description).HasColumnName("description");
            e.Property(i => i.Modalities).HasColumnName("modalities");
            e.Property(i => i.InstancesQueued).HasColumnName("instances_queued");
            e.Property(i => i.InstancesAlreadySent).HasColumnName("instances_already_sent");
            e.Property(i => i.Action).HasColumnName("action");
        });

        // ── HL7: messages / orders / procedure map ──
        modelBuilder.Entity<Hl7MessageLog>(e =>
        {
            e.ToTable("hl7_messages");
            e.Property(m => m.Id).HasColumnName("id");
            e.Property(m => m.ReceivedAt).HasColumnName("received_at");
            e.Property(m => m.Transport).HasColumnName("transport");
            e.Property(m => m.RemoteAddress).HasColumnName("remote_address");
            e.Property(m => m.SendingApplication).HasColumnName("sending_application");
            e.Property(m => m.SendingFacility).HasColumnName("sending_facility");
            e.Property(m => m.MessageType).HasColumnName("message_type");
            e.Property(m => m.ControlId).HasColumnName("control_id");
            e.Property(m => m.Status).HasColumnName("status");
            e.Property(m => m.AckCode).HasColumnName("ack_code");
            e.Property(m => m.Error).HasColumnName("error");
            e.Property(m => m.Raw).HasColumnName("raw");
        });
        modelBuilder.Entity<ImagingOrder>(e =>
        {
            e.ToTable("orders");
            e.Property(o => o.Id).HasColumnName("id");
            e.Property(o => o.OrderKey).HasColumnName("order_key");
            e.Property(o => o.SendingFacility).HasColumnName("sending_facility");
            e.Property(o => o.Accession).HasColumnName("accession");
            e.Property(o => o.PlacerNumber).HasColumnName("placer_number");
            e.Property(o => o.FillerNumber).HasColumnName("filler_number");
            e.Property(o => o.PatientMrn).HasColumnName("patient_mrn");
            e.Property(o => o.PatientIssuer).HasColumnName("patient_issuer");
            e.Property(o => o.PatientName).HasColumnName("patient_name");
            e.Property(o => o.BirthDate).HasColumnName("birth_date");
            e.Property(o => o.Sex).HasColumnName("sex");
            e.Property(o => o.PatientId).HasColumnName("patient_id");
            e.Property(o => o.ProcedureCode).HasColumnName("procedure_code");
            e.Property(o => o.ProcedureDescription).HasColumnName("procedure_description");
            e.Property(o => o.Modality).HasColumnName("modality");
            e.Property(o => o.OrderingProvider).HasColumnName("ordering_provider");
            e.Property(o => o.ScheduledAt).HasColumnName("scheduled_at");
            e.Property(o => o.StudyUid).HasColumnName("study_uid");
            e.Property(o => o.Status).HasColumnName("status");
            e.Property(o => o.OrderControl).HasColumnName("order_control");
            e.Property(o => o.Detail).HasColumnName("detail");
            e.Property(o => o.LastMessageId).HasColumnName("last_message_id");
            e.Property(o => o.CreatedAt).HasColumnName("created_at");
            e.Property(o => o.UpdatedAt).HasColumnName("updated_at");
        });
        modelBuilder.Entity<ProcedureModalityMapping>(e =>
        {
            e.ToTable("procedure_modality_map");
            e.Property(m => m.Id).HasColumnName("id");
            e.Property(m => m.ProcedureCode).HasColumnName("procedure_code");
            e.Property(m => m.DescriptionPattern).HasColumnName("description_pattern");
            e.Property(m => m.Modality).HasColumnName("modality");
            e.Property(m => m.CreatedAt).HasColumnName("created_at");
        });

        // ── agents ──
        modelBuilder.Entity<Agent>(e =>
        {
            e.ToTable("agents");
            e.Property(a => a.Id).HasColumnName("id");
            e.Property(a => a.AeTitle).HasColumnName("ae_title");
            e.Property(a => a.Host).HasColumnName("host");
            e.Property(a => a.Description).HasColumnName("description");
            e.Property(a => a.Enabled).HasColumnName("enabled");
            e.Property(a => a.StorageBackend).HasColumnName("storage_backend");
            e.Property(a => a.Version).HasColumnName("version");
            e.Property(a => a.FirstSeen).HasColumnName("first_seen");
            e.Property(a => a.LastSeen).HasColumnName("last_seen");
            e.Property(a => a.InstancesReceived).HasColumnName("instances_received");
            e.Property(a => a.ListenPort).HasColumnName("listen_port");
            e.Property(a => a.ConfigInstanceConcurrency).HasColumnName("config_instance_concurrency");
            e.Property(a => a.StagingBacklog).HasColumnName("staging_backlog");
            e.Property(a => a.StagingOldestSeconds).HasColumnName("staging_oldest_seconds");
        });
    }
}
