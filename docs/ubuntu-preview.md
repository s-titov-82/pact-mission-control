# Ubuntu desktop preview

The experimental Linux build runs the Avalonia desktop and xterm.js in
WebKitGTK. It starts terminal profiles in a Linux PTY using Bash and
`setsid --ctty`. Windows x64 remains the supported platform.

## Install a preview

On the GitHub release page choose the Ubuntu x64 package and download
`SHA256SUMS-ubuntu.txt` to the same directory. Replace `VERSION` with the
release number without the leading `v`. Check the package reports `OK`
before installing.

```sh
sha256sum --check --ignore-missing SHA256SUMS-ubuntu.txt
gh attestation verify pact-mission-control-VERSION-ubuntu-x64.deb --repo s-titov-82/pact-mission-control
sudo apt install ./pact-mission-control-VERSION-ubuntu-x64.deb
```

The optional provenance check requires GitHub CLI. The Debian package installs
the app under `/opt/pact-mission-control` and adds a desktop launcher.
Use `pact-mission-control` to start it from a shell. Apt needs access to a
repository providing `dotnet-runtime-10.0`. Install a newer package with the
same command. Remove it with `sudo apt remove pact-mission-control`.

For a portable installation, download the `.tar.gz` instead, verify that file
with the same checks, then run the following commands with the dependencies
listed below installed.

```sh
tar -xzf pact-mission-control-VERSION-ubuntu-x64.tar.gz
./pact-mission-control-VERSION-ubuntu-x64/Pact.App.Avalonia
```

Each package includes its own `RELEASE-NOTES.md`. The Windows updater, signing
status and SPDX manifest apply only to Windows downloads.

## Build on Ubuntu x86-64

Use the .NET 10 SDK, an X11 display (or XWayland), GTK 3, WebKitGTK 4.1,
SQLite 3, Bash and util-linux. Build the application project directly.
The full solution includes Windows-specific projects.

```sh
dotnet restore src/Pact.App.Avalonia --disable-parallel --locked-mode
dotnet publish src/Pact.App.Avalonia -c Release -r linux-x64 --self-contained false \
  --no-restore -o artifacts/ubuntu-preview -m:2 -nr:false -v q -p:BuildInParallel=false
artifacts/ubuntu-preview/Pact.App.Avalonia --data-root "$HOME/.local/share/pact-preview"
```

The published directory requires the .NET 10 runtime. Use a separate data
root for testing. Select **Bash terminal** under ROOT and run `tty` and
`stty size`. Resize the window and compare the new size with the viewport
in the details panel. Run `exit` to end the shell.

For GNOME dock matching, install the launcher in
`~/.local/share/applications/Pact.App.Avalonia.desktop` with
`StartupWMClass=Pact.App.Avalonia` and an absolute `Icon` path to
`src/Pact.App.Avalonia/Assets/AppIcon.png` or a persistent copy of it.
The desktop shortcut can use the same entry.

Linux uses a static Pact logo while loading. After the first document loads,
WebKitGTK keeps the current page visible across subsequent navigation starts,
including frame navigations without a matching top-level completion.

## Coverage

The initial smoke test used Ubuntu 26.04 x64 with Xvfb. It covered opening
a saved Bash tab, typing commands through the graphical terminal, changing
the viewport and exiting Bash. The Linux PTY integration test also exercises
the controlling terminal, environment and end of output.

Desktop testing on GNOME used XWayland. In an isolated Pact project,
Codex and Antigravity resumed saved conversations and transferred live
history in both directions. Each recipient recalled a distinct marker from
the original conversation. Live transfer uses the process tree and exclusive
writer locks in procfs. Use the same user session D-Bus as the desktop
so Antigravity can access the unlocked keyring.

Single-round reviews completed in both directions. In a follow-up run,
Antigravity read the two session-local skill files without a permission
prompt and the Codex reviewer ran with `--approve-for-me` without manual
approval. Antigravity can require a hint to find deferred MCP tools.

Enable desktop notifications in Appearance → Notifications. Pact uses
org.freedesktop.Notifications on the user session bus. The desktop controls
banner duration, sound hints and activation. Test notification uses the
current choices before saving. For Agy image paste on Wayland, install
`wl-clipboard` and launch Pact with `wl-paste` on PATH.

WebKitGTK stores browser data, cache, favicons and persistent cookies in
`WebView/Browser` under the selected data root. A site can still require
sign-in after restart if it uses session cookies or expires the login.
Local smoke testing covered a persistent cookie, a history API address
change and a CSS count monitor across a full application restart.

Windows IDE discovery and WebView2 profile cleanup are disabled on Linux.
Claude and isolation between simultaneous browser profiles remain untested.
Use a test account for browser sign-in checks.
