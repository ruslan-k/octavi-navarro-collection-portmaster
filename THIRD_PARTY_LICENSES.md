# Third-Party Licenses

This repository contains only original build scripts, launcher templates, PortMaster
metadata, and the `OctaviPatcher` C# IL patcher (MIT License). No copyrighted game
assets, artwork, or proprietary Unity player binaries (`libunity.so`, `libmain.so`)
are included.

The optional prebuilt ARM64 runtime release archive (`Octavi-Navarro-Collection-ARM64-Runtime-*.zip`)
contains only open-source binaries built from the following upstream projects:

- **portmaster-unity** (`ua_host`, `libil2cpp.so` Mono64 bridge, `pmu`, `asmpatch`)
  - Upstream: https://github.com/wild1walker/portmaster-unity
  - License: MIT / Apache-2.0 / BSD-3-Clause (see upstream `THIRD_PARTY.md`)
- **Unity-Technologies/mono** (`libmonobdwgc-2.0.so`, `libMonoPosixHelper.so`, `libmono-native.so`
  for branches `unity-2019.3-mbe`, `unity-2019.4-mbe`, `unity-2021.2-mbe`, `unity-2021.3-mbe`,
  `unity-2023.1-mbe`, `unity-6000.0-mbe`, and `unity-6000.3-mbe`)
  - Upstream: https://github.com/Unity-Technologies/mono
  - License: MIT (with Boehm GC & CoreFX components under MIT/BSD licenses)
- **HLSLcc** (`pmhlslcc`, host build tool only)
  - Upstream: https://github.com/Unity-Technologies/HLSLcc
  - License: MIT
- **Mono.Cecil** (NuGet build dependency of `OctaviPatcher`)
  - Upstream: https://github.com/jbevain/cecil
  - License: MIT

The official Unity Android player binaries (`libunity.so`, `libmain.so`, managed engine
modules, and Linux BCL assemblies for Unity 2021.2+) are downloaded directly from
Unity Technologies' public servers on the user's machine during `./build.sh`.
