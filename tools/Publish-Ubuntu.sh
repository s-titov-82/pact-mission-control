#!/usr/bin/env bash
# Run from a checkout on Ubuntu x86-64. Keep the Windows release tree independent.
set -euo pipefail
export DOTNET_NOLOGO=1
cd "$(dirname "$0")/.."
[[ $(uname -sm) == 'Linux x86_64' ]]
version=$(dotnet msbuild src/Pact.App.Avalonia/Pact.App.Avalonia.csproj -getProperty:VersionPrefix -nologo)
[[ $version =~ ^[0-9]+\.[0-9]+\.[0-9]+$ ]] || { echo "Invalid VersionPrefix: $version" >&2; exit 1; }
if [[ -n ${1:-} && $1 != "v$version" ]]; then
    echo "Expected v$version, got $1" >&2
    exit 1
fi

build=(--no-restore -m:2 -nr:false -v q -p:BuildInParallel=false)
test_project() {
    local project="tests/Pact.$1.Tests"
    dotnet restore "$project" --locked-mode --disable-parallel
    dotnet build "$project" "${build[@]}"
    dotnet test "$project" --no-build --no-restore -m:1 -nr:false --filter "$2" -- NUnit.NumberOfTestWorkers=2
}
test_project Infrastructure 'FullyQualifiedName~LinuxPtyTerminalBackendTests|FullyQualifiedName~Live_codex|FullyQualifiedName~SettingsFileStoreTests'
test_project Presentation 'FullyQualifiedName~TerminalCommandResolverTests|FullyQualifiedName~AgentResumeCommandExtractorTests'

name="pact-mission-control-$version-ubuntu-x64"
out="$PWD/artifacts/ubuntu/$version"
mkdir -p "$out"
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT
payload="$work/$name"
dotnet restore src/Pact.App.Avalonia --locked-mode --disable-parallel
dotnet publish src/Pact.App.Avalonia -c Release -r linux-x64 --self-contained false \
    "${build[@]}" -p:DebugType=None -p:DebugSymbols=false -o "$payload"
grep -q '[^[:space:]]' docs/ubuntu-release-notes.md
{
    echo "## Ubuntu x64 preview $version"
    echo
    cat docs/ubuntu-release-notes.md
    echo
    echo "Install with \`sudo apt install ./$name.deb\` or unpack \`$name.tar.gz\` and run \`./$name/Pact.App.Avalonia\`."
} > "$out/$name.md"
install -m 644 "$out/$name.md" "$payload/RELEASE-NOTES.md"
install -m 644 docs/ubuntu-preview.md "$payload/README.md"
install -m 644 src/Pact.App.Avalonia/Assets/AppIcon.png "$payload/Pact.png"
tar --owner=0 --group=0 -C "$work" -czf "$out/$name.tar.gz" "$name"

deb="$work/deb"
install -d "$deb/DEBIAN" "$deb/opt" "$deb/usr/bin" "$deb/usr/share/applications"
mv "$payload" "$deb/opt/pact-mission-control"
ln -s /opt/pact-mission-control/Pact.App.Avalonia "$deb/usr/bin/pact-mission-control"
cat > "$deb/DEBIAN/control" <<EOF
Package: pact-mission-control
Version: $version
Architecture: amd64
Maintainer: Sergei Titov <s-titov-82@users.noreply.github.com>
Section: devel
Priority: optional
Depends: dotnet-runtime-10.0, libgtk-3-0t64, libwebkit2gtk-4.1-0, libsqlite3-0, libx11-6, libfontconfig1, bash, util-linux
Recommends: wl-clipboard, xclip, xwayland
Description: Pact Mission Control desktop for terminal-based coding agents (Ubuntu preview)
EOF
cat > "$deb/usr/share/applications/Pact.App.Avalonia.desktop" <<'EOF'
[Desktop Entry]
Type=Application
Name=Pact Mission Control
Exec=/opt/pact-mission-control/Pact.App.Avalonia
Icon=/opt/pact-mission-control/Pact.png
Terminal=false
Categories=Development;
StartupWMClass=Pact.App.Avalonia
EOF
desktop-file-validate "$deb/usr/share/applications/Pact.App.Avalonia.desktop"
dpkg-deb --root-owner-group -Zxz -z3 --build "$deb" "$out/$name.deb"

# Check the actual extracted packages, including the executable bit and web assets.
mkdir "$work/archive"
tar -xzf "$out/$name.tar.gz" -C "$work/archive"
dpkg-deb -x "$out/$name.deb" "$work/installed"
app="$work/installed/opt/pact-mission-control"
diff -qr "$app" "$work/archive/$name"
for dir in "$app" "$work/archive/$name"; do
    test -x "$dir/Pact.App.Avalonia"
    for file in Pact.App.Avalonia.dll libSkiaSharp.so Web/terminal.html Web/vendor/xterm/xterm.js LICENSE THIRD-PARTY-NOTICES.md RELEASE-NOTES.md; do
        test -s "$dir/$file"
    done
    if find "$dir" -type f \( -iname '*.exe' -o -iname '*.pdb' \) -print -quit | grep -q .; then
        echo 'Unexpected Windows executable or debug symbols' >&2
        exit 1
    fi
done
cd "$out"
sha256sum --binary "$name.deb" "$name.tar.gz" "$name.md" > SHA256SUMS-ubuntu.txt
sha256sum --check SHA256SUMS-ubuntu.txt
if [[ -n ${GITHUB_OUTPUT:-} ]]; then
    echo "version=$version" >> "$GITHUB_OUTPUT"
    echo "commit=$(git rev-parse HEAD)" >> "$GITHUB_OUTPUT"
fi
