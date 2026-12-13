#!/usr/bin/env bash
# Downloads Godot's .NET build (the Godot Engine, MIT; ADR 0121), verifies its SHA-256 and unpacks it, for the tests that
# run and debug samples/Godot. Codalus never downloads Godot for its users: they run the Godot they have.
# Usage: eng/get-godot.sh [destination]   (default: .work/godot)
# Godot's executable ends up in <destination>, its path relative to it in <destination>/.executable; point CODALUS_GODOT
# at it (eng/validate.sh does; the tests also look there in a source checkout). The SHA-256 values are of the release's
# own assets, checked against its SHA512-SUMS.txt when they were pinned.
set -euo pipefail
. "$(dirname "${BASH_SOURCE[0]}")/machine.sh" # machine_arch: the real processor, under Windows on Arm's x64 emulation too

version="4.8-stable"
repo="$(cd "$(dirname "$0")/.." && pwd)"
destination="${1:-$repo/.work/godot}"

case "$(uname -s)-$(machine_arch)" in
  MINGW*-x86_64 | MSYS*-x86_64 | CYGWIN*-x86_64)
    asset="Godot_v${version}_mono_win64.zip"; sha="b541d52f0da14d4e568d1bea2a60f3d3d35fd3598d9ccf18c831ba5b276dadf6" ;;
  MINGW*-aarch64 | MSYS*-aarch64 | MINGW*-arm64 | MSYS*-arm64)
    asset="Godot_v${version}_mono_windows_arm64.zip"; sha="0e9fb7a6f07a0c4dc2750ff935800752dd5a3b799928b32c9044857efd11fdf6" ;;
  Linux-x86_64)
    asset="Godot_v${version}_mono_linux_x86_64.zip"; sha="f470bda737ca82c46049b8a94886f56242652b3d65e3dae40606a34a53d60324" ;;
  Linux-aarch64)
    asset="Godot_v${version}_mono_linux_arm64.zip"; sha="6946f7e3d97385fac411b004b49c677f6b4ac3b8de569cb3f4cd597753dd277e" ;;
  # 4.8 has no universal macOS build: one for Apple silicon and one for Intel Macs.
  Darwin-arm64 | Darwin-aarch64)
    asset="Godot_v${version}_mono_macos.arm64.zip"; sha="71418f020fb7e90fdf87c8ff5c2dc9c260b650bde52fada4ba55d191cb9e6f22" ;;
  Darwin-x86_64)
    asset="Godot_v${version}_mono_macos.x86_64.zip"; sha="f3f4ef15a630ca09ab8fb10d33aa962e157e7a0db3b4ee4ed3131322905ea635" ;;
  *)
    echo "Godot $version has no .NET build for $(uname -s) $(machine_arch)." >&2
    exit 2 ;;
esac

if [ -f "$destination/.version" ] && [ "$(cat "$destination/.version")" = "$version" ] && [ -f "$destination/.executable" ]; then
  echo "Godot $version is already in $destination"
  exit 0
fi

# Unpacks a zip: unzip where there is one; on Windows, whose Git Bash has none, Windows' own tar (bsdtar reads zips).
unpack_zip() {
  if command -v unzip > /dev/null; then
    unzip -q "$1" -d "$2"
  else
    mkdir -p "$2"
    "${SYSTEMROOT:-C:/Windows}/System32/tar.exe" -xf "$(cygpath -w "$1")" -C "$(cygpath -w "$2")"
  fi
}

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
curl -sSfL --retry 3 --retry-all-errors -o "$work/$asset" "https://github.com/godotengine/godot-builds/releases/download/$version/$asset"
actual="$( (sha256sum < "$work/$asset" 2>/dev/null || shasum -a 256 < "$work/$asset") | cut -d' ' -f1)" # stdin: a path with a backslash starts sha256sum's line with one
if [ "$actual" != "$sha" ]; then
  echo "SHA-256 mismatch for $asset: expected $sha, got $actual" >&2
  exit 1
fi

mkdir -p "$work/unpacked"
unpack_zip "$work/$asset" "$work/unpacked"

# The archive holds one folder (Linux, Windows: the executable with GodotSharp beside it) or the app (macOS).
rm -rf "$destination"
mkdir -p "$(dirname "$destination")"
top=("$work/unpacked"/*)
if [ "${#top[@]}" -eq 1 ] && [ -d "${top[0]}" ] && [[ "${top[0]}" != *.app ]]; then
  mv "${top[0]}" "$destination"
else
  mv "$work/unpacked" "$destination"
fi

cd "$destination"
case "$asset" in
  *macos*) executable="$(ls -d ./*.app | head -n 1)/Contents/MacOS/Godot" ;;
  *win64* | *windows*) executable="$(ls Godot_v*.exe | grep -v _console | head -n 1)" ;;
  *) executable="$(ls Godot_v* | grep -v '\.zip$' | head -n 1)"; chmod +x "$executable" ;;
esac
executable="${executable#./}"
[ -f "$executable" ] || { echo "Godot's executable wasn't found in $asset." >&2; exit 1; }
echo "$executable" > .executable
echo "$version" > .version
echo "Godot $version -> $destination/$executable"
