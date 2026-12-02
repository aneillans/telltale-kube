using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>One Helm release, read from its newest non-superseded <c>sh.helm.release.v1</c> secret. Values are never read.</summary>
public sealed record HelmReleaseInfo(string Name, string Namespace, int Revision, string Status, string? Chart, string? ChartVersion, string? AppVersion, DateTimeOffset? Updated);

/// <summary>Helm: releases (from Helm's storage secrets) plus k3s <c>helm.cattle.io</c> HelmCharts.</summary>
public static class HelmDashboard
{
    /// <summary>Superseded revisions are skipped: they are most of the payload and never the current state.</summary>
    public const string ReleaseSelector = "owner=helm,status!=superseded";

    public static ProductDefinition Definition { get; } = new(
        "helm.cattle.io",
        ["HelmChart", "HelmChartConfig"],
        [new BuiltInQuery(ResourceKinds.Secrets, ReleaseSelector)],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var releases = Releases(data[ResourceKinds.Secrets.Key])
            .Select(r => new DashboardRow(
                r.Name,
                Dash.Join(r.Namespace, r.Chart is null ? null : r.ChartVersion is null ? r.Chart : $"{r.Chart}-{r.ChartVersion}"),
                r.Status,
                Dash.Join($"revision {r.Revision}", r.AppVersion is { Length: > 0 } app ? $"app {app}" : null,
                    r.Updated is { } u ? $"updated {ResourcePresenter.FormatAge(now - u)} ago" : null),
                StatusHealth(r.Status)))
            .ToList();
        var charts = data["HelmChart"].Select(ChartRow).ToList();

        return new ProductDashboard(
            [
                new DashboardTile("Releases", Dash.Num(releases.Count), "installed", Health.Neutral),
                Dash.CountTile("Deployed", releases, "healthy"),
                Dash.AlertTile("Failed", releases.Count(r => r.Health == Health.Error), "last operation failed", Health.Error),
                Dash.AlertTile("Pending", releases.Count(r => r.Health == Health.Warning), "install, upgrade or rollback in progress"),
            ],
            [
                new("Releases", Dash.Sorted(releases), "No Helm releases found (or no permission to list secrets)."),
                new("k3s Helm charts", Dash.Sorted(charts), "No helm.cattle.io HelmCharts."),
            ]);
    }

    public static Health StatusHealth(string status) => status switch
    {
        "deployed" => Health.Ok,
        "failed" => Health.Error,
        _ when status.StartsWith("pending", StringComparison.Ordinal) || status == "uninstalling" => Health.Warning,
        _ => Health.Neutral,
    };

    /// <summary>The newest revision of each release.</summary>
    public static IReadOnlyList<HelmReleaseInfo> Releases(IEnumerable<KubeObject> secrets) =>
        secrets.Where(s => s.Labels.GetValueOrDefault("owner") == "helm")
            .Select(Parse)
            .GroupBy(r => (r.Namespace, r.Name))
            .Select(g => g.MaxBy(r => r.Revision)!)
            .ToList();

    /// <summary>Labels give name, revision and status; chart details come from the release payload when it decodes.</summary>
    public static HelmReleaseInfo Parse(KubeObject secret)
    {
        var labels = secret.Labels;
        var name = labels.GetValueOrDefault("name") ?? secret.Name;
        _ = int.TryParse(labels.GetValueOrDefault("version"), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var revision);
        var status = labels.GetValueOrDefault("status") ?? "unknown";
        var release = Decode(secret.GetString("data.release"));
        var chart = release?["chart"]?["metadata"];
        return new HelmReleaseInfo(name, secret.Namespace ?? "", revision, release?["info"]?["status"]?.ToString() ?? status,
            chart?["name"]?.ToString(), chart?["version"]?.ToString(), chart?["appVersion"]?.ToString(),
            Dash.Time(release?["info"]?["last_deployed"]?.ToString()));
    }

    /// <summary>Secret data is base64 of Helm's own base64 of gzipped JSON. Anything unexpected yields null.</summary>
    private static JsonNode? Decode(string? data)
    {
        if (string.IsNullOrEmpty(data)) return null;
        try
        {
            var bytes = Convert.FromBase64String(System.Text.Encoding.ASCII.GetString(Convert.FromBase64String(data)));
            using var input = new MemoryStream(bytes);
            Stream stream = bytes is [0x1f, 0x8b, ..] ? new GZipStream(input, CompressionMode.Decompress) : input;
            using (stream)
            {
                return JsonNode.Parse(stream);
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private static DashboardRow ChartRow(KubeObject c)
    {
        var failed = Dash.ConditionStatus(c, "Failed") == "True";
        var job = c.GetString("status.jobName");
        var chart = c.GetString("spec.chart") ?? "";
        if (chart.Contains('/', StringComparison.Ordinal)) chart = chart[(chart.LastIndexOf('/') + 1)..];
        var version = c.GetString("spec.version");
        return new DashboardRow(c.Name,
            Dash.Join(Dash.Where(c), version is { Length: > 0 } ? $"{chart} {version}" : chart, c.GetString("spec.targetNamespace") is { Length: > 0 } t ? $"into {t}" : null),
            failed ? "Failed" : job is null ? "Pending" : "Applied",
            failed ? Dash.ConditionMessage(c, "Failed") : Dash.ConditionMessage(c, "JobCreated"),
            failed ? Health.Error : job is null ? Health.Warning : Health.Ok,
            c);
    }
}
