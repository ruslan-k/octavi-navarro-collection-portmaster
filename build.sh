#!/usr/bin/env bash
# Build and assemble native ARM64 PortMaster packages for the Octavi Navarro Collection
# (10 Unity Mono Adventure Creator titles) targeting 16:9 ARM64 handhelds such as
# Anbernic RG Vita PRO (ROCKNIX).
#
# Usage:
#   ./build.sh --collection <dir-containing-gog-installers-or-extracted-games>
#              [--only <slug1,slug2,...>] [--out <dir>]
#              [--prebuilt <dir-with-arm64-runtimes>] [--pmunity <checkout-dir>]
#
# Supported slugs:
#   the-supper, the-supper-new-blood,
#   midnight-scenes-1-the-highway, midnight-scenes-2-the-goodbye-note,
#   midnight-scenes-3-the-nanny, midnight-scenes-4-from-the-woods,
#   midnight-scenes-5-a-safe-place, midnight-scenes-6-among-graves,
#   the-librarian, unwelcome
set -euo pipefail

ROOT="$(cd -P "$(dirname "${BASH_SOURCE[0]}")" && pwd -P)"
COLLECTION_DIR=""
ONLY_SLUGS=""
OUT_DIR="$ROOT/out/portmaster"
PREBUILT_DIR="${OCTAVI_PREBUILT:-$ROOT/prebuilt/arm64}"
PMUNITY_DIR="${PMUNITY:-$ROOT/vendor/portmaster-unity}"
UNITYPY_URL="https://files.pythonhosted.org/packages/10/a4/5b1c786cae645d30c882eac7933ab7c8916e13f1a571bf7d0f2cdc942a52/unitypy-1.25.4.tar.gz"
TPK_SHA256="16f1f8b809d1cd3bc3aeebf0cd43ecd3690b326a7a88b2273e57bcd83f5df608"

while [ $# -gt 0 ]; do
  case "$1" in
    --collection) COLLECTION_DIR="$2"; shift 2 ;;
    --only)       ONLY_SLUGS="$2"; shift 2 ;;
    --out)        OUT_DIR="$2"; shift 2 ;;
    --prebuilt)   PREBUILT_DIR="$2"; shift 2 ;;
    --pmunity)    PMUNITY_DIR="$2"; shift 2 ;;
    -h|--help)
      sed -n '2,17p' "$0"; exit 0 ;;
    *)
      echo "Unknown option: $1" >&2; exit 2 ;;
  esac
done

if [ -z "$COLLECTION_DIR" ] || [ ! -d "$COLLECTION_DIR" ]; then
  echo "Error: specify --collection <dir> containing the GOG installers or extracted game folders." >&2
  echo "Run './build.sh --help' for usage." >&2
  exit 2
fi
COLLECTION_DIR="$(cd -P "$COLLECTION_DIR" && pwd -P)"

DOTNET="${DOTNET:-$(command -v dotnet || echo "$HOME/.dotnet/dotnet")}"
if [ ! -x "$DOTNET" ]; then
  echo "Error: .NET 8 SDK ('dotnet') is required on PATH (or set DOTNET=/path/to/dotnet)." >&2
  exit 1
fi
for cmd in git curl cargo gcc g++; do
  command -v "$cmd" >/dev/null 2>&1 || { echo "Error: '$cmd' is required." >&2; exit 1; }
done

WORK="$ROOT/work"
mkdir -p "$WORK/players" "$WORK/winbcl" "$OUT_DIR"

# 1. Ensure portmaster-unity checkout exists
if [ ! -d "$PMUNITY_DIR/.git" ]; then
  echo "==> Cloning wild1walker/portmaster-unity..."
  mkdir -p "$(dirname "$PMUNITY_DIR")"
  git clone --depth 1 --recurse-submodules --shallow-submodules \
    https://github.com/wild1walker/portmaster-unity "$PMUNITY_DIR"
fi

