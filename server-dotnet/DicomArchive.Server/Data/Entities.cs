namespace DicomArchive.Server.Data;

public class Patient
{
    public int Id { get; set; }
    public string PatientId { get; set; } = "";
    /// <summary>Issuer of Patient ID (assigning authority). Identity = (PatientId, Issuer).</summary>
    public string Issuer { get; set; } = "";
    /// <summary>True for per-study placeholders created when an instance carried no PatientID.</summary>
    public bool IdMissing { get; set; }
    public string? Name { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? Sex { get; set; }
    public DateTime? CreatedAt { get; set; }

    public List<Exam> Exams { get; set; } = [];
}

public class Exam
{
    public int Id { get; set; }
    public int PatientId { get; set; }
    public string StudyUid { get; set; } = "";
    public DateOnly? StudyDate { get; set; }
    public string? StudyTime { get; set; }
    public string? Accession { get; set; }
    public string? Description { get; set; }
    /// <summary>Primary (image) modality of the study.</summary>
    public string? Modality { get; set; }
    /// <summary>Every modality present in the study (union over all series).</summary>
    public List<string> Modalities { get; set; } = [];
    public string? ReferringPhysician { get; set; }
    public DateTime? CreatedAt { get; set; }
    /// <summary>Under legal hold: never purged, and migrations never delete its source copy.</summary>
    public bool LegalHold { get; set; }
    public string? LegalHoldReason { get; set; }
    public DateTime? LegalHoldAt { get; set; }

    public Patient Patient { get; set; } = null!;
    public List<Series> SeriesList { get; set; } = [];
}

public class Series
{
    public int Id { get; set; }
    public int ExamId { get; set; }
    public string SeriesUid { get; set; } = "";
    public string? Modality { get; set; }
    public int? SeriesNumber { get; set; }
    public DateOnly? SeriesDate { get; set; }
    public string? BodyPart { get; set; }
    public string? Description { get; set; }
    public string? Laterality { get; set; }
    public string? ViewPosition { get; set; }
    public DateTime? CreatedAt { get; set; }

