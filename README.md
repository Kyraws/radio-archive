# Radio Archive

Radio Archive is a read-only website for recordings from Softikus Worx Internet Radio Recorder. It runs on Windows alongside the recorder and serves original MP3 and AAC files from one configured local folder, including its ordinary subfolders.

The archive automatically finds new recordings and refreshes the library. It waits for the file to settle and checks for Windows writers before offering it for local review. Use the review commands to approve files whose recorder completion cannot be verified automatically. This recorder currently needs approval for every recording version.

## Install on Windows

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on the build machine. Run the following in PowerShell from the repository. The example builds a self-contained executable for Windows x64. Use `win-arm64` for ARM64.

   ```powershell
   dotnet publish src/RadioArchive -c Release -r win-x64 --self-contained -o publish
   Copy-Item config.example.json config.json
   ```

2. Set `recordingDirectory` in `config.json` to an approved local NTFS folder. For the existing recorder, check `Music\_Recordings` in your Windows profile. Use a folder whose contents you have permission to share. Keep `config.json` and the generated `state` directory outside the recording folder.
3. Give the run account read access to that folder, read and execute access to the application, and write access to the configuration folder for its private state. A standard Windows account is sufficient. Keep the executable, configuration, and state in locations that regular listeners cannot modify.
4. Start the server and open http://127.0.0.1:8787 on the Windows host. Adjust the URL if you change the port.

   ```powershell
   .\publish\RadioArchive.exe serve .\config.json
   ```

## Review recordings

In a second PowerShell window, use the commands below. Each review line shows the approval status, a version token, the recording date, and the relative filename. The token must come from the version you reviewed. Approve only after confirming the recorder finished and you can share the audio.

```powershell
.\publish\RadioArchive.exe review .\config.json
.\publish\RadioArchive.exe approve .\config.json VERSION_FROM_REVIEW
.\publish\RadioArchive.exe revoke .\config.json VERSION_FROM_REVIEW
```

Approved recordings appear on the next scan. Revoking an approval blocks subsequent audio requests immediately. Changed or renamed files may need fresh approval. Files that are open for writing, too recent, empty, unsupported, or without readable audio properties stay out of the review list. Shortened recordings can be approved when the playable audio has finished writing. The archive never writes to the recordings. While serving a recording, it allows deletion or a rename but blocks new writers to that file until the request ends. A new request after removal receives a 404.

The `state` directory contains the private review list, approval tokens, and logs. Back up the approvals if you want to keep them across app updates. Copying recordings to a different drive can change their file identities and require new approval.

## Configuration

| Setting | Default | Behavior |
|---|---:|---|
| `recordingDirectory` | Required | Absolute path to a local recording folder. Junctions, symlinks, and multiply linked audio are excluded. |
| `port` | 8787 | Loopback HTTP port. Change it if another application uses it. |
| `scanSeconds` | 30 | Interval between reconciliations. A recording needs at least two matching observations before review. |
| `quietMinutes` | 15 | Minimum inactivity before review. If the scanner observes a change, the timer starts again. |
| `maxStreams` | 16 | Maximum active stream and download requests. Additional requests receive HTTP 429. |
| `publicHostname` | `null` | Optional external DNS name allowed in the Host header when using an HTTPS proxy. |
| `shows` | `[]` | Rules assigning a show to a station and start time. The first matching rule wins. |

For example, the following map starts from the actual capture time in the filename. Include any recorder preroll in the time range. Use English weekday names and 24-hour times. When the end is earlier than the start, the time window crosses midnight.

```json
{
  "station": "Pressing 90.1",
  "day": "Tuesday",
  "start": "20:55",
  "end": "00:20",
  "show": "Evening Show"
}
```

The server uses the date suffix from recorder filenames and the server's local time zone. Unrecognized names use the file's modification time. A folder layout ending in `Station\Show\recording.mp3` supplies grouping when names or rules lack it. The audio tag title is preferred when present. Durations from MP3 and ADTS AAC headers may be estimates.

Seek and progress tracking use the browser's audio decoder. Playback positions are saved in that browser for each recording version. Raw ADTS AAC may require the download option on some browser and operating system combinations. On platforms that reserve volume control for the device, use the system volume.

