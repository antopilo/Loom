#!/usr/bin/env bash
# Builds the native libraries Loom for iPhone embeds, for iPhones and the simulator:
#   goo-harfbuzz.xcframework and goo-harfbuzz-gpu.xcframework, Goo's text runtime (HarfBuzz, its GPU library and Goo's image decoder), built
#   from the HarfBuzz release Goo's tools/Goo.TextNative/manifest.json pins, as Goo's own macOS build does;
#   MoltenVK.xcframework, the iOS and simulator frameworks of the MoltenVK release below.
# Needs Xcode, meson and ninja. scripts/ios.ps1 runs it when the libraries are missing.
# Usage: ios-natives.sh GOO_SOURCE OUTPUT_DIRECTORY
set -euo pipefail

goo="${1:?usage: ios-natives.sh GOO_SOURCE OUTPUT_DIRECTORY}"
output="${2:?usage: ios-natives.sh GOO_SOURCE OUTPUT_DIRECTORY}"
moltenvk_version='v1.4.2'
deployment_target='17.0'

for command_name in curl install_name_tool meson ninja otool plutil python3 shasum strip tar xcodebuild xcrun; do
  command -v "$command_name" >/dev/null || { printf 'required command missing: %s\n' "$command_name" >&2; exit 1; }
done

manifest="$goo/tools/Goo.TextNative/manifest.json"
[[ -f "$manifest" ]] || { printf 'not a Goo source folder: %s\n' "$goo" >&2; exit 1; }
work="$(mktemp -d -t loom-ios-natives.XXXXXX)"
trap 'rm -rf -- "$work"' EXIT
mkdir -p "$output"
output="$(CDPATH='' cd -- "$output" && pwd)"

# HarfBuzz, as the manifest pins it.
read -r hb_url hb_sha256 hb_version < <(python3 - "$manifest" <<'PY'
import json, sys
value = json.load(open(sys.argv[1]))["source"]["harfbuzz"]
print(value["archiveUrl"], value["archiveSha256"], value["version"])
PY
)
curl -fsSL --retry 5 --retry-delay 2 --retry-all-errors "$hb_url" -o "$work/harfbuzz.tar.xz"
printf '%s  %s\n' "$hb_sha256" "$work/harfbuzz.tar.xz" | shasum -a 256 -c -
tar -xJf "$work/harfbuzz.tar.xz" -C "$work"
source_root="$work/harfbuzz-$hb_version"

# Goo's private library names, without Meson's version suffixes, as its macOS build names them.
python3 - "$source_root/src/meson.build" <<'PY'
import sys
from pathlib import Path

path = Path(sys.argv[1])
text = path.read_text(encoding="utf-8")

def rename(text, start_marker, end_marker, old_name, new_name, indent):
    start = text.find(start_marker)
    if start < 0 or text.find(start_marker, start + 1) >= 0:
        raise SystemExit(f"Meson target drift: {old_name}")
    end = text.find(end_marker, start)
    if end < 0:
        raise SystemExit(f"Meson target boundary drift: {old_name}")
    end += len(end_marker)
    block = text[start:end].replace(f"library('{old_name}'", f"library('{new_name}'", 1)
    versions = f"{indent}soversion: hb_so_version,\n{indent}version: version,\n"
    if block.count(versions) != 1:
        raise SystemExit(f"Meson versioned target drift: {old_name}")
    return text[:start] + block.replace(versions, "", 1) + text[end:]

text = rename(text, "libharfbuzz = library('harfbuzz', hb_sources,\n", "\n)\n\nlibharfbuzz_dep", "harfbuzz", "goo-harfbuzz", "  ")
text = rename(text, "  libharfbuzz_gpu = library('harfbuzz-gpu',\n", "\n  )\n\n  install_headers(hb_gpu_headers", "harfbuzz-gpu", "goo-harfbuzz-gpu", "    ")
path.write_text(text, encoding="utf-8")
PY
python3 "$goo/tools/Goo.TextNative/add-image-sources.py" --manifest "$manifest" --source-root "$source_root"

# macOS's bash 3.2 has no mapfile.
options=()
while IFS= read -r option; do options+=("$option"); done < <(python3 - "$manifest" <<'PY'
import json, sys
build = json.load(open(sys.argv[1]))["build"]
print("\n".join(build["commonOptions"] + build["harfbuzzOptions"]))
PY
)

# Writes a framework bundle around a dynamic library: its binary, install name and Info.plist.
make_framework() {
  local library="$1" name="$2" folder="$3" platform="$4"
  local framework="$folder/$name.framework"
  mkdir -p "$framework"
  cp "$library" "$framework/$name"
  install_name_tool -id "@rpath/$name.framework/$name" "$framework/$name"
  strip -x "$framework/$name"
  plutil -create xml1 "$framework/Info.plist"
  plutil -insert CFBundleExecutable -string "$name" "$framework/Info.plist"
  plutil -insert CFBundleIdentifier -string "dev.lokn.$name" "$framework/Info.plist"
  plutil -insert CFBundleName -string "$name" "$framework/Info.plist"
  plutil -insert CFBundlePackageType -string FMWK "$framework/Info.plist"
  plutil -insert CFBundleShortVersionString -string "$hb_version" "$framework/Info.plist"
  plutil -insert CFBundleVersion -string 1 "$framework/Info.plist"
  plutil -insert MinimumOSVersion -string "$deployment_target" "$framework/Info.plist"
  plutil -insert CFBundleSupportedPlatforms -json "[\"$platform\"]" "$framework/Info.plist"
}

