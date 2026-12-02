using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>Tailscale operator: services and ingresses exposed on the tailnet with their proxy health, connectors and proxy groups.</summary>
public static class TailscaleDashboard
{
    private const string ManagedSelector = "tailscale.com/managed=true";

    public static ProductDefinition Definition { get; } = new(
        "tailscale.com",
        ["Connector", "ProxyGroup", "ProxyClass", "DNSConfig", "Recorder"],
        [new BuiltInQuery(ResourceKinds.Services), new BuiltInQuery(ResourceKinds.Ingresses), new BuiltInQuery(ResourceKinds.StatefulSets, ManagedSelector)],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var proxies = data[ResourceKinds.StatefulSets.Key];
        var services = data[ResourceKinds.Services.Key]
            .Where(s => s.GetString("spec.loadBalancerClass") == "tailscale" || s.Annotations.GetValueOrDefault("tailscale.com/expose") == "true")
            .Select(s => Exposed(s, "svc", proxies, s.Annotations.GetValueOrDefault("tailscale.com/hostname")))
            .ToList();
        var ingresses = data[ResourceKinds.Ingresses.Key]
            .Where(i => i.GetString("spec.ingressClassName") == "tailscale")
            .Select(i => Exposed(i, "ingress", proxies, null))
            .ToList();
        var connectors = data["Connector"].Select(c => Operator(c, Dash.Join(
            Dash.List(Dash.Items(c["spec.subnetRouter.advertiseRoutes"]).Select(r => r.ToString())),
            c.GetString("spec.exitNode") == "true" ? "exit node" : null))).ToList();
        var groups = data["ProxyGroup"].Select(g => Operator(g, Dash.Join(g.GetString("spec.type"), g.GetLong("spec.replicas") is { } r ? $"{r} replicas" : null))).ToList();
        var others = data["ProxyClass"].Concat(data["DNSConfig"]).Concat(data["Recorder"]).Select(o => Operator(o, o.Kind)).ToList();

        return new ProductDashboard(
            [
                Dash.CountTile("Exposed services", services, "proxy ready"),
                Dash.CountTile("Ingresses", ingresses, "proxy ready"),
                Dash.CountTile("Connectors", connectors),
                Dash.CountTile("Proxy groups", groups),
            ],
            [
                new("Exposed services", Dash.Sorted(services), "No services exposed on the tailnet."),
                new("Ingresses", Dash.Sorted(ingresses), "No Tailscale ingresses."),
                new("Connectors", Dash.Sorted(connectors)),
                new("Proxy groups", Dash.Sorted(groups)),
                new("Proxy classes, DNS and recorders", Dash.Sorted(others)),
            ]);
    }

    /// <summary>Health comes from the proxy StatefulSet the operator creates for the object.</summary>
    private static DashboardRow Exposed(KubeObject o, string type, IReadOnlyList<KubeObject> proxies, string? hostnameAnnotation)
    {
        var proxy = proxies.FirstOrDefault(p => p.Labels.GetValueOrDefault("tailscale.com/parent-resource") == o.Name
            && p.Labels.GetValueOrDefault("tailscale.com/parent-resource-ns") == o.Namespace
            && p.Labels.GetValueOrDefault("tailscale.com/parent-resource-type") == type);
        var ingress = Dash.Items(o["status.loadBalancer.ingress"]).ToList();
        var host = ingress.Select(i => Dash.Str(i, "hostname")).FirstOrDefault(h => h.Length > 0) ?? hostnameAnnotation ?? "";
        var ip = Dash.List(ingress.Select(i => Dash.Str(i, "ip")));
        var (status, health) = proxy is null ? ("No proxy", Health.Warning)
            : (proxy.GetLong("status.readyReplicas") ?? 0) >= (proxy.GetLong("spec.replicas") ?? 1) ? ("Ready", Health.Ok)
            : ("Proxy not ready", Health.Error);
        return new DashboardRow(o.Name, Dash.Join(o.Namespace, host), status, Dash.Join(ip, proxy is null ? null : $"proxy {proxy.Namespace}/{proxy.Name}"), health, o);
    }

    /// <summary>Operator CRs each set a "&lt;Kind&gt;Ready" condition (ConnectorReady, ProxyGroupReady, …).</summary>
    private static DashboardRow Operator(KubeObject o, string subtitle)
    {
        var ready = Dash.Items(o["status.conditions"]).FirstOrDefault(c => Dash.Str(c, "type").EndsWith("Ready", StringComparison.Ordinal));
        var health = Dash.FromStatus(ready is null ? null : Dash.Str(ready, "status"));
        return new DashboardRow(o.Name, Dash.Join(o.Namespace, subtitle), health == Health.Ok ? "Ready" : ready is null ? "Unknown" : Dash.Str(ready, "reason"),
            ready is null ? "" : Dash.Str(ready, "message"), health, o);
    }
}
