using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>Gateway API: classes, gateways with their listeners, and whether each route was accepted by its parents.</summary>
public static class GatewayApiDashboard
{
    private static readonly string[] RouteKinds = ["HTTPRoute", "GRPCRoute", "TLSRoute", "TCPRoute", "UDPRoute"];

    public static ProductDefinition Definition { get; } = new(
        "gateway.networking.k8s.io",
        ["GatewayClass", "Gateway", "ReferenceGrant", .. RouteKinds],
        [],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var classes = data["GatewayClass"].Select(c =>
        {
            var health = Dash.ConditionHealth(c, "Accepted");
            return new DashboardRow(c.Name, c.GetString("spec.controllerName") ?? "", health == Health.Ok ? "Accepted" : Dash.ConditionStatus(c, "Accepted") ?? "Pending",
                Dash.ConditionMessage(c, "Accepted"), health, c);
        }).ToList();
        var gateways = data["Gateway"].Select(GatewayRow).ToList();
        var routes = RouteKinds.SelectMany(k => data[k]).Select(RouteRow).ToList();

        return new ProductDashboard(
            [
                Dash.CountTile("Gateway classes", classes, "accepted"),
                Dash.CountTile("Gateways", gateways, "programmed"),
                Dash.CountTile("Routes", routes, "accepted"),
                new DashboardTile("Reference grants", Dash.Num(data["ReferenceGrant"].Count), "cross-namespace refs", Health.Neutral),
            ],
            [
                new("Gateways", Dash.Sorted(gateways)),
                new("Routes", Dash.Sorted(routes)),
                new("Gateway classes", Dash.Sorted(classes)),
            ]);
    }

    private static DashboardRow GatewayRow(KubeObject g)
    {
        var programmed = Dash.Condition(g, "Programmed");
        var health = Dash.FromStatus(programmed?["status"]?.ToString());
        var listeners = Dash.Items(g["spec.listeners"]).Select(l => $"{Dash.Str(l, "name")} {Dash.Str(l, "protocol")}/{Dash.Str(l, "port")}");
        var attached = Dash.Items(g["status.listeners"]).Sum(l => long.TryParse(Dash.Str(l, "attachedRoutes"), out var n) ? n : 0);
        var addresses = Dash.List(Dash.Items(g["status.addresses"]).Select(a => Dash.Str(a, "value")));
        return new DashboardRow(g.Name, Dash.Join(Dash.Where(g), $"class {g.GetString("spec.gatewayClassName")}", addresses),
            health == Health.Ok ? "Programmed" : programmed?["reason"]?.ToString() ?? "Pending",
            Dash.Join(Dash.List(listeners), $"{attached} routes attached", health == Health.Ok ? null : programmed?["message"]?.ToString()),
            health == Health.Neutral ? Health.Warning : health, g);
    }

    /// <summary>Accepted by every parent with resolved backends → Ok; any refusal → Error; no parent status yet → Warning.</summary>
    private static DashboardRow RouteRow(KubeObject r)
    {
        var parents = Dash.Items(r["status.parents"]).ToList();
        var problems = parents
            .SelectMany(p => Dash.Items(p["conditions"]).Where(c => Dash.Str(c, "type") is "Accepted" or "ResolvedRefs" && Dash.Str(c, "status") != "True")
                .Select(c => $"{Dash.Str(p, "parentRef.name")}: {Dash.Str(c, "message")}"))
            .ToList();
        var (status, health) = parents.Count == 0 ? ("Not attached", Health.Warning) : problems.Count > 0 ? ("Not accepted", Health.Error) : ("Accepted", Health.Ok);
        var hosts = Dash.List(Dash.Items(r["spec.hostnames"]).Select(h => h.ToString()), 2);
        var backends = Dash.List(Dash.Items(r["spec.rules"]).SelectMany(rule => Dash.Items(rule["backendRefs"]))
            .Select(b => Dash.Str(b, "port") is { Length: > 0 } port ? $"{Dash.Str(b, "name")}:{port}" : Dash.Str(b, "name")));
        var parentNames = Dash.List(Dash.Items(r["spec.parentRefs"]).Select(p => Dash.Str(p, "name")));
        return new DashboardRow(r.Name, Dash.Join(Dash.Where(r), r.Kind, parentNames.Length > 0 ? $"via {parentNames}" : null),
            status, problems.Count > 0 ? string.Join("; ", problems) : Dash.Join(hosts, backends.Length > 0 ? $"→ {backends}" : null), health, r);
    }
}
