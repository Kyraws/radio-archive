# Radio archive design

## Recorder observations

The installed Internet Radio Recorder is Softikus Worx version 1.16.42.0. Observed recordings are in the Windows user's `Music\_Recordings` folder, flat in the sample. Filenames include `##.Pressing 90.1_2026-12-01_205955.mp3` and `##.Tsoumbox_2026-12-02_114955.aac`. The latter contains ADTS AAC. The date and time correspond to the start, which can precede the nominal show time. [Microsoft Store listing](https://apps.microsoft.com/detail/9MW0KLKH0QTG)

The recorder wrote directly to the final audio name. The observed AAC grew past 140 MB while Windows denied a read opened without write sharing. The accompanying `.icy` file was present from the start and kept its start timestamp. Two older MP3s allowed reads without write sharing. No completion event, completion marker, or reliable completion history was found. The active recording continued beyond the persisted schedule time, which had been edited after it started. [Windows file sharing semantics](https://learn.microsoft.com/en-us/windows/desktop/FileIO/creating-and-opening-files)

## Proposed local design

- Run one native ASP.NET Core 10 process on Windows. Serve the browser interface and API from the same origin. Use Windows Task Scheduler at sign-in under a limited account with read access to the recording directory, with restart on failure and bounded logs. Docker Desktop would add a VM and host filesystem bridge to a workload that depends on Windows sharing semantics. A Windows service is an option if access before sign-in becomes necessary. [Docker Desktop bind mounts](https://docs.docker.com/engine/storage/bind-mounts/) · [.NET support lifecycle](https://learn.microsoft.com/en-us/lifecycle/products/microsoft-net-and-net-core)
- Reconcile the approved root periodically, including nested directories. Keep an in-memory catalog with a disposable metadata cache if cold-start measurements justify it. Reuse tag and duration results for unchanged files. Use file identity to track renames and aliases and never hash every audio file. Skip reparse points, validate resolved file handles, and hide unavailable entries until they can be revalidated.
- Treat a nonempty audio file as a candidate. Require multiple unchanged observations, an idle time measured with both size and timestamps, and a successful Windows read-open that excludes writers before offering it for local review. The owner approves individual versions because no authoritative completion signal was found. Recheck the version and writer lock at playback. Playable shortened recordings are eligible once the owner confirms completion. Use the date in the filename and local timezone for the recording's start date even when a show continues past midnight.
- Read audio tags where useful and use the observed suffix pattern for date and station. Use an explicit show mapping when the name contains only the station, and preserve the original Unicode title and download filename. Serve MP3 directly. Offer original AAC and test ADTS playback separately because support depends on the browser and OS. [Web audio codec guide](https://developer.mozilla.org/en-US/docs/Web/Media/Guides/Formats/Audio_codecs)
- Use opaque recording IDs and stream from validated file handles. Use ASP.NET Core's range responses for seek and resume, including `206`, `416`, and conditional ranges. Cap concurrent streams and keep the origin on loopback. [ASP.NET Core file range handling](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/minimal-apis/responses?view=aspnetcore-10.0)

## Remote access

The selected audience is anyone with the URL. The GitHub source repository and Windows folder can stay private. The public origin will serve approved recording versions from explicitly approved folders to ordinary browsers over HTTPS. Every listener can save audio that is available for playback.

| Option | Fit |
|---|---|
| Caddy with dynamic DNS | Preferred for regular public streaming if the router and ISP allow inbound access. Listeners use a browser. Caddy manages certificate renewal and proxies to the loopback origin. The operator must maintain DNS updates, router and firewall rules, and OS and proxy updates. Confirm ISP terms for public hosting. [Automatic HTTPS](https://caddyserver.com/docs/automatic-https) |
| Tailscale Funnel | Browser-only HTTPS with no router forwards. Funnel uses a Tailscale hostname and enforces a bandwidth limit that cannot be configured. Consider it for a small audience after measuring actual relay performance and reviewing the terms for the intended use. [Funnel limitations](https://tailscale.com/docs/features/tailscale-funnel) · [Tailscale terms](https://tailscale.com/legal/terms) |
| Tailscale Serve | Private HTTPS for invited users with Tailscale, including users who accept a device share. A direct connection is preferable for audio throughput. Useful for testing before public launch. [Serve](https://tailscale.com/docs/features/tailscale-serve) · [Connection types](https://tailscale.com/docs/reference/connection-types) |
| Cloudflare public Tunnel | Avoid for this archive under the free plan because Cloudflare restricts public tunnel routes serving large files. [Tunnel FAQ](https://developers.cloudflare.com/cloudflare-one/faq/cloudflare-tunnels-faq/) |

The LAN gateway refused unauthenticated management requests and did not answer UPnP gateway discovery. Windows exposes a private LAN IPv4 address and no global IPv6 address on the active interface. CGNAT and port-forwarding availability remain unverified. To establish the direct-hosting route, compare the router's WAN IPv4 address with the public IPv4 address and check inbound access from outside the home network after launch approval. An address in the RFC 6598 shared range is evidence of carrier NAT. A one-shot 12 MB test achieved roughly 123 Mbps to Cloudflare. Sustained upload and the speed of any public relay still need testing. For scale, ten 128 kbps streams use about 1.28 Mbps of audio before overhead and bursts. [RFC 6598](https://www.rfc-editor.org/info/rfc6598/) · [Cloudflare upload test](https://github.com/cloudflare/speedtest)

## Hosted archive

GitHub Pages is the public archive. The Windows app exports an approved snapshot with the site, a versioned catalog, and the MP3 files. GitHub Actions downloads the snapshot from a temporary release asset and deploys it to Pages. The browser reads the catalog, filters it locally, and plays versioned audio URLs on the same origin. The public site can run independently of the Windows app.

The export keeps the newest approved MP3s within an 800 MB audio budget. Each deployment replaces the previous public snapshot. The local recording directory remains the archive of originals. Future audio editing can supply approved publishable MP3s using the same catalog and playback URLs. See [publishing instructions](README.md#publish-to-github-pages) and [GitHub Pages limits](https://docs.github.com/en/pages/getting-started-with-github-pages/github-pages-limits).

## Implementation plan

1. Implement catalog discovery and completion checks. Verify locks, renames, file changes, Unicode, disconnected drives, and link exclusion with local fixtures.
2. Add the range-enabled audio and download endpoints. Test real synthetic MP3 audio, including valid, conditional, and unsatisfiable ranges, plus files that change or disappear.
3. Build the responsive searchable library and persistent player. Test seeking, playback position and automatic refresh in desktop and mobile browser configurations.
4. Document installation, restart behavior, configuration, updates, and remote access. Add Windows CI. Keep development and local acceptance on loopback. Public deployment requires a separate go-ahead for activation and verified sharing rights for its source folders.