    public Exam Exam { get; set; } = null!;
    public List<Instance> Instances { get; set; } = [];
}

public class Instance
{
    public int Id { get; set; }
    public int SeriesId { get; set; }
    public string InstanceUid { get; set; } = "";
    public int? InstanceNumber { get; set; }
    public string BlobKey { get; set; } = "";
    public string? BlobUri { get; set; }
    public long? SizeBytes { get; set; }
    public string? Sha256 { get; set; }
    public string? TransferSyntax { get; set; }
    public string? SopClassUid { get; set; }
    public int? Rows { get; set; }
    public int? Columns { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public string? SendingAe { get; set; }
    public string? ReceivingAe { get; set; }
    public string Status { get; set; } = "stored";
    /// <summary>Where the blob lives (null = default location, or a volume:// key).</summary>
    public int? StorageLocationId { get; set; }
    /// <summary>Previous copy of a re-sent instance that moved location/key; deleted on confirm.</summary>
    public int? PrevStorageLocationId { get; set; }
    public string? PrevBlobKey { get; set; }
    /// <summary>When a cache agent's retention removed the file (status 'purged').</summary>
    public DateTime? PurgedAt { get; set; }

    public Series Series { get; set; } = null!;
}

public class AeDestination
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string AeTitle { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 104;
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    public string RoutingMode { get; set; } = "direct";
    public string? RemoteAgentAe { get; set; }
    public string? CoercionAction { get; set; }
    public string? CoercionPrefix { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public class RoutingRule
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public int Priority { get; set; } = 100;
    public bool Enabled { get; set; } = true;
    public string? MatchModality { get; set; }
    public string? MatchAeTitle { get; set; }
    public string? MatchReceivingAe { get; set; }
    public string? MatchBodyPart { get; set; }
    public string? MatchDescriptionPattern { get; set; }
    public string? MatchReferringPattern { get; set; }
    public bool OnReceive { get; set; }

    // ── Prior routing: when this rule first matches a study, also send that patient's priors ──
    /// <summary>Also send priors when an HL7 order for a matching procedure is received (Phase 7).</summary>
    public bool OnOrder { get; set; }
    /// <summary>How many prior studies to send (null / 0 = none).</summary>
    public int? PriorCount { get; set; }
    /// <summary>Prior must contain one of these modalities; null = the rule's modality, else the trigger study's.</summary>
    public List<string>? PriorModalities { get; set; }
    /// <summary>Only priors at most this many years older than the trigger study.</summary>
    public int? PriorMaxAgeYears { get; set; }
    /// <summary>Regex (case-insensitive) a prior's study description must match, e.g. MAMMO|BREAST.</summary>
    public string? PriorDescriptionPattern { get; set; }
    public string? Description { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public List<RuleDestination> RuleDestinations { get; set; } = [];
}

public class RuleDestination
{
    public int RuleId { get; set; }
    public int DestinationId { get; set; }

    public RoutingRule Rule { get; set; } = null!;
    public AeDestination Destination { get; set; } = null!;
}

public class RoutingLogEntry
{
    public int Id { get; set; }
    public int? InstanceId { get; set; }
    public int? RuleId { get; set; }
    public int? DestinationId { get; set; }
    public string Status { get; set; } = "queued";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime? QueuedAt { get; set; }
    public DateTime? SentAt { get; set; }
    /// <summary>Earliest time a 'failed' entry may be retried (exponential backoff).</summary>
    public DateTime? NextAttemptAt { get; set; }
    /// <summary>Lease timestamp while 'sending'; expired leases are re-queued.</summary>
    public DateTime? ClaimedAt { get; set; }
    /// <summary>Lower sends first: current exams 100, priors 200.</summary>
    public int Priority { get; set; } = 100;
    /// <summary>Last claim/success/failure time; cursor for the Topology activity feed.</summary>
    public DateTime? LastActivityAt { get; set; }

    public Instance? Instance { get; set; }
    public RoutingRule? Rule { get; set; }
    public AeDestination? Destination { get; set; }
}

public class RemoteRoutingLogEntry
{
    public int Id { get; set; }
    public string StudyUid { get; set; } = "";
    public int? RuleId { get; set; }
    public int? DestinationId { get; set; }
    public string? RemoteAgentAe { get; set; }
    public string Status { get; set; } = "published";
    public string? ServiceBusMessageId { get; set; }
    public int InstanceCount { get; set; }
    public int InstancesDelivered { get; set; }
    public string? LastError { get; set; }
    public DateTime? PublishedAt { get; set; }
    public DateTime? ClaimedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    /// <summary>Last time an instance of this study arrived; drives the stability window.</summary>
    public DateTime? LastInstanceAt { get; set; }
    /// <summary>Instances arrived while the agent was delivering; re-route after the ack.</summary>
    public bool ResendAfterAck { get; set; }
    /// <summary>Cloud relay: the Azure location the study was staged in, and when.</summary>
    public int? RelayLocationId { get; set; }
    public DateTime? RelayStagedAt { get; set; }
    public DateTime? RelayAttemptedAt { get; set; }
    public string? RelayError { get; set; }

    public RoutingRule? Rule { get; set; }
    public AeDestination? Destination { get; set; }
}

/// <summary>One instance staged in a relay container for one remote route.</summary>
public class RelayItem
{
    public long Id { get; set; }
    public int RouteId { get; set; }
    public int LocationId { get; set; }
    public string InstanceUid { get; set; } = "";
    public string BlobKey { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long SizeBytes { get; set; }
    public DateTime CreatedAt { get; set; }
}

public class Agent
{
    public int Id { get; set; }
    public string AeTitle { get; set; } = "";
    public string? Host { get; set; }
    public string? Description { get; set; }
    public bool Enabled { get; set; } = true;
    public string? StorageBackend { get; set; }
    public string? Version { get; set; }
    public DateTime? FirstSeen { get; set; }
    public DateTime? LastSeen { get; set; }
    public long InstancesReceived { get; set; }
    public int? ListenPort { get; set; }
    public int? ConfigInstanceConcurrency { get; set; }
    /// <summary>Instances staged on the agent but not yet confirmed stored (from heartbeat).</summary>
    public int StagingBacklog { get; set; }
    /// <summary>Age in seconds of the oldest un-confirmed staged instance (from heartbeat).</summary>
    public int StagingOldestSeconds { get; set; }
    /// <summary>Free / total bytes on the agent's staging disk (from heartbeat).</summary>
    public long? StagingFreeBytes { get; set; }
    public long? StagingTotalBytes { get; set; }

    // ── Storage policy ──
    /// <summary><see cref="AgentArchiveMode"/>: permanent archive, or cache (purged by retention).</summary>
    public string ArchiveMode { get; set; } = AgentArchiveMode.Permanent;
    /// <summary>Where this agent's new instances are written (null = default location).</summary>
    public int? StorageLocationId { get; set; }
    /// <summary>Cache mode: purge exams this many days after their last instance arrived.</summary>
    public int? RetentionDays { get; set; }
    /// <summary>Cache mode: only purge exams that were delivered to at least one destination.</summary>
    public bool PurgeRequiresDelivery { get; set; } = true;
    /// <summary>Remote routing through this agent downloads from an Azure relay container.</summary>
    public bool CloudRelayEnabled { get; set; }
    public int? RelayLocationId { get; set; }
    public DateTime? PolicyUpdatedAt { get; set; }
}

/// <summary>A copy-then-repoint move of instances from one storage location to another.</summary>
public class StorageMigration
{
    public int Id { get; set; }
    public int SourceLocationId { get; set; }
    public int TargetLocationId { get; set; }
    /// <summary>Only this agent's instances; null = everything in the source location.</summary>
    public string? AgentAe { get; set; }
    public bool DeleteSource { get; set; } = true;
    public int SourceDeleteGraceMinutes { get; set; } = 60;
    public int Concurrency { get; set; } = 4;
    public string Status { get; set; } = StorageMigrationStatus.Queued;
    public long? TotalInstances { get; set; }
    public long? TotalBytes { get; set; }
    public long CopiedInstances { get; set; }
    public long CopiedBytes { get; set; }
    public long FailedInstances { get; set; }
    public long SourceDeleted { get; set; }
    public int CursorInstanceId { get; set; }
    public bool SweepDone { get; set; }
    public string? LastError { get; set; }
    public string? Actor { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public static class StorageMigrationStatus
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Failed = "failed";
    public const string Cancelled = "cancelled";
}

public class StorageMigrationItem
{
    public long Id { get; set; }
    public int MigrationId { get; set; }
    public int InstanceId { get; set; }
    public string SourceBlobKey { get; set; } = "";
    /// <summary>source_pending | source_deleted | source_kept | failed</summary>
    public string Status { get; set; } = "";
    public string? Error { get; set; }
    public DateTime MovedAt { get; set; }
    public DateTime? DeletedAt { get; set; }
}

public static class AgentArchiveMode
{
    public const string Permanent = "permanent";
    public const string Cache = "cache";
}

/// <summary>Audit trail entry for storage policy changes, migrations, purges and legal holds.</summary>
public class StorageEvent
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string Event { get; set; } = "";
    public string? Actor { get; set; }
    public string? AgentAe { get; set; }
    public int? LocationId { get; set; }
    public int? MigrationId { get; set; }
    public string? StudyUid { get; set; }
    public int? Instances { get; set; }
    public long? Bytes { get; set; }
    public string? Detail { get; set; }
}

public class PatientIdentityConflict
{
    public int Id { get; set; }
    public int? PatientId { get; set; }
    public string StudyUid { get; set; } = "";
    public string? InstanceUid { get; set; }
    public string Field { get; set; } = "";
    public string? ExistingValue { get; set; }
    public string? IncomingValue { get; set; }
    public string? SendingAe { get; set; }
    public DateTime? DetectedAt { get; set; }
    public bool Resolved { get; set; }

    public Patient? Patient { get; set; }
}

/// <summary>A read-only directory tree of pre-existing DICOM files, cataloged in place.</summary>
/// <summary>A place exam files are written to: a filesystem / NAS root or an Azure container.</summary>
public class StorageLocation
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Kind { get; set; } = StorageLocationKind.Local;
    public string? RootPath { get; set; }
    public string? AzureContainer { get; set; }
    /// <summary>Name of the server setting holding the Azure connection string (never the secret itself).</summary>
    public string? ConnectionKey { get; set; }
    public string Role { get; set; } = StorageLocationRole.Archive;
    public string Status { get; set; } = StorageLocationStatus.Active;
    public long? CapacityBytes { get; set; }
    public int HighWatermarkPct { get; set; } = 90;
    public int LowWatermarkPct { get; set; } = 80;
    public bool IsDefault { get; set; }
    /// <summary>Backend comes from STORAGE_BACKEND / LOCAL_STORAGE_PATH / AZURE_CONTAINER, not this row.</summary>
    public bool ConfigManaged { get; set; }
    public string? Description { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

public static class StorageLocationKind
{
    public const string Local = "local";
    public const string Azure = "azure";
    public static readonly string[] All = [Local, Azure];
}

public static class StorageLocationRole
{
    /// <summary>Permanent archive.</summary>
    public const string Archive = "archive";
    /// <summary>Temporary storage for cache agents; purged by retention.</summary>
    public const string Cache = "cache";
    /// <summary>Azure staging area for cloud-relayed remote routing.</summary>
    public const string Relay = "relay";
    public static readonly string[] All = [Archive, Cache, Relay];
}

public static class StorageLocationStatus
{
    /// <summary>Accepts new writes.</summary>
    public const string Active = "active";
    /// <summary>Readable; no new instances are written here (e.g. being migrated away from).</summary>
    public const string ReadOnly = "read_only";
    /// <summary>Emptied by a migration; readable for stragglers, never written.</summary>
    public const string Retired = "retired";
    public static readonly string[] All = [Active, ReadOnly, Retired];
}

public class StorageVolume
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string RootPath { get; set; } = "";
    public string? Description { get; set; }
    public DateTime? CreatedAt { get; set; }
}

/// <summary>One crawl of a storage volume (or a sub-path of it).</summary>
public class ImportJob
{
    public int Id { get; set; }
    public int VolumeId { get; set; }
    public string SubPath { get; set; } = "";
    public string DefaultIssuer { get; set; } = "";
    public bool ComputeSha256 { get; set; }
    public int Workers { get; set; } = 8;
    /// <summary>queued → running → completed | failed; paused / cancelled by the operator.</summary>
    public string Status { get; set; } = "queued";
    public long FilesSeen { get; set; }
    public long FilesSkipped { get; set; }
    public long FilesIndexed { get; set; }
    public long FilesDuplicate { get; set; }
    public long FilesNotDicom { get; set; }
    public long FilesFailed { get; set; }
    public long BytesIndexed { get; set; }
    public string? CurrentPath { get; set; }
    public string? LastError { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }

    public StorageVolume Volume { get; set; } = null!;
}

/// <summary>Per-file import outcome; also the checkpoint that makes crawls resumable and incremental.</summary>
public class ImportFile
{
    public long Id { get; set; }
    public int VolumeId { get; set; }
    public int? JobId { get; set; }
    public string DirPath { get; set; } = "";
    public string RelPath { get; set; } = "";
    public long? SizeBytes { get; set; }
    public DateTime? Mtime { get; set; }
    /// <summary>indexed | duplicate | not_dicom | failed</summary>
    public string Status { get; set; } = "";
    public string? InstanceUid { get; set; }
    public string? Error { get; set; }
    public DateTime? ProcessedAt { get; set; }
}

/// <summary>
/// A request to send a patient's prior studies to a destination, created when a
/// prior-enabled rule first matches a study (trigger_type 'study'), by an HL7 order
/// ('order'), or manually ('manual'). Processed by PriorRoutingService.
/// </summary>
public class PriorRouteRequest
{
    public int Id { get; set; }
    public string TriggerType { get; set; } = "study";
    /// <summary>Study UID for study/manual triggers; "ORDER:{accession}" for orders. Unique per rule × destination.</summary>
    public string TriggerKey { get; set; } = "";
    public string? TriggerStudyUid { get; set; }
    public string? TriggerAccession { get; set; }
    public int PatientId { get; set; }
    public DateOnly? ReferenceDate { get; set; }
    public int? RuleId { get; set; }
    public int? DestinationId { get; set; }
    /// <summary>pending → queued (priors enqueued) | satisfied (all already at the destination) | skipped (safety / none qualify) | failed</summary>
    public string Status { get; set; } = "pending";
    public int PriorsSelected { get; set; }
    public int InstancesQueued { get; set; }
    public string? Detail { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? ProcessedAt { get; set; }
    /// <summary>Not processed before this time (orders: scheduled time minus the lead time).</summary>
    public DateTime? NotBefore { get; set; }
    /// <summary>Modality of the triggering order (no trigger study exists yet).</summary>
    public string? TriggerModality { get; set; }

    public Patient? Patient { get; set; }
    public RoutingRule? Rule { get; set; }
    public AeDestination? Destination { get; set; }
    public List<PriorRouteItem> Items { get; set; } = [];
}

/// <summary>One prior study chosen for a request — the audit of what was sent and why.</summary>
public class PriorRouteItem
{
    public int Id { get; set; }
    public int RequestId { get; set; }
    public int Rank { get; set; }
    public string PriorStudyUid { get; set; } = "";
    public DateOnly? PriorStudyDate { get; set; }
    public string? Description { get; set; }
    public List<string> Modalities { get; set; } = [];
    public int InstancesQueued { get; set; }
    public int InstancesAlreadySent { get; set; }
    /// <summary>direct: queued per instance; remote: study published to the agent; or already_delivered.</summary>
    public string Action { get; set; } = "";
}

/// <summary>Every inbound HL7 message, stored before it is acknowledged.</summary>
public class Hl7MessageLog
{
    public long Id { get; set; }
    public DateTime? ReceivedAt { get; set; }
    public string Transport { get; set; } = "mllp";
    public string? RemoteAddress { get; set; }
    public string? SendingApplication { get; set; }
    public string? SendingFacility { get; set; }
    public string? MessageType { get; set; }
    public string? ControlId { get; set; }
    /// <summary>received | processed | ignored | duplicate | error</summary>
    public string Status { get; set; } = "received";
    public string? AckCode { get; set; }
    public string? Error { get; set; }
    public string Raw { get; set; } = "";
}

/// <summary>An imaging order received from the RIS.</summary>
public class ImagingOrder
{
    public int Id { get; set; }
    /// <summary>"{sending facility}|{accession, else filler, else placer number}"</summary>
    public string OrderKey { get; set; } = "";
    public string? SendingFacility { get; set; }
    public string? Accession { get; set; }
    public string? PlacerNumber { get; set; }
    public string? FillerNumber { get; set; }
    public string PatientMrn { get; set; } = "";
    public string PatientIssuer { get; set; } = "";
    public string? PatientName { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? Sex { get; set; }
    public int? PatientId { get; set; }
    public string? ProcedureCode { get; set; }
    public string? ProcedureDescription { get; set; }
    public string? Modality { get; set; }
    public string? OrderingProvider { get; set; }
    public DateTime? ScheduledAt { get; set; }
    public string? StudyUid { get; set; }
    /// <summary>scheduled | in_progress | held | completed | cancelled</summary>
    public string Status { get; set; } = "scheduled";
    public string? OrderControl { get; set; }
    public string? Detail { get; set; }
    public long? LastMessageId { get; set; }
    public DateTime? CreatedAt { get; set; }
    public DateTime? UpdatedAt { get; set; }
}

/// <summary>Maps a RIS procedure code (exact) or description (regex) to a DICOM modality.</summary>
public class ProcedureModalityMapping
{
    public int Id { get; set; }
    public string? ProcedureCode { get; set; }
    public string? DescriptionPattern { get; set; }
    public string Modality { get; set; } = "";
    public DateTime? CreatedAt { get; set; }
}
