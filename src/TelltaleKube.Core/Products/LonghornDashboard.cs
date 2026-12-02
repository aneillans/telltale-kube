using System.Globalization;
using System.Text.Json.Nodes;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

/// <summary>Longhorn: volume robustness, node disk capacity, recurring jobs and backups.</summary>
public static class LonghornDashboard
{
    public static ProductDefinition Definition { get; } = new(
        "longhorn.io",
        ["Volume", "Node", "Snapshot", "Backup", "RecurringJob"],
        [],
        Build);

    public static ProductDashboard Build(DashboardData data, DateTimeOffset now)
    {
        var volumes = data["Volume"].Select(VolumeRow).ToList();
        var nodes = data["Node"].Select(NodeRow).ToList();
        long max = 0, available = 0;
        foreach (var disk in data["Node"].SelectMany(n => (n["status.diskStatus"] as JsonObject)?.Select(d => d.Value) ?? []))
        {
            max += Long(disk?["storageMaximum"]);
            available += Long(disk?["storageAvailable"]);
        }
        var usedPct = max > 0 ? 100.0 * (max - available) / max : 0;
        var backups = data["Backup"]
            .OrderByDescending(b => b.GetString("status.backupCreatedAt") ?? b.Created?.ToString("O", CultureInfo.InvariantCulture) ?? "", StringComparer.Ordinal)
            .Take(10)
            .Select(b => new DashboardRow(b.Name, Dash.Join(b.GetString("status.volumeName") ?? b.Labels.GetValueOrDefault("backup-volume"), Size(b.GetString("status.size"))),
                b.GetString("status.state") ?? "", b.GetString("status.error") ?? Age(b.GetString("status.backupCreatedAt"), now),
                b.GetString("status.state") switch { "Completed" => Health.Ok, "Error" => Health.Error, "" or null => Health.Neutral, _ => Health.Warning }, b))
            .ToList();
        var jobs = data["RecurringJob"].Select(j => new DashboardRow(j.GetString("spec.name") ?? j.Name,
            Dash.Join(j.GetString("spec.cron"), Dash.List(Dash.Items(j["spec.groups"]).Select(g => g.ToString())) is { Length: > 0 } g ? $"groups {g}" : null),
            j.GetString("spec.task") ?? "", Dash.Join(j.GetLong("spec.retain") is { } r and > 0 ? $"retain {r}" : null, j.GetLong("status.executionCount") is { } c ? $"{c} runs" : null),
            Health.Neutral, j)).ToList();

        return new ProductDashboard(
            [
                Dash.CountTile("Volumes", volumes.Where(v => v.Health != Health.Neutral).ToList(), "healthy (attached)"),
                Dash.AlertTile("Degraded / faulted", volumes.Count(v => v.Health is Health.Warning or Health.Error), "volumes",
                    volumes.Any(v => v.Health == Health.Error) ? Health.Error : Health.Warning),
                new DashboardTile("Disk used", $"{usedPct:0}%", $"{Quantity.FormatBytes(max - available)} of {Quantity.FormatBytes(max)}",
                    max == 0 ? Health.Neutral : usedPct >= 90 ? Health.Error : usedPct >= 75 ? Health.Warning : Health.Ok),
                Dash.CountTile("Nodes", nodes, "ready and schedulable"),
                new DashboardTile("Snapshots", Dash.Num(data["Snapshot"].Count), $"{data["Backup"].Count} backups", Health.Neutral),
            ],
            [
                new("Needs attention", Dash.Sorted(volumes.Where(v => v.Health is Health.Error or Health.Warning)), "All attached volumes are healthy."),
                new("Nodes", Dash.Sorted(nodes)),
                new("Volumes", Dash.Sorted(volumes)),
                new("Recurring jobs", Dash.Sorted(jobs)),
                new("Latest backups", backups, "No backups."),
            ]);
    }

    private static DashboardRow VolumeRow(KubeObject v)
    {
        var state = v.GetString("status.state") ?? "";
        var robustness = v.GetString("status.robustness") ?? "";
        var health = robustness switch
        {
            "healthy" => Health.Ok,
            "degraded" => Health.Warning,
            "faulted" => Health.Error,
            _ => Health.Neutral, // detached volumes report "unknown"
        };
        var pvc = v.GetString("status.kubernetesStatus.pvcName");
        var pvcNs = v.GetString("status.kubernetesStatus.namespace");
        return new DashboardRow(
            pvc is { Length: > 0 } ? pvc : v.Name,
            Dash.Join(pvcNs, pvc is { Length: > 0 } ? v.Name : null, $"{v.GetLong("spec.numberOfReplicas") ?? 0} replicas",
                v.GetString("status.currentNodeID") is { Length: > 0 } node ? $"on {node}" : null),
            health == Health.Neutral ? state : robustness,
            $"{Size(v.GetString("status.actualSize"))} used of {Size(v.GetString("spec.size"))}",
            health,
            v);
    }

    private static DashboardRow NodeRow(KubeObject n)
    {
        var ready = Dash.ConditionStatus(n, "Ready") == "True";
        var schedulable = Dash.ConditionStatus(n, "Schedulable") == "True" && n.GetString("spec.allowScheduling") != "false";
        long max = 0, available = 0, scheduled = 0;
        foreach (var disk in (n["status.diskStatus"] as JsonObject)?.Select(d => d.Value) ?? [])
        {
            max += Long(disk?["storageMaximum"]);
            available += Long(disk?["storageAvailable"]);
            scheduled += Long(disk?["storageScheduled"]);
        }
        return new DashboardRow(n.Name, $"{(n["status.diskStatus"] as JsonObject)?.Count ?? 0} disks",
            !ready ? "Not ready" : !schedulable ? "Unschedulable" : "Ready",
            $"{Quantity.FormatBytes(max - available)} used of {Quantity.FormatBytes(max)} · {Quantity.FormatBytes(scheduled)} scheduled",
            !ready ? Health.Error : !schedulable ? Health.Warning : Health.Ok,
            n);
    }

    private static long Long(JsonNode? n) => long.TryParse(n?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 0;

    private static string Size(string? bytes) =>
        long.TryParse(bytes, NumberStyles.Integer, CultureInfo.InvariantCulture, out var b) ? Quantity.FormatBytes(b) : bytes ?? "";

    private static string Age(string? timestamp, DateTimeOffset now) => Dash.Time(timestamp) is { } t ? $"{ResourcePresenter.FormatAge(now - t)} ago" : "";
}
