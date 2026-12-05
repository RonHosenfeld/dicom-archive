using DicomArchive.Server.Data;

namespace DicomArchive.Server.Services;

/// <summary>A node in the routing topology graph. Column: 0 = sources, 1 = rules, 2 = destinations.</summary>
public sealed record TopologyNode(
    string Id,
    string Kind,          // agent | any_agent | hl7 | orphan_agent | rule | destination | qr_clients
    int? RefId,
    string Label,
    string? Sub,
    bool Enabled,
    int Column,
    int Row,
    int RuleCount,
    List<string> Flags,
    Dictionary<string, object?> Meta);

/// <summary>An edge. Kind: match (source→rule), order (HL7→rule), route (rule→destination), delivery (agent→remote destination).</summary>
public sealed record TopologyEdge(string Id, string From, string To, string Kind, bool Enabled);

public sealed record TopologyGraph(List<TopologyNode> Nodes, List<TopologyEdge> Edges);

/// <summary>
/// Builds the Agents → Rules → Destinations graph shown on the Topology page. Pure (no I/O) so it
/// can be unit-tested. Rules link to agents only through a text match on match_receiving_ae
/// (blank = any agent), and remote destinations are delivered by the agent named in remote_agent_ae.
/// </summary>
public static class TopologyBuilder
{
    public const string AnyAgentId  = "src:any";
    public const string Hl7Id       = "src:hl7";
    public const string QrClientsId = "qr:clients";

    public static string AgentId(int id)        => $"agent:{id}";
    public static string OrphanId(string ae)    => $"orphan:{ae.Trim().ToUpperInvariant()}";
    public static string RuleId(int id)         => $"rule:{id}";
    public static string DestId(int id)         => $"dest:{id}";

    public static TopologyGraph Build(
        IReadOnlyList<Agent> agents,
        IReadOnlyList<RoutingRule> rules,
        IReadOnlyList<AeDestination> destinations,
        DateTime nowUtc,
        bool includeQrClients)
    {
        var onlineCutoff = nowUtc.AddMinutes(-3);
        var nodes = new Dictionary<string, MutableNode>();
        var edges = new List<TopologyEdge>();

        // Agents keyed by AE (case-insensitive, as AE titles are matched by operators that way)
        var agentByAe = new Dictionary<string, Agent>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in agents) agentByAe.TryAdd(a.AeTitle.Trim(), a);

        foreach (var a in agents)
        {
            var flags = new List<string>();
            var online = a.LastSeen >= onlineCutoff;
            flags.Add(online ? "online" : "offline");
            nodes[AgentId(a.Id)] = new MutableNode(AgentId(a.Id), "agent", a.Id, a.AeTitle,
                a.Description ?? a.Host, a.Enabled, 0, flags, new()
                {
                    ["host"] = a.Host,
                    ["listen_port"] = a.ListenPort,
                    ["version"] = a.Version,
                    ["last_seen"] = a.LastSeen,
                    ["online"] = online,
                    ["description"] = a.Description,
                });
        }

        string SourceFor(string ae)
        {
            if (agentByAe.TryGetValue(ae.Trim(), out var agent)) return AgentId(agent.Id);
            var id = OrphanId(ae);
            if (!nodes.ContainsKey(id))
                nodes[id] = new MutableNode(id, "orphan_agent", null, ae.Trim(), "No registered agent with this AE",
                    true, 0, ["orphan"], new());
            return id;
        }

