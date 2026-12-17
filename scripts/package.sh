#!/bin/sh
# Builds loom's packages. Runs INSIDE the gate's SDK container, from the repo mounted at /src, as gate.sh does:
#
#   docker run --rm -v "$PWD:/src:ro" -v "$PWD/out:/out" mcr.microsoft.com/dotnet/sdk:10.0.403 \
#       sh /src/scripts/package.sh <version> [all|linux|windows]
#
# Writes to /out (LOOM_OUT) loom-<version>-linux-x64.tar.gz, loom-<version>-win-x64.zip and SHA256SUMS. Each package is
# self-contained: the computer that runs it needs no .NET.
set -eu

VERSION=${1:?usage: package.sh <version> [all|linux|windows]}
PLATFORM=${2:-all}
SRC=${LOOM_SRC:-/src}
OUT=${LOOM_OUT:-/out}
# A folder of its own name, so that finding it in a binary means a path of this build was left there.
WORK=/loom-package-build
NUGET_PACKAGES=${NUGET_PACKAGES:-$HOME/.nuget/packages}
export NUGET_PACKAGES

fail() {
    echo "package.sh: $1" >&2
    exit 1
}

# Digits only, without leading zeros: an assembly version part ends at 65534.
printf '%s' "$VERSION" | tr '\n' ';' | grep -qxE '(0|[1-9][0-9]{0,3})(\.(0|[1-9][0-9]{0,3})){2}' || fail "the version must be X.Y.Z, not \"$VERSION\""
case "$PLATFORM" in all | linux | windows) ;; *) fail "the platform must be all, linux or windows, not \"$PLATFORM\"" ;; esac

rm -rf "$WORK"
mkdir -p "$WORK/repo" "$OUT"
(cd "$SRC" && tar --exclude=bin --exclude=obj --exclude=TestResults --exclude=StrykerOutput --exclude=./out --exclude=./.git --exclude=./.claude -cf - .) | (cd "$WORK/repo" && tar -xf -)
cd "$WORK/repo"

# publish <project> <runtime> <folder>: one executable with .NET inside, its native libraries beside it (inside, they
# would be unpacked to a temporary folder at each start), and no debug symbols.
publish() {
    echo "=== publish $1 for $2"
    dotnet publish "src/$1" -c Release -r "$2" --self-contained -o "$3" --nologo -v quiet \
        -p:Version="$VERSION" -p:IncludeSourceRevisionInInformationalVersion=false \
        -p:PublishSingleFile=true -p:DebugType=none -p:EnableWindowsTargeting=true \
        -p:StaticWebAssetsEnabled=false -p:IsTransformWebConfigDisabled=true
}

# licences <project> <folder> <runtime>: the licences of the .NET runtimes a project was published with, from their own
# packages; and a stop when a NuGet package it contains has no row in THIRD-PARTY-NOTICES.md.
licences() {
    deps=$(find "src/$1/bin/Release" -path "*/$3/*.deps.json" | head -n 1)
    [ -n "$deps" ] || fail "no deps.json for $1"
    mkdir -p "$2"
    grep -B1 '"type": "runtimepack"' "$deps" | sed -nE 's|.*"runtimepack\.([^/]+)/([^"]+)".*|\1 \2|p' > "$WORK/runtimes"
    [ -s "$WORK/runtimes" ] || fail "no .NET runtime in $deps"
    while read -r name version; do
        pack=$NUGET_PACKAGES/$(echo "$name" | tr '[:upper:]' '[:lower:]')/$version
        name=${name%.Runtime.*}
        find "$pack" -maxdepth 1 -iname 'license*' -exec cp {} "$2/$name-LICENSE.txt" \;
        find "$pack" -maxdepth 1 -iname 'third-party-notices*' -exec cp {} "$2/$name-THIRD-PARTY-NOTICES.txt" \;
        [ -s "$2/$name-LICENSE.txt" ] || fail "no licence found in $pack"
    done < "$WORK/runtimes"
    grep -B1 '"type": "package"' "$deps" | sed -nE 's|.*"([^"/]+)/[^"]+".*|\1|p' > "$WORK/packages"
    while read -r name; do
        grep -qF "| $name |" THIRD-PARTY-NOTICES.md || fail "$name is shipped but has no row in THIRD-PARTY-NOTICES.md"
    done < "$WORK/packages"
}

