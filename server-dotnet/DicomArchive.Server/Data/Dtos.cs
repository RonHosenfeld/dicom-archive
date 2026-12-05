using System.Text.Json.Serialization;
namespace DicomArchive.Server.Data;

// IngestEndpoints
record AgentRegistration(string AeTitle, string Host, int? ListenPort, string? StorageBackend, string? Version, bool? RemoteRoutingEnabled = false);
record AgentHeartbeat(string AeTitle, long InstancesDelta, int? StagingBacklog = null, int? StagingOldestSeconds = null,
    long? StagingFreeBytes = null, long? StagingTotalBytes = null);

// AgentEndpoints
record AgentUpdate(string? Description, bool? Enabled, int? ConfigInstanceConcurrency);

// DestinationEndpoints
record DestinationIn(string Name, string AeTitle, string Host, int Port, string? Description, bool Enabled, string RoutingMode = "direct", string? RemoteAgentAe = null, string? CoercionAction = null, string? CoercionPrefix = null);

// RuleEndpoints
record RuleIn(string Name, int Priority, bool Enabled, string? MatchModality, string? MatchAeTitle, string? MatchReceivingAe, string? MatchBodyPart, string? MatchDescriptionPattern, string? MatchReferringPattern, bool OnReceive, string? Description, List<int> DestinationIds,
    int? PriorCount = null, List<string>? PriorModalities = null, int? PriorMaxAgeYears = null, string? PriorDescriptionPattern = null,
    bool OnOrder = false);

// StudyEndpoints
record StudySummary(int Id, string StudyUid, DateOnly? StudyDate, string? Accession, string? Description, string? Modality, string PatientId, string? PatientName, DateOnly? BirthDate, int SeriesCount, int InstanceCount,
    List<string> Modalities, string PatientIssuer, bool PatientIdMissing, int PurgedCount = 0, bool LegalHold = false);
record StatsResult(long TotalPatients, long TotalStudies, long TotalSeries, long TotalInstances, long TotalBytes,
    long RoutesOk, long RoutesFailed, long RoutesQueued,
    long RemotePublished, long RemoteClaimed, long RemoteDelivered);

// MetricsEndpoints
// Explicit names: the snake_case policy writes "Exams7d" as "exams7d", but the UI (and any API
// consumer) expects "exams_7d".
record MetricsSummary(long ExamsToday,
    [property: JsonPropertyName("exams_7d")] long Exams7d,
    [property: JsonPropertyName("exams_30d")] long Exams30d,
    long InstancesToday,
    [property: JsonPropertyName("instances_7d")] long Instances7d,
    [property: JsonPropertyName("instances_30d")] long Instances30d,
    long BytesToday,
    [property: JsonPropertyName("bytes_7d")] long Bytes7d,
    [property: JsonPropertyName("bytes_30d")] long Bytes30d,
    [property: JsonPropertyName("routes_ok_30d")] long RoutesOk30d,
    [property: JsonPropertyName("routes_failed_30d")] long RoutesFailed30d);
record IngestBucket(DateTime Period, long Exams, long Series, long Instances, long Bytes);
record StorageBucket(DateTime Period, long InstancesAdded, long BytesAdded, long CumulativeBytes);
record StorageMetrics(long BaseBytes, List<StorageBucket> Buckets);
record RoutingBucket(DateTime Period, long Success, long Failed, long Queued, double? AvgLatencySec);