export SOURCE_DATE_EPOCH=0
for sdk in iphoneos iphonesimulator; do
  case "$sdk" in
    iphoneos) triple="arm64-apple-ios$deployment_target"; subsystem=ios; platform=iPhoneOS ;;
    iphonesimulator) triple="arm64-apple-ios$deployment_target-simulator"; subsystem=ios-simulator; platform=iPhoneSimulator ;;
  esac
  sysroot="$(xcrun --sdk "$sdk" --show-sdk-path)"
  flags="'-target', '$triple', '-isysroot', '$sysroot'"
  cat > "$work/$sdk.ini" <<EOF
[binaries]
c = ['$(xcrun --sdk "$sdk" -f clang)', $flags]
cpp = ['$(xcrun --sdk "$sdk" -f clang++)', $flags]
objc = ['$(xcrun --sdk "$sdk" -f clang)', $flags]
ar = '$(xcrun --sdk "$sdk" -f ar)'
strip = '$(xcrun --sdk "$sdk" -f strip)'
pkg-config = 'false'
[built-in options]
c_args = ['-O3', '-g0', '-fstack-protector-strong', '-ffile-prefix-map=$work=.']
cpp_args = ['-O3', '-g0', '-fstack-protector-strong', '-ffile-prefix-map=$work=.']
c_link_args = ['-Wl,-dead_strip']
cpp_link_args = ['-Wl,-dead_strip']
[host_machine]
system = 'darwin'
subsystem = '$subsystem'
kernel = 'xnu'
cpu_family = 'aarch64'
cpu = 'aarch64'
endian = 'little'
[properties]
needs_exe_wrapper = true
EOF
  meson setup "$work/build-$sdk" "$source_root" --cross-file "$work/$sdk.ini" "${options[@]}"
  ninja -C "$work/build-$sdk" -j"$(sysctl -n hw.logicalcpu)"
  harfbuzz="$(find "$work/build-$sdk" -type f -name 'libgoo-harfbuzz.dylib' -print | head -n 1)"
  gpu="$(find "$work/build-$sdk" -type f -name 'libgoo-harfbuzz-gpu.dylib' -print | head -n 1)"
  [[ -n "$harfbuzz" && -n "$gpu" ]] || { printf 'HarfBuzz did not build for %s\n' "$sdk" >&2; exit 1; }
  make_framework "$harfbuzz" goo-harfbuzz "$work/$sdk" "$platform"
  make_framework "$gpu" goo-harfbuzz-gpu "$work/$sdk" "$platform"
  # The GPU library loads the core one through its framework, not its Meson name.
  core_name="$(otool -L "$work/$sdk/goo-harfbuzz-gpu.framework/goo-harfbuzz-gpu" | awk '/goo-harfbuzz\.dylib/ { print $1; exit }')"
  [[ -n "$core_name" ]] || { printf 'goo-harfbuzz-gpu does not link goo-harfbuzz for %s\n' "$sdk" >&2; exit 1; }
  install_name_tool -change "$core_name" "@rpath/goo-harfbuzz.framework/goo-harfbuzz" "$work/$sdk/goo-harfbuzz-gpu.framework/goo-harfbuzz-gpu"
done

for name in goo-harfbuzz goo-harfbuzz-gpu; do
  rm -rf "$output/$name.xcframework"
  xcodebuild -create-xcframework -framework "$work/iphoneos/$name.framework" -framework "$work/iphonesimulator/$name.framework" \
    -output "$output/$name.xcframework" >/dev/null
done

# MoltenVK: only its full release carries the simulator frameworks; the iOS ones are kept.
curl -fsSL --retry 5 --retry-delay 2 --retry-all-errors "https://github.com/KhronosGroup/MoltenVK/releases/download/$moltenvk_version/MoltenVK-all.tar" -o "$work/moltenvk.tar"
tar -xf "$work/moltenvk.tar" -C "$work" MoltenVK/MoltenVK/dynamic/MoltenVK.xcframework
dynamic="$work/MoltenVK/MoltenVK/dynamic/MoltenVK.xcframework"
rm -rf "$output/MoltenVK.xcframework"
xcodebuild -create-xcframework -framework "$dynamic/ios-arm64/MoltenVK.framework" -framework "$dynamic/ios-arm64_x86_64-simulator/MoltenVK.framework" \
  -output "$output/MoltenVK.xcframework" >/dev/null

printf 'Built the iOS native libraries in %s\n' "$output"
