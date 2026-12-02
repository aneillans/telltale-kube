using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using TelltaleKube.Core.Api;
using TelltaleKube.Core.Products;
using TelltaleKube.Core.Resources;

namespace TelltaleKube.Core.Tests;

public class ProductDashboardTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    private static KubeObject Obj(string json) => new(JsonNode.Parse(json)!.AsObject());

    private static DashboardData Data(params (string Key, KubeObject[] Items)[] lists) =>
        new(lists.ToDictionary(l => l.Key, l => (IReadOnlyList<KubeObject>)l.Items, StringComparer.Ordinal));

    private static DashboardSection Section(ProductDashboard d, string title) => d.Sections.Single(s => s.Title == title);

    private static DashboardTile Tile(ProductDashboard d, string label) => d.Tiles.Single(t => t.Label == label);

    [Fact]
    public void Every_product_has_a_dashboard_under_its_sidebar_family()
    {
        Assert.Equal(
            ["cert-manager", "Flux", "Helm", "Longhorn", "Gateway API", "MetalLB", "Tailscale", "Contour"],
            Core.Products.Products.All.Select(p => CustomResourceFamily.TitleOf(p.FamilyKey)));
        Assert.All(Core.Products.Products.All, p => Assert.Equal(p.FamilyKey, CustomResourceFamily.KeyOf(p.FamilyKey)));
        Assert.Same(FluxDashboard.Definition, Core.Products.Products.For("fluxcd.io"));
        Assert.Null(Core.Products.Products.For("example.com"));
    }

    [Fact]
    public void Empty_data_builds_every_dashboard()
    {
        foreach (var product in Core.Products.Products.All)
        {
            var d = product.Build(Data(), Now);
            Assert.NotEmpty(d.Tiles);
            Assert.All(d.Sections, s => Assert.Empty(s.Rows));
        }
    }

    [Fact]
    public void Cert_manager_flags_expired_failing_and_overdue_certificates()
    {
        static KubeObject Cert(string name, string ready, string notAfter, string renewal, string? issuing = null)
        {
            var issuingCondition = issuing is null ? "" : """,{"type":"Issuing","status":"True","message":"@issuing"}""".Replace("@issuing", issuing, StringComparison.Ordinal);
            return Obj("""
                {"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":"@name","namespace":"web"},
                 "spec":{"dnsNames":["@name.example.com"]},
                 "status":{"notAfter":"@notAfter","renewalTime":"@renewal","conditions":[
                   {"type":"Ready","status":"@ready","message":"@name message"}@issuingCondition]}}
                """.Fill(("@name", name), ("@notAfter", notAfter), ("@renewal", renewal), ("@ready", ready), ("@issuingCondition", issuingCondition)));
        }

        var ok = Cert("ok", "True", "2027-02-01T00:00:00Z", "2027-01-01T00:00:00Z");
        var soon = Cert("soon", "True", "2026-12-08T00:00:00Z", "2026-12-20T00:00:00Z");
        var expired = Cert("expired", "True", "2026-11-30T00:00:00Z", "2026-11-01T00:00:00Z");
        var failing = Cert("failing", "False", "2027-02-01T00:00:00Z", "2027-01-01T00:00:00Z");
        var overdue = Cert("overdue", "True", "2026-12-25T00:00:00Z", "2026-11-25T00:00:00Z");
        var issuing = Cert("issuing", "True", "2027-02-01T00:00:00Z", "2027-01-01T00:00:00Z", "Issuing certificate as Secret does not exist");
        var issuer = Obj("""{"apiVersion":"cert-manager.io/v1","kind":"ClusterIssuer","metadata":{"name":"le"},"spec":{"acme":{"server":"https://acme-v02.api.letsencrypt.org/directory"}},"status":{"conditions":[{"type":"Ready","status":"True"}]}}""");
        var request = Obj("""{"kind":"CertificateRequest","metadata":{"name":"failing-1","namespace":"web"},"spec":{"issuerRef":{"name":"le"}},"status":{"conditions":[{"type":"Ready","status":"False","reason":"Failed","message":"rate limited"}]}}""");
        var challenge = Obj("""{"kind":"Challenge","metadata":{"name":"c1","namespace":"web"},"spec":{"dnsName":"failing.example.com","type":"DNS-01"},"status":{"state":"pending","reason":"Waiting for DNS"}}""");

        var d = CertManagerDashboard.Build(Data(("Certificate", [ok, soon, expired, failing, overdue, issuing]), ("ClusterIssuer", [issuer]), ("CertificateRequest", [request]), ("Challenge", [challenge])), Now);

        Assert.Equal("2/6", Tile(d, "Certificates").Value);
        Assert.Equal(Health.Error, Tile(d, "Certificates").Health);
        Assert.Equal("2", Tile(d, "Expiring soon").Value); // soon (7d) and expired
        Assert.Equal("1", Tile(d, "ACME challenges").Value);
        var attention = Section(d, "Needs attention").Rows;
        Assert.Equal(["expired", "failing", "issuing", "overdue"], attention.Select(r => r.Title));
        Assert.Equal(["Expired", "Not ready", "Issuing", "Renewal overdue"], attention.Select(r => r.Status));
        Assert.StartsWith("Issuing certificate", attention.Single(r => r.Title == "issuing").Detail, StringComparison.Ordinal);
        Assert.Equal(["soon", "ok"], Section(d, "Expiring next").Rows.Select(r => r.Title));
        Assert.Equal("expires in 6d · renews in 18d", Section(d, "Expiring next").Rows[0].Detail);
        Assert.Equal("ClusterIssuer · ACME acme-v02.api.letsencrypt.org", Section(d, "Issuers").Rows.Single().Subtitle);
        var failed = Section(d, "Failed requests and orders").Rows.Single();
        Assert.Equal(("Failed", "rate limited"), (failed.Status, failed.Detail));
        Assert.Equal("pending", Section(d, "Challenges").Rows.Single().Status);
    }

    [Fact]
    public void Flux_groups_kinds_and_lists_suspended_and_failing_first()
    {
        var ks = Obj("""{"kind":"Kustomization","metadata":{"name":"apps","namespace":"flux-system"},"spec":{"interval":"10m","path":"./apps","sourceRef":{"kind":"GitRepository","name":"flux-system"}},"status":{"conditions":[{"type":"Ready","status":"True","message":"Applied revision: main@sha1:abc"}]}}""");
        var broken = Obj("""{"kind":"Kustomization","metadata":{"name":"infra","namespace":"flux-system"},"spec":{"interval":"10m"},"status":{"conditions":[{"type":"Ready","status":"False","message":"kustomize build failed"}]}}""");
        var paused = Obj("""{"kind":"HelmRelease","metadata":{"name":"longhorn","namespace":"longhorn-system"},"spec":{"suspend":true,"chart":{"spec":{"chart":"longhorn","version":"1.12.2"}}},"status":{"conditions":[{"type":"Ready","status":"True"}]}}""");
        var repo = Obj("""{"kind":"GitRepository","metadata":{"name":"flux-system","namespace":"flux-system"},"spec":{"url":"ssh://git@example.com/repo"},"status":{"conditions":[{"type":"Ready","status":"Unknown","message":"reconciling"}]}}""");

        var d = FluxDashboard.Build(Data(("Kustomization", [ks, broken]), ("HelmRelease", [paused]), ("GitRepository", [repo])), Now);

        Assert.Equal("1/2", Tile(d, "Kustomizations").Value);
        Assert.Equal("1", Tile(d, "Suspended").Value);
        Assert.Equal(["infra", "flux-system"], Section(d, "Needs attention").Rows.Select(r => r.Title));
        Assert.Equal(["Failed", "Reconciling"], Section(d, "Needs attention").Rows.Select(r => r.Status));
        var hr = Section(d, "Suspended").Rows.Single();
        Assert.Equal(("longhorn", "longhorn-system · longhorn@1.12.2"), (hr.Title, hr.Subtitle));
        Assert.Equal("flux-system · GitRepository/flux-system · ./apps", Section(d, "Kustomizations").Rows.Single(r => r.Title == "apps").Subtitle);
        Assert.Equal("Applied revision: main@sha1:abc · every 10m", Section(d, "Kustomizations").Rows.Single(r => r.Title == "apps").Detail);
        Assert.Equal("flux-system · GitRepository · ssh://git@example.com/repo", Section(d, "Sources").Rows.Single().Subtitle);
    }

    private static KubeObject HelmSecret(string name, int revision, string status, string? payload)
    {
        var data = payload is null ? "bm90IGd6aXA=" : Convert.ToBase64String(Encoding.ASCII.GetBytes(Convert.ToBase64String(Gzip(payload))));
        return Obj("""
            {"kind":"Secret","type":"helm.sh/release.v1","metadata":{"name":"sh.helm.release.v1.@name.v@revision","namespace":"apps",
             "labels":{"owner":"helm","name":"@name","status":"@status","version":"@revision"}},"data":{"release":"@data"}}
            """.Fill(("@name", name), ("@revision", revision.ToString(System.Globalization.CultureInfo.InvariantCulture)), ("@status", status), ("@data", data)));
    }

    private static byte[] Gzip(string text)
    {
        using var output = new MemoryStream();
        using (var gzip = new GZipStream(output, CompressionLevel.Fastest)) gzip.Write(Encoding.UTF8.GetBytes(text));
        return output.ToArray();
    }

    [Fact]
    public void Helm_releases_decode_chart_details_and_keep_the_newest_revision()
    {
        var deployed = HelmSecret("web", 3, "deployed", """{"name":"web","info":{"status":"deployed","last_deployed":"2026-11-30T12:00:00Z"},"chart":{"metadata":{"name":"nginx","version":"1.2.3","appVersion":"1.27"}},"config":{"password":"hunter2"}}""");
        var older = HelmSecret("web", 2, "failed", null);
        var failed = HelmSecret("api", 7, "failed", null);
        var chart = Obj("""{"apiVersion":"helm.cattle.io/v1","kind":"HelmChart","metadata":{"name":"traefik","namespace":"kube-system"},"spec":{"chart":"https://example/static/charts/traefik-1.0.tgz"},"status":{"jobName":"helm-install-traefik","conditions":[{"type":"JobCreated","status":"True","message":"Applying HelmChart"},{"type":"Failed","status":"False"}]}}""");

        var releases = HelmDashboard.Releases([deployed, older, failed]);
        Assert.Equal(2, releases.Count);
        var web = releases.Single(r => r.Name == "web");
        Assert.Equal(new HelmReleaseInfo("web", "apps", 3, "deployed", "nginx", "1.2.3", "1.27", new DateTimeOffset(2026, 11, 30, 12, 0, 0, TimeSpan.Zero)), web);
        var api = releases.Single(r => r.Name == "api");
        Assert.Equal((7, "failed", null), (api.Revision, api.Status, api.Chart)); // payload that does not decode → labels only

        var d = HelmDashboard.Build(Data((ResourceKinds.Secrets.Key, [deployed, older, failed]), ("HelmChart", [chart])), Now);
        Assert.Equal("1", Tile(d, "Failed").Value);
        var rows = Section(d, "Releases").Rows;
        Assert.Equal(["api", "web"], rows.Select(r => r.Title));
        Assert.Equal(("apps · nginx-1.2.3", "revision 3 · app 1.27 · updated 1d ago"), (rows[1].Subtitle, rows[1].Detail));
        Assert.DoesNotContain(rows, r => r.Detail.Contains("hunter2", StringComparison.Ordinal) || r.Subtitle.Contains("hunter2", StringComparison.Ordinal));
        Assert.All(rows, r => Assert.Null(r.Resource));
        var k3s = Section(d, "k3s Helm charts").Rows.Single();
        Assert.Equal(("Applied", "kube-system · traefik-1.0.tgz", Health.Ok), (k3s.Status, k3s.Subtitle, k3s.Health));
    }

    [Fact]
    public void Longhorn_summarises_volume_robustness_and_disk_capacity()
    {
        static KubeObject Volume(string name, string state, string robustness) => Obj("""
            {"kind":"Volume","metadata":{"name":"@name","namespace":"longhorn-system"},"spec":{"size":"5368709120","numberOfReplicas":2},
             "status":{"state":"@state","robustness":"@robustness","actualSize":1073741824,"currentNodeID":"node1",
               "kubernetesStatus":{"namespace":"db","pvcName":"data-@name"}}}
            """.Fill(("@name", name), ("@state", state), ("@robustness", robustness)));
        var node = Obj("""
            {"kind":"Node","metadata":{"name":"node1","namespace":"longhorn-system"},"spec":{"allowScheduling":true},
             "status":{"conditions":[{"type":"Ready","status":"True"},{"type":"Schedulable","status":"True"}],
               "diskStatus":{"d1":{"storageMaximum":100000000000,"storageAvailable":20000000000,"storageScheduled":50000000000}}}}
            """);

        var d = LonghornDashboard.Build(Data(("Volume", [Volume("a", "attached", "healthy"), Volume("b", "attached", "degraded"), Volume("c", "detached", "unknown")]), ("Node", [node])), Now);

        Assert.Equal("1/2", Tile(d, "Volumes").Value); // detached volumes don't count against health
        Assert.Equal("1", Tile(d, "Degraded / faulted").Value);
        Assert.Equal(("80%", Health.Warning), (Tile(d, "Disk used").Value, Tile(d, "Disk used").Health));
        var b = Section(d, "Needs attention").Rows.Single();
        Assert.Equal(("data-b", "db · b · 2 replicas · on node1", "degraded", "1Gi used of 5Gi"), (b.Title, b.Subtitle, b.Status, b.Detail));
        Assert.Equal("detached", Section(d, "Volumes").Rows.Single(r => r.Title == "data-c").Status);
        Assert.Equal("Ready", Section(d, "Nodes").Rows.Single().Status);
    }

    [Fact]
    public void Gateway_api_reports_listeners_and_route_acceptance()
    {
        var gw = Obj("""
            {"kind":"Gateway","metadata":{"name":"public","namespace":"infra"},"spec":{"gatewayClassName":"contour","listeners":[{"name":"https","protocol":"HTTPS","port":443}]},
             "status":{"addresses":[{"value":"192.168.10.100"}],"listeners":[{"name":"https","attachedRoutes":2}],"conditions":[{"type":"Programmed","status":"True"}]}}
            """);
        var good = Obj("""{"kind":"HTTPRoute","metadata":{"name":"web","namespace":"apps"},"spec":{"hostnames":["web.example.com"],"parentRefs":[{"name":"public"}],"rules":[{"backendRefs":[{"name":"web","port":80}]}]},"status":{"parents":[{"parentRef":{"name":"public"},"conditions":[{"type":"Accepted","status":"True"},{"type":"ResolvedRefs","status":"True"}]}]}}""");
        var bad = Obj("""{"kind":"HTTPRoute","metadata":{"name":"api","namespace":"apps"},"spec":{"parentRefs":[{"name":"public"}]},"status":{"parents":[{"parentRef":{"name":"public"},"conditions":[{"type":"Accepted","status":"True"},{"type":"ResolvedRefs","status":"False","message":"service api not found"}]}]}}""");
        var orphan = Obj("""{"kind":"GRPCRoute","metadata":{"name":"rpc","namespace":"apps"},"spec":{}}""");

        var d = GatewayApiDashboard.Build(Data(("Gateway", [gw]), ("HTTPRoute", [good, bad]), ("GRPCRoute", [orphan])), Now);

        var g = Section(d, "Gateways").Rows.Single();
        Assert.Equal(("infra · class contour · 192.168.10.100", "Programmed", "https HTTPS/443 · 2 routes attached"), (g.Subtitle, g.Status, g.Detail));
        var routes = Section(d, "Routes").Rows;
        Assert.Equal(["api", "rpc", "web"], routes.Select(r => r.Title));
        Assert.Equal(("Not accepted", "public: service api not found"), (routes[0].Status, routes[0].Detail));
        Assert.Equal("Not attached", routes[1].Status);
        Assert.Equal("web.example.com · → web:80", routes[2].Detail);
        Assert.Equal("1/3", Tile(d, "Routes").Value);
    }

    [Fact]
    public void MetalLb_counts_pool_usage_and_announcing_nodes()
    {
        var pool = Obj("""{"kind":"IPAddressPool","metadata":{"name":"public","namespace":"metallb-system"},"spec":{"addresses":["192.168.10.100/31","192.168.10.110-192.168.10.111"]}}""");
        static KubeObject Svc(string name, string? ip, string? lbClass = null) => Obj("""
            {"kind":"Service","metadata":{"name":"@name","namespace":"apps","annotations":{"metallb.io/ip-allocated-from-pool":"public"}},
             "spec":{"type":"LoadBalancer"@class},
             "status":{"loadBalancer":{"ingress":[@ip]}}}
            """.Fill(("@name", name), ("@class", lbClass is null ? "" : $",\"loadBalancerClass\":\"{lbClass}\""), ("@ip", ip is null ? "" : $"{{\"ip\":\"{ip}\"}}")));
        var l2 = Obj("""{"kind":"ServiceL2Status","metadata":{"name":"l2-x","namespace":"metallb-system"},"status":{"node":"node2","serviceName":"web","serviceNamespace":"apps"}}""");

        var d = MetalLbDashboard.Build(Data(("IPAddressPool", [pool]), ("ServiceL2Status", [l2]),
            (ResourceKinds.Services.Key, [Svc("web", "192.168.10.100"), Svc("mail", "192.168.10.100"), Svc("new", null), Svc("ts", "100.1.2.3", "tailscale")])), Now);

        var p = Section(d, "Address pools").Rows.Single();
        Assert.Equal(("1/4 used", "3 services"), (p.Status, p.Detail));
        var services = Section(d, "LoadBalancer services").Rows;
        Assert.Equal(["new", "mail", "web"], services.Select(r => r.Title));
        Assert.Equal(("Pending", Health.Warning), (services[0].Status, services[0].Health));
        Assert.Equal("announced by node2", services[2].Detail);
        Assert.Equal("1", Tile(d, "Pending").Value);
        Assert.Null(MetalLbDashboard.Capacity(["fd00::/64"]));
        Assert.Equal(256, MetalLbDashboard.Capacity(["10.0.0.0/24"]));
    }

    [Fact]
    public void Tailscale_matches_exposed_services_to_their_proxies()
    {
        var svc = Obj("""{"kind":"Service","metadata":{"name":"db","namespace":"apps"},"spec":{"type":"LoadBalancer","loadBalancerClass":"tailscale"},"status":{"loadBalancer":{"ingress":[{"hostname":"db.tail1234.ts.net"},{"ip":"100.64.0.5"}]}}}""");
        var annotated = Obj("""{"kind":"Service","metadata":{"name":"cache","namespace":"apps","annotations":{"tailscale.com/expose":"true","tailscale.com/hostname":"cache"}},"spec":{"type":"ClusterIP"}}""");
        var plain = Obj("""{"kind":"Service","metadata":{"name":"web","namespace":"apps"},"spec":{"type":"ClusterIP"}}""");
        var proxy = Obj("""{"kind":"StatefulSet","metadata":{"name":"ts-db-abc","namespace":"tailscale","labels":{"tailscale.com/managed":"true","tailscale.com/parent-resource":"db","tailscale.com/parent-resource-ns":"apps","tailscale.com/parent-resource-type":"svc"}},"spec":{"replicas":1},"status":{"readyReplicas":1}}""");
        var connector = Obj("""{"kind":"Connector","metadata":{"name":"lan"},"spec":{"subnetRouter":{"advertiseRoutes":["192.168.10.0/24"]}},"status":{"conditions":[{"type":"ConnectorReady","status":"True","reason":"ConnectorCreated"}]}}""");

        var d = TailscaleDashboard.Build(Data((ResourceKinds.Services.Key, [svc, annotated, plain]), (ResourceKinds.StatefulSets.Key, [proxy]), ("Connector", [connector])), Now);

        var rows = Section(d, "Exposed services").Rows;
        Assert.Equal(["cache", "db"], rows.Select(r => r.Title));
        Assert.Equal(("No proxy", "apps · cache"), (rows[0].Status, rows[0].Subtitle));
        Assert.Equal(("Ready", "apps · db.tail1234.ts.net", "100.64.0.5 · proxy tailscale/ts-db-abc"), (rows[1].Status, rows[1].Subtitle, rows[1].Detail));
        var c = Section(d, "Connectors").Rows.Single();
        Assert.Equal(("Ready", "192.168.10.0/24", Health.Ok), (c.Status, c.Subtitle, c.Health));
    }

    [Fact]
    public void Contour_separates_virtual_hosts_from_includes_and_flags_invalid_proxies()
    {
        var root = Obj("""{"kind":"HTTPProxy","metadata":{"name":"wiki","namespace":"wiki"},"spec":{"virtualhost":{"fqdn":"wiki.example.com","tls":{"secretName":"wiki-tls"}},"routes":[{"conditions":[{"prefix":"/images/"}],"services":[{"name":"mediawiki","port":80}]},{"services":[{"name":"anubis","port":8080}]}],"includes":[{"name":"deny"}]},"status":{"currentStatus":"valid"}}""");
        var invalid = Obj("""{"kind":"HTTPProxy","metadata":{"name":"api","namespace":"apps"},"spec":{"virtualhost":{"fqdn":"api.example.com"}},"status":{"currentStatus":"invalid","description":"Service api not found"}}""");
        var orphan = Obj("""{"kind":"HTTPProxy","metadata":{"name":"deny","namespace":"policy"},"spec":{},"status":{"currentStatus":"orphaned","description":"not part of a delegation chain"}}""");
        var policy = Obj("""{"kind":"HTTPProxy","metadata":{"name":"ua-deny","namespace":"policy"},"spec":{"routes":[{"conditions":[{"prefix":"/"}],"directResponsePolicy":{"statusCode":403}}]},"status":{"currentStatus":"valid"}}""");

        var d = ContourDashboard.Build(Data(("HTTPProxy", [root, invalid, orphan, policy])), Now);

        Assert.Equal("2/4", Tile(d, "HTTPProxies").Value);
        Assert.Equal(("1", Health.Error), (Tile(d, "Invalid").Value, Tile(d, "Invalid").Health));
        Assert.Equal("1", Tile(d, "TLS virtual hosts").Value);
        Assert.Equal(["api.example.com", "deny"], Section(d, "Needs attention").Rows.Select(r => r.Title));
        var wiki = Section(d, "Virtual hosts").Rows.Single(r => r.Title == "wiki.example.com");
        Assert.Equal(("wiki/wiki · TLS", "/images/ → mediawiki:80, / → anubis:8080 · 1 includes"), (wiki.Subtitle, wiki.Detail));
        Assert.Equal("Service api not found", Section(d, "Virtual hosts").Rows.Single(r => r.Title == "api.example.com").Detail);
        Assert.Equal(["deny", "ua-deny"], Section(d, "Included proxies").Rows.Select(r => r.Title));
        Assert.Equal("/ → direct response", Section(d, "Included proxies").Rows[1].Detail);
    }
}

