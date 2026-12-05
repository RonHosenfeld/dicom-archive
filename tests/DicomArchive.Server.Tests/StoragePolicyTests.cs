using System.Security.Cryptography;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Xunit;

namespace DicomArchive.Server.Tests;

public class StoragePolicyTests
{
    private static LocationInfo Loc(int id, string role, string status = StorageLocationStatus.Active, string kind = StorageLocationKind.Local) =>
        new(id, $"loc{id}", kind, role, status);

    private static readonly LocationInfo Default = Loc(1, StorageLocationRole.Archive);
    private static readonly LocationInfo Nas = Loc(2, StorageLocationRole.Archive);
    private static readonly LocationInfo Cache = Loc(3, StorageLocationRole.Cache);
    private static readonly LocationInfo Relay = Loc(4, StorageLocationRole.Relay, kind: StorageLocationKind.Azure);

    // ── Validate ──

    [Fact]
    public void Permanent_on_default_is_valid() =>
        Assert.Null(StoragePolicy.Validate(new("permanent", null, null), null, Default, null));

    [Fact]
    public void Permanent_agent_cannot_write_to_a_cache() =>
        Assert.Contains("archive location", StoragePolicy.Validate(new("permanent", 3, null), Cache, Default, null));

    [Fact]
    public void Permanent_agent_has_no_retention() =>
        Assert.NotNull(StoragePolicy.Validate(new("permanent", 2, 30), Nas, Default, null));

    [Fact]
    public void Cache_agent_needs_a_cache_location()
    {
        Assert.NotNull(StoragePolicy.Validate(new("cache", null, 30), null, Default, null));
        Assert.NotNull(StoragePolicy.Validate(new("cache", 2, 30), Nas, Default, null));
        Assert.Null(StoragePolicy.Validate(new("cache", 3, 30), Cache, Default, null));
        Assert.Null(StoragePolicy.Validate(new("cache", 3, null), Cache, Default, null));   // capacity only
    }

    [Fact]
    public void Retention_days_must_be_in_range()
    {
        Assert.NotNull(StoragePolicy.Validate(new("cache", 3, -1), Cache, Default, null));
        Assert.Null(StoragePolicy.Validate(new("cache", 3, 0), Cache, Default, null));
    }

    [Fact]
    public void Inactive_or_missing_location_is_rejected()
    {
        Assert.NotNull(StoragePolicy.Validate(new("permanent", 9, null), null, Default, null));
        Assert.NotNull(StoragePolicy.Validate(new("permanent", 2, null), Nas with { Status = StorageLocationStatus.ReadOnly }, Default, null));
    }

    [Fact]
    public void Relay_must_be_an_active_azure_relay_location()
    {
        Assert.Null(StoragePolicy.Validate(new("permanent", null, null, CloudRelayEnabled: true, RelayLocationId: 4), null, Default, Relay));
        Assert.NotNull(StoragePolicy.Validate(new("permanent", null, null, CloudRelayEnabled: true), null, Default, null));
        Assert.NotNull(StoragePolicy.Validate(new("permanent", null, null, CloudRelayEnabled: true, RelayLocationId: 2), null, Default, Nas));
        Assert.NotNull(StoragePolicy.Validate(new("permanent", null, null, CloudRelayEnabled: true, RelayLocationId: 4), null, Default,
            Relay with { Kind = StorageLocationKind.Local }));
    }

    [Fact]
    public void Unknown_mode_is_rejected() =>
        Assert.NotNull(StoragePolicy.Validate(new("forever", null, null), null, Default, null));

    // ── ChooseTarget ──

    [Fact]
    public void New_instance_goes_to_the_agent_location() =>
        Assert.Equal(Nas, StoragePolicy.ChooseTarget(Nas, Default, null));

    [Fact]
    public void Unregistered_agent_uses_the_default() =>
        Assert.Equal(Default, StoragePolicy.ChooseTarget(null, Default, null));

    [Fact]
    public void Read_only_agent_location_falls_back_to_default() =>
        Assert.Equal(Default, StoragePolicy.ChooseTarget(Nas with { Status = StorageLocationStatus.ReadOnly }, Default, null));

    [Fact]
    public void Stored_instance_stays_put_on_resend() =>
        Assert.Equal(Nas, StoragePolicy.ChooseTarget(Default, Default, Nas));

    [Fact]
    public void Archived_instance_is_never_demoted_into_a_cache()
    {
        Assert.Equal(Nas, StoragePolicy.ChooseTarget(Cache, Default, Nas));
        Assert.Equal(Default, StoragePolicy.ChooseTarget(Cache, Default, Nas with { Status = StorageLocationStatus.ReadOnly }));
    }

