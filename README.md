# TVHeadend Enhanced for Jellyfin

TVHeadend Enhanced is an independent fork of the [Jellyfin TVHeadend plugin](https://github.com/jellyfin/jellyfin-plugin-tvheadend), distributed under the [MIT license](LICENSE).
It adds cached channel artwork, programme icon fallback, faster guide processing and optional playback optimizations.

## Install and update from Jellyfin

1. In Dashboard → Plugins → Repositories, add **TVHeadend Enhanced** with this repository URL.

   ```text
   https://github.com/nuggex/jellyfin-plugin-tvheadend-enhanced/releases/latest/download/manifest.json
   ```

2. Save, open the plugin catalog, select **TVHeadend Enhanced**, and install the latest compatible version.
3. Restart Jellyfin, check the plugin settings and refresh the guide. Leave automatic updates enabled for this plugin to receive future compatible releases.

If you already installed the original TVHeadend plugin or copied a DLL manually, stop Jellyfin first. Back up `TVHeadEnd.xml`, move the old plugin directory outside the plugins folder, and start Jellyfin before installing from the catalog. Both plugins share the same assembly and configuration names.

## Manual build and install

Use the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0). This build references Jellyfin.Controller 12.4.0.

```sh
dotnet publish TVHeadEnd/TVHeadEnd.csproj --configuration Release --output bin
```

1. Stop Jellyfin. If upgrading from the upstream plugin, back up its configuration and move its plugin directory **outside** the plugins folder.
2. Create `plugins/TVHeadEnd` under the Jellyfin data directory and copy only `bin/TVHeadEnd.dll` into it.
3. Restart Jellyfin and open Dashboard → Plugins → TVHeadend Enhanced. Verify the connection settings, refresh the guide and refresh the recording folders.

The fork has its own plugin ID (`10deb033-e126-48af-887a-8ca69dc8ef98`) and reuses `TVHeadEnd.xml`.

## Playback and credentials

Live channels, multi-audio probes and recordings use [TVHeadend playback tickets](https://docs.tvheadend.org/documentation/development/htsp/client-to-server-rpc-methods).
Recording entries store the TVHeadend ID. The plugin obtains a ticket when Jellyfin requests a playback source.
Treat playback URLs as sensitive while their tickets remain valid. TVHeadend HTTP traffic is unencrypted, so use a trusted network or VPN.
Keep the plugin configuration, Jellyfin database, caches, logs and backups private.

Earlier builds could store TVHeadend usernames and passwords in recording URLs.
Refresh every previously browsed recording folder to replace old media sources, including folders hidden since the upgrade.
Rotate the previous TVHeadend password and update the plugin settings. Old caches, logs and backups can retain earlier URLs after a refresh.

## Development

The build enforces the shared Jellyfin analyzer set (StyleCop, .NET code analysis, SerilogAnalyzer and MultithreadingAnalyzer) with `TreatWarningsAsErrors`, so warnings fail the build.
Run these checks before pushing.

```sh
dotnet format TVHeadEnd.slnx --verify-no-changes
dotnet build TVHeadEnd.slnx -c Release
dotnet run --project tests -c Release
node tests/settings.mjs
```

`dotnet format TVHeadEnd.slnx` (without the flag) applies the fixes it can automatically.

To benchmark guide decoding and conversion separately from network and database
time, run `dotnet run --project tests -c Release -- --benchmark`.
It reports five measured runs after warmup using 91 synthetic channel responses
of 164 events each. Allocations cover the current thread only.

## Publishing updates

Set a higher four-part version in `Directory.Build.props` and `build.yaml`. Update the changelog and keep `targetAbi` aligned with Jellyfin.Controller. After the changes pass CI on `main`, push a matching tag such as `v1.0.0.1`.

GitHub Actions runs the checks again, packages the DLL and license, and publishes the ZIP and `manifest.json` in one GitHub Release. Each manifest includes previous releases so older servers can still find compatible builds. Keep older release assets available. Publish every stable release through this workflow so the repository URL continues to work.

For a local preview, build in Release mode and run `python3 scripts/package.py` with PyYAML installed. The generated files are in `dist/`. Only the manifest distributed with the release has the checksum for the published ZIP.

## Channel artwork

The plugin caches TVHeadend channel icons in Jellyfin's cache directory.
It checks for updates after 24 hours or when the icon URL changes.
Jellyfin handles external HTTP and HTTPS icons.

If programmes show logos but existing channels have blank images, update to
1.0.0.1 or later, restart Jellyfin and run **Refresh Guide** under Scheduled
Tasks. This replaces stale channel image references with the cached paths.

Programmes without artwork reuse their channel's cached local icon. A guide
refresh associates the same file with each listing without copying the image
or requesting a remote logo per programme.

## Fast channel switching

In Dashboard → Plugins → TVHeadend Enhanced, enable **Fast channel switching** and save.
New live TV sessions use a 500 ms analysis window instead of 2 seconds.
Jellyfin can remux compatible streams when forced deinterlacing is off.
The optional multi-track probe retries with standard analysis on failure or
an empty track list. If playback fails or a track is missing, uncheck the
setting and reopen the channel. The setting defaults to off.

**Allow H.264 video stream copy** is a separate experimental option, off by
default. With multi-audio detection off, the first tune uses a separate TVHeadend ticket to
probe the stream. Jellyfin caches the detected format for 30 minutes. When
compatible, Jellyfin can copy H.264 video while converting audio. Clients
that need deinterlacing or subtitle burn-in may still transcode. Disable
this option if a channel changes format or playback becomes unreliable.