public class ProductActionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Uri Base = new("https://cluster.test/");

    private static KubeObject Obj(string json) => new(JsonNode.Parse(json)!.AsObject());

    [Theory]
    [InlineData("cert-manager.io/v1", "Certificate", "{}", "Renew")]
    [InlineData("cert-manager.io/v1", "CertificateRequest", "{}", "")]
    [InlineData("kustomize.toolkit.fluxcd.io/v1", "Kustomization", "{}", "Reconcile,Suspend")]
    [InlineData("kustomize.toolkit.fluxcd.io/v1", "Kustomization", """{"suspend":true}""", "Resume")]
    [InlineData("helm.toolkit.fluxcd.io/v2", "HelmRelease", "{}", "Reconcile,Force upgrade,Suspend")]
    [InlineData("source.toolkit.fluxcd.io/v1", "HelmChart", "{}", "Reconcile,Suspend")]
    [InlineData("notification.toolkit.fluxcd.io/v1beta3", "Alert", "{}", "")]
    [InlineData("longhorn.io/v1beta2", "Volume", "{}", "Snapshot")]
    [InlineData("helm.cattle.io/v1", "HelmChart", "{}", "")]
    [InlineData("example.com/v1", "Widget", "{}", "")]
    public void Actions_depend_on_kind_and_state(string apiVersion, string kind, string spec, string expected)
    {
        var o = Obj("""{"apiVersion":"@api","kind":"@kind","metadata":{"name":"x"},"spec":@spec}""".Fill(("@api", apiVersion), ("@kind", kind), ("@spec", spec)));
        Assert.Equal(expected, string.Join(',', ProductActions.For(o).Select(a => a.Label)));
    }

    [Fact]
    public void K3s_helm_chart_rerun_needs_an_install_job()
    {
        var chart = Obj("""{"apiVersion":"helm.cattle.io/v1","kind":"HelmChart","metadata":{"name":"traefik"},"status":{"jobName":"helm-install-traefik"}}""");
        var rerun = Assert.Single(ProductActions.For(chart));
        Assert.True(rerun.Destructive);
        Assert.Contains("'traefik'", rerun.ConfirmText(chart), StringComparison.Ordinal);
    }

    [Fact]
    public void Renew_sets_the_issuing_condition_like_cmctl()
    {
        var cert = Obj("""
            {"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":"web","namespace":"apps","generation":3,"resourceVersion":"77"},
             "status":{"conditions":[{"type":"Ready","status":"True"},{"type":"Issuing","status":"False","reason":"Old"}]}}
            """);
        var body = new KubeObject(ProductActions.RenewStatus(cert, Now));

        Assert.Equal("77", body.ResourceVersion);
        var conditions = (JsonArray)body["status.conditions"]!;
        Assert.Equal(2, conditions.Count);
        var issuing = conditions.Single(c => c!["type"]!.ToString() == "Issuing")!;
        Assert.Equal(("True", "ManuallyTriggered", "Certificate re-issuance manually triggered", "2026-12-01T12:00:00Z", 3L),
            (issuing["status"]!.ToString(), issuing["reason"]!.ToString(), issuing["message"]!.ToString(), issuing["lastTransitionTime"]!.ToString(), issuing["observedGeneration"]!.GetValue<long>()));
        Assert.Equal("False", cert.GetString("status.conditions.1.status")); // the original is untouched

        var bare = new KubeObject(ProductActions.RenewStatus(Obj("""{"metadata":{"name":"x"}}"""), Now));
        Assert.Equal("Issuing", bare.GetString("status.conditions.0.type"));
    }

    [Fact]
    public void Flux_force_sends_matching_requested_and_force_annotations()
    {
        var plain = ProductActions.ReconcilePatch(Now, force: false);
        Assert.Equal("""{"metadata":{"annotations":{"reconcile.fluxcd.io/requestedAt":"2026-12-01T12:00:00.0000000Z"}}}""", plain.ToJsonString());
        var force = ProductActions.ReconcilePatch(Now, force: true)["metadata"]!["annotations"]!;
        Assert.Equal(force["reconcile.fluxcd.io/requestedAt"]!.ToString(), force["reconcile.fluxcd.io/forceAt"]!.ToString());
    }

    [Fact]
    public void Longhorn_snapshot_is_created_next_to_the_volume()
    {
        var volume = Obj("""{"apiVersion":"longhorn.io/v1beta2","kind":"Volume","metadata":{"name":"pvc-01be2c1a-565a-4f91-bc35-d1a37b159d0b","namespace":"longhorn-system"}}""");
        var body = new KubeObject(ProductActions.SnapshotBody(volume, Now));
        Assert.Equal(("longhorn.io/v1beta2", "Snapshot", "longhorn-system"), (body.ApiVersion, body.Kind, body.Namespace));
        Assert.Equal("pvc-01be2c1a-565a-4f91-bc35-d1a37b159d0b-20261201120000", body.Name);
        Assert.Equal(("pvc-01be2c1a-565a-4f91-bc35-d1a37b159d0b", "true"), (body.GetString("spec.volume"), body.GetString("spec.createSnapshot")));

        var longName = Obj("""{"apiVersion":"longhorn.io/v1beta2","kind":"Volume","metadata":{"name":"@name","namespace":"longhorn-system"}}""".Fill(("@name", new string('v', 60))));
        Assert.True(new KubeObject(ProductActions.SnapshotBody(longName, Now)).Name.Length <= 63);
    }

    [Fact]
    public async Task Actions_send_the_expected_requests()
    {
        var requests = new List<string>();
        using var client = new KubeClient(new FakeHandler(req =>
        {
            var body = req.Content is null ? "" : req.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            requests.Add($"{req.Method} {req.RequestUri!.AbsolutePath} {req.Content?.Headers.ContentType?.MediaType} {body}".TrimEnd());
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":"web","namespace":"apps","resourceVersion":"9"}}""", Encoding.UTF8, "application/json"),
            };
        }), Base);
        var ct = TestContext.Current.CancellationToken;
        var certKind = new ResourceKind("Certificate", "certificates", "cert-manager.io", "v1", true, ResourceCategory.CustomResources);
        var cert = Obj("""{"apiVersion":"cert-manager.io/v1","kind":"Certificate","metadata":{"name":"web","namespace":"apps"}}""");
        await ProductActions.RunAsync(client, certKind, cert, ProductActionId.RenewCertificate, Now, ct);

        var ksKind = new ResourceKind("Kustomization", "kustomizations", "kustomize.toolkit.fluxcd.io", "v1", true, ResourceCategory.CustomResources);
        var ks = Obj("""{"apiVersion":"kustomize.toolkit.fluxcd.io/v1","kind":"Kustomization","metadata":{"name":"apps","namespace":"flux-system"}}""");
        await ProductActions.RunAsync(client, ksKind, ks, ProductActionId.FluxSuspend, Now, ct);
        await ProductActions.RunAsync(client, ksKind, ks, ProductActionId.FluxResume, Now, ct);

        var volKind = new ResourceKind("Volume", "volumes", "longhorn.io", "v1beta2", true, ResourceCategory.CustomResources);
        var vol = Obj("""{"apiVersion":"longhorn.io/v1beta2","kind":"Volume","metadata":{"name":"pvc-1","namespace":"longhorn-system"}}""");
        await ProductActions.RunAsync(client, volKind, vol, ProductActionId.LonghornSnapshot, Now, ct);

        var chartKind = new ResourceKind("HelmChart", "helmcharts", "helm.cattle.io", "v1", true, ResourceCategory.CustomResources);
        var chart = Obj("""{"apiVersion":"helm.cattle.io/v1","kind":"HelmChart","metadata":{"name":"traefik","namespace":"kube-system"},"status":{"jobName":"helm-install-traefik"}}""");
        await ProductActions.RunAsync(client, chartKind, chart, ProductActionId.HelmChartRerun, Now, ct);

        Assert.Equal("GET /apis/cert-manager.io/v1/namespaces/apps/certificates/web", requests[0]);
        Assert.StartsWith("PUT /apis/cert-manager.io/v1/namespaces/apps/certificates/web/status application/json ", requests[1], StringComparison.Ordinal);
        Assert.Contains("\"resourceVersion\":\"9\"", requests[1], StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"ManuallyTriggered\"", requests[1], StringComparison.Ordinal);
        Assert.Equal("""PATCH /apis/kustomize.toolkit.fluxcd.io/v1/namespaces/flux-system/kustomizations/apps application/merge-patch+json {"spec":{"suspend":true}}""", requests[2]);
        Assert.Equal("""PATCH /apis/kustomize.toolkit.fluxcd.io/v1/namespaces/flux-system/kustomizations/apps application/merge-patch+json {"metadata":{"annotations":{"reconcile.fluxcd.io/requestedAt":"2026-12-01T12:00:00.0000000Z"}},"spec":{"suspend":false}}""", requests[3]);
        Assert.StartsWith("POST /apis/longhorn.io/v1beta2/namespaces/longhorn-system/snapshots application/json {", requests[4], StringComparison.Ordinal);
        Assert.Contains("\"createSnapshot\":true", requests[4], StringComparison.Ordinal);
        Assert.StartsWith("DELETE /apis/batch/v1/namespaces/kube-system/jobs/helm-install-traefik", requests[5], StringComparison.Ordinal);
        Assert.Equal(6, requests.Count);
    }

    private sealed class FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) => Task.FromResult(respond(request));
    }
}

internal static class TemplateExtensions
{
    /// <summary>Replaces @placeholders (longest first, so @name never clobbers @namespace-style tokens).</summary>
    public static string Fill(this string template, params (string Token, string Value)[] values)
    {
        foreach (var (token, value) in values.OrderByDescending(v => v.Token.Length)) template = template.Replace(token, value, StringComparison.Ordinal);
        return template;
    }
}