# 2. Build host tools once: pmu, pmhlslcc, asmpatch
PMU_PATCH="$ROOT/patches/pmu-d3d11-2021-2-beta.patch"
PMU_UV_PATCH="$ROOT/patches/pmu-dxbc-vec2-uv-flip.patch"
PMU_JOY_PATCH="$ROOT/patches/pmu-ggm-joy1-axes.patch"
PMU_TOUCH_PATCH="$ROOT/patches/pmu-host-touch-mouse-fix.patch"
MONO_EXIT_PATCH="$ROOT/patches/mono64-thread-exit.patch"
PMU_BIN="$PMUNITY_DIR/setup-rs/target/release/pmu"
if [ -f "$PMU_PATCH" ] && ! grep -q "p_by_key" "$PMUNITY_DIR/setup-rs/crates/convert/src/steps/d3d11.rs" 2>/dev/null; then
  echo "==> Patching portmaster-unity d3d11 shader converter for Unity 2021.2 beta..."
  (cd "$PMUNITY_DIR" && git apply "$PMU_PATCH")
  rm -f "$PMU_BIN"
fi
if [ -f "$PMU_UV_PATCH" ] && ! grep -q "flip_vec2" "$PMUNITY_DIR/setup-rs/crates/shaderx/src/dxbc.rs" 2>/dev/null; then
  echo "==> Patching portmaster-unity dxbc gl_uv_origin for vectorized vec2 UV flips..."
  (cd "$PMUNITY_DIR" && git apply "$PMU_UV_PATCH")
  rm -f "$PMU_BIN"
fi
if [ -f "$PMU_JOY_PATCH" ] && ! grep -q "a.rewired_joysticks == 1" "$PMUNITY_DIR/setup-rs/crates/androiddata/src/ggm.rs" 2>/dev/null; then
  echo "==> Patching portmaster-unity android-data to allow --rewired-joysticks 1 for non-Rewired games..."
  (cd "$PMUNITY_DIR" && git apply "$PMU_JOY_PATCH")
  rm -f "$PMU_BIN"
fi
if [ -f "$PMU_TOUCH_PATCH" ] && ! grep -q "pointer_touch" "$PMUNITY_DIR/runtime/host/pointer.c" 2>/dev/null; then
  echo "==> Patching portmaster-unity ua_host to route touch through mouse pointer mode..."
  (cd "$PMUNITY_DIR" && git apply "$PMU_TOUCH_PATCH")
  rm -f "$PMUNITY_DIR/runtime/host/out/arm64/ua_host"
fi
if [ -f "$MONO_EXIT_PATCH" ] && [ ! -f "$PMUNITY_DIR/tools/mono64/patches/thread-exit-2021.2.patch" ]; then
  echo "==> Installing bdwgc thread-exit patch for unity-2021.2-mbe..."
  cp -f "$MONO_EXIT_PATCH" "$PMUNITY_DIR/tools/mono64/patches/thread-exit-2021.2.patch"
fi
if [ ! -x "$PMU_BIN" ]; then
  echo "==> Building pmu (Rust host converter)..."
  (cd "$PMUNITY_DIR/setup-rs" && cargo build --release --bin pmu)
fi

PMHLSLCC_BIN="$PMUNITY_DIR/tools/hlslcc/out/pmhlslcc"
if [ ! -x "$PMHLSLCC_BIN" ]; then
  echo "==> Building pmhlslcc (DX11 -> GLES3 shader translator)..."
  "$PMUNITY_DIR/tools/hlslcc/build.sh"
fi

ASMPATCH_DLL="$PMUNITY_DIR/tools/asmpatch/out/any/asmpatch.dll"
if [ ! -f "$ASMPATCH_DLL" ]; then
  echo "==> Building asmpatch..."
  DOTNET="$DOTNET" "$DOTNET" build "$PMUNITY_DIR/tools/asmpatch/asmpatch.csproj" \
    -c Release -o "$PMUNITY_DIR/tools/asmpatch/out/any" -v q -nologo
fi

# 3. Obtain UnityPy lzma.tpk class database
TPK_FILE="$WORK/lzma.tpk"
if [ ! -f "$TPK_FILE" ]; then
  echo "==> Downloading UnityPy lzma.tpk class database..."
  curl -fsSL "$UNITYPY_URL" | tar -xzO unitypy-1.25.4/UnityPy/resources/lzma.tpk > "$TPK_FILE"
  echo "$TPK_SHA256  $TPK_FILE" | sha256sum -c -
fi
export PMU_TPK="$TPK_FILE"
export PMHLSLCC="$PMHLSLCC_BIN"

# 4. Build OctaviPatcher once
echo "==> Building OctaviPatcher..."
"$DOTNET" build "$ROOT/tools/OctaviPatcher/OctaviPatcher.csproj" -c Release --no-incremental -v q -nologo
PATCHER_DLL="$ROOT/tools/OctaviPatcher/bin/Release/net8.0/OctaviPatcher.dll"

