# Octavi Navarro Collection — Native ARM64 PortMaster Ports

Native **ARM64 Linux** PortMaster ports for 10 pixel-art horror & adventure games by **Octavi Navarro**, built on [portmaster-unity](https://github.com/wild1walker/portmaster-unity) (`mono-arm64`) and targeting **16:9 ARM64 handhelds** such as **Anbernic RG Vita PRO (ROCKNIX)**.

> **No game files included.** You must own legitimate PC copies (e.g. GOG Windows installers or installed game folders) of the games you wish to build. No copyrighted assets or proprietary Unity binaries (`libunity.so`, `libmain.so`) are hosted in this repository.

## Supported Titles & Verified Performance (RG Vita PRO, ROCKNIX)

All 10 games are Unity Mono Adventure Creator projects targeting **16:9 displays**, verified live on **Anbernic RG Vita PRO** (Mali-G52, `1920x1080` OLED, ROCKNIX):

| # | Game | Slug | Unity | Render Size | Verified FPS | RAM (PSS) | Control Profile |
|---|---|---|---|---|---|---|---|
| 1 | **The Supper** | `the-supper` | `2019.3.0f5` | `1280x720` | **60 FPS** | ~475 MiB | Point & Click + Touch |
| 2 | **The Supper: New Blood** | `the-supper-new-blood` | `6000.0.31f1` | `1280x720` | **60 FPS** | ~320 MiB | Point & Click + Touch |
| 3 | **Midnight Scenes 1: The Highway** | `midnight-scenes-1-the-highway` | `2019.4.1f1` | `960x540` | **60 FPS** | ~193 MiB | Point & Click + Touch |
| 4 | **Midnight Scenes 2: The Goodbye Note** | `midnight-scenes-2-the-goodbye-note` | `2019.4.1f1` | `1280x720` | **59–60 FPS** | ~294 MiB | Point & Click + Touch |
| 5 | **Midnight Scenes 3: The Nanny** | `midnight-scenes-3-the-nanny` | `2021.2.0b16` | `640x360` | **60 FPS** | ~655 MiB | Point & Click + Touch |
| 6 | **Midnight Scenes 4: From the Woods** | `midnight-scenes-4-from-the-woods` | `2021.3.11f1` | `640x360` | **46–48 FPS** | ~803 MiB | Point & Click + Touch |
| 7 | **Midnight Scenes 5: A Safe Place** | `midnight-scenes-5-a-safe-place` | `2023.1.19f1` | `960x540` | **60 FPS** | ~271 MiB | Point & Click + Touch |
| 8 | **Midnight Scenes 6: Among Graves** *(v0.6)* | `midnight-scenes-6-among-graves` | `6000.3.8f1` | `1280x720` | **60 FPS** | ~313 MiB | Point & Click + Touch |
| 9 | **The Librarian** | `the-librarian` | `2019.4.1f1` | `1280x720` | **60 FPS** | ~354 MiB | Point & Click + Touch |
| 10 | **Uninvited (Unwelcome)** | `unwelcome` | `2021.2.0b16` | `960x540` | **53–60 FPS** *(60 FPS indoors)* | ~1055 MiB | 3D First-Person (Twin-Stick) + Touch |

> Per-game `port.env` profiles use exact integer multiples of `320x180` (`640x360` = 2×, `960x540` = 3×, `1280x720` = 4×) to keep pixel art razor-sharp while eliminating Mali-G52 fill-rate bottlenecks on heavy URP / `RetroLookPro` CRT post-processing passes. You can override the resolution anytime via `UA_RENDER_SIZE`.

## Why 16:9 Only?

- *The Supper: New Blood* and *Midnight Scenes 4–6* enforce a fixed `16:9` viewport (`ViewportController` / Adventure Creator `aspectRatioEnforcement = Fixed`) and draw `512x288` / `320x180` / `400x180` backgrounds, producing black letterbox bars on 4:3 screens.
- *The Supper*, *Midnight Scenes 1–3*, and *The Librarian* disable letterboxing (`forceAspectRatio = False`) but keep fixed camera height for `180px` widescreen rooms, cropping up to 25% horizontally on 4:3 displays.
- *Uninvited (Unwelcome)* uses 3D URP post-processing (`ProPixelizer` + `Beautify` + `HighlightPlus`) and twin-stick first-person exploration suited to 16:9 ARM64 handhelds like RG Vita PRO.

## Controls

### Point & Click Titles (9 Games)
| Input | Action |
|---|---|
| Left / Right Stick / D-Pad / Touch | Move cursor / tap & drag hotspots |
| `A` or `R2` | Left Click (interact / walk / confirm) |
| `B` or `L2` | Right Click (examine / cancel) |
| `Start` | Escape (Pause menu) |
| `X` | Space |
| `Select` | Tab |
| `Select + Start` | Exit game (PortMaster hotkey) |

### Uninvited (Unwelcome) — First-Person 3D
| Input | Action |
|---|---|
| Left Stick | Move (`WASD`) |
| Right Stick | 360-degree camera look |
| D-Pad / Touchscreen | Pointer cursor (menus & code panels) |
| `A` or `R2` | Left Click (interact) |
| `B` | Right Click |
| `L1` / `L2` | Run (`Shift`) |
| `X` / `Y` / `R1` | Items `1` (Star) / `2` (Deodorant) / `3` (Glasses) |
| `Select` | `E` (Skip intro) |
| `Start` | Escape (Pause / Main Menu) |
| `Select + Start` | Exit game (PortMaster hotkey) |

## What `./build.sh` Does

1. Applies five small upstream fixes to `portmaster-unity` (`patches/`):
   - `pmu-d3d11-2021-2-beta.patch`: supports Unity `2021.2.0b16`'s hybrid inline-parameter D3D11 shader blobs and indexes vertex/pixel matching in `O(|V|+|P|)` so *The Nanny* and *Uninvited* convert in seconds.
   - `pmu-dxbc-vec2-uv-flip.patch`: extends `dxbc::gl_uv_origin` to undo vectorized `vec2(1.0, -1.0) + vec2(0.0, 1.0)` D3D11 UV flips in `RetroLookPro` (`EdgeNoiseEffect_RLPRO`, `VHSEffect_RLPRO`), fixing upside-down frames in *Midnight Scenes 3–5*.
   - `pmu-ggm-joy1-axes.patch`: allows `--rewired-joysticks 1` to register `Joy1Axis1`–`Joy1Axis28` in `InputManager` for non-Rewired games (*Uninvited*).
   - `pmu-host-touch-mouse-fix.patch`: routes touchscreen input through `SOURCE_MOUSE` while mouse pointer mode (`UA_POINTER=1`) is active (plus registers 0-arg `MotionEvent.getTouchMajor()F`/`getTouchMinor()F` for Unity 6000.0+), preventing Unity's `Input.simulateMouseWithTouches` from overriding `Input.mousePosition` and freezing stick/D-pad cursor movement after touchscreen contacts (especially in *The Supper: New Blood*).
   - `mono64-thread-exit.patch`: applies `portmaster-unity`'s Boehm GC `GC_thread_exit_proc` double-unregister guard to `unity-2021.2-mbe`, preventing background pathfinding thread exit crashes in *Uninvited*.
2. Translates Direct3D 11 shaders to OpenGL ES 3.00 (`pmhlslcc`) and compresses textures to Mali ASTC (`pmu convert`).
3. Runs [`OctaviPatcher`](tools/OctaviPatcher/Program.cs) on `Assembly-CSharp.dll` and (when present) `Unity.RenderPipelines.Universal.Runtime.dll`:
   - Disables `SteamManager` and `AchievementManager` Steamworks calls so offline launches never quit or throw exceptions.
   - No-ops desktop-only `Screen.SetResolution` / `Screen.resolutions[0]` scripts while keeping `Escape` pause handlers intact.
   - Guards `RendererLighting.SetPointLightShaderGlobals` denominators (`1/(1-innerRadius)`, `1/(outerAngle-innerAngle)`) against `+Infinity` so URP 2D 360° point lights render properly on ARM Mali GLES3 drivers (fixes black 2D lighting in *The Supper* and URP 2D titles).
   - Applies `--urp-perf` to *Uninvited (Unwelcome)*: skips redundant occluded fullscreen Base cameras in `UniversalRenderPipeline.Render` (the game leaves both scene `Main Camera` and player `FirstPersonCamera` active, rendering every 3D room twice per frame), disables the 49-tap Bokeh `DepthOfField` pass, and switches URP `Bloom` to quarter-res / 3-mip bilinear `BloomLQ` — raising 3D indoor `01_MainHall` performance at `960x540` from ~24 FPS to locked 60 FPS with identical visuals.
   - Injects framerate-independent 360-degree right-stick camera look (`Joy1Axis3` / `Joy1Axis4`) into `AC.PlayerInput.InputGetFreeAim()` for *Uninvited (Unwelcome)*.
4. Applies `asmpatch --only=inputsystem-android` to *Midnight Scenes 6: Among Graves*.
5. Replaces Unity `2021.2+` Windows-only class libraries (`unityjit-win32`) with official Unix BCL assemblies via `pmu winbcl`.
6. Fetches each title's official Unity Android ARM64 player (`libunity.so`, `libmain.so`, managed modules, and Unity `2023.1` MemoryAdvice assets) via `pmu player fetch`.
7. Packs each game into a self-contained PortMaster folder (`<Title>.sh` + `<slug>/`).

## Building

### Prerequisites (Linux x86_64 or arm64 host)
- `.NET 8 SDK` (`dotnet`)
- `Rust` (`cargo`), `gcc`, `g++`, `git`, `curl`
- `innoextract` (when building directly from GOG `.exe` installers)
- **Either** the prebuilt open-source ARM64 runtime archive from GitHub Releases (`Octavi-Navarro-Collection-ARM64-Runtime-*.zip`), **or** Docker with `linux/arm64` binfmt support to compile `ua_host`, `libil2cpp.so`, and all 7 open-source Mono runtimes from source.

### Quick Build (with Prebuilt Open-Source ARM64 Runtime)

```bash
git clone https://github.com/ruslan-k/octavi-navarro-collection-portmaster.git
cd octavi-navarro-collection-portmaster

# Download & extract the open-source ARM64 runtime from GitHub Releases into prebuilt/arm64/
mkdir -p prebuilt/arm64
unzip Octavi-Navarro-Collection-ARM64-Runtime-v0.1.2.zip -d prebuilt/arm64

# Build all available titles in your collection directory:
./build.sh --collection "/path/to/Octavi Navarro"

# Or build specific titles only:
./build.sh --collection "/path/to/Octavi Navarro" --only the-supper,the-librarian
```

### Installing on RG Vita PRO (ROCKNIX)

Copy the generated `<Title>.sh` launcher scripts and `<slug>/` folders from `out/portmaster/` into `/storage/roms/ports/` (TF2) on your RG Vita PRO, then restart EmulationStation or refresh the Ports gamelist.

Saves are stored inside each port's `data/` folder (`<slug>/data/`).

## License

Repository scripts, configs, and `OctaviPatcher` are licensed under the [MIT License](LICENSE). See [THIRD_PARTY_LICENSES.md](THIRD_PARTY_LICENSES.md) for upstream open-source runtime licenses.
