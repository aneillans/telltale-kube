using System.Net;
using System.Net.Sockets;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>MetalLB: address pools and how full they are, LoadBalancer services and the node announcing each one.</summary>
public static class MetalLbDashboard
{
    // MetalLB 0.14+ uses metallb.io; older releases used metallb.universe.tf.
    private static readonly string[] PoolAnnotations = ["metallb.io/ip-allocated-from-pool", "metallb.universe.tf/ip-allocated-from-pool"];

    public static ProductDefinition Definition { get; } = new(
        "metallb.io",
        ["IPAddressPool", "L2Advertisement", "BGPAdvertisement", "BGPPeer", "ServiceL2Status"],
        [new BuiltInQuery(ResourceKinds.Services)],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        // Services with a loadBalancerClass belong to another implementation (e.g. Tailscale).
        var services = data[ResourceKinds.Services.Key]
            .Where(s => s.GetString("spec.type") == "LoadBalancer" && s.GetString("spec.loadBalancerClass") is null)
            .ToList();
        var announcers = data["ServiceL2Status"]
            .GroupBy(s => (s.GetString("status.serviceNamespace") ?? "", s.GetString("status.serviceName") ?? ""))
            .ToDictionary(g => g.Key, g => Dash.List(g.Select(s => s.GetString("status.node") ?? "")));

        var serviceRows = services.Select(s =>
        {
            var ips = Dash.Items(s["status.loadBalancer.ingress"]).Select(i => Dash.Str(i, "ip")).Where(ip => ip.Length > 0).ToList();
            var pool = PoolOf(s);
            var node = announcers.GetValueOrDefault((s.Namespace ?? "", s.Name));
            return new DashboardRow(s.Name, Dash.Join(s.Namespace, pool is null ? null : $"pool {pool}"),
                ips.Count > 0 ? string.Join(", ", ips) : "Pending",
                node is { Length: > 0 } ? $"announced by {node}" : ips.Count > 0 ? "" : "no address assigned",
                ips.Count > 0 ? Health.Ok : Health.Warning, s);
        }).ToList();

        var poolRows = data["IPAddressPool"].Select(p =>
        {
            var inPool = services.Where(s => PoolOf(s) == p.Name).ToList();
            var used = inPool.SelectMany(s => Dash.Items(s["status.loadBalancer.ingress"]).Select(i => Dash.Str(i, "ip"))).Where(ip => ip.Length > 0).Distinct(StringComparer.Ordinal).Count();
            var capacity = Capacity(Dash.Items(p["spec.addresses"]).Select(a => a.ToString()));
            var full = capacity is { } c && used >= c;
            return new DashboardRow(p.Name, Dash.Join(p.Namespace, Dash.List(Dash.Items(p["spec.addresses"]).Select(a => a.ToString()), 2)),
                capacity is { } cap ? $"{used}/{cap} used" : $"{used} used",
                Dash.Join($"{inPool.Count} services", p.GetString("spec.autoAssign") == "false" ? "manual assignment only" : null),
                full ? Health.Warning : Health.Ok, p);
        }).ToList();

        var adverts = data["L2Advertisement"].Select(a => Advert(a, "L2"))
            .Concat(data["BGPAdvertisement"].Select(a => Advert(a, "BGP")))
            .ToList();
        var peers = data["BGPPeer"].Select(p => new DashboardRow(p.Name, Dash.Join(p.Namespace, $"ASN {p.GetString("spec.peerASN")}"),
            p.GetString("spec.peerAddress") ?? "", $"local ASN {p.GetString("spec.myASN")}", Health.Neutral, p)).ToList();

        return new ProductDashboard(
            [
                new DashboardTile("Address pools", Dash.Num(poolRows.Count), Dash.List(poolRows.Select(p => p.Title)), Health.Neutral),
                Dash.CountTile("LoadBalancer services", serviceRows, "have an address"),
                Dash.AlertTile("Pending", serviceRows.Count(r => r.Health == Health.Warning), "waiting for an address"),
                new DashboardTile("Advertisements", Dash.Num(adverts.Count), $"{peers.Count} BGP peers", Health.Neutral),
            ],
            [
                new("Address pools", Dash.Sorted(poolRows)),
                new("LoadBalancer services", Dash.Sorted(serviceRows)),
                new("Advertisements", Dash.Sorted(adverts)),
                new("BGP peers", Dash.Sorted(peers)),
            ]);
    }

    private static string? PoolOf(KubeObject service) =>
        PoolAnnotations.Select(a => service.Annotations.GetValueOrDefault(a)).FirstOrDefault(p => p is not null);

    private static DashboardRow Advert(KubeObject a, string mode)
    {
        var pools = Dash.List(Dash.Items(a["spec.ipAddressPools"]).Select(p => p.ToString()));
        var nodes = Dash.List(Dash.Items(a["spec.nodeSelectors"]).SelectMany(s => (s["matchLabels"] as System.Text.Json.Nodes.JsonObject)?.Select(kv => $"{kv.Key}={kv.Value}") ?? []));
        return new DashboardRow(a.Name, Dash.Join(a.Namespace, mode), pools.Length > 0 ? pools : "all pools", nodes.Length > 0 ? $"nodes {nodes}" : "all nodes", Health.Neutral, a);
    }

    /// <summary>Total IPv4 addresses in CIDRs and ranges; null when any entry is IPv6 or unparseable (effectively unlimited).</summary>
    public static long? Capacity(IEnumerable<string> addresses)
    {
        long total = 0;
        foreach (var entry in addresses)
        {
            if (entry.Split('-') is [var from, var to] && V4(from.Trim()) is { } a && V4(to.Trim()) is { } b && b >= a) total += b - a + 1;
            else if (entry.Split('/') is [var ip, var bits] && V4(ip) is not null && int.TryParse(bits, out var n) && n is >= 0 and <= 32) total += 1L << (32 - n);
            else return null;
        }
        return total;
    }

    private static long? V4(string s)
    {
        if (!IPAddress.TryParse(s, out var ip) || ip.AddressFamily != AddressFamily.InterNetwork) return null;
        var b = ip.GetAddressBytes();
        return ((long)b[0] << 24) | ((long)b[1] << 16) | ((long)b[2] << 8) | b[3];
    }
}