# 5. Locate open-source ARM64 host + Mono64 bridge (prebuilt or built via Docker)
UA_HOST=""
LIBIL2CPP_MONO=""
MONO_WORK="$ROOT/.mono64"

if [ -x "$PREBUILT_DIR/ua_host" ] && [ -f "$PREBUILT_DIR/libil2cpp.so" ]; then
  UA_HOST="$PREBUILT_DIR/ua_host"
  LIBIL2CPP_MONO="$PREBUILT_DIR/libil2cpp.so"
else
  UA_HOST="$PMUNITY_DIR/runtime/host/out/arm64/ua_host"
  LIBIL2CPP_MONO="$PMUNITY_DIR/runtime/mono64/out/arm64/libil2cpp_mono.so"
  if [ ! -x "$UA_HOST" ]; then
    command -v docker >/dev/null 2>&1 || { echo "Error: Docker required to build ua_host (or use --prebuilt)." >&2; exit 1; }
    echo "==> Building ARM64 ua_host in Docker..."
    OPENH264=0 "$PMUNITY_DIR/runtime/build.sh"
  fi
  if [ ! -f "$LIBIL2CPP_MONO" ]; then
    command -v docker >/dev/null 2>&1 || { echo "Error: Docker required to build libil2cpp_mono.so (or use --prebuilt)." >&2; exit 1; }
    echo "==> Building ARM64 libil2cpp_mono.so in Docker..."
    "$PMUNITY_DIR/runtime/mono64/build.sh"
  fi
fi

printf '{"shaders":{"from":["d3d11"]}}\n' > "$WORK/convert.json"

# Helper: resolve Mono ARM64 library dir for a Unity version (e.g. 6000.0.31f1 -> unity-6000.0-mbe)
ensure_mono_runtime() {
  local ver="$1"
  local line
  line="$(echo "$ver" | sed -E 's/^([0-9]+\.[0-9]+).*/\1/')"
  local branch="unity-${line}-mbe"

  if [ -f "$PREBUILT_DIR/$branch/libmonobdwgc-2.0.so" ]; then
    echo "$PREBUILT_DIR/$branch"
    return 0
  fi
  local out="$MONO_WORK/out/$branch"
  if [ ! -f "$out/libmonobdwgc-2.0.so" ]; then
    command -v docker >/dev/null 2>&1 || {
      echo "Error: Docker required to build $branch Mono runtime (or supply --prebuilt)." >&2
      exit 1
    }
    echo "==> Building ARM64 Mono runtime ($branch) in Docker..." >&2
    "$PMUNITY_DIR/tools/mono64/build-mono.sh" "$ver" "$MONO_WORK" >&2
  fi
  echo "$out"
}

# Helper: fetch official Unity Android ARM64 player once per Unity version
ensure_unity_player() {
  local ver="$1"
  local pdir="$WORK/players/$ver"
  if [ ! -f "$pdir/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" ]; then
    echo "==> Fetching official Unity $ver ARM64 Android player..." >&2
    "$PMU_BIN" player fetch "$ver" "$pdir" --backend il2cpp --abi arm64-v8a --managed >&2
  fi
  echo "$pdir"
}

# Helper: check if slug is enabled by --only
want_slug() {
  local slug="$1"
  [ -z "$ONLY_SLUGS" ] && return 0
  case ",$ONLY_SLUGS," in
    *",$slug,"*) return 0 ;;
    *) return 1 ;;
  esac
}

# Helper: locate extracted *_Data folder or GOG .exe inside COLLECTION_DIR
discover_source() {
  local data_dirname="$1"
  local exe_glob="$2"
  local found=""
  found="$(find "$COLLECTION_DIR" -maxdepth 4 -type d -name "$data_dirname" 2>/dev/null | head -n 1 || true)"
  if [ -n "$found" ]; then
    dirname "$found"
    return 0
  fi
  found="$(find "$COLLECTION_DIR" -maxdepth 4 -type f -iname "$exe_glob" 2>/dev/null | head -n 1 || true)"
  if [ -n "$found" ]; then
    echo "$found"
    return 0
  fi
  return 0
}

