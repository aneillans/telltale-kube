using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>Flux: Kustomizations, HelmReleases and their sources, with suspended and failing objects first.</summary>
public static class FluxDashboard
{
    private static readonly string[] SourceKinds = ["GitRepository", "OCIRepository", "HelmRepository", "HelmChart", "Bucket"];

    public static ProductDefinition Definition { get; } = new(
        "fluxcd.io",
        ["Kustomization", "HelmRelease", .. SourceKinds, "ImageRepository", "ImageUpdateAutomation"],
        [],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var kustomizations = data["Kustomization"].Select(o => Row(o, Dash.Join(Dash.Where(o), Ref(o, "spec.sourceRef"), o.GetString("spec.path")))).ToList();
        var releases = data["HelmRelease"].Select(o => Row(o, Dash.Join(Dash.Where(o), Chart(o)))).ToList();
        var sources = SourceKinds.Concat(["ImageRepository", "ImageUpdateAutomation"])
            .SelectMany(k => data[k])
            .Select(o => Row(o, Dash.Join(Dash.Where(o), o.Kind, o.GetString("spec.url") ?? o.GetString("spec.image") ?? Ref(o, "spec.sourceRef"))))
            .ToList();
        var all = kustomizations.Concat(releases).Concat(sources).ToList();

        return new ProductDashboard(
            [
                Dash.CountTile("Kustomizations", kustomizations),
                Dash.CountTile("Helm releases", releases),
                Dash.CountTile("Sources", sources),
                Dash.AlertTile("Suspended", all.Count(r => r.Status == "Suspended"), "not reconciling"),
            ],
            [
                new("Needs attention", Dash.Sorted(all.Where(r => r.Health is Health.Error or Health.Warning)), "Everything is reconciled."),
                new("Suspended", Dash.Sorted(all.Where(r => r.Status == "Suspended"))),
                new("Kustomizations", Dash.Sorted(kustomizations)),
                new("Helm releases", Dash.Sorted(releases)),
                new("Sources", Dash.Sorted(sources)),
            ]);
    }

    public static bool IsSuspended(KubeObject o) => o.GetString("spec.suspend") == "true";

    private static DashboardRow Row(KubeObject o, string subtitle)
    {
        var ready = Dash.Condition(o, "Ready");
        var (status, health) = IsSuspended(o) ? ("Suspended", Health.Neutral)
            : ready?["status"]?.ToString() switch
            {
                "True" => ("Ready", Health.Ok),
                "False" => ("Failed", Health.Error),
                "Unknown" => ("Reconciling", Health.Warning),
                _ => ("Pending", Health.Warning),
            };
        var interval = o.GetString("spec.interval") is { Length: > 0 } i ? $"every {i}" : null;
        return new DashboardRow(o.Name, subtitle, status, Dash.Join(ready?["message"]?.ToString(), interval), health, o);
    }

    private static string Ref(KubeObject o, string path) =>
        o.GetString(path + ".name") is { } name ? $"{o.GetString(path + ".kind")}/{name}" : "";

    private static string Chart(KubeObject o) =>
        o.GetString("spec.chart.spec.chart") is { } chart
            ? o.GetString("spec.chart.spec.version") is { Length: > 0 } v ? $"{chart}@{v}" : chart
            : Ref(o, "spec.chartRef");
}
