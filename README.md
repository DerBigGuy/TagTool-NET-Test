# TagTool (Halo 3 Reloaded / Xbox 360 Gen3 Fork)

> **Forked from [MtnDewIt/TagTool-NET-Test](https://github.com/MtnDewIt/TagTool-NET-Test)**  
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
  - Converts Halo: MCC / H3EK Halo 3 `.map` files into standalone Xbox 360 Halo 3 v11 map bundles (`.map` + big-endian `.mapinfo` BLF + preview `.png`) for Halo 3 Reloaded (Modded Maps mode).
  - Automatically replaces stock Halo 3 tags with their authentic retail Xbox 360 donor counterparts (filtering out stripped campaign stubs) while converting MCC-exclusive/custom tags (including Halo 3: ODST weapons such as the Automag, Silenced SMG, and Brute Plasma Rifle).
  - Pulls MCC-exclusive audio directly from H3EK/MCC FMOD `.fsb` banks and encodes it to Xbox 360 XMA1.
  - Converts MCC render geometry, Havok MOPP collision/physics, animations, Xenos-tiled bitmaps, inline `Lbsp -> sLdT` lightmaps, airprobes, CHUD sprite sheets (1:1 retail sizing + MCC-to-360 flag/input remapping), `Effect`/`Item`/`Unit` split MCC flags, and MCC PBR shaders (`cook_torrance_pbr_maps`) into retail Xbox 360 equivalents.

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

## Credits

- Upstream [MtnDewIt/TagTool-NET-Test](https://github.com/MtnDewIt/TagTool-NET-Test) and all [TheGuardians/TagTool](https://github.com/TheGuardians/TagTool) contributors.
- No retail, MCC, or copyrighted Halo assets (`.map`, `.xex`, `.iso`, `.fsb`) are included in this repository or its releases.
