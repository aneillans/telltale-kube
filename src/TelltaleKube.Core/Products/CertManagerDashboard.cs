using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>cert-manager: certificate health and expiry, issuers, failed requests and live ACME challenges.</summary>
public static class CertManagerDashboard
{
    public static readonly TimeSpan ExpiringWindow = TimeSpan.FromDays(14);

    public static ProductDefinition Definition { get; } = new(
        "cert-manager.io",
        ["Certificate", "CertificateRequest", "Order", "Challenge", "Issuer", "ClusterIssuer"],
        [],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var certs = data["Certificate"].Select(c => CertificateRow(c, now)).ToList();
        var issuers = data["Issuer"].Concat(data["ClusterIssuer"]).Select(IssuerRow).ToList();
        var failedRequests = data["CertificateRequest"]
            .Where(r => Dash.ConditionStatus(r, "Ready") == "False" || Dash.ConditionStatus(r, "Denied") == "True")
            .Select(r => new DashboardRow(r.Name, Dash.Join(Dash.Where(r), r.GetString("spec.issuerRef.name")),
                Dash.Condition(r, "Denied") is { } denied && denied["status"]?.ToString() == "True" ? "Denied" : Dash.Condition(r, "Ready")?["reason"]?.ToString() ?? "Failed",
                Dash.ConditionMessage(r, "Denied") is { Length: > 0 } m ? m : Dash.ConditionMessage(r, "Ready"), Health.Error, r))
            .Concat(data["Order"]
                .Where(o => o.GetString("status.state") is "errored" or "invalid")
                .Select(o => new DashboardRow(o.Name, Dash.Join(Dash.Where(o), "Order"), o.GetString("status.state") ?? "", o.GetString("status.reason") ?? "", Health.Error, o)))
            .ToList();
        var challenges = data["Challenge"].Select(c => new DashboardRow(
            c.GetString("spec.dnsName") ?? c.Name,
            Dash.Join(Dash.Where(c), c.GetString("spec.type")),
            c.GetString("status.state") is { Length: > 0 } s ? s : "pending",
            c.GetString("status.reason") ?? "",
            c.GetString("status.state") switch { "valid" => Health.Ok, "invalid" or "errored" or "expired" => Health.Error, _ => Health.Warning },
            c)).ToList();
        var expiring = data["Certificate"].Count(c => Dash.Time(c.GetString("status.notAfter")) is { } t && t - now < ExpiringWindow);

        return new ProductDashboard(
            [
                Dash.CountTile("Certificates", certs),
                Dash.AlertTile("Expiring soon", expiring, $"within {ExpiringWindow.TotalDays:0} days"),
                Dash.CountTile("Issuers", issuers),
                Dash.AlertTile("ACME challenges", challenges.Count(c => c.Health != Health.Ok), "in progress"),
            ],
            [
                new("Needs attention", Dash.Sorted(certs.Where(c => c.Health != Health.Ok)), "All certificates are ready and current."),
                new("Expiring next", certs.Where(c => c.Health == Health.Ok)
                    .OrderBy(c => Dash.Time(c.Resource!.GetString("status.notAfter")) ?? DateTimeOffset.MaxValue).Take(10).ToList()),
                new("Issuers", Dash.Sorted(issuers)),
                new("Failed requests and orders", Dash.Sorted(failedRequests)),
                new("Challenges", Dash.Sorted(challenges), "No ACME challenges in flight."),
            ]);
    }

    public static DashboardRow CertificateRow(KubeObject c, DateTimeOffset now)
    {
        var notAfter = Dash.Time(c.GetString("status.notAfter"));
        var renewal = Dash.Time(c.GetString("status.renewalTime"));
        var ready = Dash.ConditionStatus(c, "Ready");
        var issuing = Dash.ConditionStatus(c, "Issuing") == "True";
        var (status, health) =
            notAfter is { } na && na <= now ? ("Expired", Health.Error)
            : ready == "False" ? ("Not ready", Health.Error)
            : issuing ? ("Issuing", Health.Warning)
            : renewal is { } r && now - r > TimeSpan.FromHours(1) ? ("Renewal overdue", Health.Warning)
            : ready == "True" ? ("Ready", Health.Ok)
            : ("Pending", Health.Warning);

        var expiry = notAfter is { } e
            ? e > now ? $"expires in {ResourcePresenter.FormatAge(e - now)}" : $"expired {ResourcePresenter.FormatAge(now - e)} ago"
            : null;
        var renews = renewal is { } rt && rt > now ? $"renews in {ResourcePresenter.FormatAge(rt - now)}" : null;
        var detail = health == Health.Ok ? Dash.Join(expiry, renews) : Dash.Join(Dash.ConditionMessage(c, issuing ? "Issuing" : "Ready"), expiry);
        var names = Dash.List(Dash.Items(c["spec.dnsNames"]).Select(n => n.ToString()), 2);
        return new DashboardRow(c.Name, Dash.Join(Dash.Where(c), names), status, detail, health, c);
    }

    private static DashboardRow IssuerRow(KubeObject i)
    {
        var type = i["spec.acme"] is not null ? $"ACME {Host(i.GetString("spec.acme.server"))}"
            : i["spec.ca"] is not null ? "CA"
            : i["spec.selfSigned"] is not null ? "self-signed"
            : i["spec.vault"] is not null ? "Vault"
            : i["spec.venafi"] is not null ? "Venafi"
            : "external";
        var health = Dash.ConditionHealth(i, "Ready");
        return new DashboardRow(i.Name, Dash.Join(i.Kind, i.Namespace, type), health == Health.Ok ? "Ready" : Dash.ConditionStatus(i, "Ready") ?? "Unknown",
            Dash.ConditionMessage(i, "Ready"), health, i);
    }

    private static string Host(string? url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : url ?? "";
}
