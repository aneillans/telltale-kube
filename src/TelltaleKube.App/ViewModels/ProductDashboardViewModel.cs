using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TelltaleKube.Core.Api;
using TelltaleKube.Core.Products;
using TelltaleKube.Core.Resources;
using TelltaleKube.Core.Security;

namespace TelltaleKube.App.ViewModels;

public sealed record DashboardActionItem(DashboardRowViewModel Row, ProductAction Action)
{
    public string Label => Action.Label;
    public bool Destructive => Action.Destructive;
}

public sealed class DashboardRowViewModel
{
    public DashboardRowViewModel(DashboardRow row, ResourceKind? kind, bool canMutate)
    {
        Row = row;
        Kind = kind;
        Actions = canMutate && kind is not null && row.Resource is { } obj ? ProductActions.For(obj).Select(a => new DashboardActionItem(this, a)).ToList() : [];
    }

    public DashboardRow Row { get; }
    public ResourceKind? Kind { get; }
    public IReadOnlyList<DashboardActionItem> Actions { get; }
    public string Title => Row.Title;
    public string Subtitle => Row.Subtitle;
    public string Status => Row.Status;
    public string Detail => Row.Detail;
    public Health Health => Row.Health;
    public bool CanOpen => Kind is not null && Row.Resource is not null;
    public bool HasActions => Actions.Count > 0;
}

public sealed class DashboardSectionViewModel(string title, IReadOnlyList<DashboardRowViewModel> rows, string emptyText)
{
    public string Title { get; } = title;
    public IReadOnlyList<DashboardRowViewModel> Rows { get; } = rows;
    public string EmptyText { get; } = emptyText;
    public bool IsEmpty => Rows.Count == 0;
    public string CountText => Rows.Count == 0 ? "" : Rows.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A product's dashboard under Custom Resources (cert-manager, Flux, Longhorn, …). Always cluster-wide.</summary>
public sealed partial class ProductDashboardViewModel(ClusterViewModel cluster, ProductDefinition product, string title) : ViewModelBase
{
    public ClusterViewModel Cluster { get; } = cluster;
    public ProductDefinition Product { get; } = product;
    public string Title { get; } = title;
    public ObservableCollection<DashboardTile> Tiles { get; } = [];
    public ObservableCollection<DashboardSectionViewModel> Sections { get; } = [];
    public ObservableCollection<string> Notes { get; } = [];

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string? LastUpdated { get; set; }

    [RelayCommand]
    public async Task LoadAsync()
    {
        if (Cluster.Client is not { } client) return;
        IsLoading = true;
        Error = null;
        try
        {
            var kinds = Cluster.FamilyKinds(Product.FamilyKey)
                .Select(n => n.Kind!)
                .Where(k => Product.Kinds.Contains(k.Kind))
                .GroupBy(k => k.Kind, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var notes = new List<string>();
            var custom = kinds.Values.Select(async k => (Key: k.Kind, Items: await TryList(client, k, null, notes)));
            var builtIn = Product.BuiltIns.Select(async q => (Key: q.Kind.Key, Items: await TryList(client, q.Kind, q.LabelSelector, notes)));
            var lists = await Task.WhenAll(custom.Concat(builtIn));
            var data = new DashboardData(lists.Where(l => l.Items is not null).ToDictionary(l => l.Key, l => l.Items!, StringComparer.Ordinal));
            var now = DateTimeOffset.UtcNow;
            var dashboard = Product.Build(data, now);

            Tiles.Clear();
            foreach (var t in dashboard.Tiles) Tiles.Add(t);
            Sections.Clear();
            foreach (var s in dashboard.Sections)
            {
                Sections.Add(new DashboardSectionViewModel(s.Title,
                    s.Rows.Select(r => new DashboardRowViewModel(r, r.Resource is { } o ? kinds.GetValueOrDefault(o.Kind) ?? Cluster.FindKind(o.ApiVersion, o.Kind) : null, Cluster.CanMutate)).ToList(),
                    s.EmptyText));
            }
            Notes.Clear();
            foreach (var n in notes.Distinct(StringComparer.Ordinal)) Notes.Add(n);
            LastUpdated = $"Updated {now.ToLocalTime():T} · all namespaces";
        }
        catch (Exception ex)
        {
            Error = Redactor.Redact(ex.Message);
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>A forbidden list (RBAC) leaves that part of the dashboard empty with a note instead of failing it.</summary>
    private static async Task<IReadOnlyList<KubeObject>?> TryList(KubeClient client, ResourceKind kind, string? labelSelector, List<string> notes)
    {
        try
        {
            return (await client.ListAsync(kind, labelSelector: labelSelector)).Items;
        }
        catch (KubeApiException ex) when (ex.IsForbidden)
        {
            lock (notes) notes.Add($"No permission to list {kind.Plural}, so they are left out.");
            return null;
        }
    }

    [RelayCommand]
    private void OpenRow(DashboardRowViewModel? row)
    {
        if (row is { Kind: { } kind, Row.Resource: { } obj }) Cluster.OpenDetail(kind, obj);
    }

    [RelayCommand]
    private async Task RunAction(DashboardActionItem? item)
    {
        if (item is not { Row: { Kind: { } kind, Row.Resource: { } obj } }) return;
        if (await Cluster.RunProductActionAsync(kind, obj, item.Action)) await LoadAsync();
    }
}