# check <folder>: the package holds exactly the files listed on standard input, and no path of this build.
check() {
    LC_ALL=C sort > "$WORK/expected"
    (cd "$1" && find . -type f | sed 's|^\./||' | LC_ALL=C sort) > "$WORK/actual"
    diff "$WORK/expected" "$WORK/actual" || fail "the files of $1 are not the expected ones (<: missing, >: unexpected)"
    if grep -rlaF "$WORK" "$1"; then
        fail "the files above hold a path of the build"
    fi
    find "$1" -type d -exec chmod 755 {} +
    find "$1" -type f -exec chmod 644 {} +
}

package_linux() {
    stage=$WORK/linux
    publish Loom.Host linux-x64 "$stage/loom"
    licences Loom.Host "$stage/loom/licenses" linux-x64
    cp LICENSE THIRD-PARTY-NOTICES.md scripts/loom.desktop scripts/loom.service "$stage/loom/"
    cp assets/icons/loom-icon-128.png "$stage/loom/loom.png"
    check "$stage" <<'FILES'
loom/LICENSE
loom/Loom.Host
loom/THIRD-PARTY-NOTICES.md
loom/appsettings.json
loom/libe_sqlite3.so
loom/licenses/Microsoft.AspNetCore.App-LICENSE.txt
loom/licenses/Microsoft.AspNetCore.App-THIRD-PARTY-NOTICES.txt
loom/licenses/Microsoft.NETCore.App-LICENSE.txt
loom/licenses/Microsoft.NETCore.App-THIRD-PARTY-NOTICES.txt
loom/loom.desktop
loom/loom.png
loom/loom.service
FILES
    chmod 755 "$stage/loom/Loom.Host"
    tar --owner=0 --group=0 --numeric-owner --sort=name -C "$stage" -czf "$OUT/loom-$VERSION-linux-x64.tar.gz" loom
}

package_windows() {
    stage=$WORK/windows
    publish Loom.Host win-x64 "$stage/loom"
    publish Loom.Shell.Windows win-x64 "$stage/loom-tray"
    licences Loom.Host "$stage/loom/licenses" win-x64
    licences Loom.Shell.Windows "$stage/loom-tray/licenses" win-x64
    cp LICENSE THIRD-PARTY-NOTICES.md "$stage/loom/"
    cp LICENSE THIRD-PARTY-NOTICES.md "$stage/loom-tray/"
    check "$stage" <<'FILES'
loom-tray/D3DCompiler_47_cor3.dll
loom-tray/LICENSE
loom-tray/PenImc_cor3.dll
loom-tray/PresentationNative_cor3.dll
loom-tray/THIRD-PARTY-NOTICES.md
loom-tray/licenses/Microsoft.NETCore.App-LICENSE.txt
loom-tray/licenses/Microsoft.NETCore.App-THIRD-PARTY-NOTICES.txt
loom-tray/licenses/Microsoft.WindowsDesktop.App-LICENSE.txt
loom-tray/loom-tray.exe
loom-tray/vcruntime140_cor3.dll
loom-tray/wpfgfx_cor3.dll
loom/LICENSE
loom/Loom.Host.exe
loom/THIRD-PARTY-NOTICES.md
loom/appsettings.json
loom/aspnetcorev2_inprocess.dll
loom/e_sqlite3.dll
loom/licenses/Microsoft.AspNetCore.App-LICENSE.txt
loom/licenses/Microsoft.AspNetCore.App-THIRD-PARTY-NOTICES.txt
loom/licenses/Microsoft.NETCore.App-LICENSE.txt
loom/licenses/Microsoft.NETCore.App-THIRD-PARTY-NOTICES.txt
FILES
    rm -f "$OUT/loom-$VERSION-win-x64.zip"
    # The SDK image has PowerShell and no zip.
    # shellcheck disable=SC2016 # PowerShell's variables, not the shell's
    STAGE=$stage ZIP=$OUT/loom-$VERSION-win-x64.zip pwsh -NoProfile -Command \
        '$ErrorActionPreference = "Stop"; [IO.Compression.ZipFile]::CreateFromDirectory($env:STAGE, $env:ZIP)'
}

case "$PLATFORM" in all | linux) package_linux ;; esac
case "$PLATFORM" in all | windows) package_windows ;; esac

cd "$OUT"
sha256sum loom-"$VERSION"-*.tar.gz loom-"$VERSION"-*.zip 2> /dev/null > SHA256SUMS || [ "$PLATFORM" != all ]
[ -s SHA256SUMS ] || fail "no package was written"
echo
cat SHA256SUMS