        foreach (var d in destinations)
        {
            var flags = new List<string> { d.RoutingMode == "remote" ? "remote" : "direct" };
            if (!string.IsNullOrEmpty(d.CoercionAction) && !string.IsNullOrEmpty(d.CoercionPrefix)) flags.Add("coercion");
            nodes[DestId(d.Id)] = new MutableNode(DestId(d.Id), "destination", d.Id, d.Name,
                $"{d.AeTitle}@{d.Host}:{d.Port}", d.Enabled, 2, flags, new()
                {
                    ["ae_title"] = d.AeTitle,
                    ["host"] = d.Host,
                    ["port"] = d.Port,
                    ["routing_mode"] = d.RoutingMode,
                    ["remote_agent_ae"] = d.RemoteAgentAe,
                    ["coercion_action"] = d.CoercionAction,
                    ["coercion_prefix"] = d.CoercionPrefix,
                    ["description"] = d.Description,
                });
        }

        foreach (var r in rules.OrderBy(r => r.Priority).ThenBy(r => r.Name))
        {
            var rid = RuleId(r.Id);
            var flags = new List<string>();
            if (r.PriorCount is > 0) flags.Add("priors");
            if (r.OnOrder) flags.Add("on_order");
            if (!r.OnReceive && !r.OnOrder) flags.Add("no_trigger");
            if (!string.IsNullOrWhiteSpace(r.Description)) flags.Add("note");
            var destIds = r.RuleDestinations.Select(rd => rd.DestinationId).Distinct().ToList();
            if (destIds.Count == 0) flags.Add("no_destinations");

            nodes[rid] = new MutableNode(rid, "rule", r.Id, r.Name, $"priority {r.Priority}", r.Enabled, 1, flags, new()
            {
                ["priority"] = r.Priority,
                ["match_modality"] = r.MatchModality,
                ["match_ae_title"] = r.MatchAeTitle,
                ["match_receiving_ae"] = r.MatchReceivingAe,
                ["match_body_part"] = r.MatchBodyPart,
                ["match_description_pattern"] = r.MatchDescriptionPattern,
                ["match_referring_pattern"] = r.MatchReferringPattern,
                ["on_receive"] = r.OnReceive,
                ["on_order"] = r.OnOrder,
                ["prior_count"] = r.PriorCount,
                ["prior_modalities"] = r.PriorModalities,
                ["prior_max_age_years"] = r.PriorMaxAgeYears,
                ["prior_description_pattern"] = r.PriorDescriptionPattern,
                ["description"] = r.Description,
                ["destination_ids"] = destIds,
            });

            // Source edges
            if (r.OnReceive)
            {
                string src;
                if (string.IsNullOrWhiteSpace(r.MatchReceivingAe))
                {
                    if (!nodes.ContainsKey(AnyAgentId))
                        nodes[AnyAgentId] = new MutableNode(AnyAgentId, "any_agent", null, "Any agent",
                            "Rules with no receiving AE", true, 0, [], new());
                    src = AnyAgentId;
                }
                else src = SourceFor(r.MatchReceivingAe);
                edges.Add(new TopologyEdge($"{src}>{rid}", src, rid, "match", r.Enabled));
                nodes[src].RuleCount++;
            }
            if (r.OnOrder)
            {
                if (!nodes.ContainsKey(Hl7Id))
                    nodes[Hl7Id] = new MutableNode(Hl7Id, "hl7", null, "HL7 orders", "Prior fetch on order",
                        true, 0, [], new());
                edges.Add(new TopologyEdge($"{Hl7Id}>{rid}", Hl7Id, rid, "order", r.Enabled));
                nodes[Hl7Id].RuleCount++;
            }

            // Destination edges
            foreach (var did in destIds)
            {
                var dn = DestId(did);
                if (!nodes.TryGetValue(dn, out var destNode)) continue;
                edges.Add(new TopologyEdge($"{rid}>{dn}", rid, dn, "route", r.Enabled && destNode.Enabled));
                destNode.RuleCount++;
            }
        }

        // Remote destinations are delivered by an agent
        foreach (var d in destinations.Where(d => d.RoutingMode == "remote" && !string.IsNullOrWhiteSpace(d.RemoteAgentAe)))
        {
            var src = SourceFor(d.RemoteAgentAe!);
            var dn = DestId(d.Id);
            edges.Add(new TopologyEdge($"{src}>{dn}", src, dn, "delivery", d.Enabled));
        }

