Run Bash, Codex and Antigravity sessions in Pact on Ubuntu. This preview adds
Linux PTYs, desktop notifications, conversation transfer between Codex and
Antigravity, and WebKitGTK tabs with persistent cookies and page monitoring.

Tested on Ubuntu 26.04 x64 with GNOME and XWayland. The portable archive needs
the .NET 10 runtime, GTK 3, WebKitGTK 4.1, SQLite and util-linux. Install
`wl-clipboard` for image paste in Antigravity on Wayland. Claude sign-in
and multiple simultaneous browser profiles remain untested. Update manually.

Download `SHA256SUMS-ubuntu.txt` alongside your chosen package and run
`sha256sum --check --ignore-missing SHA256SUMS-ubuntu.txt`. Check that the
package you downloaded reports `OK`.