# Helper: returns 0 if Unity version >= 2021.2 (needs winbcl for Windows builds)
needs_winbcl() {
  local ver="$1"
  local maj min
  maj="$(echo "$ver" | cut -d. -f1)"
  min="$(echo "$ver" | cut -d. -f2)"
  if [ "$maj" -gt 2021 ] || { [ "$maj" -eq 2021 ] && [ "$min" -ge 2 ]; }; then
    return 0
  fi
  return 1
}

BUILT=()
SKIPPED=()

build_game() {
  local slug="$1"
  local title="$2"
  local unity_ver="$3"
  local data_dirname="$4"
  local exe_glob="$5"
  local pkg_id="$6"
  local env_profile="$7"   # pointandclick | fps
  local extra_flags="$8"   # comma-separated: inputsystem,streaming_both,fps_rstick

  want_slug "$slug" || return 0

  local src
  src="$(discover_source "$data_dirname" "$exe_glob")"
  if [ -z "$src" ]; then
    echo "==> [$title] Source not found in $COLLECTION_DIR (expected '$data_dirname' or '$exe_glob') — skipping."
    SKIPPED+=("$title")
    return 0
  fi

  echo ""
  echo "================================================================="
  echo "  Building: $title ($slug) [Unity $unity_ver]"
  echo "================================================================="

  local player_dir mono_dir
  player_dir="$(ensure_unity_player "$unity_ver")"
  mono_dir="$(ensure_mono_runtime "$unity_ver")"

  local game_work="$WORK/$slug"
  mkdir -p "$game_work"

  local game_dir=""
  if [ -f "$src" ]; then
    command -v innoextract >/dev/null 2>&1 || {
      echo "Error: 'innoextract' is required to unpack GOG .exe installers ($src)." >&2
      exit 1
    }
    game_dir="$game_work/extracted"
    if [ ! -f "$game_dir/$data_dirname/globalgamemanagers" ]; then
      echo "==> [$title] Unpacking GOG installer..."
      rm -rf "$game_dir" && mkdir -p "$game_dir"
      innoextract -s -d "$game_dir" "$src"
    else
      echo "==> [$title] Reusing unpacked data in $game_dir"
    fi
  else
    game_dir="$(cd -P "$src" && pwd -P)"
  fi

  local data_dir=""
  for cand in "$game_dir/$data_dirname" "$game_dir/app/$data_dirname" "$game_dir"; do
    if [ -f "$cand/globalgamemanagers" ] && [ -d "$cand/Managed" ]; then
      data_dir="$cand"
      break
    fi
  done
  [ -n "$data_dir" ] || { echo "Error: '$data_dirname' not found in $game_dir" >&2; exit 1; }
  echo "==> [$title] Using game data: $data_dir"

  # 1. Convert DX11 shaders -> GLES 3.00 and textures -> ASTC
  echo "==> [$title] Converting DX11 shaders (GLES 3.00) and textures (ASTC)..."
  rm -rf "$game_work/converted"
  "$PMU_BIN" convert "$data_dir" "$game_work/converted" \
    --config "$WORK/convert.json" --steps shaders,textures

  # 2. Stage assets & apply OctaviPatcher
  echo "==> [$title] Staging assets and patching assemblies..."
  rm -rf "$game_work/staged_data" "$game_work/asmpatch_out"
  cp -a "$data_dir" "$game_work/staged_data"

  (cd "$game_work/converted" && find . -type f ! -name '.pmunity.json' -print0) | while IFS= read -r -d '' rel; do
    mkdir -p "$game_work/staged_data/$(dirname "$rel")"
    cp -f "$game_work/converted/$rel" "$game_work/staged_data/$rel"
  done

  local patcher_args=()
  case ",$extra_flags," in
    *,fps_rstick,*) patcher_args+=(--fps-rstick) ;;
  esac

  rm -f "$game_work/staged_data/Managed/Assembly-CSharp.dll"
  "$DOTNET" "$PATCHER_DLL" "${patcher_args[@]}" \
    "$data_dir/Managed/Assembly-CSharp.dll" \
    "$game_work/staged_data/Managed/Assembly-CSharp.dll"

  # Guard URP 2D Point Light denominators against +Infinity on ARM Mali GLES3 (2019.3 - 2021.3)
  # and optionally apply 3D URP mobile GPU optimizations (--urp-perf)
  if [ -f "$data_dir/Managed/Unity.RenderPipelines.Universal.Runtime.dll" ]; then
    local urp_patcher_args=(--urp-light2d)
    case ",$extra_flags," in
      *,urp_perf,*) urp_patcher_args+=(--urp-perf) ;;
    esac
    "$DOTNET" "$PATCHER_DLL" "${urp_patcher_args[@]}" \
      "$data_dir/Managed/Unity.RenderPipelines.Universal.Runtime.dll" \
      "$game_work/staged_data/Managed/Unity.RenderPipelines.Universal.Runtime.dll.patched"
    if [ -f "$game_work/staged_data/Managed/Unity.RenderPipelines.Universal.Runtime.dll.patched" ]; then
      mv -f "$game_work/staged_data/Managed/Unity.RenderPipelines.Universal.Runtime.dll.patched" \
            "$game_work/staged_data/Managed/Unity.RenderPipelines.Universal.Runtime.dll"
    fi
  fi

  # Optional: Unity Input System Android layout patch
  case ",$extra_flags," in
    *,inputsystem,*)
      mkdir -p "$game_work/asmpatch_out"
      "$DOTNET" "$ASMPATCH_DLL" --only=inputsystem-android \
        "$game_work/staged_data/Managed" "$game_work/asmpatch_out"
      [ -f "$game_work/asmpatch_out/Unity.InputSystem.dll" ] || {
        echo "Error: asmpatch did not produce Unity.InputSystem.dll for $title" >&2
        exit 1
      }
      cp -f "$game_work/asmpatch_out/Unity.InputSystem.dll" \
            "$game_work/staged_data/Managed/Unity.InputSystem.dll"
      ;;
  esac

  # 3. Unity 2021.2+ Windows builds: fetch Unix BCL (unityjit-linux) via pmu winbcl
  local extra_ad_args=()
  if needs_winbcl "$unity_ver"; then
    local bcl_dir="$WORK/winbcl/$slug"
    mkdir -p "$bcl_dir"
    echo "==> [$title] Fetching Unity $unity_ver Unix class libraries (winbcl)..."
    "$PMU_BIN" winbcl "$game_work/staged_data" "$bcl_dir" --player "$player_dir" >/dev/null
    for dll in "$bcl_dir"/*.dll; do
      [ -f "$dll" ] && extra_ad_args+=(--managed-file "$dll")
    done
  fi

  case ",$extra_flags," in
    *,streaming_both,*) extra_ad_args+=(--streaming-assets both) ;;
  esac
  case ",$extra_flags," in
    *,fps_rstick,*) extra_ad_args+=(--rewired-joysticks 1) ;;
  esac

  # 4. Pack Android ARM64 APK + any beside files (e.g. Unity 2023.1 MemoryAdvice)
  echo "==> [$title] Packing Android ARM64 APK..."
  rm -rf "$game_work/android"
  "$PMU_BIN" android-data \
    --src "$game_work/staged_data" \
    --pkg "$player_dir" \
    --name "$slug" \
    --mono64 \
    --no-video-shader \
    "${extra_ad_args[@]}" \
    --out "$game_work/android" \
    --pack apk \
    --package "$pkg_id" \
    --zip-dir "$game_work/android/zip"

  # 5. Assemble self-contained PortMaster package
  local dest="$OUT_DIR/$slug"
  local launcher_name="${title}.sh"
  local port_zip="${slug}.zip"

  echo "==> [$title] Assembling PortMaster package in $dest..."
  rm -rf "$dest"
  mkdir -p "$dest/lib" "$dest/data"

  sed \
    -e "s|@GAME_TITLE@|$title|g" \
    -e "s|@PORT_SLUG@|$slug|g" \
    -e "s|@PORT_ZIP@|$port_zip|g" \
    -e "s|@LAUNCHER_NAME@|$launcher_name|g" \
    "$ROOT/portmaster/launcher.sh.in" > "$OUT_DIR/$launcher_name"
  chmod 755 "$OUT_DIR/$launcher_name"

  cp -f "$ROOT/portmaster/${env_profile}.env" "$dest/port.env"
  [ -f "$ROOT/portmaster/games/$slug/port.env" ] && cp -f "$ROOT/portmaster/games/$slug/port.env" "$dest/port.env"
  cp -f "$ROOT/portmaster/gamepad.ini" "$dest/gamepad.ini"
  cp -f "$ROOT/portmaster/games/$slug/port.json" "$dest/port.json"

  # Copy APK, android_package.json, plugins.map, and any loose runtime files (e.g. MemoryAdvice, StreamingAssets)
  cp -a "$game_work/android/zip/." "$dest/"

  cp -f "$UA_HOST" "$dest/ua_host"
  chmod 755 "$dest/ua_host"
  cp -f "$player_dir/Variations/il2cpp/Release/Libs/arm64-v8a/libmain.so" "$dest/lib/libmain.so"
  cp -f "$player_dir/Variations/il2cpp/Release/Libs/arm64-v8a/libunity.so" "$dest/lib/libunity.so"
  cp -f "$LIBIL2CPP_MONO" "$dest/lib/libil2cpp.so"
  cp -f "$mono_dir/libmonobdwgc-2.0.so" "$dest/lib/libmonobdwgc-2.0.so"
  [ -f "$mono_dir/libMonoPosixHelper.so" ] && cp -f "$mono_dir/libMonoPosixHelper.so" "$dest/lib/libMonoPosixHelper.so"
  [ -f "$mono_dir/libmono-native.so" ] && cp -f "$mono_dir/libmono-native.so" "$dest/lib/libmono-native.so"

  echo "==> [$title] Ready: $(du -sh "$dest" | awk '{print $1}')"
  BUILT+=("$launcher_name + $slug/")
}

# All 10 Octavi Navarro titles
build_game "the-supper"                         "The Supper"                          "2019.3.0f5"  "The Supper_Data"                       "setup_the_supper_1*.exe"                       "com.octavinavarro.thesupper"         "pointandclick" ""
build_game "the-supper-new-blood"               "The Supper New Blood"                "6000.0.31f1" "The Supper New Blood_Data"             "setup_the_supper_new_blood*.exe"               "com.octavinavarro.thesuppernewblood" "pointandclick" ""
build_game "midnight-scenes-1-the-highway"      "Midnight Scenes 1 - The Highway"     "2019.4.1f1"  "Midnight Scenes The Highway_Data"      "setup_midnight_scenes_the_highway*.exe"        "com.octavinavarro.ms1highway"        "pointandclick" ""
build_game "midnight-scenes-2-the-goodbye-note" "Midnight Scenes 2 - The Goodbye Note" "2019.4.1f1" "Midnight Scenes Ep.2_Data"             "setup_midnight_scenes_the_goodbye_note*.exe"   "com.octavinavarro.ms2goodbyenote"    "pointandclick" ""
build_game "midnight-scenes-3-the-nanny"        "Midnight Scenes 3 - The Nanny"       "2021.2.0b16" "Midnight Scenes The Nanny_Data"        "setup_midnight_scenes_the_nanny*.exe"          "com.octavinavarro.ms3nanny"          "pointandclick" ""
build_game "midnight-scenes-4-from-the-woods"   "Midnight Scenes 4 - From the Woods"  "2021.3.11f1" "Midnight Scenes From the Woods_Data"   "setup_midnight_scenes_from_the_woods*.exe"     "com.octavinavarro.ms4fromthewoods"   "pointandclick" "streaming_both"
build_game "midnight-scenes-5-a-safe-place"     "Midnight Scenes 5 - A Safe Place"    "2023.1.19f1" "Midnight Scenes A Safe Place_Data"     "setup_midnight_scenes_a_safe_place*.exe"       "com.octavinavarro.ms5asafeplace"     "pointandclick" ""
build_game "midnight-scenes-6-among-graves"     "Midnight Scenes 6 - Among Graves"    "6000.3.8f1"  "Midnight Scenes Among Graves_Data"     "setup_midnight_scenes_among_graves*.exe"       "com.octavinavarro.ms6amonggraves"    "pointandclick" "inputsystem"
build_game "the-librarian"                      "The Librarian"                       "2019.4.1f1"  "The Librarian_Data"                    "setup_the_librarian*.exe"                      "com.octavinavarro.thelibrarian"      "pointandclick" ""
build_game "unwelcome"                          "Uninvited (Unwelcome)"               "2021.2.0b16" "Unwelcome_Data"                        "setup_unwelcome*.exe"                          "com.octavinavarro.unwelcome"         "fps"           "fps_rstick,urp_perf"

echo ""
echo "================================================================="
echo "  Build Summary (${#BUILT[@]} built, ${#SKIPPED[@]} skipped)"
echo "================================================================="
for item in "${BUILT[@]}"; do
  echo "  [OK] $OUT_DIR/$item"
done
for item in "${SKIPPED[@]}"; do
  echo "  [SKIP] $item"
done
