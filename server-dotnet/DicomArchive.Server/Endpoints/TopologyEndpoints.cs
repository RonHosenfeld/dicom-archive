using System.Data;
using System.Data.Common;
using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using DicomArchive.Server.Services.QueryRetrieve;
using Microsoft.EntityFrameworkCore;

namespace DicomArchive.Server.Endpoints;

/// <summary>
/// Routing Topology page: the Agents → Rules → Destinations graph, live queue state, rolling
/// traffic per node/edge, and a merged activity feed (routing, remote delivery, C-MOVE/C-GET).
/// Graph node and edge ids are produced by <see cref="TopologyBuilder"/>.
/// </summary>
public static class TopologyEndpoints
{
    private const int SparkBuckets = 12;

    private static readonly Dictionary<string, TimeSpan> Windows = new()
    {
        ["15m"] = TimeSpan.FromMinutes(15),
        ["1h"]  = TimeSpan.FromHours(1),
        ["24h"] = TimeSpan.FromHours(24),
    };

    public static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/topology");
        group.MapGet("",          GetGraph);
        group.MapGet("/live",     GetLive);
        group.MapGet("/traffic",  GetTraffic);
        group.MapGet("/activity", GetActivity);
    }

    // ── Graph ────────────────────────────────────────────────────────────────

    private static async Task<TopologyGraph> LoadGraphAsync(ArchiveDbContext db, QrOptions qr)
    {
        var agents = await db.Agents.AsNoTracking().ToListAsync();
        var rules = await db.RoutingRules.AsNoTracking().Include(r => r.RuleDestinations).ToListAsync();
        var dests = await db.AeDestinations.AsNoTracking().ToListAsync();
        return TopologyBuilder.Build(agents, rules, dests, DateTime.UtcNow, includeQrClients: qr.Enabled);
    }

    private static async Task<IResult> GetGraph(ArchiveDbContext db, QrOptions qr) =>
        Results.Ok(await LoadGraphAsync(db, qr));

    // ── Live state ───────────────────────────────────────────────────────────

    public sealed record DestLive(int DestinationId, long Queued, long Sending, long Retrying, long Dead,
        long RemoteWaiting, long RemotePublished, long RemoteClaimed, DateTime? OldestQueuedAt);

    public sealed record AgentLive(int AgentId, bool Online, int StagingBacklog, int StagingOldestSeconds,
        DateTime? LastSeen, DateTime? LastReceivedAt);

    public sealed record ActiveRoute(string Kind, int? RuleId, int? DestinationId, string? ReceivingAe, DateTime At);

    private static async Task<IResult> GetLive(ArchiveDbContext db)
    {
        var conn = await OpenAsync(db);
        var now = DateTime.UtcNow;

        var dests = new Dictionary<int, DestLive>();
        DestLive D(int id) => dests.TryGetValue(id, out var d) ? d : dests[id] = new DestLive(id, 0, 0, 0, 0, 0, 0, 0, null);

        // Active queue rows only (indexed by idx_routing_log_ready_prio / _sending / _dead_dest)
        foreach (var r in await QueryAsync(conn, """
            SELECT destination_id,
                   COUNT(*) FILTER (WHERE status = 'queued'),
                   COUNT(*) FILTER (WHERE status = 'sending'),
                   COUNT(*) FILTER (WHERE status = 'failed'),
                   COUNT(*) FILTER (WHERE status = 'dead'),
                   MIN(queued_at) FILTER (WHERE status IN ('queued', 'failed'))
            FROM routing_log
            WHERE status IN ('queued', 'sending', 'failed', 'dead') AND destination_id IS NOT NULL
            GROUP BY destination_id
            """))
        {
            var id = Convert.ToInt32(r[0]);
            dests[id] = D(id) with
            {
                Queued = Convert.ToInt64(r[1]), Sending = Convert.ToInt64(r[2]),
                Retrying = Convert.ToInt64(r[3]), Dead = Convert.ToInt64(r[4]), OldestQueuedAt = r[5] as DateTime?,
            };
        }
        foreach (var r in await QueryAsync(conn, """
            SELECT destination_id,
                   COUNT(*) FILTER (WHERE status = 'waiting'),
                   COUNT(*) FILTER (WHERE status = 'published'),
                   COUNT(*) FILTER (WHERE status = 'claimed')
            FROM remote_routing_log
            WHERE status IN ('waiting', 'published', 'claimed') AND destination_id IS NOT NULL
            GROUP BY destination_id
            """))
        {
            var id = Convert.ToInt32(r[0]);
            dests[id] = D(id) with
            {
                RemoteWaiting = Convert.ToInt64(r[1]), RemotePublished = Convert.ToInt64(r[2]), RemoteClaimed = Convert.ToInt64(r[3]),
            };
        }

        // Agents: heartbeat state + last instance received (recent window only, index on receiving_ae/received_at)
        var lastReceived = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in await QueryAsync(conn, """
            SELECT receiving_ae, MAX(received_at) FROM instances
            WHERE received_at >= NOW() - interval '10 minutes' AND receiving_ae IS NOT NULL
            GROUP BY receiving_ae
            """))
            lastReceived[(string)r[0]!] = (DateTime)r[1]!;

        var onlineCutoff = now.AddMinutes(-3);
        var agents = (await db.Agents.AsNoTracking().ToListAsync())
            .Select(a => new AgentLive(a.Id, a.LastSeen >= onlineCutoff, a.StagingBacklog, a.StagingOldestSeconds,
                a.LastSeen, lastReceived.TryGetValue(a.AeTitle.Trim(), out var t) ? t : null))
            .ToList();

        // Routes with activity in the last 2 minutes (edges pulse on the page)
        var active = new List<ActiveRoute>();
        foreach (var r in await QueryAsync(conn, """
            SELECT 'route', rl.rule_id, rl.destination_id, MAX(i.receiving_ae), MAX(rl.last_activity_at)
            FROM routing_log rl LEFT JOIN instances i ON i.id = rl.instance_id
            WHERE rl.last_activity_at >= NOW() - interval '2 minutes'
            GROUP BY rl.rule_id, rl.destination_id
            UNION ALL
            SELECT 'remote', rule_id, destination_id, MAX(remote_agent_ae),
                   MAX(GREATEST(claimed_at, completed_at))
            FROM remote_routing_log
            WHERE status IN ('claimed', 'delivered')
              AND (claimed_at >= NOW() - interval '2 minutes' OR completed_at >= NOW() - interval '2 minutes')
            GROUP BY rule_id, destination_id
            UNION ALL
            SELECT op, NULL, destination_id, MAX(calling_ae), MAX(finished_at)
            FROM qr_transfer_log WHERE finished_at >= NOW() - interval '2 minutes'
            GROUP BY op, destination_id
            """))
        {
            active.Add(new ActiveRoute((string)r[0]!, r[1] as int?, r[2] as int?, r[3] as string, (DateTime)r[4]!));
        }

        return Results.Ok(new { GeneratedAt = now, Destinations = dests.Values, Agents = agents, Active = active });
    }

    // ── Rolling traffic ──────────────────────────────────────────────────────

    public sealed class Stat
    {
        public long Instances { get; set; }
        public long Bytes { get; set; }
        public long Failed { get; set; }
        public long[] Spark { get; set; } = new long[SparkBuckets];

        public void Add(long instances, long bytes, long failed, int bucket)
        {
            Instances += instances;
            Bytes += bytes;
            Failed += failed;
            if (bucket is >= 0 and < SparkBuckets) Spark[bucket] += instances;
        }
    }

    private static async Task<IResult> GetTraffic(ArchiveDbContext db, QrOptions qr, string window = "1h")
    {
        if (!Windows.TryGetValue(window, out var span))
            return Results.BadRequest(new { error = "window must be one of 15m, 1h, 24h" });

        var graph = await LoadGraphAsync(db, qr);
        var conn = await OpenAsync(db);
        var now = DateTime.UtcNow;
        var bin = span / SparkBuckets;
        var from = now - span;
        int Bucket(DateTime t) => (int)Math.Clamp((t - from).Ticks / bin.Ticks, 0, SparkBuckets - 1);

        var nodes = new Dictionary<string, Stat>();
        var edges = new Dictionary<string, Stat>();
        Stat N(string id) => nodes.TryGetValue(id, out var s) ? s : nodes[id] = new Stat();
        Stat E(string id) => edges.TryGetValue(id, out var s) ? s : edges[id] = new Stat();

        var nodeIds = graph.Nodes.Select(n => n.Id).ToHashSet();
        var agentByAe = graph.Nodes.Where(n => n.Kind == "agent")
            .GroupBy(n => n.Label.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        // Each rule has at most one receive-source edge; its traffic is the rule's traffic.
        var sourceEdgeByRule = graph.Edges.Where(e => e.Kind == "match")
            .GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.First().Id);
        var deliveryEdgeByDest = graph.Edges.Where(e => e.Kind == "delivery")
            .GroupBy(e => e.To).ToDictionary(g => g.Key, g => g.First().Id);

        var p = new Dictionary<string, object> { ["from"] = from, ["bin"] = bin };

        // Ingest per agent (by receiving AE)
        foreach (var r in await QueryAsync(conn, """
            SELECT receiving_ae, date_bin(@bin, received_at, @from), COUNT(*), COALESCE(SUM(size_bytes), 0)
            FROM instances WHERE received_at >= @from AND receiving_ae IS NOT NULL
            GROUP BY 1, 2
            """, p))
        {
            if (agentByAe.TryGetValue(((string)r[0]!).Trim(), out var agentId))
                N(agentId).Add(Convert.ToInt64(r[2]), Convert.ToInt64(r[3]), 0, Bucket((DateTime)r[1]!));
        }

        // Direct routing per rule × destination
        foreach (var r in await QueryAsync(conn, """
            SELECT rl.rule_id, rl.destination_id, date_bin(@bin, rl.last_activity_at, @from),
                   COUNT(*) FILTER (WHERE rl.status = 'success'),
                   COALESCE(SUM(i.size_bytes) FILTER (WHERE rl.status = 'success'), 0),
                   COUNT(*) FILTER (WHERE rl.status IN ('failed', 'dead'))
            FROM routing_log rl LEFT JOIN instances i ON i.id = rl.instance_id
            WHERE rl.last_activity_at >= @from
            GROUP BY 1, 2, 3
            """, p))
            AddRoute(r[0] as int?, r[1] as int?, (DateTime)r[2]!, Convert.ToInt64(r[3]), Convert.ToInt64(r[4]),
                Convert.ToInt64(r[5]), remote: false);

        // Remote deliveries (study level; bytes unknown)
        foreach (var r in await QueryAsync(conn, """
            SELECT rule_id, destination_id, date_bin(@bin, completed_at, @from), COALESCE(SUM(instance_count), 0)
            FROM remote_routing_log
            WHERE status = 'delivered' AND completed_at >= @from
            GROUP BY 1, 2, 3
            """, p))
            AddRoute(r[0] as int?, r[1] as int?, (DateTime)r[2]!, Convert.ToInt64(r[3]), 0, 0, remote: true);

        // Q/R retrieves
        foreach (var r in await QueryAsync(conn, """
            SELECT op, destination_id, date_bin(@bin, finished_at, @from),
                   COALESCE(SUM(completed), 0), COALESCE(SUM(bytes), 0), COALESCE(SUM(failed), 0)
            FROM qr_transfer_log WHERE finished_at >= @from
            GROUP BY 1, 2, 3
            """, p))
        {
            var target = (string)r[0]! == "get" ? TopologyBuilder.QrClientsId
                : r[1] is int did ? TopologyBuilder.DestId(did) : null;
            if (target is not null && nodeIds.Contains(target))
                N(target).Add(Convert.ToInt64(r[3]), Convert.ToInt64(r[4]), Convert.ToInt64(r[5]), Bucket((DateTime)r[2]!));
        }

        return Results.Ok(new
        {
            Window = window,
            From = from,
            BucketSeconds = (int)bin.TotalSeconds,
            Nodes = nodes,
            Edges = edges,
        });

        void AddRoute(int? ruleId, int? destId, DateTime at, long ok, long bytes, long failed, bool remote)
        {
            var b = Bucket(at);
            string? ruleNode = ruleId is int rid ? TopologyBuilder.RuleId(rid) : null;
            string? destNode = destId is int did ? TopologyBuilder.DestId(did) : null;
            if (ruleNode is not null && nodeIds.Contains(ruleNode))
            {
                N(ruleNode).Add(ok, bytes, failed, b);
                if (sourceEdgeByRule.TryGetValue(ruleNode, out var srcEdge)) E(srcEdge).Add(ok, bytes, failed, b);
            }
            if (destNode is not null && nodeIds.Contains(destNode))
            {
                N(destNode).Add(ok, bytes, failed, b);
                if (ruleNode is not null) E($"{ruleNode}>{destNode}").Add(ok, bytes, failed, b);
                if (remote && deliveryEdgeByDest.TryGetValue(destNode, out var dEdge)) E(dEdge).Add(ok, bytes, failed, b);
            }
        }
    }

    // ── Activity feed ────────────────────────────────────────────────────────

    public sealed record ActivityEvent(
        string Kind, int Id, string Status, DateTime At, int Attempts, string? Error,
        int? RuleId, string? RuleName, int? DestinationId, string? DestinationName,
        string? Source, string? StudyUid, string? Accession, int Instances, long? Bytes);

    private static async Task<IResult> GetActivity(ArchiveDbContext db, DateTime? since = null, int limit = 100)
    {
        limit = Math.Clamp(limit, 1, 500);
        var sinceUtc = since?.ToUniversalTime() ?? DateTime.UtcNow.AddMinutes(-30);
        var conn = await OpenAsync(db);

        var rows = await QueryAsync(conn, """
            SELECT * FROM (
              (SELECT 'route' AS kind, rl.id, rl.status, rl.last_activity_at AS at, rl.attempts, rl.last_error,
                      rl.rule_id, ru.name, rl.destination_id, d.name, i.receiving_ae, e.study_uid, e.accession,
                      1 AS instances, i.size_bytes
               FROM routing_log rl
               LEFT JOIN instances i ON i.id = rl.instance_id
               LEFT JOIN series s ON s.id = i.series_id
               LEFT JOIN exams e ON e.id = s.exam_id
               LEFT JOIN routing_rules ru ON ru.id = rl.rule_id
               LEFT JOIN ae_destinations d ON d.id = rl.destination_id
               WHERE rl.last_activity_at > @since
               ORDER BY rl.last_activity_at DESC LIMIT @limit)
              UNION ALL
              (SELECT 'remote', r.id, r.status, GREATEST(r.published_at, r.claimed_at, r.completed_at), 0, r.last_error,
                      r.rule_id, ru.name, r.destination_id, d.name, r.remote_agent_ae, r.study_uid, e.accession,
                      r.instance_count, NULL::bigint
               FROM remote_routing_log r
               LEFT JOIN exams e ON e.study_uid = r.study_uid
               LEFT JOIN routing_rules ru ON ru.id = r.rule_id
               LEFT JOIN ae_destinations d ON d.id = r.destination_id
               WHERE r.status <> 'superseded'
                 AND GREATEST(r.published_at, r.claimed_at, r.completed_at) > @since
               ORDER BY 4 DESC LIMIT @limit)
              UNION ALL
              (SELECT 'qr_' || q.op, q.id, CASE WHEN q.failed > 0 THEN 'failed' ELSE 'success' END, q.finished_at,
                      1, CASE WHEN q.failed > 0 THEN q.failed || ' of ' || q.instances_total || ' failed' END,
                      NULL::int, NULL::text, q.destination_id, COALESCE(d.name, q.dest_ae), q.calling_ae,
                      q.study_uid, e.accession, q.completed, q.bytes
               FROM qr_transfer_log q
               LEFT JOIN ae_destinations d ON d.id = q.destination_id
               LEFT JOIN exams e ON e.study_uid = q.study_uid
               WHERE q.finished_at > @since
               ORDER BY q.finished_at DESC LIMIT @limit)
            ) ev
            ORDER BY at DESC
            LIMIT @limit
            """, new Dictionary<string, object> { ["since"] = sinceUtc, ["limit"] = limit });

        var events = rows.Select(r => new ActivityEvent(
            (string)r[0]!, Convert.ToInt32(r[1]), (string)r[2]!, (DateTime)r[3]!, Convert.ToInt32(r[4] ?? 0),
            r[5] as string, r[6] as int?, r[7] as string, r[8] as int?, r[9] as string, r[10] as string,
            r[11] as string, r[12] as string, Convert.ToInt32(r[13] ?? 0), r[14] is null ? null : Convert.ToInt64(r[14])))
            .ToList();

        var cursor = events.Count > 0 ? events.Max(e => e.At) : sinceUtc;
        return Results.Ok(new { Events = events, Cursor = cursor });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<DbConnection> OpenAsync(ArchiveDbContext db)
    {
        var conn = db.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open) await conn.OpenAsync();
        return conn;
    }

    private static async Task<List<object?[]>> QueryAsync(DbConnection conn, string sql,
        Dictionary<string, object>? parameters = null)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (parameters is not null)
            foreach (var (name, value) in parameters)
            {
                var p = cmd.CreateParameter();
                p.ParameterName = name;
                p.Value = value;
                cmd.Parameters.Add(p);
            }
        var rows = new List<object?[]>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (int i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }
}
