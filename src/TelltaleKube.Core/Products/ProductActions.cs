using System.Globalization;
using System.Text.Json.Nodes;
using TelltaleKube.Core.Api;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Products;

public enum ProductActionId
{
    RenewCertificate,
    FluxReconcile,
    FluxForce,
    FluxSuspend,
    FluxResume,
    LonghornSnapshot,
    HelmChartRerun,
}

/// <param name="Confirm">Question shown before running; {0} is the object's name.</param>
public sealed record ProductAction(ProductActionId Id, string Label, string Confirm, string Done, bool Destructive = false)
{
    public string ConfirmText(KubeObject o) => string.Format(CultureInfo.InvariantCulture, Confirm, o.Name);
}

/// <summary>Product-specific operations on custom resources: what the product's own CLI would do (cmctl renew, flux reconcile, …).</summary>
public static class ProductActions
{
    public static readonly ProductAction Renew = new(ProductActionId.RenewCertificate, "Renew",
        "Re-issue certificate '{0}' now? cert-manager requests a new certificate from the issuer, like `cmctl renew`.", "Renewal triggered");
    public static readonly ProductAction Reconcile = new(ProductActionId.FluxReconcile, "Reconcile",
        "Ask Flux to reconcile '{0}' now, like `flux reconcile`?", "Reconcile requested");
    public static readonly ProductAction Force = new(ProductActionId.FluxForce, "Force upgrade",
        "Force a one-off Helm install or upgrade of '{0}', even if nothing changed?", "Forced reconcile requested");
    public static readonly ProductAction Suspend = new(ProductActionId.FluxSuspend, "Suspend",
        "Suspend '{0}'? Flux stops reconciling it until it is resumed.", "Suspended");
    public static readonly ProductAction Resume = new(ProductActionId.FluxResume, "Resume",
        "Resume '{0}' and reconcile it now?", "Resumed");
    public static readonly ProductAction Snapshot = new(ProductActionId.LonghornSnapshot, "Snapshot",
        "Take a Longhorn snapshot of volume '{0}' now?", "Snapshot requested");
    public static readonly ProductAction Rerun = new(ProductActionId.HelmChartRerun, "Re-run install",
        "Delete the install job of HelmChart '{0}' so helm-controller runs it again?", "Install job deleted; helm-controller will recreate it", Destructive: true);

    private static readonly HashSet<string> FluxGroups = new(StringComparer.Ordinal)
    {
        "kustomize.toolkit.fluxcd.io", "helm.toolkit.fluxcd.io", "source.toolkit.fluxcd.io", "image.toolkit.fluxcd.io",
    };

    private static readonly HashSet<string> FluxKinds = new(StringComparer.Ordinal)
    {
        "Kustomization", "HelmRelease", "GitRepository", "OCIRepository", "HelmRepository", "HelmChart", "Bucket", "ImageRepository", "ImageUpdateAutomation",
    };

    public static IReadOnlyList<ProductAction> For(KubeObject o)
    {
        var group = o.ApiVersion.Contains('/', StringComparison.Ordinal) ? o.ApiVersion[..o.ApiVersion.IndexOf('/', StringComparison.Ordinal)] : "";
        return (group, o.Kind) switch
        {
            ("cert-manager.io", "Certificate") => [Renew],
            (var g, var k) when FluxGroups.Contains(g) && FluxKinds.Contains(k) => FluxDashboard.IsSuspended(o)
                ? [Resume]
                : k == "HelmRelease" ? [Reconcile, Force, Suspend] : [Reconcile, Suspend],
            ("longhorn.io", "Volume") => [Snapshot],
            ("helm.cattle.io", "HelmChart") when o.GetString("status.jobName") is { Length: > 0 } => [Rerun],
            _ => [],
        };
    }