    [Fact]
    public void Cached_instance_is_promoted_when_a_permanent_agent_resends_it() =>
        Assert.Equal(Nas, StoragePolicy.ChooseTarget(Nas, Default, Cache));

    [Fact]
    public void Stored_instance_in_read_only_location_moves_to_the_agent_location() =>
        Assert.Equal(Nas, StoragePolicy.ChooseTarget(Nas, Default, Loc(5, StorageLocationRole.Archive, StorageLocationStatus.ReadOnly)));

    // ── ValidateMigration ──

    [Fact]
    public void Migration_rules()
    {
        Assert.Null(StoragePolicy.ValidateMigration(Default, Nas));
        Assert.Null(StoragePolicy.ValidateMigration(Cache, Nas));                 // cache → archive is fine
        Assert.NotNull(StoragePolicy.ValidateMigration(Nas, Nas));                // same location
        Assert.NotNull(StoragePolicy.ValidateMigration(Nas, Cache));              // never demote
        Assert.NotNull(StoragePolicy.ValidateMigration(Relay, Nas));
        Assert.NotNull(StoragePolicy.ValidateMigration(Default, Nas with { Status = StorageLocationStatus.Retired }));
    }
}

public class RetentionPlannerTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private static PurgeCandidate Exam(int examId, int ageDays, long bytes = 100, string ae = "CACHE1", int loc = 3,
        int pending = 0, int dead = 0, int delivered = 1, bool remoteActive = false, bool remoteDelivered = false, bool hold = false) =>
        new(ae, loc, examId, $"1.2.{examId}", Now.AddDays(-ageDays), 1, bytes, pending, dead, delivered, remoteActive, remoteDelivered, hold);

    private static readonly Dictionary<string, AgentRetention> Policy30 = new() { ["CACHE1"] = new(30, true) };
    private static readonly Dictionary<int, LocationUsage> NoUsage = [];

    [Theory]
    [InlineData(1, 0, 0, false, false, true, PurgeBlock.PendingRoutes)]
    [InlineData(0, 1, 0, false, false, true, PurgeBlock.DeadRoutes)]
    [InlineData(0, 0, 0, true, false, true, PurgeBlock.RemoteRoutePending)]
    [InlineData(0, 0, 0, false, true, true, PurgeBlock.LegalHold)]
    [InlineData(0, 0, 0, false, false, true, PurgeBlock.NotDelivered)]
    [InlineData(0, 0, 0, false, false, false, PurgeBlock.None)]
    public void Gate(int pending, int dead, int delivered, bool remoteActive, bool hold, bool requiresDelivery, PurgeBlock expected) =>
        Assert.Equal(expected, RetentionPlanner.Gate(
            Exam(1, 40, pending: pending, dead: dead, delivered: delivered, remoteActive: remoteActive, hold: hold), requiresDelivery));

    [Fact]
    public void Remote_delivery_counts_as_delivered() =>
        Assert.Equal(PurgeBlock.None, RetentionPlanner.Gate(Exam(1, 40, delivered: 0, remoteDelivered: true), true));

    [Fact]
    public void Purges_by_age_only_when_past_retention()
    {
        var plan = RetentionPlanner.Plan([Exam(1, 31), Exam(2, 29)], Policy30, NoUsage, Now);
        Assert.Equal([1], plan.Purge.Select(p => p.Candidate.ExamId));
        Assert.All(plan.Purge, p => Assert.Equal(PurgeReason.Age, p.Reason));
    }

    [Fact]
    public void Blocked_exams_are_reported_only_when_due()
    {
        var plan = RetentionPlanner.Plan([Exam(1, 31, dead: 1), Exam(2, 5, pending: 2)], Policy30, NoUsage, Now);
        Assert.Empty(plan.Purge);
        var b = Assert.Single(plan.Blocked);
        Assert.Equal((1, PurgeBlock.DeadRoutes), (b.Candidate.ExamId, b.Block));
    }

    [Fact]
    public void Agents_without_cache_policy_are_never_purged() =>
        Assert.Empty(RetentionPlanner.Plan([Exam(1, 400, ae: "PERM1")], Policy30, NoUsage, Now).Purge);

    [Fact]
    public void Capacity_purges_oldest_first_down_to_low_watermark()
    {
        // 1000 capacity, 950 used (95% > 90% high): free down to 80% → 150 bytes.
        var usage = new Dictionary<int, LocationUsage> { [3] = new(3, 950, 1000, 90, 80) };
        var policy = new Dictionary<string, AgentRetention> { ["CACHE1"] = new(null, true) };   // capacity only
        var plan = RetentionPlanner.Plan(
            [Exam(1, 3, 100), Exam(2, 9, 100), Exam(3, 6, 100), Exam(4, 1, 100)], policy, usage, Now);
        Assert.Equal([2, 3], plan.Purge.Select(p => p.Candidate.ExamId));
        Assert.All(plan.Purge, p => Assert.Equal(PurgeReason.Capacity, p.Reason));
        Assert.Empty(plan.LocationsStillAboveHigh);
    }

    [Fact]
    public void Age_purges_count_towards_capacity()
    {
        var usage = new Dictionary<int, LocationUsage> { [3] = new(3, 950, 1000, 90, 80) };
        var plan = RetentionPlanner.Plan([Exam(1, 40, 200), Exam(2, 2, 100)], Policy30, usage, Now);
        Assert.Equal([1], plan.Purge.Select(p => p.Candidate.ExamId));   // 200 bytes by age already frees enough
    }

    [Fact]
    public void Reports_location_still_above_high_when_nothing_is_safe()
    {
        var usage = new Dictionary<int, LocationUsage> { [3] = new(3, 950, 1000, 90, 80) };
        var plan = RetentionPlanner.Plan([Exam(1, 2, 100, pending: 1)], Policy30, usage, Now);
        Assert.Empty(plan.Purge);
        Assert.Equal([3], plan.LocationsStillAboveHigh);
        Assert.Single(plan.Blocked);   // reported because the location is above high
    }

    [Fact]
    public void Below_high_watermark_does_not_trigger_capacity_purge()
    {
        var usage = new Dictionary<int, LocationUsage> { [3] = new(3, 850, 1000, 90, 80) };
        var policy = new Dictionary<string, AgentRetention> { ["CACHE1"] = new(null, true) };
        Assert.Empty(RetentionPlanner.Plan([Exam(1, 100)], policy, usage, Now).Purge);
    }
}