## Start at Windows sign-in

Run this from the repository once, using the account that should run the archive. Stop the foreground instance before starting the scheduled task. Use a stable installation path so the executable and configuration are still there after you sign out.

```powershell
$app = (Resolve-Path .\publish\RadioArchive.exe).Path
$config = (Resolve-Path .\config.json).Path
$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$action = New-ScheduledTaskAction -Execute $app -Argument ('serve "' + $config + '"')
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $account
$principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Limited
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -StartWhenAvailable `
  -RestartCount 20 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew `
  -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName 'Radio Archive' -Action $action -Trigger $trigger -Principal $principal -Settings $settings
Start-ScheduledTask -TaskName 'Radio Archive'
```

Task Scheduler restarts the process after errors. See `state\archive.log` and `state\archive.log.previous` for application logs, roughly 1 MiB each. A missing recording drive shows as unavailable and is retried automatically. The site is unreachable during sleep, hibernation, shutdown, or a home connection outage. The task starts again at the next sign-in. For maintenance, stop the task, replace the published executable files, and start the task again. Rebuild and republish self-contained deployments when .NET releases security updates.

## Publish to GitHub Pages

The Windows app scans and approves recordings locally. Its `export` command packages the static site, a versioned `catalog.json`, and approved MP3 copies for GitHub Pages. Listeners can play and seek while the Windows PC is off.

The export uses the newest approved MP3s up to **800 MB of audio**. It ships the source MP3 bytes. A file larger than the budget is skipped, and the archive stops at the next recording that would exceed the remaining space. AAC originals are still playable locally where the browser supports them. GitHub Pages on GitHub Free requires a public repository and has a **1 GB published site limit** and a **100 GB/month soft bandwidth limit**. [GitHub Pages limits](https://docs.github.com/en/pages/getting-started-with-github-pages/github-pages-limits)

Set the repository's Pages source to **GitHub Actions**. Create a staging release once with `gh release create pages-upload --title "Pages uploads" --notes "Temporary archive snapshots." --prerelease`. Then from the repository, using an authenticated GitHub CLI:

```powershell
$snapshot = "pages-$(Get-Date -Format yyyyMMddHHmmssfff).zip"
.\publish\RadioArchive.exe export .\config.json $snapshot
if ($LASTEXITCODE -ne 0) { throw 'Export failed.' }
gh release upload pages-upload $snapshot
if ($LASTEXITCODE -ne 0) { throw 'Upload failed.' }
gh workflow run pages.yml -f "snapshot=$snapshot"
```

Check the **Publish archive** workflow run in Actions. After it succeeds, remove the staging asset with `gh release delete-asset pages-upload $snapshot --yes`. The deployed site keeps serving its own copies. A run with a blank snapshot publishes an empty catalog.

Only approve audio you can share publicly. The staging ZIP and deployed audio are publicly downloadable. A local revocation takes effect on Pages after you deploy a fresh snapshot and remove any staging ZIPs containing the recording. Previously downloaded copies can remain with listeners.

## Direct remote access

The archive listens on loopback. Review the [deployment options](DESIGN.md#remote-access) before enabling any public route. For regular public traffic, use an HTTPS reverse proxy with dynamic DNS and confirmed inbound connectivity. With Caddy, a site block for a verified hostname is sufficient to proxy the origin once DNS and the router are configured. Set `publicHostname` to the real hostname and restart the app.

```caddyfile
radio.example.net {
    reverse_proxy 127.0.0.1:8787
}
```

Allow only required Caddy ports from the internet. This public access model has no listener login. Anyone with the URL can play and download the versions you publish. Keep the GitHub repo private if the source should be private. Recordings, local configuration, and approval state belong on the Windows host. See [Caddy HTTPS requirements](https://caddyserver.com/docs/automatic-https).

## Tests

On Windows, with Node.js and the .NET 10 SDK available:

```powershell
dotnet build src/RadioArchive
npm ci
npx playwright install chromium
npm test
```

The tests use temporary directories and generated MP3 and ADTS AAC fixtures. They exercise Windows file sharing, HTTP ranges, and real playback in desktop and mobile Chromium configurations. No personal recordings are included.