    public static async Task RunAsync(KubeClient client, ResourceKind kind, KubeObject o, ProductActionId id, DateTimeOffset now, CancellationToken ct = default)
    {
        switch (id)
        {
            case ProductActionId.RenewCertificate:
                var latest = await client.GetAsync(kind, o.Namespace, o.Name, ct).ConfigureAwait(false);
                await client.ReplaceStatusAsync(kind, RenewStatus(latest, now), ct).ConfigureAwait(false);
                break;
            case ProductActionId.FluxReconcile:
                await client.MergePatchAsync(kind, o.Namespace, o.Name, ReconcilePatch(now, force: false), ct).ConfigureAwait(false);
                break;
            case ProductActionId.FluxForce:
                await client.MergePatchAsync(kind, o.Namespace, o.Name, ReconcilePatch(now, force: true), ct).ConfigureAwait(false);
                break;
            case ProductActionId.FluxSuspend or ProductActionId.FluxResume:
                var patch = id == ProductActionId.FluxResume ? ReconcilePatch(now, force: false) : [];
                patch["spec"] = new JsonObject { ["suspend"] = id == ProductActionId.FluxSuspend };
                await client.MergePatchAsync(kind, o.Namespace, o.Name, patch, ct).ConfigureAwait(false);
                break;
            case ProductActionId.LonghornSnapshot:
                await client.CreateAsync(SnapshotKind(kind), SnapshotBody(o, now), ct).ConfigureAwait(false);
                break;
            case ProductActionId.HelmChartRerun:
                var job = o.GetString("status.jobName") ?? throw new InvalidOperationException($"HelmChart {o.Name} has no install job yet.");
                await client.DeleteAsync(ResourceKinds.Jobs, o.Namespace, job, ct).ConfigureAwait(false);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(id), id, null);
        }
    }

    /// <summary>
    /// The certificate with condition Issuing=True (reason ManuallyTriggered), exactly what <c>cmctl renew</c> writes
    /// through the status subresource. The body keeps the read resourceVersion, so a concurrent change fails cleanly.
    /// </summary>
    public static JsonObject RenewStatus(KubeObject cert, DateTimeOffset now)
    {
        var body = cert.Json.DeepClone().AsObject();
        var status = body["status"] as JsonObject ?? [];
        body["status"] = status;
        var conditions = status["conditions"] as JsonArray ?? [];
        status["conditions"] = conditions;
        var issuing = new JsonObject
        {
            ["type"] = "Issuing",
            ["status"] = "True",
            ["reason"] = "ManuallyTriggered",
            ["message"] = "Certificate re-issuance manually triggered",
            ["lastTransitionTime"] = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        };
        if (cert.GetLong("metadata.generation") is { } generation) issuing["observedGeneration"] = generation;
        var index = conditions.ToList().FindIndex(c => c?["type"]?.ToString() == "Issuing");
        if (index >= 0) conditions[index] = issuing;
        else conditions.Add((JsonNode)issuing);
        return body;
    }

    /// <summary>Flux reconciles when requestedAt changes; forceAt must carry the same value in the same update.</summary>
    public static JsonObject ReconcilePatch(DateTimeOffset now, bool force)
    {
        var stamp = now.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
        var annotations = new JsonObject { ["reconcile.fluxcd.io/requestedAt"] = stamp };
        if (force) annotations["reconcile.fluxcd.io/forceAt"] = stamp;
        return new JsonObject { ["metadata"] = new JsonObject { ["annotations"] = annotations } };
    }

    /// <summary>A Longhorn Snapshot CR with createSnapshot=true, next to the volume (Longhorn's own namespace).</summary>
    public static JsonObject SnapshotBody(KubeObject volume, DateTimeOffset now)
    {
        var suffix = "-" + now.UtcDateTime.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        var name = volume.Name.Length + suffix.Length > 63 ? volume.Name[..(63 - suffix.Length)].TrimEnd('-', '.') : volume.Name;
        return new JsonObject
        {
            ["apiVersion"] = volume.ApiVersion,
            ["kind"] = "Snapshot",
            ["metadata"] = new JsonObject { ["name"] = name + suffix, ["namespace"] = volume.Namespace },
            ["spec"] = new JsonObject { ["volume"] = volume.Name, ["createSnapshot"] = true },
        };
    }

    private static ResourceKind SnapshotKind(ResourceKind volumeKind) =>
        new("Snapshot", "snapshots", volumeKind.Group, volumeKind.Version, true, ResourceCategory.CustomResources);
}
