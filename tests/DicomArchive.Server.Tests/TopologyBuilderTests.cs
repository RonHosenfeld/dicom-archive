using DicomArchive.Server.Data;
using DicomArchive.Server.Services;
using Xunit;

namespace DicomArchive.Server.Tests;

public class TopologyBuilderTests
{
    private static readonly DateTime Now = new(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc);

    private static Agent AgentOf(int id, string ae, bool online = true) => new()
    {
        Id = id, AeTitle = ae, LastSeen = online ? Now.AddSeconds(-30) : Now.AddHours(-1),
    };

    private static AeDestination Dest(int id, string name, string mode = "direct", string? remoteAe = null) => new()
    {
        Id = id, Name = name, AeTitle = name.ToUpperInvariant(), Host = "h", Port = 104,
        RoutingMode = mode, RemoteAgentAe = remoteAe,
    };

    private static RoutingRule Rule(int id, string name, string? receivingAe, params int[] destIds) => new()
    {
        Id = id, Name = name, MatchReceivingAe = receivingAe, OnReceive = true,
        RuleDestinations = destIds.Select(d => new RuleDestination { RuleId = id, DestinationId = d }).ToList(),
    };

    private static TopologyGraph Build(Agent[] agents, RoutingRule[] rules, AeDestination[] dests, bool qr = false) =>
        TopologyBuilder.Build(agents, rules, dests, Now, qr);

    [Fact]
    public void Rule_with_receiving_ae_links_agent_to_rule_to_destinations()
    {
        var g = Build([AgentOf(1, "SITE_A")], [Rule(10, "MG", "site_a", 100, 101)],
            [Dest(100, "pacs"), Dest(101, "reader")]);

        Assert.Contains(g.Edges, e => e.From == "agent:1" && e.To == "rule:10" && e.Kind == "match");
        Assert.Contains(g.Edges, e => e.From == "rule:10" && e.To == "dest:100" && e.Kind == "route");
        Assert.Contains(g.Edges, e => e.From == "rule:10" && e.To == "dest:101" && e.Kind == "route");
        Assert.Equal(1, g.Nodes.Single(n => n.Id == "agent:1").RuleCount);
        Assert.Equal(1, g.Nodes.Single(n => n.Id == "dest:100").RuleCount);
        Assert.Contains("online", g.Nodes.Single(n => n.Id == "agent:1").Flags);
    }

    [Fact]
    public void Blank_receiving_ae_uses_any_agent_node()
    {
        var g = Build([AgentOf(1, "SITE_A")], [Rule(10, "All CT", null, 100)], [Dest(100, "pacs")]);

        var any = g.Nodes.Single(n => n.Id == TopologyBuilder.AnyAgentId);
        Assert.Equal("any_agent", any.Kind);
        Assert.Equal(1, any.RuleCount);
        Assert.Contains(g.Edges, e => e.From == TopologyBuilder.AnyAgentId && e.To == "rule:10");
        Assert.Equal(0, g.Nodes.Single(n => n.Id == "agent:1").RuleCount);
    }

    [Fact]
    public void Unknown_receiving_ae_creates_orphan_node()
    {
        var g = Build([AgentOf(1, "SITE_A")], [Rule(10, "Old", "GONE_AE", 100)], [Dest(100, "pacs")]);

        var orphan = g.Nodes.Single(n => n.Kind == "orphan_agent");
        Assert.Equal("orphan:GONE_AE", orphan.Id);
        Assert.Contains("orphan", orphan.Flags);
        Assert.Contains(g.Edges, e => e.From == orphan.Id && e.To == "rule:10");
    }

    [Fact]
    public void On_order_rule_gets_hl7_source_and_no_trigger_flag_when_neither()
    {
        var hl7Rule = Rule(10, "Priors", null, 100);
        hl7Rule.OnReceive = false;
        hl7Rule.OnOrder = true;
        var idle = Rule(11, "Idle", "SITE_A", 100);
        idle.OnReceive = false;

        var g = Build([AgentOf(1, "SITE_A")], [hl7Rule, idle], [Dest(100, "pacs")]);

        Assert.Contains(g.Edges, e => e.From == TopologyBuilder.Hl7Id && e.To == "rule:10" && e.Kind == "order");
        Assert.DoesNotContain(g.Nodes, n => n.Id == TopologyBuilder.AnyAgentId);
        Assert.Contains("no_trigger", g.Nodes.Single(n => n.Id == "rule:11").Flags);
        Assert.DoesNotContain(g.Edges, e => e.To == "rule:11");
    }

    [Fact]
    public void Remote_destination_gets_delivery_edge_from_agent()
    {
        var g = Build([AgentOf(1, "SITE_A"), AgentOf(2, "SITE_B")], [Rule(10, "MG", "SITE_A", 100)],
            [Dest(100, "clinic", "remote", "site_b")]);

        var edge = Assert.Single(g.Edges, e => e.Kind == "delivery");
        Assert.Equal("agent:2", edge.From);
        Assert.Equal("dest:100", edge.To);
        Assert.Contains("remote", g.Nodes.Single(n => n.Id == "dest:100").Flags);
    }

    [Fact]
    public void Disabled_items_and_unrouted_destination_are_flagged()
    {
        var rule = Rule(10, "MG", "SITE_A", 100);
        rule.Enabled = false;
        var off = Dest(101, "spare");
        off.Enabled = false;

        var g = Build([AgentOf(1, "SITE_A", online: false)], [rule], [Dest(100, "pacs"), off]);

        Assert.False(g.Nodes.Single(n => n.Id == "rule:10").Enabled);
        Assert.All(g.Edges.Where(e => e.From == "rule:10" || e.To == "rule:10"), e => Assert.False(e.Enabled));
        Assert.Contains("unrouted", g.Nodes.Single(n => n.Id == "dest:101").Flags);
        Assert.DoesNotContain("unrouted", g.Nodes.Single(n => n.Id == "dest:100").Flags);
        Assert.Contains("offline", g.Nodes.Single(n => n.Id == "agent:1").Flags);
    }

    [Fact]
    public void Rows_follow_sources_to_reduce_crossings()
    {
        // Agents A, B; rule for B listed first by priority; destinations should follow rule order.
        var rB = Rule(1, "to-y", "B", 200);
        rB.Priority = 10;
        var rA = Rule(2, "to-x", "A", 100);
        rA.Priority = 20;

        var g = Build([AgentOf(1, "A"), AgentOf(2, "B")], [rB, rA], [Dest(100, "x"), Dest(200, "y")]);

        int Row(string id) => g.Nodes.Single(n => n.Id == id).Row;
        Assert.True(Row("agent:1") < Row("agent:2"));
        Assert.True(Row("rule:2") < Row("rule:1"));      // rule for A above rule for B
        Assert.True(Row("dest:100") < Row("dest:200"));  // x (from A) above y (from B)
    }

    [Fact]
    public void Qr_clients_node_only_when_enabled()
    {
        Assert.DoesNotContain(Build([], [], []).Nodes, n => n.Kind == "qr_clients");
        Assert.Contains(Build([], [], [], qr: true).Nodes, n => n.Kind == "qr_clients" && n.Column == 2);
    }
}