public class LocalBlobStoreTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"blobstore-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static string Sha(byte[] b) => Convert.ToHexStringLower(SHA256.HashData(b));

    [Fact]
    public async Task Write_verifies_and_commits()
    {
        var store = new LocalBlobStore(_root);
        var data = "hello dicom"u8.ToArray();
        var stored = await store.WriteAsync("20260101/1/2/3.dcm", new MemoryStream(data), Sha(data), data.Length, default);
        Assert.Equal(Sha(data), stored.Sha256);
        Assert.Equal(data, await File.ReadAllBytesAsync(store.TryGetLocalPath("20260101/1/2/3.dcm")!));
    }

    [Fact]
    public async Task Hash_mismatch_leaves_nothing_behind()
    {
        var store = new LocalBlobStore(_root);
        await Assert.ThrowsAsync<BlobIntegrityException>(() =>
            store.WriteAsync("a/b.dcm", new MemoryStream([1, 2, 3]), new string('0', 64), null, default));
        Assert.False(await store.ExistsAsync("a/b.dcm", default));
        Assert.Empty(Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Keys_cannot_escape_the_root()
    {
        var store = new LocalBlobStore(_root);
        Assert.Throws<UnauthorizedAccessException>(() => store.ResolvePath("../outside.dcm"));
        Assert.Throws<UnauthorizedAccessException>(() => store.ResolvePath("a/../../outside.dcm"));
    }

    [Fact]
    public async Task Delete_removes_file_and_empty_directories()
    {
        var store = new LocalBlobStore(_root);
        await store.WriteAsync("d/e/f.dcm", new MemoryStream([1]), null, null, default);
        Assert.True(await store.DeleteAsync("d/e/f.dcm", default));
        Assert.False(Directory.Exists(Path.Combine(_root, "d")));
        Assert.False(await store.DeleteAsync("d/e/f.dcm", default));
    }

    [Fact]
    public async Task Read_only_store_refuses_writes_and_deletes()
    {
        var store = new LocalBlobStore(_root, readOnly: true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.WriteAsync("x.dcm", new MemoryStream([1]), null, null, default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.DeleteAsync("x.dcm", default));
    }

    [Fact]
    public async Task Probe_reports_writable_and_free_space()
    {
        var probe = await new LocalBlobStore(_root).ProbeAsync(default);
        Assert.True(probe.Writable, probe.Error);
        Assert.True(probe.FreeBytes > 0);
    }
}
