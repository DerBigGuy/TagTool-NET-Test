# TagTool (Halo 3 Reloaded / Xbox 360 Gen3 Fork)

> **Forked from [MtnDewIt/TagTool-NET-Test](https://github.com/MtnDewIt/TagTool-NET-Test)**, which builds on the original **[TheGuardians/TagTool](https://github.com/TheGuardians/TagTool)** ([GPL-3.0](https://github.com/TheGuardians/TagTool?tab=GPL-3.0-1-ov-file)).  
> This fork extends upstream TagTool with native Xbox 360 Halo 3 (Gen3 v11) `.map` writing and automated Halo: MCC (H3EK) -> Halo 3 Reloaded map conversion (`ConvertMccMap` and `SetCache`).

[![Upstream Build status](https://github.com/TheGuardians/TagTool/actions/workflows/build.yml/badge.svg)](https://github.com/TheGuardians/TagTool/actions)
[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/MtnDewIt/TagTool-NET-Test)

A command-line tool designed to aid in the research and modification of Halo cache files. Upstream supports Gen3 (Halo 3, Halo 3: ODST, partial Reach) and Halo Online (`ms23` and newer).

---

## What This Fork Adds

- **Native Xbox 360 Halo 3 (Gen3 v11) Cache Writing:**
  - Tag allocation, serialization, resource page creation/pruning, string table expansion, salted SHA-1 page signing, and Halo 3 map header checksum calculation (`Halo3Checksum`).
  - Native Xbox 360 XMA1 audio encoding (`Xma1Encoder`) + `ugh!` sound gestalt merging.
- **`SetCache` Command:**
  - Persistently links your Halo 3 Reloaded `mods\maps` folder (saved in `cache_dir.txt` next to `TagTool.exe`) so `ConvertMccMap` writes converted map bundles directly where Halo 3 Reloaded expects them.
- **`ConvertMccMap` Command:**
  - Converts Halo: MCC / H3EK Halo 3 `.map` files into standalone Xbox 360 Halo 3 v11 map bundles (`.map` + big-endian `.mapinfo` BLF + preview `.png`/`.jpg`) for Halo 3 Reloaded (Modded Maps mode).
  - Automatically replaces stock Halo 3 tags with their authentic retail Xbox 360 donor counterparts (filtering out stripped campaign stubs) while natively converting non-stock H3EK / MCC-exclusive assets (ODST weapons, custom weapons/vehicles/bipeds/grenades, Saber/HO `s3d_*` assets, etc.).
  - Auto-syncs custom non-retail `matg` (`PlayerRepresentation`, `Grenades`) and `mulg` (`GameVariantWeapons`, `GameVariantVehicles`) overrides, and upgrades shared `unic` string lists and CHUD sprite sheets in-place when MCC adds extra entries.
  - Full H3EK `rmdf`-accurate shader template resolution across all 12 shader families (`shader`, `halogram`, `terrain`, `water`, `decal`, `particle`, `foliage`, `custom`, `cortana`, `beam`, `contrail`, `light_volume`), MCC PBR (`cook_torrance_pbr_maps` / `car_paint`) scalar calibration, and full Xbox 360 animated shader routing (`EntryPoints` / `Passes` / `RoutingInfo` / BE `Functions` + `QueryableProperties`) rebuilding against retail 360 `rmt2` templates.
  - Native MCC PC DX11 water mesh -> Xbox 360 tessellated water geometry conversion (rebuilds `Unknown1C` + packed MCC `TesselatedWaterParameters` into native 360 `WaterTriangleIndices` + 36-byte `TesselatedWaterParameters` + factor export buffers).
  - Complete Xbox 360 Xenos-tiled bitmap conversion matrix (`Dxt1`, `Dxt3`, `Dxt5`, `Dxn`, `DxnMonoAlpha`, `Ctx1`, `Dxt3a*`, `Dxt5a*`, `A8R8G8B8`, `X8R8G8B8`, `A8`, `Y8`, `AY8`, `A8Y8`, `V8U8`, `V16U16`, `Abgrfp16`, `R5G6B5`, `A1R5G5B5`, `A4R4G4B4`), plus 1:1 retail CHUD mip-stepping.
  - Automatic FMOD `.fsb` -> Xbox 360 XMA1 audio extraction & `ugh!` merging (with automatic 48 kHz -> 44.1 kHz resampling).
  - Full MCC LE -> Xbox 360 BE Halo Script (`HsSyntaxNode`) conversion (remapping script tag `DatumHandle`s and `StringId`s), inline `Lbsp -> sLdT` lightmaps & airprobes, Havok MOPP conversion, `_merged` Z-fighting suppression, and MCC/ODST-only tag-group guards (`cmpu`, `rsod`, `Lbsp`, etc.).
  - Auto-detects Campaign (`SinglePlayer`) vs `Multiplayer` scenarios, H3EK `maps\info\*.mapinfo` metadata, and preview images.

---

## Quick Usage

1. Download the latest x64 Release zip from the **Releases** page and extract it.
2. Launch `TagTool.exe` (you can pass your Halo 3 base map or enter commands directly):
   ```text
   SetCache "C:\Users\<You>\AppData\Local\halo3\mods\maps"
   ConvertMccMap "C:\Program Files (x86)\Steam\steamapps\common\H3EK\maps\warlock.map" --install
   ```
3. Launch Halo 3 Reloaded with **Modded Maps** enabled and select the converted map in Custom Games.

### Building From Source

Requires the .NET 10 SDK (Windows x64) and git submodules initialized (`git clone --recursive`):

```powershell
dotnet build TagTool/TagTool.csproj -c Release
```

---

## Credits & Upstream Projects

- **[TheGuardians/TagTool](https://github.com/TheGuardians/TagTool)** ([GPL-3.0 License](https://github.com/TheGuardians/TagTool?tab=GPL-3.0-1-ov-file)) — Original TagTool project and all upstream contributors who built the Halo cache, tag definition, and porting framework this tool is based on.
- **[MtnDewIt/TagTool-NET-Test](https://github.com/MtnDewIt/TagTool-NET-Test)** — Direct upstream .NET fork from which this repository was forked.

## Contributors (Halo 3 Reloaded Fork)

- **[DerBigGuy](https://github.com/DerBigGuy)** — Fork maintainer, direction, in-game testing, and Halo 3 Reloaded integration.
- **Antigravity (Google DeepMind)** — AI coding assistance (Xbox 360 Gen3 `.map` writer, `ConvertMccMap` / `SetCache`, H3EK shader/bitmap/script/audio porting, and bug fixes).

## License & Disclaimer

- Licensed under the **GNU General Public License v3.0 (GPL-3.0)** in accordance with upstream [TheGuardians/TagTool](https://github.com/TheGuardians/TagTool?tab=GPL-3.0-1-ov-file). See [LICENSE](LICENSE) for full terms.
- No retail, MCC, or copyrighted Halo assets (`.map`, `.xex`, `.iso`, `.fsb`) are included in this repository or its releases.