        foreach (var d in destinations)
            if (nodes[DestId(d.Id)].RuleCount == 0) nodes[DestId(d.Id)].Flags.Add("unrouted");

        if (includeQrClients)
            nodes[QrClientsId] = new MutableNode(QrClientsId, "qr_clients", null, "Q/R clients",
                "C-GET retrieves", true, 2, [], new());

        AssignRows(nodes, edges);

        var outNodes = nodes.Values
            .OrderBy(n => n.Column).ThenBy(n => n.Row)
            .Select(n => new TopologyNode(n.Id, n.Kind, n.RefId, n.Label, n.Sub, n.Enabled, n.Column, n.Row,
                n.RuleCount, n.Flags, n.Meta))
            .ToList();
        return new TopologyGraph(outNodes, edges);
    }

    /// <summary>
    /// Orders rows within each column to reduce edge crossings: sources alphabetically (special
    /// sources last), rules by the mean row of their sources, destinations by the mean row of their
    /// rules, then sources re-ordered by the mean row of their rules/destinations (one barycenter sweep).
    /// </summary>
    private static void AssignRows(Dictionary<string, MutableNode> nodes, List<TopologyEdge> edges)
    {
        static int SourceRank(MutableNode n) => n.Kind switch
        {
            "agent" => 0, "orphan_agent" => 1, "any_agent" => 2, "hl7" => 3, _ => 4,
        };

        var col0 = nodes.Values.Where(n => n.Column == 0)
            .OrderBy(SourceRank).ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).ToList();
        Number(col0);

        double Bary(MutableNode n, bool incoming, double fallback)
        {
            var rows = edges.Where(e => incoming ? e.To == n.Id : e.From == n.Id)
                .Select(e => nodes.TryGetValue(incoming ? e.From : e.To, out var o) ? o.Row : (int?)null)
                .Where(r => r.HasValue).Select(r => (double)r!.Value).ToList();
            return rows.Count > 0 ? rows.Average() : fallback;
        }

        var col1 = nodes.Values.Where(n => n.Column == 1).Select((n, i) => (n, i)).ToList();
        var rulesOrdered = col1
            .OrderBy(x => Bary(x.n, incoming: true, fallback: double.MaxValue))
            .ThenBy(x => x.i).Select(x => x.n).ToList();
        Number(rulesOrdered);

        var col2 = nodes.Values.Where(n => n.Column == 2).ToList();
        var destOrdered = col2
            .OrderBy(n => n.Kind == "qr_clients" ? 1 : 0)
            .ThenBy(n => Bary(n, incoming: true, fallback: double.MaxValue))
            .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).ToList();
        Number(destOrdered);

        // Sweep back: sources by their rules (rank kept so special sources stay at the bottom)
        var srcOrdered = col0
            .OrderBy(SourceRank)
            .ThenBy(n => Bary(n, incoming: false, fallback: double.MaxValue))
            .ThenBy(n => n.Label, StringComparer.OrdinalIgnoreCase).ToList();
        Number(srcOrdered);
    }

    private static void Number(List<MutableNode> ordered)
    {
        for (int i = 0; i < ordered.Count; i++) ordered[i].Row = i;
    }

    private sealed class MutableNode(string id, string kind, int? refId, string label, string? sub,
        bool enabled, int column, List<string> flags, Dictionary<string, object?> meta)
    {
        public string Id { get; } = id;
        public string Kind { get; } = kind;
        public int? RefId { get; } = refId;
        public string Label { get; } = label;
        public string? Sub { get; } = sub;
        public bool Enabled { get; } = enabled;
        public int Column { get; } = column;
        public List<string> Flags { get; } = flags;
        public Dictionary<string, object?> Meta { get; } = meta;
        public int Row { get; set; }
        public int RuleCount { get; set; }
    }
}
