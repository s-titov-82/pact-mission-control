The Ubuntu preview now shows an hourglass while Antigravity waits for
background commands or subagents. Codex reviewers also recognize the
folder trust prompt with the extra quit shortcut seen on Ubuntu.

Tested on Ubuntu 26.04 x64 with GNOME and XWayland. The portable archive needs
the .NET 10 runtime, GTK 3, WebKitGTK 4.1, SQLite and util-linux. Install
`wl-clipboard` for image paste in Antigravity on Wayland. Claude sign-in
and multiple simultaneous browser profiles remain untested. Update manually.

Download `SHA256SUMS-ubuntu.txt` alongside your chosen package and run
`sha256sum --check --ignore-missing SHA256SUMS-ubuntu.txt`. Check that the
package you downloaded reports `OK`.
