using System.Globalization;
using System.Text.Json.Nodes;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

public sealed record DashboardTile(string Label, string Value, string Detail, Health Health);

/// <param name="Resource">The resource the row opens and acts on; null for rows without one (e.g. Helm releases).</param>
public sealed record DashboardRow(string Title, string Subtitle, string Status, string Detail, Health Health, KubeObject? Resource = null);

public sealed record DashboardSection(string Title, IReadOnlyList<DashboardRow> Rows, string EmptyText = "None.");

public sealed record ProductDashboard(IReadOnlyList<DashboardTile> Tiles, IReadOnlyList<DashboardSection> Sections);

/// <summary>A built-in list a dashboard also reads, e.g. LoadBalancer services for MetalLB.</summary>
public sealed record BuiltInQuery(ResourceKind Kind, string? LabelSelector = null);

/// <summary>What a dashboard was given: custom objects keyed by Kind name, built-in lists keyed by <see cref="ResourceKind.Key"/>.</summary>
public sealed class DashboardData(IReadOnlyDictionary<string, IReadOnlyList<KubeObject>> items)
{
    public IReadOnlyList<KubeObject> this[string key] => items.TryGetValue(key, out var v) ? v : [];
}

/// <param name="FamilyKey">The <see cref="CustomResourceFamily.KeyOf"/> key whose sidebar entry gets the dashboard.</param>
/// <param name="Kinds">Custom kinds (by Kind name) the dashboard lists, when the cluster serves them.</param>
public sealed record ProductDefinition(
    string FamilyKey,
    IReadOnlyList<string> Kinds,
    IReadOnlyList<BuiltInQuery> BuiltIns,
    Func<DashboardData, DateTimeOffset, ProductDashboard> Build);

/// <summary>Products with a dashboard of their own under Custom Resources.</summary>
public static class Products
{
    public static IReadOnlyList<ProductDefinition> All { get; } =
    [
        CertManagerDashboard.Definition,
        FluxDashboard.Definition,
        HelmDashboard.Definition,
        LonghornDashboard.Definition,
        GatewayApiDashboard.Definition,
        MetalLbDashboard.Definition,
        TailscaleDashboard.Definition,
        ContourDashboard.Definition,
    ];

    public static ProductDefinition? For(string familyKey) => All.FirstOrDefault(p => p.FamilyKey == familyKey);
}

/// <summary>Small helpers the product dashboards share.</summary>
internal static class Dash
{
    public static JsonNode? Condition(KubeObject o, string type) => Condition(o["status.conditions"], type);

    public static JsonNode? Condition(JsonNode? conditions, string type) =>
        (conditions as JsonArray)?.FirstOrDefault(c => c?["type"]?.ToString() == type);

    public static string? ConditionStatus(KubeObject o, string type) => Condition(o, type)?["status"]?.ToString();

    public static string ConditionMessage(KubeObject o, string type) => Condition(o, type)?["message"]?.ToString() ?? "";

    /// <summary>True → Ok, False → Error, Unknown → Warning, absent → Neutral.</summary>
    public static Health FromStatus(string? status) => status switch
    {
        "True" => Health.Ok,
        "False" => Health.Error,
        "Unknown" => Health.Warning,
        _ => Health.Neutral,
    };

    public static Health ConditionHealth(KubeObject o, string type) => FromStatus(ConditionStatus(o, type));

    /// <summary>Problems first, then by name.</summary>
    public static List<DashboardRow> Sorted(IEnumerable<DashboardRow> rows) =>
        rows.OrderBy(r => Rank(r.Health)).ThenBy(r => r.Title, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.Subtitle, StringComparer.Ordinal).ToList();

    private static int Rank(Health h) => h switch
    {
        Health.Error => 0,
        Health.Warning => 1,
        Health.Neutral => 2,
        _ => 3,
    };

    /// <summary>"7/9 ready": Error if any row failed, Warning if any is pending, Ok when all are fine.</summary>
    public static DashboardTile CountTile(string label, IReadOnlyCollection<DashboardRow> rows, string detail = "ready")
    {
        var ok = rows.Count(r => r.Health == Health.Ok);
        var health = rows.Count == 0 ? Health.Neutral
            : rows.Any(r => r.Health == Health.Error) ? Health.Error
            : rows.Any(r => r.Health == Health.Warning) ? Health.Warning
            : Health.Ok;
        return new DashboardTile(label, $"{ok}/{rows.Count}", detail, health);
    }

    /// <summary>A plain count that turns amber when non-zero (failures, pending items).</summary>
    public static DashboardTile AlertTile(string label, int count, string detail, Health whenNonZero = Health.Warning) =>
        new(label, Num(count), detail, count > 0 ? whenNonZero : Health.Ok);

    public static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);

    public static string Where(KubeObject o) => o.Namespace is { } ns ? ns : "cluster";

    public static string Join(params string?[] parts) => string.Join(" · ", parts.Where(p => !string.IsNullOrEmpty(p)));

    public static DateTimeOffset? Time(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d : null;

    public static IEnumerable<JsonNode> Items(JsonNode? node) => (node as JsonArray)?.Where(n => n is not null).Select(n => n!) ?? [];

    public static string Str(JsonNode? node, string path) => KubeObject.Path(node, path) is JsonValue v ? v.ToString() : "";

    /// <summary>Up to <paramref name="max"/> values, then "+N".</summary>
    public static string List(IEnumerable<string> values, int max = 3)
    {
        var all = values.Where(v => v.Length > 0).Distinct(StringComparer.Ordinal).ToList();
        return all.Count <= max ? string.Join(", ", all) : $"{string.Join(", ", all.Take(max))} +{all.Count - max}";
    }
}
