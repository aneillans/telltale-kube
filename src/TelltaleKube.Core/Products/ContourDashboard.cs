using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>Contour: HTTPProxy validity, virtual hosts and where they route, TLS delegations and extension services.</summary>
public static class ContourDashboard
{
    public static ProductDefinition Definition { get; } = new(
        "projectcontour.io",
        ["HTTPProxy", "TLSCertificateDelegation", "ExtensionService"],
        [],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var proxies = data["HTTPProxy"].Select(ProxyRow).ToList();
        var roots = proxies.Where(p => p.Resource!["spec.virtualhost"] is not null).ToList();
        var delegations = data["TLSCertificateDelegation"].Select(d => new DashboardRow(d.Name, Dash.Where(d),
            Dash.List(Dash.Items(d["spec.delegations"]).Select(x => Dash.Str(x, "secretName"))),
            $"to {Dash.List(Dash.Items(d["spec.delegations"]).SelectMany(x => Dash.Items(x["targetNamespaces"])).Select(n => n.ToString()))}", Health.Neutral, d)).ToList();
        var extensions = data["ExtensionService"].Select(e =>
        {
            var health = Dash.ConditionHealth(e, "Valid");
            return new DashboardRow(e.Name, Dash.Where(e), health == Health.Ok ? "Valid" : Dash.ConditionStatus(e, "Valid") ?? "Unknown",
                Dash.List(Dash.Items(e["spec.services"]).Select(s => $"{Dash.Str(s, "name")}:{Dash.Str(s, "port")}")), health, e);
        }).ToList();

        return new ProductDashboard(
            [
                Dash.CountTile("HTTPProxies", proxies, "valid"),
                Dash.AlertTile("Invalid", proxies.Count(p => p.Health == Health.Error), "rejected by Contour", Health.Error),
                Dash.AlertTile("Orphaned", proxies.Count(p => p.Status == "orphaned"), "included by no root"),
                new DashboardTile("TLS virtual hosts", Dash.Num(roots.Count(r => r.Resource!["spec.virtualhost.tls"] is not null)), $"of {roots.Count} virtual hosts", Health.Neutral),
            ],
            [
                new("Needs attention", Dash.Sorted(proxies.Where(p => p.Health is Health.Error or Health.Warning)), "All HTTPProxies are valid."),
                new("Virtual hosts", Dash.Sorted(roots)),
                new("Included proxies", Dash.Sorted(proxies.Where(p => p.Resource!["spec.virtualhost"] is null))),
                new("TLS certificate delegations", Dash.Sorted(delegations)),
                new("Extension services", Dash.Sorted(extensions)),
            ]);
    }

    private static DashboardRow ProxyRow(KubeObject p)
    {
        var status = p.GetString("status.currentStatus") ?? "";
        var health = status switch
        {
            "valid" => Health.Ok,
            "invalid" => Health.Error,
            "orphaned" => Health.Warning,
            _ => Health.Neutral,
        };
        var routes = Dash.List(Dash.Items(p["spec.routes"]).Select(r =>
        {
            var prefix = Dash.Items(r["conditions"]).Select(c => Dash.Str(c, "prefix")).FirstOrDefault(x => x.Length > 0) ?? "/";
            var target = Dash.List(Dash.Items(r["services"]).Select(s => $"{Dash.Str(s, "name")}:{Dash.Str(s, "port")}"), 2);
            if (target.Length == 0) target = r["requestRedirectPolicy"] is not null ? "redirect" : r["directResponsePolicy"] is not null ? "direct response" : "no backend";
            return $"{prefix} → {target}";
        }), 2);
        var includes = Dash.Items(p["spec.includes"]).Count();
        var fqdn = p.GetString("spec.virtualhost.fqdn");
        return new DashboardRow(fqdn ?? p.Name,
            Dash.Join(fqdn is null ? p.Namespace : $"{p.Namespace}/{p.Name}", p["spec.virtualhost.tls"] is not null ? "TLS" : null),
            status.Length > 0 ? status : "unknown",
            health == Health.Ok ? Dash.Join(routes, includes > 0 ? $"{includes} includes" : null) : p.GetString("status.description") ?? "",
            health, p);
    }
}
