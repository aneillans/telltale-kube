<p align="center">
  <img src="assets/brand/telltale-kube-1024.png" width="112" alt="Telltale Kube logo" />
</p>

<h1 align="center">Telltale Kube</h1>

Telltale Kube is a Kubernetes client in the style of Lens / Freelens for Windows, macOS, Linux, Android, iPhone and
iPad. Built using a single .NET 11 codebase on Avalonia, currently compiles to a ~40 MB native app. 

Why did I build this? Because I wanted to keep an eye on my clusters while on the move, and everything currently out
there seemed to have either buried in-app purchases, odd telemetry or was just ... shady as heck. So I built this. And 
figure that there might be other people out there like me who would find something simple, fast, and portable useful.

| Desktop | Phone |
|---|---|
| ![Pod detail](docs/screenshots/04-pod-detail.png) | ![Pod list](docs/screenshots/06-phone-list.png) |

More screenshots can be found here if you are interested: [docs/SCREENSHOTS.md](docs/SCREENSHOTS.md).

## Install

<p align="center">
  <a href="https://github.com/aneillans/telltale-kube/releases/latest"><strong>⬇ Download the latest release</strong></a>
  <br />
  <a href="https://github.com/aneillans/telltale-kube/releases/latest"><img src="https://img.shields.io/github/v/release/aneillans/telltale-kube?label=latest" alt="Latest release" /></a>
</p>

Grab the file for your platform from the [releases page](https://github.com/aneillans/telltale-kube/releases/latest):

| Platform | File |
|---|---|
| Windows (x64 / ARM64) | `TelltaleKube-<version>-win-<arch>-Setup.exe`, or `-Portable.zip` if you don't want an installer |
| macOS (Apple Silicon / Intel) | `TelltaleKube-<version>-osx-<arch>-Setup.pkg`, or `-Portable.zip` |
| Linux (x64 / ARM64) | `TelltaleKube-<version>-linux-<arch>.AppImage`, or `.tar.gz` |
| Android | `TelltaleKube-<version>-android.apk` |
| iPhone / iPad | Not available yet as a download until I get the money to sort dev account again.|

Installed desktop builds check GitHub releases for updates and can apply them in place. You can turn this off in
Settings.

The Windows and macOS builds aren't code signed yet, so expect a SmartScreen
warning on Windows ("More info" > "Run anyway") and a Gatekeeper block on macOS (right-click the app > Open, or allow
it under System Settings > Privacy & Security). On Android you will need to allow installs from unknown sources if you are side loading - or drop me a message and I will invite you to the closed test track (I need to get enough testors onboarded before I can go public with the app 😢).

## Features

### Clusters and resources
- Import kubeconfigs from a file or the clipboard and pick which contexts to keep. On desktop, `~/.kube/config` and
  `$KUBECONFIG` are also read live. You can also import from your Google Drive etc!
- No cluster to hand? Try the read-only demo cluster from the empty home screen. It runs on built-in sample data and
  makes no network calls.
- Live list + watch views for every built-in kind (workloads, networking, config, storage, RBAC) and for CRDs.
- Custom resources are discovered automatically and grouped by product in the sidebar (Longhorn, Flux,
  cert-manager, Gateway API and so on).
- Known products get a Dashboard entry under their sidebar group: cert-manager, Flux, Helm, Longhorn, Gateway API,
  MetalLB, Tailscale and Contour. Each shows health tiles, what needs attention, and the product's own view of its
  objects (certificate expiry, pool usage, proxy readiness and so on). Rows open the usual detail pane.
- Product actions, on dashboard rows and in the detail pane: Renew a cert-manager Certificate (as `cmctl renew` does),
  Reconcile / Suspend / Resume Flux objects plus Force upgrade for HelmReleases, Snapshot a Longhorn volume, and
  Re-run a k3s HelmChart install job. They confirm first and are hidden on read-only clusters.
- The Helm dashboard lists releases from Helm's own storage secrets. It shows chart, version, revision and status,
  never values.
- Resource details show health, conditions, containers, labels, annotations, owner chain, events and YAML.
- Objects stuck terminating get a Force delete action: no grace period, and optionally remove the finalizers
  holding them (namespaces use the finalize subresource).
- 
### Lists
- Click a header to sort. Numbers, ages, quantities (`10Gi`), percentages and ready ratios (`2/3`) sort as values.
- Filter with per-column boxes, a health filter, or the query language in the search box:
  `web status:Running restarts:>3 age:<1h label:app=api name:web-* namespace:!kube-system`.
  If you have ever used something like datadog, this will be second nature.

### Stats without Prometheus - thank you kube-metrics!
- The overview shows cluster CPU and memory (usage, requests and limits against allocatable), pod slots, node disk,
  pressure and cordon flags, sparklines, and the top pods by CPU and memory relative to their requests and limits.

### Pods, logs and workloads
- Each pod row has a container strip (● main, ■ sidecar, ○ init, □ debug) coloured by health. READY and RESTARTS
  count native sidecars, just as kubectl does.
- The pod detail has a card per container with role, image, state, restarts and last exit reason.
- Logs for one container or all containers merged, with follow, timestamps, filtering and previous-instance logs.
- "Controlled by" shows the full owner chain, each step clickable, with a back button in the detail pane.

## Security

I have given thought to security too when this was built.

| Concern | Measure |
|---|---|
| Credentials at rest | Device secure storage used |
| TLS | TLS 1.2+ only. The cluster CA is pinned and system roots are not consulted. `insecure-skip-tls-verify` is refused unless allowed per cluster |
| Malicious kubeconfigs | Exec credential plugins need approval of the exact command line (fingerprinted), never run through a shell, and are disabled on mobile |
| Accidental changes | Per-cluster read-only mode enforced in the HTTP pipeline. Cluster-scoped deletes and every force delete need the name typed back. Force delete only appears on objects already terminating. Scale to zero needs confirmation |
| Secrets in the UI | Masked until revealed. Reveal needs biometrics on mobile. Copied secrets clear from the clipboard after 45 s |
| Lost device | Auto-lock with biometrics or passcode, privacy screen in the app switcher, Android `FLAG_SECURE`, vault excluded from backups |
| Privacy | No telemetry or accounts. The only network calls are to your clusters and the desktop update check (on by default, can be turned off in Settings) |


## Build

```sh
dotnet test --project tests/TelltaleKube.Core.Tests
dotnet test --project tests/TelltaleKube.App.Tests                 # headless UI tests against a fake API server
dotnet run  --project src/TelltaleKube.Desktop
dotnet publish src/TelltaleKube.Desktop -c Release -r linux-x64    # NativeAOT binary
```

The SDK version is pinned in `global.json`.

## Distribution

I am hoping to (eventually) get this up onto WinGet, Flathub, Android store and the iOS app store - however, some of these
(WinGet) are dependant on me sorting a CodeSigning cert out (which is expensive, and right now not something I can afford to do).

## License

Apache-2.0. See [LICENSE](LICENSE).
