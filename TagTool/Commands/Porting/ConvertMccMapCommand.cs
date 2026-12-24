using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using TagTool.Audio;
using TagTool.Audio.Bank;
using TagTool.Audio.Converter;
using TagTool.Audio.Utils;
using TagTool.Bitmaps;
using TagTool.Bitmaps.Utils;
using TagTool.BlamFile;
using TagTool.BlamFile.Chunks;
using TagTool.Cache;
using TagTool.Cache.Gen3;
using TagTool.Cache.Gen3.Headers;
using TagTool.Cache.Resources;
using TagTool.Commands.Common;
using TagTool.Common;
using TagTool.Direct3D.D3D9;
using TagTool.Direct3D.D3D9x;
using TagTool.Geometry;
using TagTool.Geometry.BspCollisionGeometry;
using TagTool.Havok;
using TagTool.IO;
using TagTool.Scripting;
using TagTool.Serialization;
using TagTool.Shaders;
using TagTool.Shaders.ShaderFunctions;
using TagTool.Tags;
using TagTool.Tags.Definitions;
using TagTool.Tags.Definitions.Common;
using TagTool.Tags.Resources;

namespace TagTool.Commands.Porting
{
    public class ConvertMccMapCommand : Command
    {
        private readonly GameCache _openCache;

        public ConvertMccMapCommand(GameCache cache) : base(
            true,
            "ConvertMccMap",
            "Converts a Halo: MCC (H3EK) Halo 3 .map into an Xbox 360 Halo 3 v11 bundle for Halo 3 Reloaded.",
            "ConvertMccMap [mccMapPath] [outputDir] [--install] [--base <360.map>] [--halo3-dir <dir>] [--disc-maps <dir>] [--xex <default.xex>] [--donor-dir <dir>] [--fmod-dir <dir>] [--stem <name>] [--map-id <id>] [--verbose]",
            "Converts a Halo: MCC Halo 3 map (compiled with H3EK) into a native Xbox 360 Halo 3 v11\n" +
            ".map + big-endian .mapinfo + preview .png ready for Halo 3 Reloaded (beta, Modded Maps).\n\n" +
            "Stock Xbox 360 tags are automatically reused from the base map or copied verbatim from\n" +
            "your retail Xbox 360 Halo 3 disc/DLC donor maps. Map-unique and MCC-exclusive tags\n" +
            "(BSP, lightmaps, bitmaps, geometry, animations, shaders, ODST weapons, FMOD audio)\n" +
            "are converted automatically to native Xbox 360 Halo 3 formats.\n\n" +
            "Examples:\n" +
            "  ConvertMccMap \"C:\\Program Files (x86)\\Steam\\steamapps\\common\\H3EK\\maps\\resuscitation.map\"\n" +
            "  ConvertMccMap \"C:\\Program Files (x86)\\Steam\\steamapps\\common\\H3EK\\maps\\warlock.map\" --install\n" +
            "  ConvertMccMap --install   (when an MCC Halo 3 .map is already open in TagTool)\n\n" +
            "Options:\n" +
            "  --install           Also copy output .map, .mapinfo, and .png into <halo3-dir>\\mods\\maps\\\n" +
            "  --base <path>       Base retail 360 .map (default: auto-detected sandbox.map or riverworld.map)\n" +
            "  --halo3-dir <dir>   Halo 3 Reloaded data directory (default: %LOCALAPPDATA%\\halo3)\n" +
            "  --disc-maps <dir>   Retail 360 disc maps folder (default: <halo3-dir>\\disc\\maps)\n" +
            "  --xex <path>        Retail 360 default.xex for SHA-1 page signing (default: <halo3-dir>\\disc\\default.xex)\n" +
            "  --donor-dir <dir>   Extra retail 360 donor map directory (repeatable)\n" +
            "  --fmod-dir <dir>    Extra MCC/H3EK FMOD sound bank directory (repeatable; auto-detected if present)\n" +
            "  --stem <name>       Override output filename stem (default: source map filename)\n" +
            "  --map-id <int>      Override Scenario MapId (default: keep MCC MapId)\n" +
            "  --verbose           Print detailed per-tag porting diagnostics\n")
        {
            _openCache = cache;
        }

        public override object Execute(List<string> args)
        {
            string halo3Dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "halo3");
            if (!Directory.Exists(halo3Dir))
            {
                string userProfileHalo3 = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AppData", "Local", "halo3");
                if (Directory.Exists(userProfileHalo3))
                    halo3Dir = userProfileHalo3;
            }
            string mccMapPath = null;
            string outputDir = null;
            string baseRetailMapPath = null;
            string discMapsDir = null;
            string defaultXexPath = null;
            string mapStemOverride = null;
            int? mapIdOverride = null;
            bool verbose = false;
            bool installToMods = false;
            var extraDonorDirs = new List<string>();
            var extraFmodDirs = new List<string>();
            var positional = new List<string>();

            for (int i = 0; i < args.Count; i++)
            {
                string raw = args[i].Trim('"');
                if (raw.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                    raw.Equals("/?", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine(Usage);
                    Console.WriteLine();
                    Console.WriteLine(HelpMessage);
                    return true;
                }

                string key = raw;
                string inlineVal = null;
                int eq = raw.IndexOf('=');
                if (raw.StartsWith("--") && eq > 2)
                {
                    key = raw.Substring(0, eq);
                    inlineVal = raw.Substring(eq + 1).Trim('"');
                }

                string NextVal(string flagName)
                {
                    if (inlineVal != null) return inlineVal;
                    if (i + 1 >= args.Count)
                        throw new ArgumentException($"Missing value for {flagName}");
                    return args[++i].Trim('"');
                }

                switch (key.ToLowerInvariant())
                {
                    case "--install":
                        installToMods = true;
                        break;
                    case "--verbose":
                    case "-v":
                        verbose = true;
                        break;
                    case "--base":
                        baseRetailMapPath = NextVal("--base");
                        break;
                    case "--halo3-dir":
                        halo3Dir = NextVal("--halo3-dir");
                        break;
                    case "--disc-maps":
                        discMapsDir = NextVal("--disc-maps");
                        break;
                    case "--xex":
                        defaultXexPath = NextVal("--xex");
                        break;
                    case "--donor-dir":
                        extraDonorDirs.Add(NextVal("--donor-dir"));
                        break;
                    case "--fmod-dir":
                        extraFmodDirs.Add(NextVal("--fmod-dir"));
                        break;
                    case "--stem":
                        mapStemOverride = NextVal("--stem");
                        break;
                    case "--map-id":
                        if (!int.TryParse(NextVal("--map-id"), out int parsedId))
                            return new TagToolError(CommandError.ArgInvalid, "Invalid integer for --map-id");
                        mapIdOverride = parsedId;
                        break;
                    default:
                        if (raw.StartsWith("--"))
                            return new TagToolError(CommandError.ArgInvalid, $"Unknown option: {raw}");
                        positional.Add(raw);
                        break;
                }
            }

            // Determine source MCC .map path (either explicit arg or currently-open MCC cache)
            GameCacheGen3 openMcc = _openCache as GameCacheGen3;
            bool hasOpenMcc = openMcc != null && openMcc.Platform == CachePlatform.MCC && openMcc.CacheFile != null;

            if (positional.Count == 0)
            {
                if (hasOpenMcc)
                    mccMapPath = openMcc.CacheFile.FullName;
                else
                    return new TagToolError(CommandError.ArgCount, "Specify an MCC Halo 3 .map path, or open an MCC .map first.\nUsage: " + Usage);
            }
            else if (positional.Count == 1)
            {
                if (hasOpenMcc && !positional[0].EndsWith(".map", StringComparison.OrdinalIgnoreCase) && !File.Exists(positional[0]))
                {
                    mccMapPath = openMcc.CacheFile.FullName;
                    outputDir = positional[0];
                }
                else
                {
                    mccMapPath = positional[0];
                }
            }
            else
            {
                mccMapPath = positional[0];
                outputDir = positional[1];
            }

            mccMapPath = Path.GetFullPath(mccMapPath);
            if (!File.Exists(mccMapPath))
                return new TagToolError(CommandError.FileNotFound, $"Source MCC map not found: {mccMapPath}");

            discMapsDir ??= Path.Combine(halo3Dir, "disc", "maps");
            defaultXexPath ??= Path.Combine(halo3Dir, "disc", "default.xex");

            if (string.IsNullOrWhiteSpace(baseRetailMapPath))
            {
                // Inspect the MCC map header to auto-select a matching Campaign vs Multiplayer retail 360 base map
                bool isSinglePlayerMcc = false;
                try
                {
                    var probeMcc = GameCache.Open(new FileInfo(mccMapPath)) as GameCacheGen3;
                    if (probeMcc?.BaseMapFile?.Header is CacheFileHeaderHalo3 ph)
                        isSinglePlayerMcc = (short)ph.ScenarioType == (short)ScenarioMapType.SinglePlayer;
                }
                catch { }

                string[] baseCandidates = isSinglePlayerMcc
                    ? new[]
                    {
                        Path.Combine(discMapsDir, "010_jungle.map"),
                        Path.Combine(discMapsDir, "020_base.map"),
                        Path.Combine(halo3Dir, "dlc", "odst_mythic", "sandbox.map"),
                        Path.Combine(discMapsDir, "riverworld.map")
                    }
                    : new[]
                    {
                        Path.Combine(discMapsDir, "chill.map"),
                        Path.Combine(discMapsDir, "salvation.map"),
                        Path.Combine(discMapsDir, "guardian.map"),
                        Path.Combine(halo3Dir, "dlc", "odst_mythic", "sandbox.map"),
                        Path.Combine(discMapsDir, "sandbox.map"),
                        Path.Combine(discMapsDir, "riverworld.map")
                    };
                baseRetailMapPath = baseCandidates.FirstOrDefault(File.Exists);
                if (baseRetailMapPath == null && Directory.Exists(discMapsDir))
                {
                    baseRetailMapPath = Directory.GetFiles(discMapsDir, "*.map")
                        .FirstOrDefault(f =>
                        {
                            string fn = Path.GetFileName(f).ToLowerInvariant();
                            return fn != "shared.map" && fn != "campaign.map" && fn != "mainmenu.map";
                        });
                }
            }

            if (string.IsNullOrWhiteSpace(baseRetailMapPath) || !File.Exists(baseRetailMapPath))
                return new TagToolError(CommandError.FileNotFound,
                    $"Base retail Xbox 360 map not found (checked {halo3Dir}). Pass --base <path> or --halo3-dir <dir>.");
            if (!Directory.Exists(discMapsDir))
                return new TagToolError(CommandError.DirectoryNotFound,
                    $"Retail Xbox 360 disc maps directory not found: {discMapsDir}. Pass --disc-maps <dir>.");
            if (!File.Exists(defaultXexPath))
                return new TagToolError(CommandError.FileNotFound,
                    $"Retail Xbox 360 default.xex not found: {defaultXexPath}. Pass --xex <path>.");

            string derivedStem = string.IsNullOrWhiteSpace(mapStemOverride)
                ? Path.GetFileNameWithoutExtension(mccMapPath).ToLowerInvariant()
                : mapStemOverride.ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(outputDir))
            {
                string configuredCacheDir = SetCacheCommand.GetConfiguredCacheDirectory();
                if (!string.IsNullOrWhiteSpace(configuredCacheDir))
                {
                    outputDir = configuredCacheDir;
                    Console.WriteLine($"Using linked SetCache folder: {outputDir}");
                }
                else
                {
                    outputDir = Path.Combine(Directory.GetCurrentDirectory(), derivedStem + "-h3reloaded");
                }
            }
            outputDir = Path.GetFullPath(outputDir);

            // Auto-discover retail Xbox 360 donor directories (disc\maps + all dlc\* folders + base map folder + --donor-dir)
            var donorDirList = new List<string>();
            void AddDonorDir(string d)
            {
                if (string.IsNullOrWhiteSpace(d) || !Directory.Exists(d)) return;
                string full = Path.GetFullPath(d);
                if (!donorDirList.Contains(full, StringComparer.OrdinalIgnoreCase))
                    donorDirList.Add(full);
            }
            AddDonorDir(discMapsDir);
            string dlcRoot = Path.Combine(halo3Dir, "dlc");
            if (Directory.Exists(dlcRoot))
            {
                if (Directory.GetFiles(dlcRoot, "*.map").Length > 0)
                    AddDonorDir(dlcRoot);
                foreach (var sub in Directory.GetDirectories(dlcRoot).OrderBy(s => s))
                {
                    if (Directory.GetFiles(sub, "*.map").Length > 0)
                        AddDonorDir(sub);
                }
            }
            AddDonorDir(Path.GetDirectoryName(baseRetailMapPath));
            foreach (var d in extraDonorDirs)
                AddDonorDir(d);

            try
            {
                RunConversion(
                    MccMapPath: mccMapPath,
                    BaseRetailMapPath: Path.GetFullPath(baseRetailMapPath),
                    DiscMapsDir: Path.GetFullPath(discMapsDir),
                    DefaultXexPath: Path.GetFullPath(defaultXexPath),
                    RetailDonorDirs: donorDirList.ToArray(),
                    ExtraFmodDirs: extraFmodDirs.ToArray(),
                    OutputDir: outputDir,
                    MapStemOverride: mapStemOverride,
                    MapIdOverride: mapIdOverride,
                    Verbose: verbose);

                if (installToMods)
                {
                    string modsMapsDir = Path.GetFullPath(Path.Combine(halo3Dir, "mods", "maps"));
                    if (outputDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Equals(modsMapsDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
                    {
                        Console.WriteLine($"Converted map bundle already written directly into: {modsMapsDir}");
                    }
                    else
                    {
                        string modsInfoDir = Path.Combine(modsMapsDir, "info");
                        string modsImagesDir = Path.Combine(modsMapsDir, "images");
                        Directory.CreateDirectory(modsMapsDir);
                        Directory.CreateDirectory(modsInfoDir);
                        Directory.CreateDirectory(modsImagesDir);

                        string srcMap = Path.Combine(outputDir, derivedStem + ".map");
                        string srcInfo = Path.Combine(outputDir, "info", derivedStem + ".mapinfo");

                        File.Copy(srcMap, Path.Combine(modsMapsDir, derivedStem + ".map"), overwrite: true);
                        if (File.Exists(srcInfo))
                            File.Copy(srcInfo, Path.Combine(modsInfoDir, derivedStem + ".mapinfo"), overwrite: true);
                        foreach (var ext in new[] { ".png", ".jpg", ".jpeg" })
                        {
                            string srcImg = Path.Combine(outputDir, "images", derivedStem + ext);
                            if (File.Exists(srcImg))
                                File.Copy(srcImg, Path.Combine(modsImagesDir, derivedStem + ext), overwrite: true);
                        }

                        Console.WriteLine($"Installed converted map bundle into: {modsMapsDir}");
                    }
                }

                return true;
            }
            catch (Exception ex) when (!Debugger.IsAttached)
            {
                return new TagToolError(CommandError.CustomError, $"ConvertMccMap failed: {ex.Message}\n{ex.StackTrace}");
            }
        }

        private static void RunConversion(
            string MccMapPath,
            string BaseRetailMapPath,
            string DiscMapsDir,
            string DefaultXexPath,
            string[] RetailDonorDirs,
            string[] ExtraFmodDirs,
            string OutputDir,
            string MapStemOverride,
            int? MapIdOverride,
            bool Verbose)
        {
            // Keep MccFallbackTags empty so MCC-exclusive tags (including ODST weapons: automag,
            // smg_silenced, plasma_rifle_red, custom vehicles, props, etc.) port natively with
            // converted geometry, animations, bitmaps, shaders, and FMOD -> XMA1 sounds!
            var MccFallbackTags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // =============================================================================
            // ENTRY POINT
            // =============================================================================
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            string mapStem = string.IsNullOrWhiteSpace(MapStemOverride)
                ? Path.GetFileNameWithoutExtension(MccMapPath).ToLowerInvariant()
                : MapStemOverride.ToLowerInvariant();

            Directory.CreateDirectory(OutputDir);
            Directory.CreateDirectory(Path.Combine(OutputDir, "info"));
            Directory.CreateDirectory(Path.Combine(OutputDir, "images"));

            string outMapPath = Path.Combine(OutputDir, mapStem + ".map");
            string outMapInfoPath = Path.Combine(OutputDir, "info", mapStem + ".mapinfo");
            string outImagePath = Path.Combine(OutputDir, "images", mapStem + ".png");

            Console.WriteLine("======================================================================");
            Console.WriteLine($"MCC -> Halo 3 Reloaded (Xbox 360 v11) Converter");
            Console.WriteLine($"  Source MCC map : {MccMapPath}");
            Console.WriteLine($"  Base 360 map   : {BaseRetailMapPath}");
            Console.WriteLine($"  Output map     : {outMapPath}");
            Console.WriteLine("======================================================================");

            // 1. Copy base retail Xbox 360 map to output path
            Console.WriteLine("\n[1/7] Copying base retail Xbox 360 map...");
            File.Copy(BaseRetailMapPath, outMapPath, overwrite: true);

            var mcc = GameCache.Open(new FileInfo(MccMapPath)) as GameCacheGen3;
            if (mcc == null || mcc.Platform != CachePlatform.MCC || mcc.Version != CacheVersion.Halo3Retail)
                throw new InvalidOperationException(
                    $"Source map must be a Halo: MCC Halo 3 (H3EK) .map file (got Version={mcc?.Version}, Platform={mcc?.Platform}).");
            var dest = (GameCacheGen3)GameCache.Open(new FileInfo(outMapPath));
            if (!dest.IsWritable)
                throw new InvalidOperationException("Base retail map is not writable in TagTool.");

            // Wire disc shared.map / mainmenu.map / campaign.map into a cache so DLC maps can read shared resources
            var sharedCachesByName = new Dictionary<string, GameCacheGen3>(StringComparer.OrdinalIgnoreCase);
            foreach (var sharedName in new[] { "shared.map", "mainmenu.map", "campaign.map" })
            {
                string sp = Path.Combine(DiscMapsDir, sharedName);
                if (File.Exists(sp))
                    sharedCachesByName[sharedName] = (GameCacheGen3)GameCache.Open(new FileInfo(sp));
            }
            void AttachSharedCaches(GameCacheGen3 cache)
            {
                foreach (var kv in sharedCachesByName)
                {
                    string key = Path.Combine(cache.Directory.FullName, kv.Key);
                    if (!cache.SharedCacheFiles.ContainsKey(key))
                        cache.SharedCacheFiles[key] = kv.Value;
                }
            }
            AttachSharedCaches(dest);

            // 2. Index retail Xbox 360 donor maps (disc maps first, then DLC maps)
            Console.WriteLine("[2/7] Indexing retail Xbox 360 donor maps...");
            var donorCaches = new Dictionary<string, GameCacheGen3>(StringComparer.OrdinalIgnoreCase);
            var donorValidResourceTags = new Dictionary<GameCacheGen3, HashSet<int>>();
            var donorStrippedTags = new Dictionary<GameCacheGen3, HashSet<int>>();
            var retailTagDonor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var retailTagHasValidResources = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            var retailRmt2Donor = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var destTagIndex = new Dictionary<string, CachedTagGen3>(StringComparer.OrdinalIgnoreCase);

            foreach (var t in dest.TagCacheGen3.Instances)
            {
                if (t != null && t.GroupIndex >= 0 && !string.IsNullOrEmpty(t.Name))
                {
                    string key = $"{t.Name}.{t.Group.Tag}";
                    if (!destTagIndex.ContainsKey(key))
                        destTagIndex[key] = t;
                }
            }

            // Detect stripped stub tags in the base retail 360 map (e.g. chill.map's unused icicle_06_inch.mode,
            // shade.mode, flood_chips.pmdf, snow decals whose TagResource slot is Invalid/TypeIdx=-1) so we NEVER
            // reuse a stripped stub and instead repair it in-place from a healthy retail 360 donor or MCC!
            dest.ResourceCacheGen3.LoadResourceCache();
            var destValidResTags = new HashSet<int>();
            var destInitRg = dest.ResourceCacheGen3.ResourceGestalt;
            var destInitRl = dest.ResourceCacheGen3.ResourceLayoutTable;
            if (destInitRg != null && destInitRl != null)
            {
                foreach (var tr in destInitRg.TagResources)
                {
                    if (tr?.ParentTag == null || tr.ResourceTypeIndex < 0 ||
                        tr.SegmentIndex < 0 || tr.SegmentIndex >= destInitRl.Sections.Count) continue;
                    var sec = destInitRl.Sections[tr.SegmentIndex];
                    if (sec.RequiredPageIndex >= 0 || sec.OptionalPageIndex >= 0)
                        destValidResTags.Add(tr.ParentTag.Index);
                }
            }
            var destStrippedStubs = new HashSet<int>();
            foreach (var t in dest.TagCacheGen3.Instances)
            {
                if (t == null || t.GroupIndex < 0 || string.IsNullOrEmpty(t.Name)) continue;
                string g = t.Group.Tag.ToString();
                if (g != "mode" && g != "pmdf" && g != "jmad" && g != "bitm") continue;
                if (!destValidResTags.Contains(t.Index))
                    destStrippedStubs.Add(t.Index);
            }

            foreach (var dir in RetailDonorDirs)
            {
                if (!Directory.Exists(dir)) continue;
                foreach (var file in Directory.GetFiles(dir, "*.map")
                    .OrderBy(f => Path.GetFileName(f).Equals("mainmenu.map", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ThenBy(f => f))
                {
                    string fn = Path.GetFileName(file).ToLowerInvariant();
                    if (fn == "shared.map" || fn == "campaign.map") continue;
                    var g = (GameCacheGen3)GameCache.Open(new FileInfo(file));
                    if (g.Platform != CachePlatform.Original) continue;
                    AttachSharedCaches(g);
                    g.ResourceCacheGen3.LoadResourceCache();
                    donorCaches[file] = g;

                    // Track which tags in this donor map have valid paged resources vs stripped/unpaged stubs
                    // (e.g. 005_intro.map has hanging_vines_climbers.mode with 0 resources; 050_floodvoi.map has autoturret with req=-1/opt=-1)
                    var strippedTags = new HashSet<int>();
                    var validResourceTags = new HashSet<int>();
                    var drg = g.ResourceCacheGen3.ResourceGestalt;
                    var drl = g.ResourceCacheGen3.ResourceLayoutTable;
                    if (drg?.TagResources != null && drl?.Sections != null)
                    {
                        foreach (var r in drg.TagResources)
                        {
                            if (r?.ParentTag == null) continue;
                            bool hasPage = r.ResourceTypeIndex >= 0 &&
                                           r.SegmentIndex >= 0 && r.SegmentIndex < drl.Sections.Count &&
                                           (drl.Sections[r.SegmentIndex].RequiredPageIndex >= 0 || drl.Sections[r.SegmentIndex].OptionalPageIndex >= 0);
                            if (hasPage && r.Flags != ResourceData.ResourceDataFlags.Invalid)
                                validResourceTags.Add(r.ParentTag.Index);
                            else
                                strippedTags.Add(r.ParentTag.Index);
                        }
                    }
                    donorValidResourceTags[g] = validResourceTags;
                    donorStrippedTags[g] = strippedTags;

                    foreach (var t in g.TagCacheGen3.Instances)
                    {
                        if (t == null || t.GroupIndex < 0 || string.IsNullOrEmpty(t.Name)) continue;
                        string grp = t.Group.Tag.ToString();
                        string key = $"{t.Name}.{grp}";
                        bool needsResource = grp == "mode" || grp == "bitm" || grp == "jmad" || grp == "pmdf";
                        bool isValid = !strippedTags.Contains(t.Index) && (!needsResource || validResourceTags.Contains(t.Index));
                        if (!retailTagDonor.ContainsKey(key) || (isValid && !retailTagHasValidResources[key]))
                        {
                            retailTagDonor[key] = file;
                            retailTagHasValidResources[key] = isValid;
                        }
                        if (grp == "rmt2" && !retailRmt2Donor.ContainsKey(t.Name))
                            retailRmt2Donor[t.Name] = file;
                    }
                }
            }
            Console.WriteLine($"  Indexed {donorCaches.Count} retail 360 maps: {retailTagDonor.Count} unique tags, {retailRmt2Donor.Count} rmt2 templates.");

            // =============================================================================
            // HELPER: Xenos (Xbox 360) Texture Tiling + D3DFormat Construction
            // Ported directly from Halo 3 Reloaded port/data/texture_convert.cpp
            // =============================================================================
            uint AlignUp(uint v, uint a) => (v + a - 1u) & ~(a - 1u);
            uint Log2Ceil(uint v) { uint r = 0; while ((1u << (int)r) < v) r++; return r; }
            uint Log2Floor(uint v) { uint r = 0; while ((v >>= 1) != 0) r++; return r; }
            uint NextPow2(uint v) => 1u << (int)Log2Ceil(v);

            uint XenosTiledCombine(uint outerInnerBytes, uint bank, uint pipe, uint yLsb)
            {
                return (yLsb << 4) | (pipe << 6) | (bank << 11) | (outerInnerBytes & 0xFu) |
                       (((outerInnerBytes >> 4) & 1u) << 5) | (((outerInnerBytes >> 5) & 7u) << 8) |
                       ((outerInnerBytes >> 8) << 12);
            }

            uint XenosTiledOffset2D(uint x, uint y, uint pitchBlocks, uint bpbLog2)
            {
                uint outer = ((y >> 5) * (pitchBlocks >> 5) + (x >> 5)) << 6;
                uint inner = (((y >> 1) & 7u) << 3) | (x & 7u);
                uint bytes = (outer | inner) << (int)bpbLog2;
                uint bank = (y >> 4) & 1u;
                uint pipe = ((x >> 3) & 3u) ^ (((y >> 3) & 1u) << 1);
                return XenosTiledCombine(bytes, bank, pipe, y & 1u);
            }

            uint XenosTiledOffset3D(uint x, uint y, uint z, uint pitchBlocks, uint heightBlocks, uint bpbLog2)
            {
                uint outer = ((((z >> 2) * (heightBlocks >> 4) + (y >> 4)) * (pitchBlocks >> 5)) + (x >> 5)) << 7;
                uint inner = ((z & 3u) << 5) | (((y >> 1) & 3u) << 3) | (x & 7u);
                uint bytes = (outer | inner) << (int)bpbLog2;
                uint bank = ((y >> 3) ^ (z >> 2)) & 1u;
                uint pipe = ((x >> 3) & 3u) ^ (bank << 1);
                return XenosTiledCombine(bytes, bank, pipe, y & 1u);
            }

            uint GetPackedMipLevel(uint width, uint height)
            {
                uint log2Size = Log2Ceil(Math.Min(width, height));
                return log2Size > 4 ? log2Size - 4 : 0;
            }

            void GetPackedMipOffset(uint width, uint height, uint depth, uint blockWidth, uint blockHeight, uint level,
                out uint xBlocks, out uint yBlocks, out uint zBlocks)
            {
                uint log2Width = Log2Ceil(width);
                uint log2Height = Log2Ceil(height);
                uint log2Size = Math.Min(log2Width, log2Height);
                xBlocks = yBlocks = zBlocks = 0;
                if (log2Size > 4 + level) return;
                uint packedBase = log2Size > 4 ? log2Size - 4 : 0;
                uint packed = level - packedBase;
                uint x = 0, y = 0, z = 0;
                if (packed < 3)
                {
                    if (log2Width > log2Height) y = 16u >> (int)packed;
                    else x = 16u >> (int)packed;
                }
                else
                {
                    uint offset;
                    if (log2Width > log2Height)
                    {
                        offset = (1u << (int)(log2Width - packedBase)) >> (int)(packed - 2);
                        x = offset;
                    }
                    else
                    {
                        offset = (1u << (int)(log2Height - packedBase)) >> (int)(packed - 2);
                        y = offset;
                    }
                    if (offset < 4)
                    {
                        uint log2Depth = Log2Ceil(depth);
                        z = log2Depth > 1 + level ? (log2Depth - level) * 4 : 4;
                    }
                }
                xBlocks = x / blockWidth;
                yBlocks = y / blockHeight;
                zBlocks = z;
            }

            (int d3dFormat, uint blockW, uint blockH, uint bpb, int endianSwapUnit) GetXbox360D3DFormat(BitmapFormat fmt, BitmapImageCurve curve)
            {
                // On Xbox 360 Halo 3, sRGB, xRGB, and Unknown diffuse curves all use hardware gamma signs (0x7E00);
                // only Linear (and Gamma2) use linear signs.
                bool srgb = (curve == BitmapImageCurve.sRGB || curve == BitmapImageCurve.xRGB || curve == BitmapImageCurve.Unknown);
                // D3DFORMAT layout: format[0..5] | endian[6..7] | tiled[8] | signs[9..16] | swizzle[18..29]
                // Standard RGBA identity swizzle = (0 | 1<<3 | 2<<6 | 3<<9) << 18 = 0x1A200000
                // Gamma RGB (sign=3 for R,G,B; 0 for A) = (3 | 3<<2 | 3<<4) << 9 = 0x00007E00
                // Tiled = 0x100
                switch (fmt)
                {
                    case BitmapFormat.Dxt1:
                        return (srgb ? unchecked((int)0x1A207F73) : unchecked((int)0x1A200152), 4, 4, 8, 2);
                    case BitmapFormat.Dxt3:
                        return (srgb ? unchecked((int)0x1A207F74) : unchecked((int)0x1A200153), 4, 4, 16, 2);
                    case BitmapFormat.Dxt5:
                        return (srgb ? unchecked((int)0x1A207F75) : unchecked((int)0x1A200154), 4, 4, 16, 2);
                    case BitmapFormat.Dxn:
                        return (unchecked((int)0x1A215571), 4, 4, 16, 2);
                    case BitmapFormat.DxnMonoAlpha:
                        return (srgb ? unchecked((int)0x08007F71) : unchecked((int)0x08000171), 4, 4, 16, 2);
                    case BitmapFormat.Ctx1:
                        return (unchecked((int)0x1A21557C), 4, 4, 8, 2);
                    case BitmapFormat.Dxt5a:
                        return (srgb ? unchecked((int)0x1A207F7B) : unchecked((int)0x1A20017B), 4, 4, 8, 2);
                    case BitmapFormat.Dxt5aAlpha:
                        return (srgb ? unchecked((int)0x1C907F7B) : unchecked((int)0x1C90017B), 4, 4, 8, 2);
                    case BitmapFormat.Dxt5aMono:
                        return (srgb ? unchecked((int)0x2A207F7B) : unchecked((int)0x2A20017B), 4, 4, 8, 2);
                    case BitmapFormat.Dxt3aAlpha:
                        return (srgb ? unchecked((int)0x1C907F7A) : unchecked((int)0x1C90017A), 4, 4, 8, 2);
                    case BitmapFormat.Dxt3aMono:
                        return (srgb ? unchecked((int)0x2A207F7A) : unchecked((int)0x2A20017A), 4, 4, 8, 2);
                    case BitmapFormat.A8R8G8B8:
                        return (srgb ? unchecked((int)0x18287FB2) : unchecked((int)0x18280186), 1, 1, 4, 4);
                    case BitmapFormat.X8R8G8B8:
                        return (srgb ? unchecked((int)0x28287FB2) : unchecked((int)0x28280186), 1, 1, 4, 4);
                    case BitmapFormat.A8:
                        return (srgb ? unchecked((int)0x04907F02) : unchecked((int)0x04900102), 1, 1, 1, 1);
                    case BitmapFormat.Y8:
                        return (srgb ? unchecked((int)0x28007F02) : unchecked((int)0x28000102), 1, 1, 1, 1);
                    case BitmapFormat.AY8:
                        return (srgb ? unchecked((int)0x1A207F02) : unchecked((int)0x1A200102), 1, 1, 1, 1);
                    case BitmapFormat.A8Y8:
                        return (srgb ? unchecked((int)0x08007F4A) : unchecked((int)0x0800014A), 1, 1, 2, 2);
                    case BitmapFormat.V8U8:
                        return (unchecked((int)0x2D20AB4A), 1, 1, 2, 2);
                    case BitmapFormat.V16U16:
                        // GPUTEXTUREFORMAT_16_16 (25 = 0x19), signed (0xAA00), tiled (0x100), 8in16 endian (0x40)
                        return (unchecked((int)0x2D20AB59), 1, 1, 4, 2);
                    case BitmapFormat.Abgrfp16:
                        // GPUTEXTUREFORMAT_16_16_16_16_EXPAND (29 = 0x1D), tiled (0x100), 8in16 endian (0x40)
                        return (unchecked((int)0x1A22AB5D), 1, 1, 8, 2);
                    case BitmapFormat.R5G6B5:
                        return (srgb ? unchecked((int)0x28287F44) : unchecked((int)0x28280144), 1, 1, 2, 2);
                    case BitmapFormat.A1R5G5B5:
                        return (srgb ? unchecked((int)0x18287F43) : unchecked((int)0x18280143), 1, 1, 2, 2);
                    case BitmapFormat.A4R4G4B4:
                        return (srgb ? unchecked((int)0x18287F4F) : unchecked((int)0x1828014F), 1, 1, 2, 2);
                    default:
                        throw new NotSupportedException($"Unsupported MCC bitmap format for Xbox 360 conversion: {fmt}");
                }
            }

            byte[] EndianSwapTextureBytes(byte[] src, int unit)
            {
                var dst = new byte[src.Length];
                if (unit == 2)
                {
                    for (int i = 0; i + 1 < src.Length; i += 2)
                    {
                        dst[i] = src[i + 1];
                        dst[i + 1] = src[i];
                    }
                }
                else if (unit == 4)
                {
                    for (int i = 0; i + 3 < src.Length; i += 4)
                    {
                        dst[i] = src[i + 3];
                        dst[i + 1] = src[i + 2];
                        dst[i + 2] = src[i + 1];
                        dst[i + 3] = src[i];
                    }
                }
                else
                {
                    Buffer.BlockCopy(src, 0, dst, 0, src.Length);
                }
                return dst;
            }

            byte[] ConvertBc5SnormToXbox360Dxn(byte[] src)
            {
                // Xbox 360 Xenos GPUTEXTUREFORMAT_DXN with GPUSIGN_BIAS (0x1A215571) stores X in bytes 0..7
                // and Y in bytes 8..15 (same channel order as PC BC5_SNORM — do NOT swap X/Y like ATI2!).
                // Flip only the sign bit (^ 0x80) on the two endpoints of each 8-byte BC4 block so signed
                // [-128..127] converts to biased unsigned [0..255], matching Halo 3 Reloaded's k_transcode_bc5_bias.
                var dst = new byte[src.Length];
                Buffer.BlockCopy(src, 0, dst, 0, src.Length);
                for (int i = 0; i + 15 < dst.Length; i += 16)
                {
                    dst[i + 0] ^= 0x80;
                    dst[i + 1] ^= 0x80;
                    dst[i + 8] ^= 0x80;
                    dst[i + 9] ^= 0x80;
                }
                return dst;
            }

            byte[] ConvertBgraToY8(byte[] bgra, uint w, uint h)
            {
                // Lossless single-channel grayscale extraction for large linear height/parallax/mask maps
                // (4x smaller than A8R8G8B8 with ZERO DXT block artifacts!).
                int px = (int)(w * h);
                var dst = new byte[px];
                for (int i = 0; i < px && i * 4 + 2 < bgra.Length; i++)
                    dst[i] = bgra[i * 4 + 2]; // R channel (identical to G/B for grayscale maps)
                return dst;
            }

            // Pre-scan MCC map bitmaps to detect massive 2K/4K custom maps (e.g. >45 custom textures >1024px)
            // so we preserve full 2048px resolution on primary diffuse/albedo/foliage textures while keeping
            // total pinned RequiredPages comfortably within Halo 3's ~266 MB physical tag-resource pool
            // (ensuring >= 80 MB remains for the LRUV OptionalPage cache so Mip 0 actually stays resident!).
            int mccOversized2kCount = 0;
            using (var probeStream = mcc.OpenCacheRead())
            {
                foreach (var t in mcc.TagCacheGen3.Instances)
                {
                    if (t == null || t.Group.Tag != "bitm") continue;
                    string bk = $"{t.Name}.bitm";
                    if (destTagIndex.ContainsKey(bk) || retailTagDonor.ContainsKey(bk)) continue;
                    try
                    {
                        var probeB = mcc.Deserialize<Bitmap>(probeStream, t);
                        if (probeB?.Images != null && probeB.Images.Count > 0 &&
                            probeB.Images[0].Type == BitmapType.Texture2D &&
                            Math.Max((int)probeB.Images[0].Width, (int)probeB.Images[0].Height) > 1024)
                        {
                            mccOversized2kCount++;
                        }
                    }
                    catch { }
                }
            }
            bool heavy2kMap = mccOversized2kCount > 45;
            bool ultraHeavy2kMap = mccOversized2kCount > 120;
            long usedMccBitmReqBytes = 0;
            // Reserve a generous LRUV OptionalPage pool (>= 55-80 MB) inside Halo 3's ~305 MB tag-resource
            // physical memory budget so Mip 0 actually stays resident instead of thrashing to blurry Mip 1!
            const long ultraHeavy2kDiffBudgetBytes = 70L * 1024 * 1024;
            if (ultraHeavy2kMap)
                Console.WriteLine($"  Detected ultra-heavy 2K+ custom map ({mccOversized2kCount} custom bitmaps >1024px): preserving hero foliage/weapon/character diffuse at 2048px, bulk diffuse/decals at 1024px, and aux maps at 512px so Mip 0 stays resident in Halo 3's LRUV cache.");
            else if (heavy2kMap)
                Console.WriteLine($"  Detected heavy 2K+ custom map ({mccOversized2kCount} custom bitmaps >1024px): keeping diffuse/foliage at up to 2048px and capping secondary aux maps at 1024px to protect LRUV Mip-0 pool.");

            byte[] CompressBgraToDxt5(byte[] bgra, uint w, uint h, bool forceOpaqueAlpha)
            {
                const SquishLib.SquishFlags dxt5Flags =
                    SquishLib.SquishFlags.kDxt5 | SquishLib.SquishFlags.kColourClusterFit | SquishLib.SquishFlags.kSourceBgra;
                if (w >= 4 && h >= 4 && (w % 4) == 0 && (h % 4) == 0)
                {
                    if (forceOpaqueAlpha)
                    {
                        var copy = new byte[bgra.Length];
                        Buffer.BlockCopy(bgra, 0, copy, 0, bgra.Length);
                        for (int p = 3; p < copy.Length; p += 4) copy[p] = 255;
                        return new SquishLib.Compressor(dxt5Flags, copy, (int)w, (int)h).CompressTexture();
                    }
                    return new SquishLib.Compressor(dxt5Flags, bgra, (int)w, (int)h).CompressTexture();
                }
                // Pad sub-4x4 mip tail up to 4x4 by clamping edge pixels so DXT5 has a clean 4x4 block
                uint pw = Math.Max(4u, AlignUp(w, 4u));
                uint ph = Math.Max(4u, AlignUp(h, 4u));
                var padded = new byte[pw * ph * 4];
                for (uint y = 0; y < ph; y++)
                {
                    uint sy = Math.Min(y, h - 1);
                    for (uint x = 0; x < pw; x++)
                    {
                        uint sx = Math.Min(x, w - 1);
                        int srcOff = (int)((sy * w + sx) * 4);
                        int dstOff = (int)((y * pw + x) * 4);
                        if (srcOff + 4 <= bgra.Length)
                        {
                            padded[dstOff + 0] = bgra[srcOff + 0];
                            padded[dstOff + 1] = bgra[srcOff + 1];
                            padded[dstOff + 2] = bgra[srcOff + 2];
                            padded[dstOff + 3] = forceOpaqueAlpha ? (byte)255 : bgra[srcOff + 3];
                        }
                    }
                }
                return new SquishLib.Compressor(dxt5Flags, padded, (int)pw, (int)ph).CompressTexture();
            }

            BitmapTextureInteropResource ConvertMccBitmapImageToXbox360(Bitmap mccBitm, int imageIndex, string tagName, int maxWidth = 0, int maxHeight = 0)
            {
                var extractor = new BitmapExtractorGen3(mcc, mccBitm, imageIndex);
                if (extractor.HasInvalidResource)
                    return null;

                var img = mccBitm.Images[imageIndex];
                string lowerName = (tagName ?? "").ToLowerInvariant();
                bool isLightmap = lowerName.Contains("lightmap");
                bool isUiOrGradient = lowerName.StartsWith("ui\\") || lowerName.Contains("_gradients") || lowerName.Contains("\\chud\\");

                uint width = (uint)img.Width;
                uint height = (uint)img.Height;
                uint depth = img.Type == BitmapType.Texture3D ? (uint)Math.Max(1, (int)img.Depth) : 1u;
                uint layers = img.Type == BitmapType.CubeMap ? 6u
                            : img.Type == BitmapType.Array ? (uint)Math.Max(1, (int)img.Depth)
                            : 1u;
                // Xbox 360 BitmapTextureInteropDefinition.MipmapCount is total levels (including level 0),
                // whereas Bitmap.Image.MipmapCount is mip levels excluding level 0!
                uint levels = (uint)(img.MipmapCount + 1);
                int startLevel = 0;

                // 1a. When upgrading an existing retail 360 sprite-sheet bitmap in-place (e.g. MCC 2x HD CHUD sheets
                //     like hud_reticles 1024x1024 -> 512x512 or weapon_scematics 1024x512 -> 512x256), step down top
                //     mip level(s) to match the exact retail 360 dimensions so CHUD sprites draw at 1:1 retail scale!
                if (img.Type == BitmapType.Texture2D && maxWidth > 0 && maxHeight > 0)
                {
                    while (levels > 1 && (width > (uint)maxWidth || height > (uint)maxHeight))
                    {
                        startLevel++;
                        width = Math.Max(1u, width >> 1);
                        height = Math.Max(1u, height >> 1);
                        levels--;
                    }
                }

                // 1b. Preserve full native MCC resolution up to 2048px!
                //    Only cap >2048px (4K) textures, OR on massive 2K-packed custom maps (>45 custom >1024px bitmaps)
                //    cap secondary auxiliary maps (_bump/_zbump/_rough/_spec/_height/_parallax/_mask) at 1024px so
                //    primary diffuse/albedo/foliage textures keep full 2048px sharpness AND RequiredPages stay well
                //    below Halo 3's ~266 MB physical RAM ceiling (preventing LRUV Mip-0 cache starvation!).
                //    IMPORTANT: Do NOT mutate img.Width/Height/MipmapCount/Format until AFTER extractor.ExtractSurface()
                //    finishes, because BitmapExtractorGen3 reads mccBitm.Images[imageIndex] to compute MCC mip offsets!
                bool isAuxMap = lowerName.EndsWith("_bump") || lowerName.EndsWith("_zbump") ||
                                lowerName.EndsWith("_normal") || lowerName.EndsWith("_rough") ||
                                lowerName.EndsWith("_spec") || lowerName.EndsWith("_height") ||
                                lowerName.EndsWith("_parallax") || lowerName.EndsWith("_mask") ||
                                lowerName.EndsWith("_illum") || lowerName.EndsWith("_detailbump") ||
                                lowerName.EndsWith("_microbump") || lowerName.EndsWith("_blend") ||
                                lowerName.Contains("\\blendmaps\\") || lowerName.Contains("_blend");
                bool isHero2kDiffuse = !isAuxMap &&
                                !lowerName.Contains("\\terrain\\") &&
                                !lowerName.Contains("debris") &&
                                (!lowerName.Contains("\\decal\\") || lowerName.Contains("new_leaves")) && (
                                lowerName.Contains("foliage") || lowerName.Contains("vine") ||
                                lowerName.Contains("leaf") || lowerName.Contains("leaves") ||
                                lowerName.Contains("fig") || lowerName.Contains("atlas") ||
                                lowerName.Contains("billboard") || lowerName.Contains("fern") ||
                                lowerName.Contains("weapon") || lowerName.Contains("character") ||
                                Math.Max(width, height) <= 1200u);
                uint maxDimCap = 2048u;
                if (ultraHeavy2kMap && isAuxMap)
                    maxDimCap = 512u;
                else if (heavy2kMap && isAuxMap)
                    maxDimCap = 1024u;
                else if (ultraHeavy2kMap && (!isHero2kDiffuse || usedMccBitmReqBytes >= ultraHeavy2kDiffBudgetBytes))
                    maxDimCap = 1024u;
                if (img.Type == BitmapType.Texture2D && !isLightmap && !isUiOrGradient)
                {
                    while (levels > 1 && Math.Max(width, height) > maxDimCap)
                    {
                        startLevel++;
                        width = Math.Max(1u, width >> 1);
                        height = Math.Max(1u, height >> 1);
                        levels--;
                    }
                }

                // 2. Preserve lossless A8R8G8B8 / X8R8G8B8 up to 512x512 (zero hyper-compression!).
                //    For very large uncompressed textures (>=1024px):
                //      - Grayscale linear height/parallax maps -> lossless single-channel Y8 (4x smaller, zero DXT artifacts!)
                //      - Color diffuse maps -> high-quality DXT5 (4x smaller) to protect Halo 3's physical RAM pool.
                BitmapFormat srcFormat = img.Format;
                BitmapFormat outFormat = srcFormat;
                bool compressToDxt5 = false;
                bool convertToY8 = false;
                bool forceOpaqueAlpha = false;
                bool isHeightOrParallax = lowerName.EndsWith("_height") || lowerName.EndsWith("_parallax");
                if (img.Type == BitmapType.Texture2D && !isLightmap && !isUiOrGradient &&
                    (srcFormat == BitmapFormat.A8R8G8B8 || srcFormat == BitmapFormat.X8R8G8B8) &&
                    Math.Max(width, height) >= 1024u)
                {
                    if (isHeightOrParallax && img.Curve == BitmapImageCurve.Linear)
                    {
                        convertToY8 = true;
                        outFormat = BitmapFormat.Y8;
                    }
                    else if ((width % 4u) == 0 && (height % 4u) == 0)
                    {
                        compressToDxt5 = true;
                        forceOpaqueAlpha = (srcFormat == BitmapFormat.X8R8G8B8);
                        outFormat = BitmapFormat.Dxt5;
                    }
                }

                var (d3dFormat, blockW, blockH, bpb, swapUnit) = GetXbox360D3DFormat(outFormat, img.Curve);

                bool is3D = img.Type == BitmapType.Texture3D;
                bool isArray = img.Type == BitmapType.Array;
                bool packedMips = levels > 1;
                uint packedLevel = packedMips ? GetPackedMipLevel(width, height) : 0xFFFFFFFFu;
                uint bpbLog2 = Log2Floor(bpb);
                uint mipLayers = isArray && layers > 1 ? AlignUp(layers, 4u) : layers;

                // Compute exact Xenos layout matching port/data/texture_convert.cpp::xenos_texture_get_layout
                var lvlOffsets = new uint[levels];
                var lvlRowPitchBytes = new uint[levels];
                var lvlHeightBlocks = new uint[levels];
                var lvlSliceStride = new uint[levels];
                var lvlPackedX = new uint[levels];
                var lvlPackedY = new uint[levels];
                var lvlPackedZ = new uint[levels];

                uint baseSize = 0;
                uint mipOffset = 0;
                for (uint level = 0; level < levels; level++)
                {
                    bool isBase = level == 0;
                    uint storageLevel = Math.Min(level, packedLevel);
                    uint pitchTexels = isBase ? width : Math.Max(NextPow2(width) >> (int)storageLevel, 1u);
                    uint rowsTexels = isBase ? height : Math.Max(NextPow2(height) >> (int)storageLevel, 1u);
                    uint slices = isBase ? depth : Math.Max(NextPow2(depth) >> (int)storageLevel, 1u);

                    uint pitchBlocks = AlignUp(AlignUp(pitchTexels, blockW) / blockW, 32u);
                    uint heightBlocks = AlignUp(AlignUp(rowsTexels, blockH) / blockH, 32u);

                    lvlRowPitchBytes[level] = pitchBlocks * bpb;
                    lvlHeightBlocks[level] = heightBlocks;
                    uint sliceStride = lvlRowPitchBytes[level] * heightBlocks;
                    if (is3D) sliceStride *= AlignUp(slices, 4u);
                    lvlSliceStride[level] = AlignUp(sliceStride, 4096u);

                    if (level >= packedLevel)
                        GetPackedMipOffset(width, height, depth, blockW, blockH, level, out lvlPackedX[level], out lvlPackedY[level], out lvlPackedZ[level]);

                    if (isBase)
                    {
                        lvlOffsets[level] = 0;
                        baseSize = lvlSliceStride[level] * layers;
                    }
                    else
                    {
                        uint tailFirst = packedLevel == 0 ? 1u : packedLevel;
                        if (level <= tailFirst)
                        {
                            lvlOffsets[level] = mipOffset;
                            mipOffset += lvlSliceStride[level] * mipLayers;
                        }
                        else
                        {
                            lvlOffsets[level] = lvlOffsets[tailFirst];
                        }
                    }
                }

                // 3. Split high-res Mip 0 into SecondaryResourceData (OptionalPage, HighResInSecondaryResource = 1)
                //    for standard 2D mipmapped textures >= 16 KB (matches retail Xbox 360 Halo 3 streaming and keeps
                //    RequiredPages comfortably under Halo 3's ~266 MB physical RAM ceiling!).
                //    Keep lightmaps contiguous in PrimaryResourceData so CPU lightmap sampling works directly.
                //    Also keep non-power-of-two hero foliage textures (e.g. Warlock 1080x1080 atlas_dif) contiguous:
                //    their Mip 1 already uses NextPow2(1080)>>1 = 1024x1024 (1408 KB) in Primary, so keeping their
                //    1296 KB Mip 0 contiguous guarantees razor-sharp foreground leaves even under heavy LRUV pressure!
                bool isNonPow2Hero = isHero2kDiffuse &&
                                     (((width & (width - 1u)) != 0u) || ((height & (height - 1u)) != 0u)) &&
                                     baseSize <= 1600u * 1024u;
                bool splitHighRes = img.Type == BitmapType.Texture2D && !isLightmap && !isUiOrGradient && !isNonPow2Hero &&
                                    levels >= 2 && packedLevel > 0 && baseSize >= 16384u && mipOffset > 0;

                byte[] primaryBuf;
                byte[] secondaryBuf;
                uint contiguousMipOffset = (packedLevel == 0) ? 0u : baseSize;
                if (splitHighRes)
                {
                    primaryBuf = new byte[mipOffset];
                    secondaryBuf = new byte[baseSize];
                }
                else
                {
                    uint totalSize = Math.Max(baseSize, contiguousMipOffset + mipOffset);
                    primaryBuf = new byte[totalSize];
                    secondaryBuf = Array.Empty<byte>();
                }

                for (uint level = 0; level < levels; level++)
                {
                    uint lw = Math.Max(1u, width >> (int)level);
                    uint lh = Math.Max(1u, height >> (int)level);
                    uint ld = Math.Max(1u, depth >> (int)level);
                    uint wb = AlignUp(lw, blockW) / blockW;
                    uint hb = AlignUp(lh, blockH) / blockH;
                    uint pitchBlocks = lvlRowPitchBytes[level] / bpb;
                    byte[] targetBuf = splitHighRes ? ((level == 0) ? secondaryBuf : primaryBuf) : primaryBuf;
                    uint baseRegionOffset = splitHighRes ? 0u : ((level == 0) ? 0u : contiguousMipOffset);

                    for (uint layer = 0; layer < layers; layer++)
                    {
                        // Xbox 360 cubemaps swap faces 1 and 2 relative to PC/MCC order!
                        int srcLayer = (int)layer;
                        if (img.Type == BitmapType.CubeMap)
                        {
                            if (layer == 1) srcLayer = 2;
                            else if (layer == 2) srcLayer = 1;
                        }

                        byte[] linearSurf = extractor.ExtractSurface(srcLayer, startLevel + (int)level);
                        if (convertToY8)
                            linearSurf = ConvertBgraToY8(linearSurf, lw, lh);
                        else if (compressToDxt5)
                            linearSurf = CompressBgraToDxt5(linearSurf, lw, lh, forceOpaqueAlpha);
                        else if (srcFormat == BitmapFormat.Dxn)
                            linearSurf = ConvertBc5SnormToXbox360Dxn(linearSurf);

                        byte[] swapped = EndianSwapTextureBytes(linearSurf, swapUnit);
                        uint layerBase = baseRegionOffset + lvlOffsets[level] + layer * lvlSliceStride[level];

                        for (uint z = 0; z < ld; z++)
                        {
                            for (uint by = 0; by < hb; by++)
                            {
                                for (uint bx = 0; bx < wb; bx++)
                                {
                                    uint srcOff = ((z * hb + by) * wb + bx) * bpb;
                                    if (srcOff + bpb > (uint)swapped.Length) continue;

                                    uint tx = bx + lvlPackedX[level];
                                    uint ty = by + lvlPackedY[level];
                                    uint tz = z + lvlPackedZ[level];
                                    uint tiledRel = is3D
                                        ? XenosTiledOffset3D(tx, ty, tz, pitchBlocks, lvlHeightBlocks[level], bpbLog2)
                                        : XenosTiledOffset2D(tx, ty, pitchBlocks, bpbLog2);
                                    uint dstOff = layerBase + tiledRel;
                                    if (dstOff + bpb <= (uint)targetBuf.Length)
                                        Buffer.BlockCopy(swapped, (int)srcOff, targetBuf, (int)dstOff, (int)bpb);
                                }
                            }
                        }
                    }
                }

                // Update image metadata to match Xbox 360 conventions (AFTER all ExtractSurface calls complete!).
                // CRITICAL: Xbox360TiledTexture (bit 3 = 0x8) MUST be set so CPU lightmap sampling
                // (bitmap_2d_xenon_get_real_pixel) untiles Xenos-tiled lightmap & diffuse textures accurately!
                img.Width = (short)width;
                img.Height = (short)height;
                img.MipmapCount = (sbyte)(levels - 1);
                if (convertToY8)
                {
                    img.Format = BitmapFormat.Y8;
                    img.Flags &= ~BitmapFlags.Compressed;
                }
                else if (compressToDxt5)
                {
                    img.Format = BitmapFormat.Dxt5;
                    img.Flags |= BitmapFlags.Compressed;
                }
                img.XboxFlags = BitmapFlagsXbox.Xbox360PitchMemorySpacing
                              | BitmapFlagsXbox.Xbox360ByteOrder
                              | BitmapFlagsXbox.Xbox360TiledTexture
                              | (splitHighRes ? BitmapFlagsXbox.Xbox360HighResolutionOffsetIsValid : 0);
                img.InterleavedInterop = -1;
                img.InterleavedTextureIndex = 0;
                img.PixelDataOffset = 0;
                img.PixelDataSize = splitHighRes ? (int)(baseSize + mipOffset) : primaryBuf.Length;
                img.HighResPixelsOffsetOffset = 0;
                img.HighResPixelsSize = splitHighRes ? (int)baseSize : 0;
                img.HardwareFormat = -1;
                img.Flags &= ~BitmapFlags.PreferLowDetail;

                if (!isLightmap)
                    usedMccBitmReqBytes += primaryBuf.Length;

                return new BitmapTextureInteropResource
                {
                    Texture = new D3DStructure<BitmapTextureInteropResource.BitmapDefinition>
                    {
                        Definition = new BitmapTextureInteropResource.BitmapDefinition
                        {
                            PrimaryResourceData = new TagData(primaryBuf) { AddressType = CacheAddressType.Data },
                            SecondaryResourceData = splitHighRes
                                ? new TagData(secondaryBuf) { AddressType = CacheAddressType.SecondaryData }
                                : new TagData(Array.Empty<byte>()),
                            Bitmap = new BitmapTextureInteropDefinition
                            {
                                Width = img.Width,
                                Height = img.Height,
                                Depth = (byte)Math.Max(1, (int)img.Depth),
                                MipmapCount = (sbyte)levels,
                                BitmapType = img.Type,
                                HighResInSecondaryResource = (byte)(splitHighRes ? 1 : 0),
                                D3DFormat = d3dFormat
                            }
                        }
                    }
                };
            }

            // =============================================================================
            // HELPER: Vertex & Index Buffer Conversion (MCC LE -> Xbox 360 BE)
            // Matches Halo 3 Reloaded port/data/geometry_swap.cpp & xenos_vertex.cpp
            // =============================================================================
            uint PackDHen3N(float x, float y, float z)
            {
                int xi = (int)Math.Round(Math.Clamp(x, -1.0f, 1.0f) * 511.0f);
                int yi = (int)Math.Round(Math.Clamp(y, -1.0f, 1.0f) * 1023.0f);
                int zi = (int)Math.Round(Math.Clamp(z, -1.0f, 1.0f) * 1023.0f);
                return (((uint)zi & 0x7FFu) << 21) | (((uint)yi & 0x7FFu) << 10) | ((uint)xi & 0x3FFu);
            }

            uint PackDec3N(float x, float y, float z)
            {
                int xi = (int)Math.Round(Math.Clamp(x, -1.0f, 1.0f) * 511.0f);
                int yi = (int)Math.Round(Math.Clamp(y, -1.0f, 1.0f) * 511.0f);
                int zi = (int)Math.Round(Math.Clamp(z, -1.0f, 1.0f) * 511.0f);
                return (((uint)zi & 0x3FFu) << 20) | (((uint)yi & 0x3FFu) << 10) | ((uint)xi & 0x3FFu);
            }

            float ReadShortNFromUShortN(float u) => u <= 0.5f ? 2.0f * u : (u - 1.0f) * 2.0f;

            RealVector3d DecodeMccNormal(RealVector3d v) =>
                new RealVector3d(ReadShortNFromUShortN(v.I), ReadShortNFromUShortN(v.J), ReadShortNFromUShortN(v.K));

            uint InvConvertStaticPerVertexColor(uint c)
            {
                uint c1 = (c - 0x7Fu) & 0xFFu;
                uint c2 = ((c >> 8) - 0x7Fu) & 0xFFu;
                uint c3 = ((c >> 16) - 0x7Fu) & 0xFFu;
                uint c4 = ((c >> 24) - 0x7Fu) & 0xFFu;
                return c1 | (c2 << 8) | (c3 << 16) | (c4 << 24);
            }

            VertexBufferDefinition ConvertMccVertexBufferToXbox360(VertexBufferDefinition srcVb)
            {
                var srcBytes = srcVb.Data?.Data ?? Array.Empty<byte>();
                int count = srcVb.Count;
                int outCount = count;
                var outMem = new MemoryStream();
                var outElem = new VertexElementStream(outMem, EndianFormat.BigEndian);
                var outWriter = new EndianWriter(outMem, EndianFormat.BigEndian);

                short newStride;
                using (var inMem = new MemoryStream(srcBytes))
                {
                    var inStream = new VertexStreamHalo3RetailMCC(inMem);
                    var inReader = new EndianReader(inMem, EndianFormat.LittleEndian);

                    switch (srcVb.Format)
                    {
                        case VertexBufferFormat.World:
                            newStride = 32;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadWorldVertex();
                                var n = DecodeMccNormal(v.Normal);
                                var t = DecodeMccNormal(v.Tangent.IJK);
                                var b = DecodeMccNormal(v.Binormal);
                                outElem.WriteFloat3(v.Position.IJK);
                                outElem.WriteFloat2(v.Texcoord);
                                outWriter.Write(PackDHen3N(n.I, n.J, n.K));
                                outWriter.Write(PackDHen3N(t.I, t.J, t.K));
                                outWriter.Write(PackDHen3N(b.I, b.J, b.K));
                            }
                            break;

                        case VertexBufferFormat.Rigid:
                            newStride = 24;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadRigidVertex();
                                var n = DecodeMccNormal(v.Normal);
                                var t = DecodeMccNormal(v.Tangent.IJK);
                                var b = DecodeMccNormal(v.Binormal);
                                outElem.WriteUShort4N(v.Position);
                                outElem.WriteUShort2N(v.Texcoord);
                                outWriter.Write(PackDHen3N(n.I, n.J, n.K));
                                outWriter.Write(PackDHen3N(t.I, t.J, t.K));
                                outWriter.Write(PackDHen3N(b.I, b.J, b.K));
                            }
                            break;

                        case VertexBufferFormat.Skinned:
                            newStride = 32;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadSkinnedVertex();
                                var n = DecodeMccNormal(v.Normal);
                                var t = DecodeMccNormal(v.Tangent.IJK);
                                var b = DecodeMccNormal(v.Binormal);
                                outElem.WriteUShort4N(v.Position);
                                outElem.WriteUShort2N(v.Texcoord);
                                outWriter.Write(PackDHen3N(n.I, n.J, n.K));
                                outWriter.Write(PackDHen3N(t.I, t.J, t.K));
                                outWriter.Write(PackDHen3N(b.I, b.J, b.K));
                                outElem.WriteUByte4(v.BlendIndices);
                                outElem.WriteUByte4N(new RealQuaternion(v.BlendWeights));
                            }
                            break;

                        case VertexBufferFormat.StaticPerPixel:
                            newStride = 4;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadStaticPerPixelData();
                                outElem.WriteUShort2N(v.Texcoord);
                            }
                            break;

                        case VertexBufferFormat.StaticPerVertex:
                            newStride = 20;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadStaticPerVertexData();
                                outWriter.Write(InvConvertStaticPerVertexColor(v.Color1));
                                outWriter.Write(InvConvertStaticPerVertexColor(v.Color2));
                                outWriter.Write(InvConvertStaticPerVertexColor(v.Color3));
                                outWriter.Write(InvConvertStaticPerVertexColor(v.Color4));
                                outWriter.Write(InvConvertStaticPerVertexColor(v.Color5));
                            }
                            break;

                        case VertexBufferFormat.StaticPerVertexColor:
                            newStride = 12;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadStaticPerVertexColorData();
                                outElem.WriteFloat3(v.Color);
                            }
                            break;

                        case VertexBufferFormat.AmbientPrt:
                            newStride = 4;
                            // Xbox 360 Halo 3 AmbientPrt packs 4 vertices per 4-byte UBYTE4N element (1 byte per vertex,
                            // Count = ceil(vertexCount / 4)), matching retail 360 models and Halo 3 Reloaded's vfetch!
                            outCount = (count + 3) / 4;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadAmbientPrtData();
                                byte b = (byte)Math.Round(Math.Clamp(v.SHCoefficient, 0.0f, 1.0f) * 255.0f);
                                outWriter.Write(b);
                            }
                            for (int pad = count; pad < outCount * 4; pad++)
                                outWriter.Write((byte)0);
                            break;

                        case VertexBufferFormat.LinearPrt:
                            newStride = 4;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadLinearPrtData();
                                outElem.WriteSByte4N(v.SHCoefficients);
                            }
                            break;

                        case VertexBufferFormat.QuadraticPrt:
                            newStride = 12;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadQuadraticPrtData();
                                outWriter.Write(PackDec3N(v.SHCoefficients1.I, v.SHCoefficients1.J, v.SHCoefficients1.K));
                                outWriter.Write(PackDec3N(v.SHCoefficients2.I, v.SHCoefficients2.J, v.SHCoefficients2.K));
                                outWriter.Write(PackDec3N(v.SHCoefficients3.I, v.SHCoefficients3.J, v.SHCoefficients3.K));
                            }
                            break;

                        case VertexBufferFormat.TinyPosition:
                            newStride = 16;
                            for (int i = 0; i < count; i++)
                            {
                                // MCC: ushort3N pos (6B) + ushort variant (2B) + ubyte4 normal (4B) + uint color (4B) = 16B
                                // 360: BE ushort3N pos (6B) + BE ushort variant (2B) + sbyte4N normal (4B) + BE uint color (4B) = 16B
                                ushort px = inReader.ReadUInt16();
                                ushort py = inReader.ReadUInt16();
                                ushort pz = inReader.ReadUInt16();
                                ushort variant = inReader.ReadUInt16();
                                byte[] nb = inReader.ReadBytes(4);
                                uint color = inReader.ReadUInt32();
                                outWriter.Write(px);
                                outWriter.Write(py);
                                outWriter.Write(pz);
                                outWriter.Write(variant);
                                // MCC TinyPosition normal bytes are reversed unsigned [0..255] -> 360 signed sbyte4N [-128..127]
                                outWriter.Write(unchecked((sbyte)(nb[3] - 128)));
                                outWriter.Write(unchecked((sbyte)(nb[2] - 128)));
                                outWriter.Write(unchecked((sbyte)(nb[1] - 128)));
                                outWriter.Write(unchecked((sbyte)(nb[0] - 128)));
                                outWriter.Write(color);
                            }
                            break;

                        case VertexBufferFormat.Decorator:
                            newStride = 16;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadDecoratorVertex();
                                var n = DecodeMccNormal(v.Normal.IJK);
                                outElem.WriteUShort4N(v.Position);
                                outElem.WriteUShort2N(v.Texcoord);
                                outWriter.Write(PackDHen3N(n.I, n.J, n.K));
                            }
                            break;

                        case VertexBufferFormat.ParticleModel:
                            newStride = 16;
                            for (int i = 0; i < count; i++)
                            {
                                var v = inStream.ReadParticleModelVertex();
                                outElem.WriteUShort4N(new RealQuaternion(v.Position, 1.0f));
                                outElem.WriteUShort2N(v.Texcoord);
                                outWriter.Write(PackDHen3N(v.Normal.I, v.Normal.J, v.Normal.K));
                            }
                            break;

                        case VertexBufferFormat.WaterTriangleIndices:
                            newStride = 12;
                            for (int i = 0; i < count * 6; i++)
                                outWriter.Write(inReader.ReadInt16());
                            break;

                        case VertexBufferFormat.TesselatedWaterParameters:
                            newStride = 36;
                            for (int i = 0; i < count * 9; i++)
                                outWriter.Write(inReader.ReadSingle());
                            break;

                        case VertexBufferFormat.Unknown1C:
                            newStride = 128;
                            for (int i = 0; i < count * 32; i++)
                                outWriter.Write(inReader.ReadUInt32());
                            break;

                        default:
                            throw new NotSupportedException($"Unsupported MCC VertexBufferFormat: {srcVb.Format} (stride={srcVb.VertexSize})");
                    }
                }

                return new VertexBufferDefinition
                {
                    Count = outCount,
                    Format = srcVb.Format,
                    VertexSize = newStride,
                    Data = new TagData(outMem.ToArray())
                };
            }

            IndexBufferDefinition ConvertMccIndexBufferToXbox360(IndexBufferDefinition srcIb)
            {
                var srcBytes = srcIb.Data?.Data ?? Array.Empty<byte>();
                var outBytes = new byte[srcBytes.Length];
                for (int i = 0; i + 1 < srcBytes.Length; i += 2)
                {
                    outBytes[i] = srcBytes[i + 1];
                    outBytes[i + 1] = srcBytes[i];
                }
                return new IndexBufferDefinition
                {
                    Format = srcIb.Format,
                    Data = new TagData(outBytes)
                };
            }

            TagResourceReference ConvertMccRenderGeometryResource(TagResourceReference mccResRef, RenderGeometry ownerGeometry = null)
            {
                if (mccResRef == null || mccResRef.Gen3ResourceID == DatumHandle.None)
                    return null;

                var srcGeo = mcc.ResourceCache.GetRenderGeometryApiResourceDefinition(mccResRef);
                if (srcGeo == null)
                    return null;

                var dstGeo = new RenderGeometryApiResourceDefinition
                {
                    Textures = new TagBlock<D3DStructure<BitmapTextureInteropResource.BitmapDefinition>>(CacheAddressType.Definition),
                    InterleavedTextures = new TagBlock<D3DStructure<BitmapTextureInterleavedInteropResource.BitmapInterleavedDefinition>>(CacheAddressType.Definition),
                    VertexBuffers = new TagBlock<D3DStructure<VertexBufferDefinition>>(CacheAddressType.Definition),
                    IndexBuffers = new TagBlock<D3DStructure<IndexBufferDefinition>>(CacheAddressType.Definition)
                };

                if (srcGeo.VertexBuffers != null)
                {
                    foreach (var vb in srcGeo.VertexBuffers)
                    {
                        dstGeo.VertexBuffers.Add(new D3DStructure<VertexBufferDefinition>
                        {
                            Definition = ConvertMccVertexBufferToXbox360(vb.Definition)
                        });
                    }
                }

                if (srcGeo.IndexBuffers != null)
                {
                    foreach (var ib in srcGeo.IndexBuffers)
                    {
                        dstGeo.IndexBuffers.Add(new D3DStructure<IndexBufferDefinition>
                        {
                            Definition = ConvertMccIndexBufferToXbox360(ib.Definition)
                        });
                    }
                }

                // Convert MCC PC DX11 water meshes -> native Xbox 360 Halo 3 tessellated water buffers:
                // MCC PC stores pre-expanded 156B/tri vertices in vb[6] (Unknown1C, stride 128) and packed 24B/corner
                // (local_info float3 + base_texcoord float3) in vb[7] (TesselatedWaterParameters, indexed by ib[0] corner).
                // Xbox 360 Halo 3 / Reloaded expects:
                //   vb[6] = WaterTriangleIndices (stride 12: 3 x BE (ushort meshVertexIdx, ushort waterParamIdx) per water tri)
                //   vb[7] = TesselatedWaterParameters (stride 36: BE local_info float3 @ +0, zeros @ +12, BE base_texcoord float3 @ +24)
                //   ib[1] = tessellation factor export buffer (>= totalWaterTris * 12 bytes)
                if (ownerGeometry?.Meshes != null && srcGeo.VertexBuffers != null && srcGeo.IndexBuffers != null)
                {
                    var convertedWaterVb6 = new HashSet<int>();
                    var convertedWaterVb7 = new HashSet<int>();
                    int convertedWaterMeshCount = 0;
                    int convertedWaterTriTotal = 0;

                    for (int mi = 0; mi < ownerGeometry.Meshes.Count; mi++)
                    {
                        var mesh = ownerGeometry.Meshes[mi];
                        if (mesh?.Parts == null || mesh.VertexBufferIndices == null || mesh.IndexBufferIndices == null)
                            continue;
                        if (mesh.VertexBufferIndices.Length < 8 || mesh.IndexBufferIndices.Length < 2)
                            continue;

                        short vb6Idx = mesh.VertexBufferIndices[6];
                        short vb7Idx = mesh.VertexBufferIndices[7];
                        short ib0Idx = mesh.IndexBufferIndices[0];
                        short ib1Idx = mesh.IndexBufferIndices[1];
                        if (vb6Idx < 0 || vb6Idx >= srcGeo.VertexBuffers.Count) continue;
                        if (srcGeo.VertexBuffers[vb6Idx].Definition.Format != VertexBufferFormat.Unknown1C) continue;
                        if (ib0Idx < 0 || ib0Idx >= srcGeo.IndexBuffers.Count) continue;

                        var waterParts = new List<(int PartIdx, Part Part)>();
                        int maxWaterPartIdx = -1;
                        for (int pi = 0; pi < mesh.Parts.Count; pi++)
                        {
                            var part = mesh.Parts[pi];
                            if (part.FlagsNew.HasFlag(Part.PartFlagsNew.IsWaterSurface) && part.IndexCount.Value >= 3)
                            {
                                waterParts.Add((pi, part));
                                if (pi > maxWaterPartIdx) maxWaterPartIdx = pi;
                            }
                        }
                        if (waterParts.Count == 0) continue;

                        byte[] mccIb0 = srcGeo.IndexBuffers[ib0Idx].Definition.Data?.Data;
                        byte[] mccVb7 = (vb7Idx >= 0 && vb7Idx < srcGeo.VertexBuffers.Count)
                            ? srcGeo.VertexBuffers[vb7Idx].Definition.Data?.Data : null;
                        if (mccIb0 == null || mccIb0.Length < 6) continue;

                        if (mesh.Water == null) mesh.Water = new List<Mesh.WaterBlock>();
                        while (mesh.Water.Count <= maxWaterPartIdx)
                            mesh.Water.Add(new Mesh.WaterBlock { Value = 0 });

                        var uniqueWaterVerts = new List<(uint f0, uint f1, uint f2, uint f3, uint f4, uint f5)>();
                        var uniqueWaterMap = new Dictionary<(uint, uint, uint, uint, uint, uint), ushort>();
                        using var triOut = new MemoryStream();
                        int runningWaterIdx = 0;
                        int totalWaterTris = 0;

                        foreach (var (partIdx, wp) in waterParts)
                        {
                            mesh.Water[partIdx] = new Mesh.WaterBlock { Value = (short)Math.Min(runningWaterIdx, (int)short.MaxValue) };
                            int firstIdx = wp.FirstIndex.Value;
                            int triCount = wp.IndexCount.Value / 3;
                            for (int t = 0; t < triCount; t++)
                            {
                                for (int k = 0; k < 3; k++)
                                {
                                    int c = firstIdx + t * 3 + k;
                                    ushort meshVIdx = (c * 2 + 1 < mccIb0.Length)
                                        ? (ushort)(mccIb0[c * 2] | (mccIb0[c * 2 + 1] << 8)) : (ushort)0;

                                    uint f0 = 0, f1 = 0, f2 = 0, f3 = 0, f4 = 0x3F800000u, f5 = 0;
                                    int off7 = c * 24;
                                    if (mccVb7 != null && off7 + 24 <= mccVb7.Length)
                                    {
                                        f0 = (uint)(mccVb7[off7 + 0] | (mccVb7[off7 + 1] << 8) | (mccVb7[off7 + 2] << 16) | (mccVb7[off7 + 3] << 24));
                                        f1 = (uint)(mccVb7[off7 + 4] | (mccVb7[off7 + 5] << 8) | (mccVb7[off7 + 6] << 16) | (mccVb7[off7 + 7] << 24));
                                        f2 = (uint)(mccVb7[off7 + 8] | (mccVb7[off7 + 9] << 8) | (mccVb7[off7 + 10] << 16) | (mccVb7[off7 + 11] << 24));
                                        f3 = (uint)(mccVb7[off7 + 12] | (mccVb7[off7 + 13] << 8) | (mccVb7[off7 + 14] << 16) | (mccVb7[off7 + 15] << 24));
                                        f4 = (uint)(mccVb7[off7 + 16] | (mccVb7[off7 + 17] << 8) | (mccVb7[off7 + 18] << 16) | (mccVb7[off7 + 19] << 24));
                                        f5 = (uint)(mccVb7[off7 + 20] | (mccVb7[off7 + 21] << 8) | (mccVb7[off7 + 22] << 16) | (mccVb7[off7 + 23] << 24));
                                    }

                                    var key = (f0, f1, f2, f3, f4, f5);
                                    if (!uniqueWaterMap.TryGetValue(key, out ushort waterVIdx))
                                    {
                                        if (uniqueWaterVerts.Count < ushort.MaxValue)
                                        {
                                            waterVIdx = (ushort)uniqueWaterVerts.Count;
                                            uniqueWaterVerts.Add(key);
                                            uniqueWaterMap[key] = waterVIdx;
                                        }
                                        else
                                        {
                                            waterVIdx = (ushort)(uniqueWaterVerts.Count - 1);
                                        }
                                    }

                                    // Write BE (ushort meshVIdx, ushort waterVIdx)
                                    triOut.WriteByte((byte)(meshVIdx >> 8));
                                    triOut.WriteByte((byte)(meshVIdx & 0xFF));
                                    triOut.WriteByte((byte)(waterVIdx >> 8));
                                    triOut.WriteByte((byte)(waterVIdx & 0xFF));
                                }
                                totalWaterTris++;
                            }
                            runningWaterIdx += wp.IndexCount.Value;
                        }

                        if (totalWaterTris == 0) continue;

                        byte[] newVb7Bytes = new byte[uniqueWaterVerts.Count * 36];
                        for (int vi = 0; vi < uniqueWaterVerts.Count; vi++)
                        {
                            var wv = uniqueWaterVerts[vi];
                            int o = vi * 36;
                            // POSITION1 (local_info) @ +0
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 0, 4), wv.f0);
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 4, 4), wv.f1);
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 8, 4), wv.f2);
                            // POSITION2 @ +12 stays zero
                            // POSITION3 (base_texcoord) @ +24
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 24, 4), wv.f3);
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 28, 4), wv.f4);
                            BinaryPrimitives.WriteUInt32BigEndian(newVb7Bytes.AsSpan(o + 32, 4), wv.f5);
                        }

                        var newVb6Def = new VertexBufferDefinition
                        {
                            Count = totalWaterTris,
                            Format = VertexBufferFormat.WaterTriangleIndices,
                            VertexSize = 12,
                            Data = new TagData(triOut.ToArray())
                        };
                        var newVb7Def = new VertexBufferDefinition
                        {
                            Count = uniqueWaterVerts.Count,
                            Format = VertexBufferFormat.TesselatedWaterParameters,
                            VertexSize = 36,
                            Data = new TagData(newVb7Bytes)
                        };

                        if (convertedWaterVb6.Add(vb6Idx))
                        {
                            dstGeo.VertexBuffers[vb6Idx].Definition = newVb6Def;
                        }
                        else
                        {
                            mesh.VertexBufferIndices[6] = (short)dstGeo.VertexBuffers.Count;
                            dstGeo.VertexBuffers.Add(new D3DStructure<VertexBufferDefinition> { Definition = newVb6Def });
                        }

                        if (vb7Idx >= 0 && vb7Idx < dstGeo.VertexBuffers.Count && convertedWaterVb7.Add(vb7Idx))
                        {
                            dstGeo.VertexBuffers[vb7Idx].Definition = newVb7Def;
                        }
                        else
                        {
                            mesh.VertexBufferIndices[7] = (short)dstGeo.VertexBuffers.Count;
                            dstGeo.VertexBuffers.Add(new D3DStructure<VertexBufferDefinition> { Definition = newVb7Def });
                        }

                        int neededFactorBytes = totalWaterTris * 12;
                        if (ib1Idx < 0 || ib1Idx >= dstGeo.IndexBuffers.Count)
                        {
                            byte[] fbuf = new byte[neededFactorBytes];
                            Array.Fill(fbuf, (byte)0xCD);
                            mesh.IndexBufferIndices[1] = (short)dstGeo.IndexBuffers.Count;
                            dstGeo.IndexBuffers.Add(new D3DStructure<IndexBufferDefinition>
                            {
                                Definition = new IndexBufferDefinition { Format = IndexBufferFormat.TriangleList, Data = new TagData(fbuf) }
                            });
                        }
                        else
                        {
                            var ib1Def = dstGeo.IndexBuffers[ib1Idx].Definition;
                            if (ib1Def.Data?.Data == null || ib1Def.Data.Data.Length < neededFactorBytes)
                            {
                                byte[] fbuf = new byte[neededFactorBytes];
                                Array.Fill(fbuf, (byte)0xCD);
                                ib1Def.Data = new TagData(fbuf);
                            }
                        }

                        convertedWaterMeshCount++;
                        convertedWaterTriTotal += totalWaterTris;
                    }

                    if (convertedWaterMeshCount > 0)
                        Console.WriteLine($"    [water geometry -> 360] Rebuilt {convertedWaterMeshCount} MCC water mesh(es) ({convertedWaterTriTotal} tris) to native WaterTriangleIndices + TesselatedWaterParameters.");
                }

                return dest.ResourceCacheGen3.CreateRenderGeometryApiResource(dstGeo);
            }

            // =============================================================================
            // HELPER: Havok MOPP Code Conversion (MCC 29-bit -> Xbox 360 Halo 3 Retail)
            // Exact inverse of TagTool.Havok.HavokConverter.ConvertMoppCodes
            // =============================================================================
            void ConvertMccMoppDataToXbox360(IList<byte> data)
            {
                if (data == null || data.Count == 0) return;

                for (int i = 0; i < data.Count; i++)
                {
                    byte op = data[i];
                    switch (op)
                    {
                        case 0x00:
                            break;
                        case byte t when t >= 0x30 && t <= 0x4F:
                            break;
                        case 0x05: case 0x09: case 0x50: case 0x54:
                        case 0x60: case 0x61: case 0x62: case 0x63:
                            i += 1;
                            break;
                        case 0x06: case 0x0A: case 0x0C:
                        case 0x20: case 0x21: case 0x22:
                        case 0x26: case 0x27: case 0x28:
                        case 0x51: case 0x55:
                        case 0x64: case 0x65: case 0x66: case 0x67:
                            i += 2;
                            break;
                        case 0x01: case 0x02: case 0x03: case 0x04:
                        case 0x07:
                        case 0x10: case 0x11: case 0x12: case 0x13: case 0x14: case 0x15: case 0x16:
                        case 0x17: case 0x18: case 0x19: case 0x1A: case 0x1B: case 0x1C:
                        case 0x52: case 0x56:
                            i += 3;
                            break;
                        case 0x57:
                        case 0x68: case 0x69: case 0x6A: case 0x6B:
                            i += 4;
                            break;
                        case 0x0D:
                            i += 5;
                            break;
                        case 0x23: case 0x24: case 0x25:
                        case 0x29: case 0x2A: case 0x2B:
                            i += 6;
                            break;
                        case 0x0B: // HK_MOPP_TERM_REOFFSET32
                        case 0x53: // HK_MOPP_TERM32
                            if (i + 4 >= data.Count) return;
                            uint key = ((uint)data[i + 1] << 24) | ((uint)data[i + 2] << 16) | ((uint)data[i + 3] << 8) | data[i + 4];
                            uint descriptor = (key >> 29) & 0x7u;
                            uint converted = key;
                            if (descriptor == 1u) // World surface
                            {
                                uint flags = (key >> 26) & 0x7u;
                                uint surface = key & 0xFFFFu;
                                converted = (1u << 29) | (flags << 16) | surface;
                            }
                            else if (descriptor == 2u) // Instanced geometry
                            {
                                uint surface = (key >> 26) & 0x7u;
                                uint instIdx = key & 0xFFFFu;
                                converted = (2u << 29) | (surface << 16) | instIdx;
                            }
                            else if (descriptor == 0u || descriptor == 3u)
                            {
                                uint flags = (key >> 26) & 0x7u;
                                uint surface = key & 0xFFFFu;
                                converted = (descriptor << 29) | (flags << 16) | surface;
                            }
                            data[i + 1] = (byte)((converted >> 24) & 0x7Fu);
                            data[i + 2] = (byte)((converted >> 16) & 0xFFu);
                            data[i + 3] = (byte)((converted >> 8) & 0xFFu);
                            data[i + 4] = (byte)(converted & 0xFFu);
                            i += 4;
                            break;
                        default:
                            // Stop quietly if non-standard MOPP data (e.g. physics model shape MOPP without 32-bit world keys)
                            return;
                    }
                }
            }

            // =============================================================================
            // HELPER: MCC 64-bit LE Serialized hkMoppCode Blob -> Xbox 360 32-bit BE Blob
            // Used by RenderGeometry.MeshClusterVisibility[i].MoppCode and PhysicsModel.MoppData
            // =============================================================================
            uint RdLe32(byte[] b, int o) => (uint)(b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24));
            ushort RdLe16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
            uint RdBe32(byte[] b, int o) => ((uint)b[o] << 24) | ((uint)b[o + 1] << 16) | ((uint)b[o + 2] << 8) | b[o + 3];
            ushort RdBe16(byte[] b, int o) => (ushort)((b[o] << 8) | b[o + 1]);
            void WrBe32(byte[] b, int o, uint v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }
            void WrBe16(byte[] b, int o, ushort v) { b[o] = (byte)(v >> 8); b[o + 1] = (byte)v; }
            void Swap32InPlace(byte[] b, int off, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    int p = off + i * 4;
                    if (p + 3 >= b.Length) break;
                    byte t0 = b[p], t1 = b[p + 1];
                    b[p] = b[p + 3]; b[p + 1] = b[p + 2]; b[p + 2] = t1; b[p + 3] = t0;
                }
            }

            void ConvertMccMoppCodeBlobTo360(byte[] blob)
            {
                if (blob == null || blob.Length < 0x30) return;
                // Skip if already Xbox 360 32-bit BE (memSizeAndFlags=0x0030, refCount=0x0080 at +0x04)
                if (blob[4] == 0x00 && blob[5] == 0x30 && blob[6] == 0x00 && blob[7] == 0x80)
                    return;

                int cur = 0;
                while (cur + 0x30 <= blob.Length)
                {
                    ushort memSz = RdLe16(blob, cur + 0x08);
                    ushort refCnt = RdLe16(blob, cur + 0x0A);
                    uint ox = RdLe32(blob, cur + 0x10);
                    uint oy = RdLe32(blob, cur + 0x14);
                    uint oz = RdLe32(blob, cur + 0x18);
                    uint ow = RdLe32(blob, cur + 0x1C);
                    uint mSize = RdLe32(blob, cur + 0x28);
                    uint mCap = RdLe32(blob, cur + 0x2C);

                    if (mSize == 0 || mSize > (uint)(blob.Length - cur - 0x30))
                        break;

                    // Repack 0x30 header into Xbox 360 32-bit BE layout (m_data.m_size at +0x24)
                    Array.Clear(blob, cur, 0x30);
                    WrBe16(blob, cur + 0x04, memSz != 0 ? memSz : (ushort)0x0030);
                    WrBe16(blob, cur + 0x06, refCnt != 0 ? refCnt : (ushort)0x0080);
                    WrBe32(blob, cur + 0x10, ox);
                    WrBe32(blob, cur + 0x14, oy);
                    WrBe32(blob, cur + 0x18, oz);
                    WrBe32(blob, cur + 0x1C, ow);
                    WrBe32(blob, cur + 0x24, mSize);
                    WrBe32(blob, cur + 0x28, mCap);

                    int step = (int)((mSize + 63u) & ~15u);
                    if (step < 0x30 || cur + step > blob.Length) break;
                    cur += step;
                }
            }

            // =============================================================================
            // HELPER: MCC LE TagFunction (c_function_definition) Blob -> Xbox 360 BE Blob
            // Exact inverse of Halo 3 Reloaded port/data/cache_swap.cpp swap_function_blob
            // =============================================================================
            void ConvertMccTagFunctionTo360(byte[] blob)
            {
                if (blob == null || blob.Length < 32) return;
                uint compactLe = RdLe32(blob, 28);
                uint avail = (uint)(blob.Length - 32);
                uint compactSize = compactLe <= avail ? compactLe : avail;
                byte fnType = blob[0];
                byte fnFlags = blob[1];
                int cur = 32;
                int end = 32 + (int)compactSize;
                int fnCount = (fnFlags & 1) != 0 ? 2 : 1;

                for (int fi = 0; fi < fnCount && cur < end; fi++)
                {
                    switch (fnType)
                    {
                        case 0: case 1: break;
                        case 2: if (end - cur >= 12) { Swap32InPlace(blob, cur + 4, 2); cur += 12; } else cur = end; break;
                        case 3: if (end - cur >= 20) { Swap32InPlace(blob, cur + 4, 4); cur += 20; } else cur = end; break;
                        case 4: if (end - cur >= 8)  { Swap32InPlace(blob, cur, 2); cur += 8; } else cur = end; break;
                        case 5: if (end - cur >= 80) { Swap32InPlace(blob, cur, 20); cur += 80; } else cur = end; break;
                        case 7: if (end - cur >= 16) { Swap32InPlace(blob, cur, 4); cur += 16; } else cur = end; break;
                        case 8:
                            if (end - cur >= 4)
                            {
                                uint partCount = RdLe32(blob, cur);
                                Swap32InPlace(blob, cur, 1);
                                cur += 4;
                                for (uint pi = 0; pi < partCount && end - cur >= 8; pi++)
                                {
                                    byte ptype = blob[cur];
                                    int psize = ptype == 4 ? 16 : (ptype == 7 ? 24 : 36);
                                    if (end - cur < psize) { cur = end; break; }
                                    Swap32InPlace(blob, cur + 4, (psize - 4) >> 2);
                                    cur += psize;
                                }
                            }
                            else cur = end;
                            break;
                        case 9:  if (end - cur >= 12) { Swap32InPlace(blob, cur, 3); cur += 12; } else cur = end; break;
                        case 10: if (end - cur >= 28) { Swap32InPlace(blob, cur, 7); cur += 28; } else cur = end; break;
                        default: cur = end; break;
                    }
                }
                Swap32InPlace(blob, 4, 7);
            }

            // =============================================================================
            // HELPER: Cleanroom XEX2 Section "00" Salt Reader + Halo 3 Salted SHA-1
            // Dynamically reads the 34-byte Halo 3 hash salt from user's local default.xex
            // =============================================================================
            byte[] LoadHalo3HashSaltFromXex(string xexPath)
            {
                if (!File.Exists(xexPath))
                    throw new FileNotFoundException($"Retail Halo 3 default.xex not found at {xexPath} (needed for ResourcePage SHA-1 signing).", xexPath);

                byte[] xex = File.ReadAllBytes(xexPath);
                if (xex.Length < 0x200 || xex[0] != 'X' || xex[1] != 'E' || xex[2] != 'X' || xex[3] != '2')
                    throw new InvalidOperationException("Not a valid XEX2 file: " + xexPath);

                uint peOffset = RdBe32(xex, 8);
                uint security = RdBe32(xex, 0x10);
                uint headerCount = RdBe32(xex, 0x14);
                uint resOffset = 0, fmtOffset = 0;
                for (uint i = 0; i < headerCount; i++)
                {
                    uint key = RdBe32(xex, (int)(0x18 + 8 * i));
                    uint val = RdBe32(xex, (int)(0x1c + 8 * i));
                    if (key == 0x000002FFu) resOffset = val;
                    if (key == 0x000003FFu) fmtOffset = val;
                }

                uint targetVa = 0, targetSize = 0;
                uint infoSize = RdBe32(xex, (int)resOffset);
                uint nRes = (infoSize - 4) / 16;
                for (uint i = 0; i < nRes; i++)
                {
                    int eo = (int)(resOffset + 4 + 16 * i);
                    string name = System.Text.Encoding.ASCII.GetString(xex, eo, 8).TrimEnd('\0');
                    if (name == "00")
                    {
                        targetVa = RdBe32(xex, eo + 8);
                        targetSize = RdBe32(xex, eo + 12);
                        break;
                    }
                }
                if (targetVa == 0 || targetSize < 34)
                    throw new InvalidOperationException("Could not find section \"00\" in default.xex");

                uint fmtSize = RdBe32(xex, (int)fmtOffset);
                ushort encryption = RdBe16(xex, (int)fmtOffset + 4);
                ushort compression = RdBe16(xex, (int)fmtOffset + 6);
                if (compression != 1)
                    throw new NotSupportedException($"Unsupported XEX2 compression mode: {compression}");

                uint blocks = (fmtSize - 8) / 8;
                uint rawLen = (uint)(((xex.Length - (int)peOffset) / 16) * 16);
                uint resOff = targetVa - 0x82000000u;
                uint resEnd = resOff + targetSize;
                byte[] outBuf = new byte[targetSize];

                byte[] sessionKey = null;
                if (encryption == 1)
                {
                    byte[] retailKey = { 0x20,0xB1,0x85,0xA5,0x9D,0x28,0xFD,0xC3,0x40,0x58,0x3F,0xBB,0x08,0x96,0xBF,0x91 };
                    using (var aes = Aes.Create())
                    {
                        aes.Mode = CipherMode.ECB;
                        aes.Padding = PaddingMode.None;
                        aes.Key = retailKey;
                        using (var dec = aes.CreateDecryptor())
                            sessionKey = dec.TransformFinalBlock(xex, (int)(security + 0x150), 16);
                    }
                }

                using (var aesSess = Aes.Create())
                {
                    aesSess.Mode = CipherMode.ECB;
                    aesSess.Padding = PaddingMode.None;
                    if (sessionKey != null) aesSess.Key = sessionKey;
                    using (var decSess = sessionKey != null ? aesSess.CreateDecryptor() : null)
                    {
                        uint srcPos = 0, dstPos = 0;
                        for (uint i = 0; i < blocks && dstPos < resEnd; i++)
                        {
                            uint d = RdBe32(xex, (int)(fmtOffset + 8 + 8 * i));
                            uint z = RdBe32(xex, (int)(fmtOffset + 12 + 8 * i));
                            uint ovStart = Math.Max(dstPos, resOff);
                            uint ovEnd = Math.Min(dstPos + d, resEnd);
                            if (ovStart < ovEnd && srcPos + d <= rawLen)
                            {
                                uint rawStart = srcPos + (ovStart - dstPos);
                                uint rawEnd = srcPos + (ovEnd - dstPos);
                                if (encryption == 0)
                                {
                                    Buffer.BlockCopy(xex, (int)(peOffset + rawStart), outBuf, (int)(ovStart - resOff), (int)(rawEnd - rawStart));
                                }
                                else
                                {
                                    uint blkFirst = rawStart & ~15u;
                                    uint blkLast = (rawEnd + 15u) & ~15u;
                                    byte[] pt = new byte[16];
                                    for (uint blk = blkFirst; blk < blkLast && blk + 16u <= rawLen; blk += 16u)
                                    {
                                        decSess.TransformBlock(xex, (int)(peOffset + blk), 16, pt, 0);
                                        if (blk > 0)
                                            for (int b = 0; b < 16; b++) pt[b] ^= xex[peOffset + blk - 16u + b];
                                        uint cs = Math.Max(blk, rawStart);
                                        uint ce = Math.Min(blk + 16u, rawEnd);
                                        Buffer.BlockCopy(pt, (int)(cs - blk), outBuf, (int)((ovStart - resOff) + (cs - rawStart)), (int)(ce - cs));
                                    }
                                }
                            }
                            srcPos += d;
                            dstPos += d + z;
                        }
                    }
                }

                byte[] salt = new byte[34];
                Buffer.BlockCopy(outBuf, 0, salt, 0, 34);
                return salt;
            }

            byte[] ComputeSaltedSha1(byte[] salt, byte[] data, int offset, int count)
            {
                using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA1))
                {
                    sha.AppendData(salt);
                    sha.AppendData(data, offset, count);
                    return sha.GetHashAndReset();
                }
            }

            // =============================================================================
            // HELPER: StringId + Generic Object-Graph Remapper
            // =============================================================================
            StringId RemapStringId(GameCacheGen3 srcCache, StringId srcId)
            {
                if (srcId == StringId.Empty)
                    return StringId.Empty;
                if (srcId == StringId.Invalid)
                    return StringId.Invalid;
                string s = srcCache.StringTable.GetString(srcId);
                if (string.IsNullOrEmpty(s))
                    return StringId.Empty;
                var existing = dest.StringTable.GetStringId(s);
                if (existing != StringId.Invalid)
                    return existing;
                return dest.StringTableGen3.AddString(s);
            }

            // Halo 3's find_named_block_entry_with_size() binary-searches jmad lookup blocks using signed
            // 32-bit int StringId comparisons (*element > key / *element < key). After StringIds are remapped
            // into dest.StringTable, every sorted lookup table on a ModelAnimationGraph MUST be re-sorted so
            // Halo 3's binary search never misses modes (e.g. warthog_d), weapon classes/types, actions, overlays,
            // death/damage blocks, or weapon type remaps!
            void SortAnimationGraphLookupTables(ModelAnimationGraph jmad)
            {
                if (jmad == null) return;
                static int CmpSid(StringId a, StringId b) => unchecked((int)a.Value).CompareTo(unchecked((int)b.Value));
                if (jmad.Modes != null)
                {
                    jmad.Modes.Sort((a, b) => CmpSid(a.Name, b.Name));
                    foreach (var m in jmad.Modes)
                    {
                        if (m?.WeaponClass == null) continue;
                        m.WeaponClass.Sort((a, b) => CmpSid(a.Label, b.Label));
                        foreach (var wc in m.WeaponClass)
                        {
                            if (wc?.WeaponType == null) continue;
                            wc.WeaponType.Sort((a, b) => CmpSid(a.Label, b.Label));
                            foreach (var wt in wc.WeaponType)
                            {
                                var set = wt?.Set;
                                if (set == null) continue;
                                set.Actions?.Sort((a, b) => CmpSid(a.Label, b.Label));
                                set.Overlays?.Sort((a, b) => CmpSid(a.Label, b.Label));
                                set.DeathAndDamage?.Sort((a, b) => CmpSid(a.Label, b.Label));
                            }
                        }
                    }
                }
                jmad.WeaponList?.Sort((a, b) => CmpSid(a.WeaponName, b.WeaponName));
            }

            // Find best matching retail 360 rmt2 name for an MCC rmt2 name across all H3EK shader families
            string ResolveRetailRmt2Name(string mccRmt2Name)
            {
                if (string.IsNullOrEmpty(mccRmt2Name)) return null;
                if (retailRmt2Donor.ContainsKey(mccRmt2Name)) return mccRmt2Name;

                // Parse prefix (e.g. "shaders\shader_templates\") and option array
                int lastSlash = mccRmt2Name.LastIndexOf('\\');
                if (lastSlash < 0) return null;
                string folder = mccRmt2Name.Substring(0, lastSlash + 1);
                string suffix = mccRmt2Name.Substring(lastSlash + 1);
                var srcOpts = suffix.Split('_', StringSplitOptions.RemoveEmptyEntries)
                    .Select(s => int.TryParse(s, out int v) ? v : -1).ToArray();

                // Normalize MCC/H3EK-only category options to their exact retail Xbox 360 Halo 3 equivalents
                // derived directly from H3EK's rmdf definitions across all shader families!
                int targetCatLen = srcOpts.Length;
                int[] weights;

                if (folder.Equals(@"shaders\shader_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    // MCC shader has 13 cats (added [10]=distortion, [11]=soft_fade, [12]=misc_attr_animation); 360 has 10.
                    targetCatLen = Math.Min(srcOpts.Length, 10);
                    if (srcOpts.Length > 0 && srcOpts[0] >= 10)
                    {
                        int a = srcOpts[0];
                        if (a == 10 || a == 12 || a == 15) srcOpts[0] = 4; // two_change_color
                        else if (a == 11 || a == 13 || a == 14 || a == 16) srcOpts[0] = 5; // color_mask
                        else if (a == 18) srcOpts[0] = 3; // two_detail
                        else srcOpts[0] = 0; // default
                    }
                    if (srcOpts.Length > 1 && srcOpts[1] >= 3)
                        srcOpts[1] = 2; // detail_masked / detail_plus_detail_masked / detail_unorm -> detail
                    if (srcOpts.Length > 3 && srcOpts[3] >= 3)
                        srcOpts[3] = 1; // specular_mask_from_color_texture -> specular_mask_from_diffuse
                    if (srcOpts.Length > 4 && srcOpts[4] >= 8)
                    {
                        int mm = srcOpts[4];
                        if (mm == 12) srcOpts[4] = 2; // two_lobe_phong_tint_map -> two_lobe_phong
                        else srcOpts[4] = 1; // car_paint (8) & cook_torrance_* (9..16) -> cook_torrance
                    }
                    if (srcOpts.Length > 5 && srcOpts[5] >= 4)
                        srcOpts[5] = srcOpts[5] == 5 ? 3 : 1; // from_flat_exture_as_cubemap -> from_flat_texture; custom_map -> per_pixel
                    if (srcOpts.Length > 6 && srcOpts[6] >= 9)
                        srcOpts[6] = srcOpts[6] == 11 ? 4 : 1; // illum_change_color -> change_color; *_four_cc -> simple
                    // Prioritize primary visual channels (BlendMode=28, Albedo=22, AlphaTest=20, SelfIllum=12,
                    // Bump=10, EnvMap=10) over MaterialModel (7) so shaders never drop color_mask_map,
                    // self_illum_map, or static environment_map just to keep a secondary material_model variant!
                    weights = new[] { 22, 10, 20, 8, 7, 10, 12, 28, 6, 3 };
                }
                else if (folder.Equals(@"shaders\halogram_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    // MCC halogram has 9 cats (added [7]=distortion, [8]=soft_fade); 360 has 7.
                    targetCatLen = Math.Min(srcOpts.Length, 7);
                    if (srcOpts.Length > 1 && srcOpts[1] >= 10)
                    {
                        int si = srcOpts[1];
                        if (si == 10 || si == 11) srcOpts[1] = 5; // ml_add_four/five_change_color -> multilayer_additive
                        else if (si == 12) srcOpts[1] = 3; // plasma_wide_and_sharp_five_change_color -> plasma
                        else srcOpts[1] = 1; // self_illum_holograms -> simple
                    }
                    weights = new[] { 8, 10, 15, 4, 6, 5, 4 };
                }
                else if (folder.Equals(@"shaders\terrain_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    // MCC terrain added Cat[2..4] options 3..7 (self_illum/heightmap/two_detail/up_vector); 360 has 0..2.
                    for (int m = 2; m <= 4 && m < srcOpts.Length; m++)
                    {
                        if (srcOpts[m] == 3 || srcOpts[m] == 6) srcOpts[m] = 1; // diffuse_only
                        else if (srcOpts[m] >= 4) srcOpts[m] = 2; // diffuse_plus_specular
                    }
                    weights = new[] { 10, 8, 8, 8, 8, 4 };
                }
                else if (folder.Equals(@"shaders\water_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    if (srcOpts.Length > 2 && srcOpts[2] >= 3) srcOpts[2] = 1; // static_ssr -> static
                    if (srcOpts.Length > 7 && srcOpts[7] >= 3) srcOpts[7] = 1; // foam both -> auto
                    // Weight foam higher when MCC explicitly had foam=none (0) so we prefer a foam=none template if available.
                    int foamW = (srcOpts.Length > 7 && srcOpts[7] == 0) ? 14 : 5;
                    weights = new[] { 10, 12, 8, 8, 6, 4, 6, foamW };
                }
                else if (folder.Equals(@"shaders\decal_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    if (srcOpts.Length > 2 && srcOpts[2] >= 2) srcOpts[2] = 0; // transparent -> pre_lighting
                    if (srcOpts.Length > 5 && srcOpts[5] >= 3) srcOpts[5] = 1; // tinting fallback
                    weights = new[] { 10, 15, 6, 5, 5, 4 };
                }
                else if (folder.Equals(@"shaders\particle_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    if (srcOpts.Length > 2 && srcOpts[2] >= 3) srcOpts[2] = 1; // distortion_diffuse -> distortion
                    weights = new[] { 10, 15, 8, 10, 4, 6, 4, 6, 5, 6 };
                }
                else if (folder.Equals(@"shaders\custom_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    targetCatLen = Math.Min(srcOpts.Length, 10);
                    weights = new[] { 22, 10, 20, 8, 7, 10, 12, 28, 6, 3 };
                }
                else
                {
                    weights = new[] { 10, 10, 8, 8, 6, 6, 4, 4 };
                }

                // Check exact retail match after normalizing & trimming MCC-only trailing categories
                string normExact = folder + "_" + string.Join("_", srcOpts.Take(targetCatLen));
                if (retailRmt2Donor.ContainsKey(normExact))
                    return normExact;

                // Score all retail rmt2 in same folder by category similarity
                string bestName = null;
                int bestScore = int.MinValue;

                foreach (var candidate in retailRmt2Donor.Keys)
                {
                    if (!candidate.StartsWith(folder, StringComparison.OrdinalIgnoreCase)) continue;
                    var candOpts = candidate.Substring(lastSlash + 1)
                        .Split('_', StringSplitOptions.RemoveEmptyEntries)
                        .Select(s => int.TryParse(s, out int v) ? v : -1).ToArray();
                    int score = 0;
                    int n = Math.Min(targetCatLen, candOpts.Length);
                    for (int i = 0; i < n; i++)
                    {
                        int w = i < weights.Length ? weights[i] : 1;
                        if (srcOpts[i] == candOpts[i]) score += w * 10;
                        else if (candOpts[i] == 0) score += w; // prefer default option 0 over unrelated non-zero option
                        else score -= w * 3;
                    }
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestName = candidate;
                    }
                }
                if (bestName == null)
                {
                    // Safe fallback for MCC-only template folders not present in Halo 3 Retail 360 (e.g. screen_templates)
                    if (retailRmt2Donor.ContainsKey(@"shaders\shader_templates\_0_1_0_0_0_0_0_0_0_0"))
                        return @"shaders\shader_templates\_0_1_0_0_0_0_0_0_0_0";
                    return retailRmt2Donor.Keys.FirstOrDefault(k => k.StartsWith(@"shaders\shader_templates\", StringComparison.OrdinalIgnoreCase));
                }
                return bestName;
            }

            // =============================================================================
            // RECURSIVE PORTING ENGINE (Two-Pass Batch Mode: Retail Donor First -> MCC Convert)
            // =============================================================================
            // Load resource cache now, then defer zone/play serialization & per-tag header checksums
            // until Pass 2 so TagSection never leaks intermediate zone/play/TagInstances copies!
            dest.ResourceCacheGen3.LoadResourceCache();
            var savedZoneTag = dest.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("zone"), out var zt) ? zt : null;
            var savedPlayTag = dest.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("play"), out var pt) ? pt : null;
            dest.TagCacheGen3.GlobalInstances.Remove(new Tag("zone"));
            dest.TagCacheGen3.GlobalInstances.Remove(new Tag("play"));

            var portedByKey = new Dictionary<string, CachedTagGen3>(StringComparer.OrdinalIgnoreCase);
            var donorStreams = new Dictionary<string, Stream>(StringComparer.OrdinalIgnoreCase);
            var pendingTagWrites = new List<(CachedTagGen3 Tag, object Definition, List<TagResourceReference> OwnedResources)>();
            var activeOwnerResources = new Stack<List<TagResourceReference>>();
            var mccMergedOnlyMeshIndices = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);
            var mccMergedOnlyMeshIndicesByOrder = new List<HashSet<int>>();
            int countReused = 0, countDonor = 0, countConverted = 0, countFallback = 0;

            void TrackResource(TagResourceReference r)
            {
                if (r != null && r.Gen3ResourceID != DatumHandle.None && activeOwnerResources.Count > 0)
                    activeOwnerResources.Peek().Add(r);
            }

            Stream GetDonorStream(string donorPath)
            {
                if (!donorStreams.TryGetValue(donorPath, out var st))
                {
                    st = donorCaches[donorPath].OpenCacheRead();
                    donorStreams[donorPath] = st;
                }
                return st;
            }

            Stream mccStream = mcc.OpenCacheRead();
            // Pre-grow ResourceSection once by 80 MB to avoid repeated file shifts while writing resource pages
            Console.WriteLine("  Pre-allocating ResourceSection buffer (80 MB)...");
            using (var preStream = dest.OpenCacheReadWrite())
            {
                dest.ResizeSection(preStream, CacheFileSectionType.ResourceSection, 80 * 1024 * 1024);
            }
            Stream destStream = dest.OpenCacheReadWrite();
            int oldTagCount = dest.TagCache.Count;

            // Load destination SoundCacheFileGestalt (ugh!) so every ported retail 360 snd! tag
            // cleanly merges its PitchRanges/Permutations/Chunks/Codecs/etc. into dest's ugh!.
            var destUghTag = (CachedTagGen3)dest.TagCache.FindFirstInGroup("ugh!");
            var destUgh = destUghTag != null ? dest.Deserialize<SoundCacheFileGestalt>(destStream, destUghTag) : null;
            bool destUghDirty = false;
            int countMergedSounds = 0;
            int countConvertedMccSounds = 0;
            int countSilencedMccSounds = 0;
            var donorUghCache = new Dictionary<string, SoundCacheFileGestalt>(StringComparer.OrdinalIgnoreCase);
            var destImportNameMap = new Dictionary<uint, short>();
            if (destUgh?.ImportNames != null)
            {
                for (int i = 0; i < destUgh.ImportNames.Count; i++)
                    destImportNameMap.TryAdd(destUgh.ImportNames[i].Name.Value, (short)i);
            }

            // Load MCC SoundCacheFileGestalt (ugh!) + auto-discover any available FMOD sound banks (fmod\pc\*.fsb)
            // so MCC-exclusive tags (such as ODST weapons & custom sounds) port with real working XMA1 audio!
            var mccUghTag = (CachedTagGen3)mcc.TagCache.FindFirstInGroup("ugh!");
            var mccUgh = mccUghTag != null ? mcc.Deserialize<SoundCacheFileGestalt>(mccStream, mccUghTag) : null;
            var fmodBankList = new List<SoundBank>();
            {
                var fmodDirCandidates = new List<string>();
                void AddFmodCandidate(string dirPath)
                {
                    if (string.IsNullOrWhiteSpace(dirPath)) return;
                    try
                    {
                        string full = Path.GetFullPath(dirPath);
                        if (Directory.Exists(full) && !fmodDirCandidates.Contains(full, StringComparer.OrdinalIgnoreCase))
                            fmodDirCandidates.Add(full);
                    }
                    catch { }
                }

                if (ExtraFmodDirs != null)
                {
                    foreach (var d in ExtraFmodDirs)
                    {
                        AddFmodCandidate(Path.Combine(d, "fmod", "pc"));
                        AddFmodCandidate(Path.Combine(d, "pc"));
                        AddFmodCandidate(d);
                    }
                }

                string mccMapDir = Path.GetDirectoryName(MccMapPath) ?? "";
                string mccParentDir = Directory.GetParent(mccMapDir)?.FullName ?? "";
                string mccGrandParentDir = !string.IsNullOrEmpty(mccParentDir) ? (Directory.GetParent(mccParentDir)?.FullName ?? "") : "";
                AddFmodCandidate(Path.Combine(mccMapDir, "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccParentDir, "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccMapDir, "maps", "halo3odst", "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccParentDir, "maps", "halo3odst", "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccParentDir, "halo3odst", "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccGrandParentDir, "halo3odst", "fmod", "pc"));
                AddFmodCandidate(Path.Combine(mccGrandParentDir, "halo3", "fmod", "pc"));

                // Standard Steam H3EK & MCC installs
                string[] steamRoots =
                {
                    @"C:\Program Files (x86)\Steam\steamapps\common",
                    @"C:\Program Files\Steam\steamapps\common",
                    @"D:\SteamLibrary\steamapps\common",
                    @"E:\SteamLibrary\steamapps\common"
                };
                foreach (var sr in steamRoots)
                {
                    AddFmodCandidate(Path.Combine(sr, "H3EK", "fmod", "pc"));
                    AddFmodCandidate(Path.Combine(sr, "H3EK", "maps", "maps", "halo3odst", "fmod", "pc"));
                    AddFmodCandidate(Path.Combine(sr, "H3ODSTEK", "fmod", "pc"));
                    AddFmodCandidate(Path.Combine(sr, "Halo The Master Chief Collection", "halo3", "fmod", "pc"));
                    AddFmodCandidate(Path.Combine(sr, "Halo The Master Chief Collection", "halo3odst", "fmod", "pc"));
                }

                var loadedBankPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var fdir in fmodDirCandidates)
                {
                    foreach (var fsb in Directory.GetFiles(fdir, "*.fsb").OrderBy(f => f))
                    {
                        if (!File.Exists(fsb + ".info")) continue;
                        if (!loadedBankPaths.Add(fsb)) continue;
                        try
                        {
                            fmodBankList.Add(new SoundBank(fsb));
                        }
                        catch (Exception ex)
                        {
                            if (Verbose) Console.WriteLine($"  [WARN] Skipped FMOD bank {Path.GetFileName(fsb)}: {ex.Message}");
                        }
                    }
                }
                if (fmodBankList.Count > 0)
                    Console.WriteLine($"  Loaded {fmodBankList.Count} FMOD sound banks from {fmodDirCandidates.Count} folder(s) for MCC-exclusive audio.");
            }

            BlamSound ExtractFmodSound(uint hash)
            {
                if (hash == 0 || fmodBankList.Count == 0) return null;
                foreach (var bank in fmodBankList)
                {
                    int idx = bank.FindSound(hash);
                    if (idx != -1)
                        return bank.ExtractSound(idx);
                }
                return null;
            }

            SoundCacheFileGestalt GetDonorUgh(GameCacheGen3 donor, Stream donorStream)
            {
                string keyPath = donor.CacheFile.FullName;
                if (!donorUghCache.TryGetValue(keyPath, out var u))
                {
                    var uTag = (CachedTagGen3)donor.TagCache.FindFirstInGroup("ugh!");
                    u = uTag != null ? donor.Deserialize<SoundCacheFileGestalt>(donorStream, uTag) : null;
                    donorUghCache[keyPath] = u;
                }
                return u;
            }

            short GetOrAddDestImportName(GameCacheGen3 donor, SoundCacheFileGestalt donorUgh, short donorImportIdx)
            {
                if (donorImportIdx < 0 || donorUgh?.ImportNames == null || donorImportIdx >= donorUgh.ImportNames.Count)
                    return -1;
                var remappedSid = RemapStringId(donor, donorUgh.ImportNames[donorImportIdx].Name);
                if (destImportNameMap.TryGetValue(remappedSid.Value, out short existing))
                    return existing;
                if (destUgh.ImportNames == null) destUgh.ImportNames = new List<ImportName>();
                short newIdx = (short)destUgh.ImportNames.Count;
                destUgh.ImportNames.Add(new ImportName { Name = remappedSid });
                destImportNameMap[remappedSid.Value] = newIdx;
                return newIdx;
            }

            void MergeDonorSoundIntoDestUgh(GameCacheGen3 donor, Stream donorStream, Sound snd)
            {
                if (snd == null || destUgh == null) return;
                var donorUgh = GetDonorUgh(donor, donorStream);
                if (donorUgh == null) return;
                var sr = snd.SoundReference;

                // 1. PlatformCodecIndex (deduplicate by SampleRate, Encoding, Compression)
                if (sr.PlatformCodecIndex >= 0 && donorUgh.PlatformCodecs != null && sr.PlatformCodecIndex < donorUgh.PlatformCodecs.Count)
                {
                    var dc = donorUgh.PlatformCodecs[sr.PlatformCodecIndex];
                    if (destUgh.PlatformCodecs == null) destUgh.PlatformCodecs = new List<PlatformCodec>();
                    int found = -1;
                    for (int i = 0; i < destUgh.PlatformCodecs.Count; i++)
                    {
                        var c = destUgh.PlatformCodecs[i];
                        if (c.SampleRate.value == dc.SampleRate.value && c.Encoding == dc.Encoding && c.Compression == dc.Compression)
                        {
                            found = i;
                            break;
                        }
                    }
                    if (found < 0)
                    {
                        found = destUgh.PlatformCodecs.Count;
                        destUgh.PlatformCodecs.Add(new PlatformCodec
                        {
                            SampleRate = dc.SampleRate,
                            Encoding = dc.Encoding,
                            Compression = dc.Compression
                        });
                    }
                    sr.PlatformCodecIndex = (short)found;
                }
                else
                {
                    sr.PlatformCodecIndex = -1;
                }

                // 2. PlaybackParameterIndex
                if (sr.PlaybackParameterIndex >= 0 && donorUgh.PlaybackParameters != null && sr.PlaybackParameterIndex < donorUgh.PlaybackParameters.Count)
                {
                    if (destUgh.PlaybackParameters == null) destUgh.PlaybackParameters = new List<PlaybackParameter>();
                    var dp = donorUgh.PlaybackParameters[sr.PlaybackParameterIndex];
                    sr.PlaybackParameterIndex = (short)destUgh.PlaybackParameters.Count;
                    destUgh.PlaybackParameters.Add(dp);
                }
                else
                {
                    sr.PlaybackParameterIndex = -1;
                }

                // 3. ScaleIndex
                if (sr.ScaleIndex >= 0 && donorUgh.Scales != null && sr.ScaleIndex < donorUgh.Scales.Count)
                {
                    if (destUgh.Scales == null) destUgh.Scales = new List<Scale>();
                    var ds = donorUgh.Scales[sr.ScaleIndex];
                    sr.ScaleIndex = (short)destUgh.Scales.Count;
                    destUgh.Scales.Add(ds);
                }
                else
                {
                    sr.ScaleIndex = -1;
                }

                // 4. PromotionIndex (sbyte, max 127)
                if (sr.PromotionIndex >= 0 && donorUgh.Promotions != null && sr.PromotionIndex < donorUgh.Promotions.Count)
                {
                    if (destUgh.Promotions == null) destUgh.Promotions = new List<Promotion>();
                    if (destUgh.Promotions.Count < 127)
                    {
                        var dpr = donorUgh.Promotions[sr.PromotionIndex];
                        sr.PromotionIndex = (sbyte)destUgh.Promotions.Count;
                        destUgh.Promotions.Add(dpr);
                    }
                    else
                    {
                        sr.PromotionIndex = -1;
                    }
                }
                else
                {
                    sr.PromotionIndex = -1;
                }

                // 5. CustomPlaybackIndex (sbyte, max 127)
                if (sr.CustomPlaybackIndex >= 0 && donorUgh.CustomPlaybacks != null && sr.CustomPlaybackIndex < donorUgh.CustomPlaybacks.Count)
                {
                    if (destUgh.CustomPlaybacks == null) destUgh.CustomPlaybacks = new List<CustomPlayback>();
                    if (destUgh.CustomPlaybacks.Count < 127)
                    {
                        var dcp = donorUgh.CustomPlaybacks[sr.CustomPlaybackIndex];
                        sr.CustomPlaybackIndex = (sbyte)destUgh.CustomPlaybacks.Count;
                        destUgh.CustomPlaybacks.Add(dcp);
                    }
                    else
                    {
                        sr.CustomPlaybackIndex = -1;
                    }
                }
                else
                {
                    sr.CustomPlaybackIndex = -1;
                }

                // 6. ExtraInfoIndex
                if (sr.ExtraInfoIndex >= 0 && donorUgh.ExtraInfo != null && sr.ExtraInfoIndex < donorUgh.ExtraInfo.Count)
                {
                    if (destUgh.ExtraInfo == null) destUgh.ExtraInfo = new List<ExtraInfo>();
                    var dei = donorUgh.ExtraInfo[sr.ExtraInfoIndex];
                    sr.ExtraInfoIndex = (short)destUgh.ExtraInfo.Count;
                    destUgh.ExtraInfo.Add(dei);
                }
                else
                {
                    sr.ExtraInfoIndex = -1;
                }

                // 7. PitchRanges -> Permutations -> PermutationChunks (+ RuntimePermutationFlags)
                int prCount = sr.PitchRangeCount;
                if (prCount > 0 && sr.PitchRangeIndex >= 0 && donorUgh.PitchRanges != null && sr.PitchRangeIndex + prCount <= donorUgh.PitchRanges.Count)
                {
                    if (destUgh.PitchRanges == null) destUgh.PitchRanges = new List<PitchRange>();
                    if (destUgh.PitchRangeParameters == null) destUgh.PitchRangeParameters = new List<PitchRangeParameter>();
                    if (destUgh.Permutations == null) destUgh.Permutations = new List<Permutation>();
                    if (destUgh.PermutationChunks == null) destUgh.PermutationChunks = new List<PermutationChunk>();
                    if (destUgh.RuntimePermutationFlags == null) destUgh.RuntimePermutationFlags = new List<byte>();

                    int newFirstPr = destUgh.PitchRanges.Count;
                    for (int pri = 0; pri < prCount; pri++)
                    {
                        var dpr = donorUgh.PitchRanges[sr.PitchRangeIndex + pri];
                        short newImportIdx = GetOrAddDestImportName(donor, donorUgh, dpr.ImportNameIndex);

                        short newPrParamIdx = -1;
                        if (dpr.PitchRangeParametersIndex >= 0 && donorUgh.PitchRangeParameters != null && dpr.PitchRangeParametersIndex < donorUgh.PitchRangeParameters.Count)
                        {
                            var dpParam = donorUgh.PitchRangeParameters[dpr.PitchRangeParametersIndex];
                            int foundParam = -1;
                            for (int k = 0; k < destUgh.PitchRangeParameters.Count; k++)
                            {
                                var ep = destUgh.PitchRangeParameters[k];
                                if (ep.NaturalPitch == dpParam.NaturalPitch &&
                                    ep.BendBounds.Lower == dpParam.BendBounds.Lower && ep.BendBounds.Upper == dpParam.BendBounds.Upper &&
                                    ep.MaxGainPitchBounds.Lower == dpParam.MaxGainPitchBounds.Lower && ep.MaxGainPitchBounds.Upper == dpParam.MaxGainPitchBounds.Upper &&
                                    ep.PlaybackBendBounds.Lower == dpParam.PlaybackBendBounds.Lower && ep.PlaybackBendBounds.Upper == dpParam.PlaybackBendBounds.Upper)
                                {
                                    foundParam = k;
                                    break;
                                }
                            }
                            if (foundParam < 0)
                            {
                                foundParam = destUgh.PitchRangeParameters.Count;
                                destUgh.PitchRangeParameters.Add(dpParam);
                            }
                            newPrParamIdx = (short)foundParam;
                        }

                        int permCount = (dpr.EncodedPermutationCount >> 4) & 63;
                        short newRtFlagIdx = -1;
                        if (dpr.EncodedRuntimePermutationFlagIndex >= 0 && permCount > 0)
                        {
                            int startBit = destUgh.RuntimePermutationFlags.Count * 8;
                            int bytesNeeded = (permCount + 7) >> 3;
                            for (int b = 0; b < bytesNeeded; b++)
                                destUgh.RuntimePermutationFlags.Add(0);
                            newRtFlagIdx = (short)startBit;
                        }

                        ushort newFirstPerm = (ushort)destUgh.Permutations.Count;
                        for (int pi = 0; pi < permCount; pi++)
                        {
                            int srcPermIdx = dpr.FirstPermutationIndex + pi;
                            if (donorUgh.Permutations == null || srcPermIdx < 0 || srcPermIdx >= donorUgh.Permutations.Count)
                                break;
                            var dperm = donorUgh.Permutations[srcPermIdx];
                            short newPermImportIdx = GetOrAddDestImportName(donor, donorUgh, dperm.ImportNameIndex);

                            int newFirstChunk = destUgh.PermutationChunks.Count;
                            int chunkCount = dperm.PermutationChunkCount;
                            for (int ci = 0; ci < chunkCount; ci++)
                            {
                                int srcChunkIdx = dperm.FirstPermutationChunkIndex + ci;
                                if (donorUgh.PermutationChunks == null || srcChunkIdx < 0 || srcChunkIdx >= donorUgh.PermutationChunks.Count)
                                    break;
                                var dch = donorUgh.PermutationChunks[srcChunkIdx];
                                destUgh.PermutationChunks.Add(new PermutationChunk
                                {
                                    Offset = dch.Offset,
                                    EncodedSize = dch.EncodedSize,
                                    RuntimeIndex = dch.RuntimeIndex,
                                    FirstSample = dch.FirstSample,
                                    LastSample = dch.LastSample
                                });
                            }

                            destUgh.Permutations.Add(new Permutation
                            {
                                ImportNameIndex = newPermImportIdx,
                                EncodedSkipFraction = dperm.EncodedSkipFraction,
                                SampleCount = dperm.SampleCount,
                                FirstPermutationChunkIndex = newFirstChunk,
                                PermutationChunkCount = (short)(destUgh.PermutationChunks.Count - newFirstChunk),
                                EncodedGain = dperm.EncodedGain,
                                PermutationInfoIndex = dperm.PermutationInfoIndex
                            });
                        }

                        destUgh.PitchRanges.Add(new PitchRange
                        {
                            ImportNameIndex = newImportIdx,
                            PitchRangeParametersIndex = newPrParamIdx,
                            EncodedPermutationDataIndex = dpr.EncodedPermutationDataIndex,
                            EncodedRuntimePermutationFlagIndex = newRtFlagIdx,
                            EncodedPermutationCount = dpr.EncodedPermutationCount,
                            FirstPermutationIndex = newFirstPerm
                        });
                    }
                    sr.PitchRangeIndex = (short)newFirstPr;
                }
                else
                {
                    sr.PitchRangeCount = 0;
                    sr.PitchRangeIndex = -1;
                }

                // 8. LanguageIndex (LanguageDurations)
                if (sr.LanguageIndex >= 0 && prCount > 0 && donorUgh.LanguageDurations != null && destUgh.LanguageDurations != null && destUgh.LanguageDurations.Count > 0)
                {
                    int langCount = Math.Min(destUgh.LanguageDurations.Count, donorUgh.LanguageDurations.Count);
                    int alignedLangIdx = 0;
                    for (int l = 0; l < langCount; l++)
                    {
                        var dl = destUgh.LanguageDurations[l];
                        if (dl.PitchRangeDurations == null) dl.PitchRangeDurations = new List<LanguageBlock.PitchRangeDurationBlock>();
                        if (dl.PitchRangeDurations.Count > alignedLangIdx)
                            alignedLangIdx = dl.PitchRangeDurations.Count;
                    }
                    bool copiedAnyLang = false;
                    for (int l = 0; l < langCount; l++)
                    {
                        var dstLang = destUgh.LanguageDurations[l];
                        var srcLang = donorUgh.LanguageDurations[l];
                        if (dstLang.PermutationDurations == null) dstLang.PermutationDurations = new List<LanguageBlock.PermutationDurationBlock>();
                        while (dstLang.PitchRangeDurations.Count < alignedLangIdx)
                            dstLang.PitchRangeDurations.Add(new LanguageBlock.PitchRangeDurationBlock());
                        if (srcLang?.PitchRangeDurations != null && sr.LanguageIndex + prCount <= srcLang.PitchRangeDurations.Count)
                        {
                            for (int pri = 0; pri < prCount; pri++)
                            {
                                var srcPrDur = srcLang.PitchRangeDurations[sr.LanguageIndex + pri];
                                short newPermStart = (short)dstLang.PermutationDurations.Count;
                                if (srcLang.PermutationDurations != null && srcPrDur.PermutationStartIndex >= 0 &&
                                    srcPrDur.PermutationStartIndex + srcPrDur.PermutationCount <= srcLang.PermutationDurations.Count)
                                {
                                    for (int pi = 0; pi < srcPrDur.PermutationCount; pi++)
                                        dstLang.PermutationDurations.Add(new LanguageBlock.PermutationDurationBlock
                                        {
                                            FrameCount = srcLang.PermutationDurations[srcPrDur.PermutationStartIndex + pi].FrameCount
                                        });
                                }
                                dstLang.PitchRangeDurations.Add(new LanguageBlock.PitchRangeDurationBlock
                                {
                                    PermutationStartIndex = newPermStart,
                                    PermutationCount = (short)(dstLang.PermutationDurations.Count - newPermStart)
                                });
                            }
                            copiedAnyLang = true;
                        }
                        else
                        {
                            for (int pri = 0; pri < prCount; pri++)
                                dstLang.PitchRangeDurations.Add(new LanguageBlock.PitchRangeDurationBlock());
                        }
                    }
                    sr.LanguageIndex = copiedAnyLang ? (short)alignedLangIdx : (short)-1;
                }
                else
                {
                    sr.LanguageIndex = -1;
                }

                snd.SoundReference = sr;
                destUghDirty = true;
                countMergedSounds++;
            }

            // Convert an MCC-only Sound (FMOD FSB5 -> PCM -> pure-C# Xbox 360 XMA1 + dest ugh! entries)
            bool ConvertMccSoundFromFmod(Sound mccSnd, string key)
            {
                if (mccSnd == null || destUgh == null || mccUgh == null || fmodBankList.Count == 0)
                    return false;
                var sr = mccSnd.SoundReference;
                int prCount = sr.PitchRangeCount;
                if (prCount <= 0 || sr.PitchRangeIndex < 0 || mccUgh.PitchRanges == null ||
                    sr.PitchRangeIndex + prCount > mccUgh.PitchRanges.Count)
                    return false;

                // Extract & encode every permutation across all pitch ranges into one combined XMA1 buffer
                bool haveFormat = false;
                SampleRate.SampleRateValue targetSrEnum = SampleRate.SampleRateValue._44khz;
                int targetSrHz = 44100;
                EncodingValue targetEncEnum = EncodingValue.Stereo;
                int targetCh = 2;

                var combinedXma = new MemoryStream();
                var encodedPitchRanges = new List<(PitchRange SrcPr, List<(Permutation SrcPerm, int ChunkOffset, int ChunkLen, uint OutSamples)> Perms)>();
                int totalEncodedPerms = 0;
                int maxPlayTimeMs = 0;

                for (int pri = 0; pri < prCount; pri++)
                {
                    var mpr = mccUgh.PitchRanges[sr.PitchRangeIndex + pri];
                    int permCount = mccUgh.GetPermutationCount(mpr, CachePlatform.MCC);
                    int firstPermIdx = mccUgh.GetFirstPermutationIndex(mpr, CachePlatform.MCC);
                    var prPerms = new List<(Permutation, int, int, uint)>();

                    for (int pi = 0; pi < permCount; pi++)
                    {
                        int srcPermIdx = firstPermIdx + pi;
                        if (mccUgh.Permutations == null || srcPermIdx < 0 || srcPermIdx >= mccUgh.Permutations.Count)
                            break;
                        var mperm = mccUgh.Permutations[srcPermIdx];
                        var fmodBlam = ExtractFmodSound(mperm.FsbSoundHash);
                        if (fmodBlam == null || fmodBlam.Data == null || fmodBlam.Data.Length == 0)
                            continue;

                        BlamSound pcmBlam = fmodBlam.Compression == Compression.PCM
                            ? fmodBlam
                            : AudioConverter.Convert(fmodBlam, Compression.PCM);
                        if (pcmBlam == null || pcmBlam.Data == null || pcmBlam.Data.Length == 0)
                            continue;

                        byte[] pcmBytes = pcmBlam.Data;
                        int inRate = pcmBlam.SampleRate > 0 ? pcmBlam.SampleRate : 44100;
                        int inCh = pcmBlam.ChannelCount > 0 ? pcmBlam.ChannelCount : 1;

                        // Keep a uniform Halo 3 sample rate + channel encoding across all permutations of the same snd!
                        if (haveFormat && (inRate != targetSrHz || inCh != targetCh))
                        {
                            short[] resampled = Xma1Encoder.PreparePcm(pcmBytes, inRate, inCh, targetSrHz, targetCh);
                            pcmBytes = new byte[resampled.Length * 2];
                            Buffer.BlockCopy(resampled, 0, pcmBytes, 0, pcmBytes.Length);
                            inRate = targetSrHz;
                            inCh = targetCh;
                        }

                        byte[] xmaBytes = Xma1Encoder.Encode(
                            pcmBytes, inRate, inCh,
                            out var outSrEnum, out int outSrHz,
                            out var outEncEnum, out int outCh,
                            out uint outSamples);

                        if (!haveFormat)
                        {
                            targetSrEnum = outSrEnum;
                            targetSrHz = outSrHz;
                            targetEncEnum = outEncEnum;
                            targetCh = outCh;
                            haveFormat = true;
                        }

                        int chunkOff = (int)combinedXma.Position;
                        combinedXma.Write(xmaBytes, 0, xmaBytes.Length);
                        prPerms.Add((mperm, chunkOff, xmaBytes.Length, outSamples));
                        totalEncodedPerms++;

                        int durMs = (int)Math.Ceiling(outSamples * 1000.0 / outSrHz);
                        if (durMs > maxPlayTimeMs) maxPlayTimeMs = durMs;
                    }

                    if (prPerms.Count > 0)
                        encodedPitchRanges.Add((mpr, prPerms));
                }

                if (totalEncodedPerms == 0 || combinedXma.Length == 0)
                    return false;

                // Create Xbox 360 SoundResourceDefinition
                var sndResDef = new SoundResourceDefinition
                {
                    Data = new TagData(combinedXma.ToArray())
                };
                var resRef = dest.ResourceCacheGen3.CreateSoundResource(sndResDef);
                TrackResource(resRef);
                mccSnd.Resource = resRef;

                // 1. PlatformCodecIndex (deduplicate in destUgh)
                if (destUgh.PlatformCodecs == null) destUgh.PlatformCodecs = new List<PlatformCodec>();
                int codecIdx = -1;
                for (int i = 0; i < destUgh.PlatformCodecs.Count; i++)
                {
                    var c = destUgh.PlatformCodecs[i];
                    if (c.SampleRate.value == targetSrEnum && c.Encoding == targetEncEnum && c.Compression == Compression.XMA)
                    {
                        codecIdx = i;
                        break;
                    }
                }
                if (codecIdx < 0)
                {
                    codecIdx = destUgh.PlatformCodecs.Count;
                    destUgh.PlatformCodecs.Add(new PlatformCodec
                    {
                        SampleRate = new SampleRate { value = targetSrEnum },
                        Encoding = targetEncEnum,
                        Compression = Compression.XMA
                    });
                }
                sr.PlatformCodecIndex = (short)codecIdx;

                // 2. PlaybackParameterIndex
                if (sr.PlaybackParameterIndex >= 0 && mccUgh.PlaybackParameters != null && sr.PlaybackParameterIndex < mccUgh.PlaybackParameters.Count)
                {
                    if (destUgh.PlaybackParameters == null) destUgh.PlaybackParameters = new List<PlaybackParameter>();
                    var mp = mccUgh.PlaybackParameters[sr.PlaybackParameterIndex];
                    sr.PlaybackParameterIndex = (short)destUgh.PlaybackParameters.Count;
                    destUgh.PlaybackParameters.Add(mp);
                }
                else sr.PlaybackParameterIndex = -1;

                // 3. ScaleIndex
                if (sr.ScaleIndex >= 0 && mccUgh.Scales != null && sr.ScaleIndex < mccUgh.Scales.Count)
                {
                    if (destUgh.Scales == null) destUgh.Scales = new List<Scale>();
                    var ms = mccUgh.Scales[sr.ScaleIndex];
                    sr.ScaleIndex = (short)destUgh.Scales.Count;
                    destUgh.Scales.Add(ms);
                }
                else sr.ScaleIndex = -1;

                // 4. PromotionIndex
                if (sr.PromotionIndex >= 0 && mccUgh.Promotions != null && sr.PromotionIndex < mccUgh.Promotions.Count)
                {
                    if (destUgh.Promotions == null) destUgh.Promotions = new List<Promotion>();
                    if (destUgh.Promotions.Count < 127)
                    {
                        var mpr = mccUgh.Promotions[sr.PromotionIndex];
                        sr.PromotionIndex = (sbyte)destUgh.Promotions.Count;
                        destUgh.Promotions.Add(mpr);
                    }
                    else sr.PromotionIndex = -1;
                }
                else sr.PromotionIndex = -1;

                // 5. CustomPlaybackIndex
                if (sr.CustomPlaybackIndex >= 0 && mccUgh.CustomPlaybacks != null && sr.CustomPlaybackIndex < mccUgh.CustomPlaybacks.Count)
                {
                    if (destUgh.CustomPlaybacks == null) destUgh.CustomPlaybacks = new List<CustomPlayback>();
                    if (destUgh.CustomPlaybacks.Count < 127)
                    {
                        var mcp = mccUgh.CustomPlaybacks[sr.CustomPlaybackIndex];
                        sr.CustomPlaybackIndex = (sbyte)destUgh.CustomPlaybacks.Count;
                        destUgh.CustomPlaybacks.Add(mcp);
                    }
                    else sr.CustomPlaybackIndex = -1;
                }
                else sr.CustomPlaybackIndex = -1;

                // 6. PitchRanges -> Permutations -> PermutationChunks
                if (destUgh.PitchRanges == null) destUgh.PitchRanges = new List<PitchRange>();
                if (destUgh.PitchRangeParameters == null) destUgh.PitchRangeParameters = new List<PitchRangeParameter>();
                if (destUgh.Permutations == null) destUgh.Permutations = new List<Permutation>();
                if (destUgh.PermutationChunks == null) destUgh.PermutationChunks = new List<PermutationChunk>();
                if (destUgh.RuntimePermutationFlags == null) destUgh.RuntimePermutationFlags = new List<byte>();

                int newFirstPr = destUgh.PitchRanges.Count;
                foreach (var (mpr, prPerms) in encodedPitchRanges)
                {
                    short newImportIdx = GetOrAddDestImportName(mcc, mccUgh, mpr.ImportNameIndex);
                    short newPrParamIdx = -1;
                    if (mpr.PitchRangeParametersIndex >= 0 && mccUgh.PitchRangeParameters != null && mpr.PitchRangeParametersIndex < mccUgh.PitchRangeParameters.Count)
                    {
                        var dpParam = mccUgh.PitchRangeParameters[mpr.PitchRangeParametersIndex];
                        int foundParam = -1;
                        for (int k = 0; k < destUgh.PitchRangeParameters.Count; k++)
                        {
                            var ep = destUgh.PitchRangeParameters[k];
                            if (ep.NaturalPitch == dpParam.NaturalPitch &&
                                ep.BendBounds.Lower == dpParam.BendBounds.Lower && ep.BendBounds.Upper == dpParam.BendBounds.Upper &&
                                ep.MaxGainPitchBounds.Lower == dpParam.MaxGainPitchBounds.Lower && ep.MaxGainPitchBounds.Upper == dpParam.MaxGainPitchBounds.Upper &&
                                ep.PlaybackBendBounds.Lower == dpParam.PlaybackBendBounds.Lower && ep.PlaybackBendBounds.Upper == dpParam.PlaybackBendBounds.Upper)
                            {
                                foundParam = k;
                                break;
                            }
                        }
                        if (foundParam < 0)
                        {
                            foundParam = destUgh.PitchRangeParameters.Count;
                            destUgh.PitchRangeParameters.Add(dpParam);
                        }
                        newPrParamIdx = (short)foundParam;
                    }

                    int actualCount = prPerms.Count;
                    short newRtFlagIdx = -1;
                    if (actualCount > 0)
                    {
                        int startBit = destUgh.RuntimePermutationFlags.Count * 8;
                        int bytesNeeded = (actualCount + 7) >> 3;
                        for (int b = 0; b < bytesNeeded; b++)
                            destUgh.RuntimePermutationFlags.Add(0);
                        newRtFlagIdx = (short)startBit;
                    }

                    ushort newFirstPerm = (ushort)destUgh.Permutations.Count;
                    foreach (var (mperm, chunkOff, chunkLen, outSamples) in prPerms)
                    {
                        short newPermImportIdx = GetOrAddDestImportName(mcc, mccUgh, mperm.ImportNameIndex);
                        int newChunkIdx = destUgh.PermutationChunks.Count;
                        destUgh.PermutationChunks.Add(new PermutationChunk
                        {
                            Offset = chunkOff,
                            EncodedSize = unchecked((int)(0xE8000000u | ((uint)chunkLen & 0x03FFFFFFu))),
                            RuntimeIndex = -1,
                            FirstSample = (uint)Xma1Encoder.FirstSampleOffset,
                            LastSample = (uint)Xma1Encoder.FirstSampleOffset + outSamples
                        });

                        destUgh.Permutations.Add(new Permutation
                        {
                            ImportNameIndex = newPermImportIdx,
                            EncodedSkipFraction = mperm.EncodedSkipFraction,
                            SampleCount = outSamples,
                            FirstPermutationChunkIndex = newChunkIdx,
                            PermutationChunkCount = 1,
                            EncodedGain = mperm.EncodedGain,
                            PermutationInfoIndex = -1
                        });
                    }

                    short encodedPermCount = (short)(((actualCount & 63) << 4) | 0x0400);
                    destUgh.PitchRanges.Add(new PitchRange
                    {
                        ImportNameIndex = newImportIdx,
                        PitchRangeParametersIndex = newPrParamIdx,
                        EncodedPermutationDataIndex = -1,
                        EncodedRuntimePermutationFlagIndex = newRtFlagIdx,
                        EncodedPermutationCount = encodedPermCount,
                        FirstPermutationIndex = newFirstPerm
                    });
                }

                sr.PitchRangeIndex = (short)newFirstPr;
                sr.PitchRangeCount = (sbyte)encodedPitchRanges.Count;
                sr.LanguageIndex = -1;
                sr.ExtraInfoIndex = -1;
                if (maxPlayTimeMs > 0)
                    sr.MaximumPlayTime = maxPlayTimeMs;
                mccSnd.SoundReference = sr;

                destUghDirty = true;
                countConvertedMccSounds++;
                Console.WriteLine($"    [FMOD -> XMA1] {key}: {totalEncodedPerms} perm(s), {targetSrHz} Hz {targetEncEnum}, {combinedXma.Length / 1024} KB");
                return true;
            }

            // Convert MCC ModelAnimationTagResource (LE -> Xbox 360 BE) across all Halo 3 animation codecs
            TagResourceReference ConvertMccAnimationResource(TagResourceReference mccRef)
            {
                if (mccRef == null || mccRef.Gen3ResourceID == DatumHandle.None)
                    return null;
                var resDef = mcc.ResourceCache.GetModelAnimationTagResource(mccRef);
                if (resDef == null)
                    return null;

                if (resDef.GroupMembers != null)
                {
                    foreach (var member in resDef.GroupMembers)
                    {
                        member.Name = RemapStringId(mcc, member.Name);
                        var animData = member.AnimationData?.Data;
                        if (animData == null || animData.Length == 0)
                            continue;

                        int movementDataSize = member.PackedDataSizes.MovementData;
                        int staticNodeFlagsSize = member.PackedDataSizes.StaticNodeFlags;
                        int animatedNodeFlagsSize = member.PackedDataSizes.AnimatedNodeFlags;
                        int compressedDataSize = member.PackedDataSizes.CompressedDataSize;
                        int staticDataSize = member.PackedDataSizes.StaticDataSize;

                        using (var sourceStream = new MemoryStream(animData))
                        using (var sourceReader = new EndianReader(sourceStream, EndianFormat.LittleEndian))
                        using (var destAnimStream = new MemoryStream(animData.Length))
                        using (var destWriter = new EndianWriter(destAnimStream, EndianFormat.BigEndian))
                        {
                            var dataContext = new DataSerializationContext(sourceReader, destWriter, CacheAddressType.Memory, false);

                            var codec = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.Codec>(dataContext);
                            dest.Serializer.Serialize(dataContext, codec);

                            if (codec.AnimationCodec == ModelAnimationTagResource.AnimationCompressionFormats.Type1)
                            {
                                var format1 = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.UncompressedHeader>(dataContext);
                                dest.Serializer.Serialize(dataContext, format1);

                                for (int i = 0; i < codec.RotationNodeCount; i++)
                                    dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.RotationFrame>(dataContext));

                                sourceStream.Position = format1.TranslationDataOffset;
                                destAnimStream.Position = sourceStream.Position;
                                for (int i = 0; i < codec.TranslationNodeCount; i++)
                                    dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.PositionFrame>(dataContext));

                                sourceStream.Position = format1.ScaleDataOffset;
                                destAnimStream.Position = sourceStream.Position;
                                for (int i = 0; i < codec.ScaleNodeCount; i++)
                                    dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));

                                codec = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.Codec>(dataContext);
                                dest.Serializer.Serialize(dataContext, codec);
                            }

                            switch (codec.AnimationCodec)
                            {
                                case ModelAnimationTagResource.AnimationCompressionFormats.Type3:
                                {
                                    var header = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.UncompressedHeader>(dataContext);
                                    dest.Serializer.Serialize(dataContext, header);

                                    for (int nodeIndex = 0; nodeIndex < codec.RotationNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.RotationFrame>(dataContext));

                                    sourceStream.Position = header.TranslationDataOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    for (int nodeIndex = 0; nodeIndex < codec.TranslationNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.PositionFrame>(dataContext));

                                    sourceStream.Position = header.ScaleDataOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    for (int nodeIndex = 0; nodeIndex < codec.ScaleNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));
                                    break;
                                }

                                case ModelAnimationTagResource.AnimationCompressionFormats.Type4:
                                case ModelAnimationTagResource.AnimationCompressionFormats.Type5:
                                case ModelAnimationTagResource.AnimationCompressionFormats.Type6:
                                case ModelAnimationTagResource.AnimationCompressionFormats.Type7:
                                {
                                    var chdr = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.CompressedHeader>(dataContext);
                                    dest.Serializer.Serialize(dataContext, chdr);

                                    var rotCounts = new List<uint>(codec.RotationNodeCount);
                                    var posCounts = new List<uint>(codec.TranslationNodeCount);
                                    var sclCounts = new List<uint>(codec.ScaleNodeCount);

                                    for (int i = 0; i < codec.RotationNodeCount; i++)
                                    {
                                        var fi = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfo>(dataContext);
                                        dest.Serializer.Serialize(dataContext, fi);
                                        rotCounts.Add(fi.FrameCount & 0x00000FFFu);
                                    }
                                    for (int i = 0; i < codec.TranslationNodeCount; i++)
                                    {
                                        var fi = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfo>(dataContext);
                                        dest.Serializer.Serialize(dataContext, fi);
                                        posCounts.Add(fi.FrameCount & 0x00000FFFu);
                                    }
                                    for (int i = 0; i < codec.ScaleNodeCount; i++)
                                    {
                                        var fi = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfo>(dataContext);
                                        dest.Serializer.Serialize(dataContext, fi);
                                        sclCounts.Add(fi.FrameCount & 0x00000FFFu);
                                    }

                                    bool isType5or7 = codec.AnimationCodec == ModelAnimationTagResource.AnimationCompressionFormats.Type5 ||
                                                      codec.AnimationCodec == ModelAnimationTagResource.AnimationCompressionFormats.Type7;

                                    sourceStream.Position = chdr.RotationKeyframesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in rotCounts)
                                        for (int i = 0; i < fc; i++)
                                            if (isType5or7) dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.KeyframeType5>(dataContext));
                                            else dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.Keyframe>(dataContext));

                                    sourceStream.Position = chdr.PositionKeyframesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in posCounts)
                                        for (int i = 0; i < fc; i++)
                                            if (isType5or7) dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.KeyframeType5>(dataContext));
                                            else dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.Keyframe>(dataContext));

                                    sourceStream.Position = chdr.ScaleKeyframesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in sclCounts)
                                        for (int i = 0; i < fc; i++)
                                            if (isType5or7) dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.KeyframeType5>(dataContext));
                                            else dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.Keyframe>(dataContext));

                                    sourceStream.Position = chdr.RotationFramesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in rotCounts)
                                        for (int i = 0; i < fc; i++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.RotationFrame>(dataContext));

                                    sourceStream.Position = chdr.PositionFramesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in posCounts)
                                        for (int i = 0; i < fc; i++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.PositionFrame>(dataContext));

                                    sourceStream.Position = chdr.ScaleFramesOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    foreach (var fc in sclCounts)
                                        for (int i = 0; i < fc; i++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));
                                    break;
                                }

                                case ModelAnimationTagResource.AnimationCompressionFormats.Type8:
                                {
                                    var format8 = mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.UncompressedHeader>(dataContext);
                                    dest.Serializer.Serialize(dataContext, format8);

                                    for (int nodeIndex = 0; nodeIndex < codec.RotationNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.RotationFrameFloat>(dataContext));

                                    sourceStream.Position = format8.TranslationDataOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    for (int nodeIndex = 0; nodeIndex < codec.TranslationNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.PositionFrame>(dataContext));

                                    sourceStream.Position = format8.ScaleDataOffset + staticDataSize;
                                    destAnimStream.Position = sourceStream.Position;
                                    for (int nodeIndex = 0; nodeIndex < codec.ScaleNodeCount; nodeIndex++)
                                        for (int frameIndex = 0; frameIndex < member.FrameCount; frameIndex++)
                                            dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));
                                    break;
                                }

                                case ModelAnimationTagResource.AnimationCompressionFormats.None_:
                                    member.AnimationData.Data = animData;
                                    continue;

                                default:
                                    Console.WriteLine($"  [WARN] Unsupported MCC animation codec {codec.AnimationCodec}; skipping member.");
                                    continue;
                            }

                            // Node flag blocks (each uint32 word swapped LE -> BE)
                            sourceStream.Position = staticDataSize + compressedDataSize;
                            destAnimStream.Position = sourceStream.Position;
                            for (int f = 0; f < staticNodeFlagsSize; f += 4)
                                dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));
                            for (int f = 0; f < animatedNodeFlagsSize; f += 4)
                                dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.ScaleFrame>(dataContext));

                            // Root movement data
                            switch (member.MovementDataType)
                            {
                                case ModelAnimationTagResource.GroupMemberMovementDataType.dx_dy:
                                    for (int i = 0; i < member.FrameCount; i++)
                                        dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfoDxDy>(dataContext));
                                    break;
                                case ModelAnimationTagResource.GroupMemberMovementDataType.dx_dy_dyaw:
                                    for (int i = 0; i < member.FrameCount; i++)
                                        dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfoDxDyDyaw>(dataContext));
                                    break;
                                case ModelAnimationTagResource.GroupMemberMovementDataType.dx_dy_dz_dyaw:
                                    for (int i = 0; i < member.FrameCount; i++)
                                        dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.FrameInfoDxDyDzDyaw>(dataContext));
                                    break;
                            }

                            // Pill offset data
                            if (member.PackedDataSizes.PillOffsetData > 0)
                            {
                                for (int i = 0; i < member.FrameCount; i++)
                                    dest.Serializer.Serialize(dataContext, mcc.Deserializer.Deserialize<ModelAnimationTagResource.GroupMember.PositionFrame>(dataContext));
                            }

                            member.AnimationData.Data = destAnimStream.ToArray();
                        }
                    }
                }

                var created = dest.ResourceCacheGen3.CreateModelAnimationGraphResource(resDef);
                TrackResource(created);
                return created;
            }

            // Forward declarations for mutual recursion
            Func<GameCacheGen3, Stream, CachedTag, CachedTagGen3> PortTagFromSource = null;
            Action<GameCacheGen3, Stream, object, bool> RemapObjectGraph = null;

            // Copy a Gen3 resource verbatim from a retail Xbox 360 donor map into dest
            TagResourceReference CopyRetailResource(GameCacheGen3 donor, TagResourceReference donorRef)
            {
                TagResourceReference InvalidRef() => new TagResourceReference { Gen3ResourceID = DatumHandle.None };
                if (donorRef == null || donorRef.Gen3ResourceID == DatumHandle.None)
                    return InvalidRef();
                var tr = donor.ResourceCacheGen3.GetTagResourceFromReference(donorRef);
                if (!donor.ResourceCacheGen3.IsResourceValid(tr))
                    return InvalidRef();

                // Skip stripped/unpaged stub resources (e.g. unused campaign tags with RequiredPageIndex == -1 && OptionalPageIndex == -1)
                if (tr.SegmentIndex < 0 || tr.SegmentIndex >= donor.ResourceCacheGen3.ResourceLayoutTable.Sections.Count)
                    return InvalidRef();
                var donorSeg = donor.ResourceCacheGen3.ResourceLayoutTable.Sections[tr.SegmentIndex];
                if (donorSeg.RequiredPageIndex < 0 && donorSeg.OptionalPageIndex < 0)
                    return InvalidRef();

                string typeName = donor.StringTable.GetString(donor.ResourceCacheGen3.ResourceGestalt.ResourceDefinitions[tr.ResourceTypeIndex].Name);
                TagResourceReference created = null;
                switch (typeName)
                {
                    case "bitmap_texture_interop_resource":
                        var b = donor.ResourceCache.GetBitmapTextureInteropResource(donorRef);
                        created = b != null ? dest.ResourceCacheGen3.CreateBitmapResource(b) : null;
                        break;
                    case "bitmap_texture_interleaved_interop_resource":
                        var bi = donor.ResourceCache.GetBitmapTextureInterleavedInteropResource(donorRef);
                        created = bi != null ? dest.ResourceCacheGen3.CreateBitmapInterleavedResource(bi) : null;
                        break;
                    case "render_geometry_api_resource_definition":
                        var rg = donor.ResourceCache.GetRenderGeometryApiResourceDefinition(donorRef);
                        if (rg != null)
                        {
                            if (rg.Textures != null) rg.Textures.AddressType = CacheAddressType.Definition;
                            if (rg.InterleavedTextures != null) rg.InterleavedTextures.AddressType = CacheAddressType.Definition;
                            if (rg.VertexBuffers != null) rg.VertexBuffers.AddressType = CacheAddressType.Definition;
                            if (rg.IndexBuffers != null) rg.IndexBuffers.AddressType = CacheAddressType.Definition;
                        }
                        created = rg != null ? dest.ResourceCacheGen3.CreateRenderGeometryApiResource(rg) : null;
                        break;
                    case "model_animation_tag_resource":
                        var ma = donor.ResourceCache.GetModelAnimationTagResource(donorRef);
                        if (ma?.GroupMembers != null)
                        {
                            foreach (var member in ma.GroupMembers)
                                member.Name = RemapStringId(donor, member.Name);
                        }
                        created = ma != null ? dest.ResourceCacheGen3.CreateModelAnimationGraphResource(ma) : null;
                        break;
                    case "sound_resource_definition":
                        var snd = donor.ResourceCache.GetSoundResourceDefinition(donorRef);
                        created = snd != null ? dest.ResourceCacheGen3.CreateSoundResource(snd) : null;
                        break;
                    case "structure_bsp_tag_resources":
                        var sb = donor.ResourceCache.GetStructureBspTagResources(donorRef);
                        if (sb != null) RemapObjectGraph(donor, GetDonorStream(donor.CacheFile.FullName), sb, false);
                        created = sb != null ? dest.ResourceCacheGen3.CreateStructureBspResource(sb) : null;
                        break;
                    case "structure_bsp_cache_file_tag_resources":
                        // Halo 3 Retail Xbox 360 has only 6 resource definitions; skip ODST/MCC-only pathfinding resource
                        return null;
                    case "bink_resource":
                        var bk = donor.ResourceCache.GetBinkResource(donorRef);
                        created = bk != null ? dest.ResourceCacheGen3.CreateBinkResource(bk) : null;
                        break;
                    default:
                        Console.WriteLine($"  [WARN] Unhandled retail resource type: {typeName}");
                        return null;
                }
                TrackResource(created);
                return created;
            }

            // Reflection-based recursive object graph walker: remaps CachedTag, StringId, TagResourceReference (for retail donors), and TagHkpMoppCode (for MCC)
            var typeFieldsCache = new Dictionary<Type, FieldInfo[]>();
            FieldInfo[] GetWalkableFields(Type t)
            {
                if (!typeFieldsCache.TryGetValue(t, out var fields))
                {
                    var list = new List<FieldInfo>();
                    for (Type cur = t; cur != null && cur != typeof(object) && cur != typeof(ValueType); cur = cur.BaseType)
                    {
                        foreach (var f in cur.GetFields(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
                        {
                            if (f.IsStatic || f.IsLiteral) continue;
                            var attrs = f.GetCustomAttributes<TagFieldAttribute>();
                            if (attrs.Any(a => a.Flags.HasFlag(TagFieldFlags.Runtime))) continue;
                            list.Add(f);
                        }
                    }
                    fields = list.ToArray();
                    typeFieldsCache[t] = fields;
                }
                return fields;
            }

            TDst ConvertFlagsByName<TSrc, TDst>(TSrc src) where TSrc : struct, Enum where TDst : struct, Enum
            {
                ulong srcVal = Convert.ToUInt64(src);
                if (srcVal == 0) return default;
                ulong dstVal = 0;
                foreach (TSrc bit in Enum.GetValues<TSrc>())
                {
                    ulong bv = Convert.ToUInt64(bit);
                    if (bv != 0 && (srcVal & bv) == bv)
                    {
                        if (Enum.TryParse<TDst>(bit.ToString(), out var mapped))
                            dstVal |= Convert.ToUInt64(mapped);
                    }
                }
                return (TDst)Enum.ToObject(typeof(TDst), dstVal);
            }

            TDst ConvertEnumByName<TSrc, TDst>(TSrc src) where TSrc : struct, Enum where TDst : struct, Enum
            {
                if (Enum.TryParse<TDst>(src.ToString(), out var mapped))
                    return mapped;
                return default;
            }

            RemapObjectGraph = (GameCacheGen3 srcCache, Stream srcStream, object obj, bool isMcc) =>
            {
                if (obj == null) return;
                var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);

                void Walk(object cur)
                {
                    if (cur == null) return;
                    Type type = cur.GetType();
                    if (type.IsPrimitive || type == typeof(string) || type.IsEnum || type == typeof(byte[])) return;

                    if (!type.IsValueType)
                    {
                        if (!visited.Add(cur)) return;
                    }

                    if (cur is RenderMethod embeddedRm && isMcc)
                    {
                        ConvertMccRenderMethod(embeddedRm, "embedded_rm");
                        return;
                    }

                    if (cur is TagHkpMoppCode mopp && isMcc)
                    {
                        ConvertMccMoppDataToXbox360(mopp.Data);
                        return;
                    }

                    if (cur is RenderGeometry.PerMeshMoppBlock perMeshMopp && isMcc)
                    {
                        ConvertMccMoppCodeBlobTo360(perMeshMopp.MoppCode);
                        return;
                    }

                    if (cur is PhysicsModel phmoObj && isMcc && phmoObj.MoppData != null)
                    {
                        ConvertMccMoppCodeBlobTo360(phmoObj.MoppData);
                        // Fall through to remap remaining fields on PhysicsModel
                    }

                    if (cur is TagFunction tagFn && isMcc)
                    {
                        ConvertMccTagFunctionTo360(tagFn.Data);
                        return;
                    }

                    if (cur is StructureSurface ss && isMcc)
                    {
                        ss.FirstSurfaceToTriangleMappingIndexOld = (ushort)ss.FirstSurfaceToTriangleMappingIndex;
                        ss.SurfaceToTriangleMappingCountOld = (short)ss.SurfaceToTriangleMappingCount;
                        return;
                    }

                    if (cur is Effect eff && isMcc)
                    {
                        if (eff.Flags == EffectFlags.None && eff.FlagsMCC != EffectFlagsMCC.None)
                            eff.Flags = ConvertFlagsByName<EffectFlagsMCC, EffectFlags>(eff.FlagsMCC);
                        // Fall through to walk remaining fields on Effect
                    }

                    if (cur is Item.ItemDefinitionFlags itemFlags && isMcc)
                    {
                        if (itemFlags.Flags == Item.ItemFlagBits.None && itemFlags.FlagsMCC != Item.ItemFlagBitsMCC.None)
                            itemFlags.Flags = ConvertFlagsByName<Item.ItemFlagBitsMCC, Item.ItemFlagBits>(itemFlags.FlagsMCC);
                        return;
                    }

                    if (cur is Unit.UnitDefinitionFlags unitFlags && isMcc)
                    {
                        if (unitFlags.Flags == Unit.UnitFlagBits.None && unitFlags.FlagsMCC != Unit.UnitFlagBitsMCC.None)
                            unitFlags.Flags = ConvertFlagsByName<Unit.UnitFlagBitsMCC, Unit.UnitFlagBits>(unitFlags.FlagsMCC);
                        return;
                    }

                    if (cur is ChudDefinition.HudWidgetBase.StateDatum chudSd && isMcc)
                    {
                        if (chudSd.GameStateH3 == 0 && chudSd.GameStateMCC != 0)
                            chudSd.GameStateH3 = ConvertFlagsByName<ChudDefinition.HudWidgetBase.StateDatum.GameStateFlagsMCC, ChudDefinition.HudWidgetBase.StateDatum.GameStateFlagsH3>(chudSd.GameStateMCC);
                        if (chudSd.SandboxState == 0 && chudSd.SandboxStateMCC != 0)
                            chudSd.SandboxState = chudSd.SandboxStateMCC;
                        if (chudSd.NonWeaponFlash == 0 && chudSd.NonWeaponFlashMCC != 0)
                            chudSd.NonWeaponFlash = ConvertFlagsByName<ChudDefinition.HudWidgetBase.StateDatum.NonWeaponFlashFlagsMCC, ChudDefinition.HudWidgetBase.StateDatum.NonWeaponFlashFlags>(chudSd.NonWeaponFlashMCC);
                        // Fall through so any remaining fields are still walked
                    }

                    if (cur is ChudDefinition.HudWidgetBase.RenderDatum chudRd && isMcc)
                    {
                        if (chudRd.ExternalInput_H3 == 0 && chudRd.ExternalInput_H3MCC != 0)
                            chudRd.ExternalInput_H3 = ConvertEnumByName<ChudDefinition.HudWidgetBase.RenderDatum.ChudRenderExternalInput_H3MCC, ChudDefinition.HudWidgetBase.RenderDatum.ChudRenderExternalInput_H3>(chudRd.ExternalInput_H3MCC);
                        if (chudRd.RangeInput_H3 == 0 && chudRd.RangeInput_H3MCC != 0)
                            chudRd.RangeInput_H3 = ConvertEnumByName<ChudDefinition.HudWidgetBase.RenderDatum.ChudRenderExternalInput_H3MCC, ChudDefinition.HudWidgetBase.RenderDatum.ChudRenderExternalInput_H3>(chudRd.RangeInput_H3MCC);
                        // Fall through so any remaining fields are still walked
                    }

                    if (cur is ChudDefinition.HudWidget.TextWidget chudTw && isMcc)
                    {
                        if (chudTw.TextFlags_H3Original == 0 && chudTw.TextFlags_H3MCC != 0)
                            chudTw.TextFlags_H3Original = ConvertFlagsByName<ChudDefinition.HudWidget.TextWidget.WidgetTextFlags_H3MCC, ChudDefinition.HudWidget.TextWidget.WidgetTextFlags_H3Original>(chudTw.TextFlags_H3MCC);
                        if (chudTw.Font_H3 == 0 && chudTw.Font_H3MCC != 0)
                            chudTw.Font_H3 = ConvertEnumByName<WidgetFontValue_H3MCC, WidgetFontValue_H3Original>(chudTw.Font_H3MCC);
                        // Fall through so any remaining fields are still walked
                    }

                    if (cur is Array arr)
                    {
                        Type elemType = type.GetElementType();
                        if (elemType.IsPrimitive || elemType == typeof(string) || elemType.IsEnum) return;
                        for (int i = 0; i < arr.Length; i++)
                        {
                            object val = arr.GetValue(i);
                            if (val == null) continue;
                            if (val is CachedTag ct)
                                arr.SetValue(PortTagFromSource(srcCache, srcStream, ct), i);
                            else if (val is StringId sid)
                                arr.SetValue(RemapStringId(srcCache, sid), i);
                            else if (val is TagResourceReference trr && !isMcc)
                                arr.SetValue(CopyRetailResource(srcCache, trr), i);
                            else
                                Walk(val);
                        }
                        return;
                    }

                    if (cur is IList list)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            object val = list[i];
                            if (val == null) continue;
                            if (val is CachedTag ct)
                                list[i] = PortTagFromSource(srcCache, srcStream, ct);
                            else if (val is StringId sid)
                                list[i] = RemapStringId(srcCache, sid);
                            else if (val is TagResourceReference trr && !isMcc)
                                list[i] = CopyRetailResource(srcCache, trr);
                            else
                            {
                                Walk(val);
                                if (val.GetType().IsValueType) list[i] = val;
                            }
                        }
                        return;
                    }

                    foreach (var f in GetWalkableFields(type))
                    {
                        Type ft = f.FieldType;
                        if (ft.IsPrimitive || ft == typeof(string) || ft.IsEnum || ft == typeof(byte[])) continue;
                        object val = f.GetValue(cur);
                        if (val == null) continue;

                        if (ft == typeof(CachedTag) || val is CachedTag)
                        {
                            f.SetValue(cur, PortTagFromSource(srcCache, srcStream, (CachedTag)val));
                        }
                        else if (ft == typeof(StringId))
                        {
                            f.SetValue(cur, RemapStringId(srcCache, (StringId)val));
                        }
                        else if (ft == typeof(TagResourceReference))
                        {
                            if (!isMcc)
                                f.SetValue(cur, CopyRetailResource(srcCache, (TagResourceReference)val));
                        }
                        else
                        {
                            Walk(val);
                            if (ft.IsValueType)
                                f.SetValue(cur, val);
                        }
                    }
                }

                Walk(obj);
            };

            // Convert MCC RenderMethod (rmsh, rmtr, rmw , rmd , etc.) to use a native retail 360 rmt2
            void ConvertMccRenderMethod(RenderMethod rm, string tagName)
            {
                if (rm.ShaderProperties == null || rm.ShaderProperties.Count == 0)
                    return;

                var sp = rm.ShaderProperties[0];
                if (sp.Template == null) return;

                var mccRmt2 = mcc.Deserialize<RenderMethodTemplate>(mccStream, sp.Template);
                string targetRmt2Name = ResolveRetailRmt2Name(sp.Template.Name);
                if (targetRmt2Name == null)
                    throw new InvalidOperationException($"Could not resolve any retail 360 rmt2 for {sp.Template.Name} (shader {tagName})");

                if (!string.Equals(targetRmt2Name, sp.Template.Name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(targetRmt2Name + "_0_0_0", sp.Template.Name, StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine($"  [rmt2 fallback] {tagName}: {sp.Template.Name} -> {targetRmt2Name}");
                }

                // Extract animated shader parameter bindings from MCC BEFORE overwriting sp constants/template!
                // ShaderFunctionHelper.GetAnimatedParameters reads only MCC SourceIndex + FunctionIndex (never MCC's DX11 RegisterIndex).
                var animatedParams = (sp.Functions != null && sp.Functions.Count > 0)
                    ? ShaderFunctionHelper.GetAnimatedParameters(mcc, rm, mccRmt2)
                    : new List<ShaderFunctionHelper.AnimatedParameter>();

                // Port the native retail 360 rmt2 (with its native 360 vtsh & pixl!)
                string donorPath = retailRmt2Donor[targetRmt2Name];
                var donor = donorCaches[donorPath];
                var donorStream = GetDonorStream(donorPath);
                var donorRmt2Tag = donor.TagCache.GetTag(targetRmt2Name, new Tag("rmt2"));
                var destRmt2Tag = PortTagFromSource(donor, donorStream, donorRmt2Tag);
                var retRmt2 = donor.Deserialize<RenderMethodTemplate>(donorStream, donorRmt2Tag);

                // Trim rm.Options to match retail 360 rmt2 option count
                int targetOptCount = targetRmt2Name.Substring(targetRmt2Name.LastIndexOf('\\') + 1)
                    .Split('_', StringSplitOptions.RemoveEmptyEntries).Length;
                if (rm.Options != null && rm.Options.Count > targetOptCount)
                    rm.Options = rm.Options.Take(targetOptCount).ToList();

                // Build lookup maps from MCC rmt2 parameter names -> indices
                var mccTexIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < (mccRmt2.TextureParameterNames?.Count ?? 0); i++)
                    mccTexIdx[mcc.StringTable.GetString(mccRmt2.TextureParameterNames[i].Name) ?? ""] = i;

                var mccRealIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < (mccRmt2.RealParameterNames?.Count ?? 0); i++)
                    mccRealIdx[mcc.StringTable.GetString(mccRmt2.RealParameterNames[i].Name) ?? ""] = i;

                var mccIntIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < (mccRmt2.IntegerParameterNames?.Count ?? 0); i++)
                    mccIntIdx[mcc.StringTable.GetString(mccRmt2.IntegerParameterNames[i].Name) ?? ""] = i;

                var mccBoolIdx = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < (mccRmt2.BooleanParameterNames?.Count ?? 0); i++)
                    mccBoolIdx[mcc.StringTable.GetString(mccRmt2.BooleanParameterNames[i].Name) ?? ""] = i;

                // Build set of retail texture parameter names so we know which missing RealConstants are UV transforms
                var retTexParamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                for (int i = 0; i < (retRmt2.TextureParameterNames?.Count ?? 0); i++)
                    retTexParamNames.Add(donor.StringTable.GetString(retRmt2.TextureParameterNames[i].Name) ?? "");

                bool isWaterTemplate = targetRmt2Name.StartsWith(@"shaders\water_templates\", StringComparison.OrdinalIgnoreCase);
                bool mccWaterFoamNone = false;
                bool mccWaterGlobalShapeNone = false;
                if (isWaterTemplate && sp.Template?.Name != null)
                {
                    var wOpts = sp.Template.Name.Substring(sp.Template.Name.LastIndexOf('\\') + 1)
                        .Split('_', StringSplitOptions.RemoveEmptyEntries);
                    if (wOpts.Length > 6 && int.TryParse(wOpts[6], out int gsOpt) && gsOpt == 0)
                        mccWaterGlobalShapeNone = true;
                    if (wOpts.Length > 7 && int.TryParse(wOpts[7], out int fmOpt) && fmOpt == 0)
                        mccWaterFoamNone = true;
                }

                RenderMethod.RenderMethodPostprocessBlock.RealConstant DefaultMissingRealConstant(string pname)
                {
                    if (isWaterTemplate)
                    {
                        // CRITICAL: In Halo 3 water_shading.fx:
                        //   foam_factor_auto = pow(saturate((base_tex.z - foam_height) / saturate(base_tex.w - foam_height)), foam_pow);
                        // Leaving foam_pow = 0 causes pow(x, 0) = 1.0 everywhere -> solid white foam across the entire pond!
                        if (pname.Equals("foam_height", StringComparison.OrdinalIgnoreCase))
                        {
                            float fh = mccWaterFoamNone ? 1000f : 1f;
                            return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = fh, Arg1 = fh, Arg2 = fh, Arg3 = fh };
                        }
                        if (pname.Equals("foam_pow", StringComparison.OrdinalIgnoreCase))
                        {
                            float fp = mccWaterFoamNone ? 10f : 2f;
                            return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = fp, Arg1 = fp, Arg2 = fp, Arg3 = fp };
                        }
                        if (pname.Equals("globalshape_infuence_depth", StringComparison.OrdinalIgnoreCase))
                        {
                            float gs = mccWaterGlobalShapeNone ? 0.0001f : 1f;
                            return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = gs, Arg1 = gs, Arg2 = gs, Arg3 = gs };
                        }
                    }
                    if (retTexParamNames.Contains(pname) ||
                        pname.EndsWith("_map", StringComparison.OrdinalIgnoreCase) ||
                        pname.EndsWith("_xform", StringComparison.OrdinalIgnoreCase) ||
                        pname.EndsWith("_transform", StringComparison.OrdinalIgnoreCase) ||
                        (pname.EndsWith("_texture", StringComparison.OrdinalIgnoreCase) && !pname.StartsWith("use_", StringComparison.OrdinalIgnoreCase)))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 1f, Arg1 = 1f, Arg2 = 0f, Arg3 = 0f };
                    }
                    if (pname.Equals("use_material_texture", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0f, Arg1 = 0f, Arg2 = 0f, Arg3 = 0f };
                    }
                    if (pname.Equals("normal_specular_tint", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("glancing_specular_tint", StringComparison.OrdinalIgnoreCase))
                    {
                        if (mccRealIdx.TryGetValue("specular_tint", out int stIdx) && stIdx < sp.RealConstants.Count)
                            return sp.RealConstants[stIdx];
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 1f, Arg1 = 1f, Arg2 = 1f, Arg3 = 1f };
                    }
                    if (pname.Equals("normal_specular_power", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("glancing_specular_power", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("specular_power", StringComparison.OrdinalIgnoreCase))
                    {
                        float power = 16f;
                        if (mccRealIdx.TryGetValue("roughness", out int rIdx) && rIdx < sp.RealConstants.Count)
                        {
                            float r = Math.Clamp(sp.RealConstants[rIdx].Arg0, 0.05f, 1.0f);
                            power = Math.Clamp(2f / Math.Max(r * r, 0.04f), 4f, 64f);
                        }
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = power, Arg1 = power, Arg2 = power, Arg3 = power };
                    }
                    if (pname.Equals("water_color_pure", StringComparison.OrdinalIgnoreCase))
                    {
                        if (mccRealIdx.TryGetValue("water_diffuse", out int wdIdx) && wdIdx < sp.RealConstants.Count)
                            return sp.RealConstants[wdIdx];
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0.05f, Arg1 = 0.12f, Arg2 = 0.10f, Arg3 = 1f };
                    }
                    if (pname.Equals("fresnel_curve_steepness", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 5f, Arg1 = 5f, Arg2 = 5f, Arg3 = 5f };
                    }
                    if (pname.IndexOf("self_illum", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pname.IndexOf("emissive", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        pname.Equals("albedo_specular_tint_blend", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("analytical_anti_shadow_control", StringComparison.OrdinalIgnoreCase) ||
                        pname.EndsWith("_contribution", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0f, Arg1 = 0f, Arg2 = 0f, Arg3 = 0f };
                    }
                    if (pname.Equals("env_roughness_scale", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0.5f, Arg1 = 0.5f, Arg2 = 0.5f, Arg3 = 0.5f };
                    }
                    if (pname.EndsWith("_tint", StringComparison.OrdinalIgnoreCase) ||
                        pname.EndsWith("_color", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("diffuse_coefficient", StringComparison.OrdinalIgnoreCase) ||
                        pname.Equals("bump_detail_coefficient", StringComparison.OrdinalIgnoreCase))
                    {
                        return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 1f, Arg1 = 1f, Arg2 = 1f, Arg3 = 1f };
                    }
                    return new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0f, Arg1 = 0f, Arg2 = 0f, Arg3 = 0f };
                }

                // Detect whether the MCC source shader used an MCC-only PBR material_model (Cat[4] = 9..16 except 12),
                // where PBR material_texture (*_rough.bitm) overrides legacy scalar constants and uses dielectric F0 = 0.04.
                // When mapped to retail 360 cook_torrance (mm = 1, use_material_texture = 0), legacy/PBR-scaled constants
                // like specular_coefficient = 200.0 (climber/dead_leaves/grip_pad) or fresnel_color = 0.50 + diffuse = 0.30 (fern)
                // blow out foliage and stone to neon yellow or silver-white unless calibrated to retail 360 ranges.
                bool isMccPbrMaterial = false;
                if (sp.Template.Name != null && sp.Template.Name.StartsWith(@"shaders\shader_templates\", StringComparison.OrdinalIgnoreCase))
                {
                    var srcOpts = sp.Template.Name.Substring(sp.Template.Name.LastIndexOf('\\') + 1)
                        .Split('_', StringSplitOptions.RemoveEmptyEntries);
                    if (srcOpts.Length > 4 && int.TryParse(srcOpts[4], out int srcMm))
                        isMccPbrMaterial = srcMm >= 8 && srcMm <= 16 && srcMm != 12;
                }

                // Remap RealConstants first (so TextureTransformConstantIndex can be remapped accurately!)
                var oldRealToNewReal = new Dictionary<int, int>();
                var newReals = new List<RenderMethod.RenderMethodPostprocessBlock.RealConstant>();
                for (int i = 0; i < (retRmt2.RealParameterNames?.Count ?? 0); i++)
                {
                    string pname = donor.StringTable.GetString(retRmt2.RealParameterNames[i].Name) ?? "";
                    if (mccRealIdx.TryGetValue(pname, out int srcIdx) && srcIdx < sp.RealConstants.Count)
                    {
                        oldRealToNewReal[srcIdx] = i;
                        var rc = sp.RealConstants[srcIdx];
                        if (isMccPbrMaterial)
                        {
                            if (pname.Equals("specular_coefficient", StringComparison.OrdinalIgnoreCase))
                            {
                                float sc = rc.Arg0;
                                if (sc > 2.0f) sc = 0.20f;
                                else if (sc > 0.35f) sc = 0.35f;
                                rc = new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = sc, Arg1 = sc, Arg2 = sc, Arg3 = sc };
                            }
                            else if (pname.Equals("fresnel_color", StringComparison.OrdinalIgnoreCase))
                            {
                                rc = new RenderMethod.RenderMethodPostprocessBlock.RealConstant
                                {
                                    Arg0 = Math.Min(rc.Arg0, 0.25f),
                                    Arg1 = Math.Min(rc.Arg1, 0.25f),
                                    Arg2 = Math.Min(rc.Arg2, 0.25f),
                                    Arg3 = rc.Arg3
                                };
                            }
                            else if (pname.Equals("diffuse_coefficient", StringComparison.OrdinalIgnoreCase))
                            {
                                if (rc.Arg0 > 0.0f && rc.Arg0 < 0.85f)
                                    rc = new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0.85f, Arg1 = 0.85f, Arg2 = 0.85f, Arg3 = 0.85f };
                            }
                            else if (pname.Equals("environment_map_specular_contribution", StringComparison.OrdinalIgnoreCase))
                            {
                                float ec = Math.Min(rc.Arg0, 0.50f);
                                rc = new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = ec, Arg1 = ec, Arg2 = ec, Arg3 = ec };
                            }
                        }
                        newReals.Add(rc);
                    }
                    else
                    {
                        newReals.Add(DefaultMissingRealConstant(pname));
                    }
                }

                // Remap TextureConstants
                CachedTagGen3 ResolveDefaultBitm(string bitmName, CachedTagGen3 fallback)
                {
                    string key = bitmName + ".bitm";
                    if (destTagIndex.TryGetValue(key, out var existing))
                        return existing;
                    if (retailTagDonor.TryGetValue(key, out var dPath))
                    {
                        var dCache = donorCaches[dPath];
                        var dTag = dCache.TagCache.GetTag(bitmName, new Tag("bitm"));
                        if (dTag != null) return PortTagFromSource(dCache, GetDonorStream(dPath), dTag);
                    }
                    return fallback;
                }
                var defaultGrayBitm = destTagIndex.TryGetValue(@"shaders\default_bitmaps\bitmaps\gray_50_percent.bitm", out var gb)
                    ? gb : dest.TagCacheGen3.Instances.First(t => t != null && t.Group.Tag == "bitm");
                var defaultBlackBitm = ResolveDefaultBitm(@"shaders\default_bitmaps\bitmaps\color_black", defaultGrayBitm);
                var defaultCubeBitm = ResolveDefaultBitm(@"shaders\default_bitmaps\bitmaps\default_dynamic_cube_map", null);
                var defaultVectorBitm = ResolveDefaultBitm(@"shaders\default_bitmaps\bitmaps\default_vector", defaultGrayBitm);
                var defaultDetailBitm = ResolveDefaultBitm(@"shaders\default_bitmaps\bitmaps\default_detail", defaultGrayBitm);

                // Check if use_material_texture is disabled (0) on an MCC PBR shader mapped to cook_torrance:
                // if so, the 2K *_rough PBR material_texture is NEVER sampled by the Xbox 360 pixel shader —
                // skip porting it so we don't waste tens of MB of physical RAM & LRUV cache on unused textures!
                bool materialTextureDisabled = false;
                if (isMccPbrMaterial && retRmt2.RealParameterNames != null)
                {
                    int umtIdx = retRmt2.RealParameterNames.FindIndex(p =>
                        string.Equals(donor.StringTable.GetString(p.Name), "use_material_texture", StringComparison.OrdinalIgnoreCase));
                    if (umtIdx >= 0 && umtIdx < newReals.Count && newReals[umtIdx].Arg0 == 0f)
                        materialTextureDisabled = true;
                }

                bool waterEnvMapWasNotCube = false;
                var oldTexToNewTex = new Dictionary<int, int>();
                var newTextures = new List<RenderMethod.RenderMethodPostprocessBlock.TextureConstant>();
                for (int i = 0; i < (retRmt2.TextureParameterNames?.Count ?? 0); i++)
                {
                    string pname = donor.StringTable.GetString(retRmt2.TextureParameterNames[i].Name) ?? "";
                    bool expectsCube = !pname.Equals("flat_environment_map", StringComparison.OrdinalIgnoreCase) && (
                                       pname.IndexOf("environment_map", StringComparison.OrdinalIgnoreCase) >= 0
                                    || pname.IndexOf("cube_map", StringComparison.OrdinalIgnoreCase) >= 0);
                    bool expectsBump = pname.IndexOf("bump", StringComparison.OrdinalIgnoreCase) >= 0
                                    || pname.IndexOf("normal", StringComparison.OrdinalIgnoreCase) >= 0;
                    bool expectsDetail = !expectsBump && pname.IndexOf("detail", StringComparison.OrdinalIgnoreCase) >= 0
                                      && pname.IndexOf("illum", StringComparison.OrdinalIgnoreCase) < 0
                                      && pname.IndexOf("mask", StringComparison.OrdinalIgnoreCase) < 0;
                    if (isWaterTemplate && mccWaterFoamNone &&
                        (pname.Equals("foam_texture", StringComparison.OrdinalIgnoreCase) ||
                         pname.Equals("foam_texture_detail", StringComparison.OrdinalIgnoreCase)))
                    {
                        newTextures.Add(new RenderMethod.RenderMethodPostprocessBlock.TextureConstant
                        {
                            Bitmap = defaultBlackBitm,
                            TextureTransformConstantIndex = -1
                        });
                        continue;
                    }
                    if (materialTextureDisabled && pname.Equals("material_texture", StringComparison.OrdinalIgnoreCase))
                    {
                        newTextures.Add(new RenderMethod.RenderMethodPostprocessBlock.TextureConstant
                        {
                            Bitmap = defaultGrayBitm,
                            TextureTransformConstantIndex = -1
                        });
                        continue;
                    }
                    if (mccTexIdx.TryGetValue(pname, out int srcIdx) && srcIdx < sp.TextureConstants.Count)
                    {
                        oldTexToNewTex[srcIdx] = i;
                        var tc = sp.TextureConstants[srcIdx];
                        var srcBitmTag = tc.Bitmap;
                        tc.Bitmap = PortTagFromSource(mcc, mccStream, srcBitmTag);
                        // Guard against MCC shaders (e.g. water environment_map = color_white) binding a 2D bitmap to a CubeMap sampler.
                        // On MCC DX11 a 2D texture in a TextureCube slot silently samples (0,0,0,0), whereas Halo 3 Reloaded binds
                        // g_dummy_cube (0xffffffff = pure white), which multiplied by water reflection_coefficient (e.g. 600) blows out solid white!
                        if (expectsCube && defaultCubeBitm != null && srcBitmTag != null)
                        {
                            var srcBitmDef = mcc.Deserialize<Bitmap>(mccStream, (CachedTagGen3)srcBitmTag);
                            if (srcBitmDef?.Images == null || srcBitmDef.Images.Count == 0 || srcBitmDef.Images[0].Type != BitmapType.CubeMap)
                            {
                                tc.Bitmap = defaultCubeBitm;
                                if (isWaterTemplate)
                                    waterEnvMapWasNotCube = true;
                            }
                        }
                        if (tc.TextureTransformConstantIndex >= 0)
                            tc.TextureTransformConstantIndex = oldRealToNewReal.TryGetValue(tc.TextureTransformConstantIndex, out int mapped)
                                ? (sbyte)mapped : (sbyte)-1;
                        // Clamp FilterMode to valid 360 enum values
                        if ((byte)tc.FilterMode > 7)
                            tc.FilterMode = RenderMethod.RenderMethodPostprocessBlock.TextureConstant.SamplerFilterMode.Trilinear;
                        newTextures.Add(tc);
                    }
                    else
                    {
                        CachedTagGen3 fallbackBitm = (expectsCube && defaultCubeBitm != null) ? defaultCubeBitm
                                                   : expectsBump ? defaultVectorBitm
                                                   : expectsDetail ? defaultDetailBitm
                                                   : defaultGrayBitm;
                        if (isWaterTemplate && expectsCube)
                            waterEnvMapWasNotCube = true;
                        newTextures.Add(new RenderMethod.RenderMethodPostprocessBlock.TextureConstant
                        {
                            Bitmap = fallbackBitm,
                            TextureTransformConstantIndex = -1
                        });
                    }
                }

                // If a water shader had no valid CubeMap for environment_map (so MCC DX11 sampled 0 reflection),
                // zero reflection_coefficient so default_dynamic_cube_map * 600 never blows out to blinding white!
                if (waterEnvMapWasNotCube && retRmt2.RealParameterNames != null)
                {
                    int reflIdx = retRmt2.RealParameterNames.FindIndex(p =>
                        string.Equals(donor.StringTable.GetString(p.Name), "reflection_coefficient", StringComparison.OrdinalIgnoreCase));
                    if (reflIdx >= 0 && reflIdx < newReals.Count)
                        newReals[reflIdx] = new RenderMethod.RenderMethodPostprocessBlock.RealConstant { Arg0 = 0f, Arg1 = 0f, Arg2 = 0f, Arg3 = 0f };
                }

                // Remap IntegerConstants
                var newInts = new List<uint>();
                for (int i = 0; i < (retRmt2.IntegerParameterNames?.Count ?? 0); i++)
                {
                    string pname = donor.StringTable.GetString(retRmt2.IntegerParameterNames[i].Name) ?? "";
                    if (mccIntIdx.TryGetValue(pname, out int srcIdx) && srcIdx < sp.IntegerConstants.Count)
                        newInts.Add(sp.IntegerConstants[srcIdx]);
                    else
                        newInts.Add(0);
                }

                // Remap BooleanConstants bitmask
                uint newBools = 0;
                for (int i = 0; i < (retRmt2.BooleanParameterNames?.Count ?? 0); i++)
                {
                    string pname = donor.StringTable.GetString(retRmt2.BooleanParameterNames[i].Name) ?? "";
                    if (mccBoolIdx.TryGetValue(pname, out int srcIdx) && ((sp.BooleanConstants >> srcIdx) & 1u) != 0)
                        newBools |= (1u << i);
                }

                // Remap QueryableProperties indices safely using Halo 3's exact slot layout:
                // Slots 0, 1, 2, 3, 5 = Texture parameter indices; Slot 4 = Real parameter index; Slots 6..7 = unused (-1).
                if (sp.QueryableProperties != null)
                {
                    for (int q = 0; q < sp.QueryableProperties.Length; q++)
                    {
                        short idx = sp.QueryableProperties[q];
                        if (idx < 0) continue;
                        if (q == 0 || q == 1 || q == 2 || q == 3 || q == 5)
                        {
                            sp.QueryableProperties[q] = oldTexToNewTex.TryGetValue(idx, out int mappedTex) ? (short)mappedTex : (short)-1;
                        }
                        else if (q == 4)
                        {
                            sp.QueryableProperties[q] = oldRealToNewReal.TryGetValue(idx, out int mappedReal) ? (short)mappedReal : (short)-1;
                        }
                        else
                        {
                            sp.QueryableProperties[q] = -1;
                        }
                    }
                }

                sp.Template = destRmt2Tag;
                sp.TextureConstants = newTextures;
                sp.RealConstants = newReals;
                sp.IntegerConstants = newInts;
                sp.BooleanConstants = newBools;
                sp.ConstantBufferResource = null;

                // Rebuild Xbox 360 animated shader routing (EntryPoints/Passes/RoutingInfo/Functions) against retail 360 retRmt2!
                // MCC stores DX11 constant-buffer-encoded register indices (0x7000+/0x7100+) in sp.RoutingInfo[i].RegisterIndex;
                // rebuilding directly from retRmt2 yields genuine Xbox 360 Xenos register indices (0..255 / sampler 0..31) so
                // water waves, waterfalls, grav lift beams, holograms, shields, and scrolling effects animate natively without crashing!
                var newEntryPoints = new List<TagBlockIndex>();
                var newPasses = new List<RenderMethod.RenderMethodPostprocessBlock.RenderMethodPostprocessPassBlock>();
                var newRoutingInfo = new List<RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock>();

                if (animatedParams.Count > 0 && sp.Functions != null && sp.Functions.Count > 0 &&
                    retRmt2.EntryPoints != null && retRmt2.Passes != null && retRmt2.RoutingInfo != null)
                {
                    // 1. Convert MCC LE TagFunctions -> Xbox 360 BE and remap InputName/RangeName StringIds
                    foreach (var fn in sp.Functions)
                    {
                        fn.InputName = RemapStringId(mcc, fn.InputName);
                        fn.RangeName = RemapStringId(mcc, fn.RangeName);
                        if (float.IsNaN(fn.TimePeriod) || float.IsInfinity(fn.TimePeriod))
                            fn.TimePeriod = 1.0f;
                        if (fn.Function?.Data != null && fn.Function.Data.Length >= 32)
                            ConvertMccTagFunctionTo360(fn.Function.Data);
                    }

                    // 2. Mirror retRmt2.EntryPoints & retRmt2.Passes 1:1 and emit valid Xbox 360 RoutingInfo blocks
                    foreach (var ep in retRmt2.EntryPoints)
                        newEntryPoints.Add(new TagBlockIndex { Offset = ep.Offset, Count = ep.Count });

                    for (int pIdx = 0; pIdx < retRmt2.Passes.Count; pIdx++)
                    {
                        var rmtPass = retRmt2.Passes[pIdx];
                        var rmPass = new RenderMethod.RenderMethodPostprocessBlock.RenderMethodPostprocessPassBlock();

                        var texRoutes = new List<RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock>();
                        var vsRoutes = new List<RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock>();
                        var psRoutes = new List<RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock>();

                        // Collect parameter mappings present in this retail 360 rmt2 pass
                        void GatherPassRoutes(ParameterUsage usage, Dictionary<string, List<RenderMethodTemplate.RoutingInfoBlock>> map)
                        {
                            var range = rmtPass.Values[(int)usage];
                            for (int ri = range.Offset; ri < range.Offset + range.Count && ri < retRmt2.RoutingInfo.Count; ri++)
                            {
                                var rb = retRmt2.RoutingInfo[ri];
                                string pName = null;
                                if (usage == ParameterUsage.Texture && rb.SourceIndex < (retRmt2.TextureParameterNames?.Count ?? 0))
                                    pName = donor.StringTable.GetString(retRmt2.TextureParameterNames[rb.SourceIndex].Name);
                                else if ((usage == ParameterUsage.VS_Real || usage == ParameterUsage.PS_Real) && rb.SourceIndex < (retRmt2.RealParameterNames?.Count ?? 0))
                                    pName = donor.StringTable.GetString(retRmt2.RealParameterNames[rb.SourceIndex].Name);
                                if (string.IsNullOrEmpty(pName)) continue;
                                if (!map.TryGetValue(pName, out var lst)) { lst = new List<RenderMethodTemplate.RoutingInfoBlock>(); map[pName] = lst; }
                                lst.Add(rb);
                            }
                        }

                        var passTexMap = new Dictionary<string, List<RenderMethodTemplate.RoutingInfoBlock>>(StringComparer.OrdinalIgnoreCase);
                        var passVsMap = new Dictionary<string, List<RenderMethodTemplate.RoutingInfoBlock>>(StringComparer.OrdinalIgnoreCase);
                        var passPsMap = new Dictionary<string, List<RenderMethodTemplate.RoutingInfoBlock>>(StringComparer.OrdinalIgnoreCase);
                        GatherPassRoutes(ParameterUsage.Texture, passTexMap);
                        GatherPassRoutes(ParameterUsage.VS_Real, passVsMap);
                        GatherPassRoutes(ParameterUsage.PS_Real, passPsMap);

                        foreach (var ap in animatedParams)
                        {
                            if (string.IsNullOrEmpty(ap.Name) || ap.FunctionIndex < 0 || ap.FunctionIndex >= sp.Functions.Count)
                                continue;

                            if (ap.Type == ShaderFunctionHelper.ParameterType.Texture)
                            {
                                if (passTexMap.TryGetValue(ap.Name, out var rbs))
                                {
                                    foreach (var rb in rbs)
                                    {
                                        int reg = rb.DestinationIndex + ((rb.Flags & 1) != 0 ? 20 : 0);
                                        if (reg >= 0 && reg < 32 && rb.SourceIndex < newTextures.Count && texRoutes.Count < 63)
                                        {
                                            texRoutes.Add(new RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock
                                            {
                                                RegisterIndex = (short)reg,
                                                FunctionIndex = (byte)ap.FunctionIndex,
                                                SourceIndex = rb.SourceIndex
                                            });
                                        }
                                    }
                                }
                            }
                            else if (ap.Type == ShaderFunctionHelper.ParameterType.Real)
                            {
                                if (passVsMap.TryGetValue(ap.Name, out var vsRbs))
                                {
                                    foreach (var rb in vsRbs)
                                    {
                                        if (rb.DestinationIndex < 256 && rb.SourceIndex < newReals.Count && vsRoutes.Count < 63)
                                        {
                                            vsRoutes.Add(new RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock
                                            {
                                                RegisterIndex = (short)rb.DestinationIndex,
                                                FunctionIndex = (byte)ap.FunctionIndex,
                                                SourceIndex = rb.SourceIndex
                                            });
                                        }
                                    }
                                }
                                if (passPsMap.TryGetValue(ap.Name, out var psRbs))
                                {
                                    foreach (var rb in psRbs)
                                    {
                                        if (rb.DestinationIndex < 256 && rb.SourceIndex < newReals.Count && psRoutes.Count < 63)
                                        {
                                            psRoutes.Add(new RenderMethod.RenderMethodPostprocessBlock.RenderMethodRoutingInfoBlock
                                            {
                                                RegisterIndex = (short)rb.DestinationIndex,
                                                FunctionIndex = (byte)ap.FunctionIndex,
                                                SourceIndex = rb.SourceIndex
                                            });
                                        }
                                    }
                                }
                            }
                        }

                        if (texRoutes.Count > 0 && newRoutingInfo.Count + texRoutes.Count <= 1023)
                        {
                            rmPass.Texture.Offset = (ushort)newRoutingInfo.Count;
                            rmPass.Texture.Count = (ushort)texRoutes.Count;
                            newRoutingInfo.AddRange(texRoutes);
                        }
                        if (vsRoutes.Count > 0 && newRoutingInfo.Count + vsRoutes.Count <= 1023)
                        {
                            rmPass.RealVertex.Offset = (ushort)newRoutingInfo.Count;
                            rmPass.RealVertex.Count = (ushort)vsRoutes.Count;
                            newRoutingInfo.AddRange(vsRoutes);
                        }
                        if (psRoutes.Count > 0 && newRoutingInfo.Count + psRoutes.Count <= 1023)
                        {
                            rmPass.RealPixel.Offset = (ushort)newRoutingInfo.Count;
                            rmPass.RealPixel.Count = (ushort)psRoutes.Count;
                            newRoutingInfo.AddRange(psRoutes);
                        }

                        newPasses.Add(rmPass);
                    }
                }

                if (newRoutingInfo.Count > 0)
                {
                    sp.EntryPoints = newEntryPoints;
                    sp.Passes = newPasses;
                    sp.RoutingInfo = newRoutingInfo;
                    // Validate TextureTransformOverlayIndices against sp.Functions
                    foreach (var tc in sp.TextureConstants)
                    {
                        if (tc.TextureTransformOverlayIndices.Count > 0 &&
                            tc.TextureTransformOverlayIndices.Offset + tc.TextureTransformOverlayIndices.Count > sp.Functions.Count)
                        {
                            tc.TextureTransformOverlayIndices = new TagBlockIndex();
                        }
                    }
                }
                else
                {
                    sp.EntryPoints?.Clear();
                    sp.Passes?.Clear();
                    sp.RoutingInfo?.Clear();
                    sp.Functions?.Clear();
                    foreach (var tc in sp.TextureConstants)
                        tc.TextureTransformOverlayIndices = new TagBlockIndex();
                }

                // Remap BaseRenderMethod (rmdf) and any remaining StringIds/TagRefs on rm
                rm.BaseRenderMethod = PortTagFromSource(mcc, mccStream, rm.BaseRenderMethod);
                rm.Parameters?.Clear(); // Editor-only parameters block (stripped in retail maps)
                rm.Version = 0;
            }

            // Core recursive tag porting function
            PortTagFromSource = (GameCacheGen3 srcCache, Stream srcStream, CachedTag srcTag) =>
            {
                if (srcTag == null) return null;

                string groupStr = srcTag.Group.Tag.ToString();
                string key = $"{srcTag.Name}.{groupStr}";

                // 1. Already ported in this run?
                if (portedByKey.TryGetValue(key, out var already))
                    return already;

                // 2. MCC-only fallback substitution?
                if (srcCache == mcc && MccFallbackTags.TryGetValue(key, out var fallbackKey))
                {
                    if (destTagIndex.TryGetValue(fallbackKey, out var fbDest))
                    {
                        portedByKey[key] = fbDest;
                        countFallback++;
                        Console.WriteLine($"  [fallback] {key} -> {fallbackKey} (in base)");
                        return fbDest;
                    }
                    if (retailTagDonor.TryGetValue(fallbackKey, out var fbDonorPath))
                    {
                        var fbDonor = donorCaches[fbDonorPath];
                        int dot = fallbackKey.LastIndexOf('.');
                        var fbTag = fbDonor.TagCache.GetTag(fallbackKey.Substring(0, dot), new Tag(fallbackKey.Substring(dot + 1)));
                        var ported = PortTagFromSource(fbDonor, GetDonorStream(fbDonorPath), fbTag);
                        portedByKey[key] = ported;
                        countFallback++;
                        Console.WriteLine($"  [fallback] {key} -> {fallbackKey} (from {Path.GetFileName(fbDonorPath)})");
                        return ported;
                    }
                }

                // 3. Already exists in base destination map?
                CachedTagGen3 overwriteDestSlot = null;
                List<(int Width, int Height)> overwriteTargetDims = null;
                bool isDestStrippedStub = false;
                if (destTagIndex.TryGetValue(key, out var existingDest))
                {
                    bool mccHasMoreSpriteContent = false;
                    if (destStrippedStubs.Contains(existingDest.Index) &&
                        ((retailTagHasValidResources.TryGetValue(key, out bool hasHealthyDonor) && hasHealthyDonor) ||
                         (srcCache == mcc && (groupStr == "mode" || groupStr == "pmdf" || groupStr == "bitm"))))
                    {
                        isDestStrippedStub = true;
                        overwriteDestSlot = existingDest;
                        if (srcCache == mcc)
                            Console.WriteLine($"  [repair stripped base stub] {key} (slot {existingDest.Index} has invalid/stripped resource in base map)");
                    }
                    else if (srcCache == mcc && groupStr == "decs")
                    {
                        try
                        {
                            var mccDecsCheck = mcc.Deserialize<DecalSystem>(mccStream, (CachedTagGen3)srcTag);
                            var dstDecsCheck = dest.Deserialize<DecalSystem>(destStream, existingDest);
                            bool specDiff = false;
                            if (mccDecsCheck?.Decal != null && dstDecsCheck?.Decal != null)
                            {
                                int cnt = Math.Min(mccDecsCheck.Decal.Count, dstDecsCheck.Decal.Count);
                                for (int di = 0; di < cnt; di++)
                                {
                                    if (Math.Abs(dstDecsCheck.Decal[di].RuntimeSpecularMultiplier - mccDecsCheck.Decal[di].RuntimeSpecularMultiplier) > 0.01f)
                                    {
                                        dstDecsCheck.Decal[di].RuntimeSpecularMultiplier = mccDecsCheck.Decal[di].RuntimeSpecularMultiplier;
                                        specDiff = true;
                                    }
                                }
                            }
                            if (specDiff)
                            {
                                portedByKey[key] = existingDest;
                                pendingTagWrites.Add((existingDest, dstDecsCheck, new List<TagResourceReference>()));
                                countReused++;
                                return existingDest;
                            }
                        }
                        catch { }
                    }
                    else if (srcCache == mcc && groupStr == "bitm")
                    {
                        try
                        {
                            var mccBitmCheck = mcc.Deserialize<Bitmap>(mccStream, (CachedTagGen3)srcTag);
                            var dstBitmCheck = dest.Deserialize<Bitmap>(destStream, existingDest);
                            int mSeq = mccBitmCheck.Sequences?.Count ?? 0;
                            int dSeq = dstBitmCheck.Sequences?.Count ?? 0;
                            int mImg = mccBitmCheck.Images?.Count ?? 0;
                            int dImg = dstBitmCheck.Images?.Count ?? 0;
                            if (mSeq > dSeq || mImg > dImg)
                            {
                                mccHasMoreSpriteContent = true;
                                overwriteDestSlot = existingDest;
                                overwriteTargetDims = dstBitmCheck.Images?.Select(di => ((int)di.Width, (int)di.Height)).ToList();
                                Console.WriteLine($"  [upgrade MCC bitm] {key}: MCC seq={mSeq}/img={mImg} > 360 seq={dSeq}/img={dImg} (updating in-place)");
                            }
                        }
                        catch { }
                    }
                    else if (srcCache == mcc && groupStr == "unic")
                    {
                        try
                        {
                            var mccUnicCheck = mcc.Deserialize<MultilingualUnicodeStringList>(mccStream, (CachedTagGen3)srcTag);
                            var dstUnicCheck = dest.Deserialize<MultilingualUnicodeStringList>(destStream, existingDest);
                            int mStr = mccUnicCheck.Strings?.Count ?? 0;
                            int dStr = dstUnicCheck.Strings?.Count ?? 0;
                            if (mStr > dStr)
                            {
                                mccHasMoreSpriteContent = true;
                                overwriteDestSlot = existingDest;
                                Console.WriteLine($"  [upgrade MCC unic] {key}: MCC strings={mStr} > 360 strings={dStr} (updating in-place)");
                            }
                        }
                        catch { }
                    }
                    if (!mccHasMoreSpriteContent && !isDestStrippedStub)
                    {
                        portedByKey[key] = existingDest;
                        countReused++;
                        return existingDest;
                    }
                }

                // 4. Skip MCC-only & ODST-only tag groups that do not exist in Halo 3 Retail Xbox 360
                if (groupStr == "rsod" || groupStr == "Lbsp" || groupStr == "cmpu" ||
                    groupStr == "aigl" || groupStr == "form" || groupStr == "sqtm" ||
                    groupStr == "sdzg" || groupStr == "rmss" || groupStr == "vmdx" ||
                    groupStr == "gpdt" || groupStr == "achi" || groupStr == "siin" ||
                    groupStr == "argd" || groupStr == "fwtg" || groupStr == "chdg")
                {
                    // Lbsp is embedded inline into sLdT.Lightmaps; cmpu/rsod/ODST groups are not in H3 Retail 360
                    return null;
                }

                // 5. Redirect to a healthy retail 360 donor map whenever:
                //    (a) called from MCC, OR
                //    (b) called transitively from a retail donor map (e.g. 005_intro.map / 050_floodvoi.map) whose own
                //        copy of this resource-bearing tag is a stripped stub (0 resources or req=-1 && opt=-1)!
                bool srcDonorIsStripped = false;
                if (srcCache != mcc && overwriteDestSlot == null)
                {
                    bool needsRes = groupStr == "mode" || groupStr == "bitm" || groupStr == "jmad" || groupStr == "pmdf";
                    bool isStripped = donorStrippedTags.TryGetValue(srcCache, out var stSet) && stSet.Contains(srcTag.Index);
                    bool hasValid = !needsRes || (donorValidResourceTags.TryGetValue(srcCache, out var vrSet) && vrSet.Contains(srcTag.Index));
                    srcDonorIsStripped = isStripped || !hasValid;
                }

                if ((srcCache == mcc || srcDonorIsStripped) && (overwriteDestSlot == null || isDestStrippedStub) && retailTagDonor.TryGetValue(key, out var donorPath))
                {
                    bool donorValid = !retailTagHasValidResources.TryGetValue(key, out bool hasValidRes) || hasValidRes;
                    var donor = donorCaches[donorPath];
                    var donorTag = (donorValid && donor != srcCache) ? donor.TagCache.GetTag(srcTag.Name, srcTag.Group.Tag) : null;
                    if (donorTag != null && srcCache == mcc && groupStr == "bitm")
                    {
                        try
                        {
                            var mccBitmCheck = mcc.Deserialize<Bitmap>(mccStream, (CachedTagGen3)srcTag);
                            var donBitmCheck = donor.Deserialize<Bitmap>(GetDonorStream(donorPath), (CachedTagGen3)donorTag);
                            if ((mccBitmCheck.Sequences?.Count ?? 0) > (donBitmCheck.Sequences?.Count ?? 0) ||
                                (mccBitmCheck.Images?.Count ?? 0) > (donBitmCheck.Images?.Count ?? 0))
                            {
                                overwriteTargetDims = donBitmCheck.Images?.Select(di => ((int)di.Width, (int)di.Height)).ToList();
                                donorTag = null;
                            }
                        }
                        catch { }
                    }
                    if (donorTag != null)
                    {
                        if (srcDonorIsStripped)
                            Console.WriteLine($"  [redirect stripped donor] {key}: {Path.GetFileName(srcCache.CacheFile.FullName)} -> {Path.GetFileName(donorPath)}");
                        return PortTagFromSource(donor, GetDonorStream(donorPath), donorTag);
                    }
                    if (srcDonorIsStripped && mcc.TagCache.TryGetTag(key, out var mccSubTag))
                    {
                        Console.WriteLine($"  [fallback stripped donor -> MCC] {key}");
                        return PortTagFromSource(mcc, mccStream, mccSubTag);
                    }
                    if (!donorValid)
                        Console.WriteLine($"  [skip stripped 360 donor] {key} -> converting real MCC tag instead");
                }
                else if (srcDonorIsStripped && overwriteDestSlot == null && mcc.TagCache.TryGetTag(key, out var mccSubTag2))
                {
                    Console.WriteLine($"  [fallback stripped donor -> MCC] {key}");
                    return PortTagFromSource(mcc, mccStream, mccSubTag2);
                }

                // 5b. Never copy MCC PC DX11 RenderMethodTemplate (rmt2) -> always resolve to a retail Xbox 360 rmt2!
                if (srcCache == mcc && groupStr == "rmt2")
                {
                    string targetRmt2 = ResolveRetailRmt2Name(srcTag.Name);
                    if (targetRmt2 != null && retailRmt2Donor.TryGetValue(targetRmt2, out var rmt2DonorPath))
                    {
                        var donor = donorCaches[rmt2DonorPath];
                        var donorTag = donor.TagCache.GetTag(targetRmt2, new Tag("rmt2"));
                        if (donorTag != null)
                        {
                            var portedRmt2 = PortTagFromSource(donor, GetDonorStream(rmt2DonorPath), donorTag);
                            portedByKey[key] = portedRmt2;
                            return portedRmt2;
                        }
                    }
                }

                // 6. Allocate destination tag slot BEFORE recursing (or reuse existing slot when upgrading an MCC sprite-sheet bitmap or repairing a stripped base stub in-place)
                var destTag = overwriteDestSlot ?? (CachedTagGen3)dest.TagCacheGen3.AllocateTag(srcTag.Group, srcTag.Name);
                if (overwriteDestSlot != null)
                    destStrippedStubs.Remove(overwriteDestSlot.Index);
                portedByKey[key] = destTag;
                destTagIndex[key] = destTag;

                bool isMcc = (srcCache == mcc);

                if (!isMcc)
                {
                    // Copy native Xbox 360 tag from retail donor map (queued for Pass 2 batch write)
                    var owned = new List<TagResourceReference>();
                    activeOwnerResources.Push(owned);
                    object def;
                    try
                    {
                        def = srcCache.Deserialize(srcStream, (CachedTagGen3)srcTag);
                        if (def is Sound donorSnd)
                            MergeDonorSoundIntoDestUgh(srcCache, srcStream, donorSnd);
                        else if (def is DecalSystem donorDecs && donorDecs.Decal != null &&
                                 mcc.TagCache.TryGetTag(key, out var mccDecsTag) && mccDecsTag != null)
                        {
                            // Retail campaign donors (e.g. 100_citadel water_icy_03/04, drip_icy_01..03) can have
                            // RuntimeSpecularMultiplier = 1.0f (pure mirror G-buffer specular) when MCC sets 0.0f.
                            // Sync MCC's RuntimeSpecularMultiplier so icy decals don't turn walls into chrome blotches!
                            try
                            {
                                var mccDecs = mcc.Deserialize<DecalSystem>(mccStream, (CachedTagGen3)mccDecsTag);
                                if (mccDecs?.Decal != null)
                                {
                                    int cnt = Math.Min(donorDecs.Decal.Count, mccDecs.Decal.Count);
                                    for (int di = 0; di < cnt; di++)
                                        donorDecs.Decal[di].RuntimeSpecularMultiplier = mccDecs.Decal[di].RuntimeSpecularMultiplier;
                                }
                            }
                            catch { }
                        }
                        RemapObjectGraph(srcCache, srcStream, def, false);
                        if (def is ModelAnimationGraph donorJmad)
                            SortAnimationGraphLookupTables(donorJmad);
                    }
                    finally
                    {
                        activeOwnerResources.Pop();
                    }
                    pendingTagWrites.Add((destTag, def, owned));
                    countDonor++;
                    if (Verbose) Console.WriteLine($"  [donor] {key} ({Path.GetFileName(srcCache.CacheFile.FullName)})");
                    return destTag;
                }

                // 7. Convert custom MCC tag -> Xbox 360 Halo 3 Retail (queued for Pass 2 batch write)
                Console.WriteLine($"  [convert MCC] {key}");
                var mccOwned = new List<TagResourceReference>();
                activeOwnerResources.Push(mccOwned);
                object mccDef;
                try
                {
                    mccDef = mcc.Deserialize(mccStream, (CachedTagGen3)srcTag);

                    if (mccDef is Bitmap bitm)
                    {
                        var newHw = new List<TagResourceReference>();
                        for (int i = 0; i < bitm.Images.Count; i++)
                        {
                            int maxW = (overwriteTargetDims != null && i < overwriteTargetDims.Count) ? overwriteTargetDims[i].Width : 0;
                            int maxH = (overwriteTargetDims != null && i < overwriteTargetDims.Count) ? overwriteTargetDims[i].Height : 0;
                            var xboxRes = ConvertMccBitmapImageToXbox360(bitm, i, srcTag.Name, maxW, maxH);
                            if (xboxRes != null)
                            {
                                var r = dest.ResourceCacheGen3.CreateBitmapResource(xboxRes);
                                TrackResource(r);
                                newHw.Add(r);
                            }
                            else
                                newHw.Add(null);
                        }
                        bitm.HardwareTextures = newHw;
                        bitm.InterleavedHardwareTextures?.Clear();
                        RemapObjectGraph(mcc, mccStream, bitm, true);
                    }
                    else if (mccDef is RenderMethod rm)
                    {
                        ConvertMccRenderMethod(rm, srcTag.Name);
                    }
                    else if (mccDef is RenderModel mode)
                    {
                        var r = ConvertMccRenderGeometryResource(mode.Geometry.Resource);
                        TrackResource(r);
                        mode.Geometry.Resource = r;
                        RemapObjectGraph(mcc, mccStream, mode, true);
                    }
                    else if (mccDef is ModelAnimationGraph jmad)
                    {
                        if (jmad.ResourceGroups != null)
                        {
                            foreach (var grp in jmad.ResourceGroups)
                                grp.ResourceReference = ConvertMccAnimationResource(grp.ResourceReference);
                        }
                        RemapObjectGraph(mcc, mccStream, jmad, true);
                        SortAnimationGraphLookupTables(jmad);
                    }
                    else if (mccDef is ParticleModel pmdf)
                    {
                        if (pmdf.Geometry?.Resource != null)
                        {
                            var r = ConvertMccRenderGeometryResource(pmdf.Geometry.Resource);
                            TrackResource(r);
                            pmdf.Geometry.Resource = r;
                        }
                        RemapObjectGraph(mcc, mccStream, pmdf, true);
                    }
                    else if (mccDef is Bink bink)
                    {
                        if (bink.ResourceReference != null)
                        {
                            var bk = mcc.ResourceCache.GetBinkResource(bink.ResourceReference);
                            var r = bk != null ? dest.ResourceCacheGen3.CreateBinkResource(bk) : null;
                            TrackResource(r);
                            bink.ResourceReference = r;
                        }
                        RemapObjectGraph(mcc, mccStream, bink, true);
                    }
                    else if (mccDef is ScenarioStructureBsp sbsp)
                    {
                        // Unpack MCC StructureBspCacheFileTagResources (PathfindingResource) back inline into sbsp!
                        // In Halo 3 Retail Xbox 360, StructureSurfaces, StructureSurfaceToTriangleMapping, and EdgeToSeamEdge
                        // live inline on sbsp (required by geometry_sampling.cpp for CPU dynamic object lightmap sampling!).
                        if (sbsp.PathfindingResource != null && sbsp.PathfindingResource.Gen3ResourceID != DatumHandle.None)
                        {
                            var cfRes = mcc.ResourceCache.GetStructureBspCacheFileTagResources(sbsp.PathfindingResource);
                            if (cfRes != null)
                            {
                                if ((sbsp.StructureSurfaces == null || sbsp.StructureSurfaces.Count == 0) &&
                                    cfRes.SurfacePlanes != null && cfRes.SurfacePlanes.Count > 0)
                                {
                                    sbsp.StructureSurfaces = cfRes.SurfacePlanes.Select(sp => new StructureSurface
                                    {
                                        FirstSurfaceToTriangleMappingIndexOld = (ushort)Math.Min(sp.FirstSurfaceToTriangleMappingIndex, (int)ushort.MaxValue),
                                        SurfaceToTriangleMappingCountOld = (short)Math.Min(sp.SurfaceToTriangleMappingCount, (int)short.MaxValue),
                                        FirstSurfaceToTriangleMappingIndex = sp.FirstSurfaceToTriangleMappingIndex,
                                        SurfaceToTriangleMappingCount = sp.SurfaceToTriangleMappingCount
                                    }).ToList();
                                }
                                if ((sbsp.StructureSurfaceToTriangleMapping == null || sbsp.StructureSurfaceToTriangleMapping.Count == 0) &&
                                    cfRes.Planes != null && cfRes.Planes.Count > 0)
                                {
                                    sbsp.StructureSurfaceToTriangleMapping = cfRes.Planes.ToList();
                                }
                                if ((sbsp.EdgeToSeamEdge == null || sbsp.EdgeToSeamEdge.Count == 0) &&
                                    cfRes.EdgeToSeams != null && cfRes.EdgeToSeams.Count > 0)
                                {
                                    sbsp.EdgeToSeamEdge = cfRes.EdgeToSeams.ToList();
                                }
                                Console.WriteLine($"    [inline PathfindingResource -> sbsp] Surfaces={sbsp.StructureSurfaces?.Count ?? 0}, SurfToTri={sbsp.StructureSurfaceToTriangleMapping?.Count ?? 0}, EdgeToSeams={sbsp.EdgeToSeamEdge?.Count ?? 0}");
                            }
                        }

                        // Convert LargeStructureSurfaces (int32, MCC) -> StructureSurfaces (ushort/short, 360) if needed
                        if ((sbsp.StructureSurfaces == null || sbsp.StructureSurfaces.Count == 0) &&
                            sbsp.LargeStructureSurfaces != null && sbsp.LargeStructureSurfaces.Count > 0)
                        {
                            sbsp.StructureSurfaces = sbsp.LargeStructureSurfaces.Select(ls => new StructureSurface
                            {
                                FirstSurfaceToTriangleMappingIndexOld = (ushort)Math.Min(ls.FirstSurfaceToTriangleMappingIndex, (int)ushort.MaxValue),
                                SurfaceToTriangleMappingCountOld = (short)Math.Min(ls.SurfaceToTriangleMappingCount, (int)short.MaxValue),
                                FirstSurfaceToTriangleMappingIndex = ls.FirstSurfaceToTriangleMappingIndex,
                                SurfaceToTriangleMappingCount = ls.SurfaceToTriangleMappingCount
                            }).ToList();
                        }

                        // Convert render geometry resources (if populated; note when lightmapped, sbsp.Geometry.Resource is empty and geometry lives in Lbsp)
                        if (sbsp.Geometry?.Resource != null)
                        {
                            var r = ConvertMccRenderGeometryResource(sbsp.Geometry.Resource, sbsp.Geometry);
                            TrackResource(r);
                            sbsp.Geometry.Resource = r;
                        }
                        if (sbsp.DecoratorGeometry?.Resource != null)
                        {
                            var r = ConvertMccRenderGeometryResource(sbsp.DecoratorGeometry.Resource);
                            TrackResource(r);
                            sbsp.DecoratorGeometry.Resource = r;
                        }

                        // Convert StructureBspTagResources (CollisionBspResource)
                        // Also detect MCC-only "*_merged" RenderOnly instanced geometry duplicates:
                        // MCC sets bit 5 (Unknown5 = 0x20) on original collidable instances so MCC skips rendering them
                        // and draws the "*_merged" copy instead. Xbox 360 Halo 3 ignores bit 5 and renders BOTH at the
                        // exact same coordinates, causing severe Z-fighting on columns, ramps, rocks, and trees!
                        // Suppressing the dedicated "*_merged" RenderOnly meshes keeps all original instances + collision intact.
                        var mergedOnlyMeshes = new HashSet<int>();
                        if (sbsp.CollisionBspResource != null)
                        {
                            var colRes = mcc.ResourceCache.GetStructureBspTagResources(sbsp.CollisionBspResource);
                            if (colRes != null)
                            {
                                if (sbsp.InstancedGeometryInstances != null && colRes.InstancedGeometry != null)
                                {
                                    var nonMergedMeshes = new HashSet<int>();
                                    var mergedCandidateMeshes = new HashSet<int>();
                                    int clearedUnk5 = 0;
                                    foreach (var inst in sbsp.InstancedGeometryInstances)
                                    {
                                        string iname = mcc.StringTable.GetString(inst.Name) ?? "";
                                        bool isMergedRenderOnly = iname.EndsWith("_merged", StringComparison.OrdinalIgnoreCase)
                                            && inst.Flags.HasFlag(InstancedGeometryInstance.InstancedGeometryFlags.RenderOnly)
                                            && !inst.Flags.HasFlag(InstancedGeometryInstance.InstancedGeometryFlags.Collidable);
                                        int meshIdx = (inst.DefinitionIndex >= 0 && inst.DefinitionIndex < colRes.InstancedGeometry.Count)
                                            ? colRes.InstancedGeometry[inst.DefinitionIndex].MeshIndex : -1;
                                        if (isMergedRenderOnly)
                                        {
                                            if (meshIdx >= 0) mergedCandidateMeshes.Add(meshIdx);
                                        }
                                        else
                                        {
                                            if (meshIdx >= 0) nonMergedMeshes.Add(meshIdx);
                                            if (inst.Flags.HasFlag(InstancedGeometryInstance.InstancedGeometryFlags.Unknown5))
                                            {
                                                inst.Flags &= ~InstancedGeometryInstance.InstancedGeometryFlags.Unknown5;
                                                clearedUnk5++;
                                            }
                                        }
                                    }
                                    foreach (int mi in mergedCandidateMeshes)
                                        if (!nonMergedMeshes.Contains(mi))
                                            mergedOnlyMeshes.Add(mi);
                                    if (mergedOnlyMeshes.Count > 0)
                                    {
                                        mccMergedOnlyMeshIndices[srcTag.Name] = mergedOnlyMeshes;
                                        if (sbsp.Geometry?.Meshes != null)
                                        {
                                            foreach (int mi in mergedOnlyMeshes)
                                            {
                                                if (mi >= 0 && mi < sbsp.Geometry.Meshes.Count)
                                                {
                                                    sbsp.Geometry.Meshes[mi].Parts?.Clear();
                                                    sbsp.Geometry.Meshes[mi].SubParts?.Clear();
                                                }
                                            }
                                        }
                                        Console.WriteLine($"    [fix MCC _merged Z-fighting] Suppressed {mergedOnlyMeshes.Count} _merged RenderOnly meshes, cleared Unknown5 on {clearedUnk5} originals.");
                                    }
                                }

                                RemapObjectGraph(mcc, mccStream, colRes, true);
                                var r = dest.ResourceCacheGen3.CreateStructureBspResource(colRes);
                                TrackResource(r);
                                sbsp.CollisionBspResource = r;
                            }
                            else
                                sbsp.CollisionBspResource = null;
                        }

                        // Halo 3 Retail Xbox 360 has only 6 resource definitions (no structure_bsp_cache_file_tag_resources)
                        sbsp.PathfindingResource = null;
                        mccMergedOnlyMeshIndicesByOrder.Add(mergedOnlyMeshes);

                        RemapObjectGraph(mcc, mccStream, sbsp, true);
                    }
                    else if (mccDef is ScenarioLightmap sldt)
                    {
                        // In Halo 3 Retail Xbox 360, Lightmaps are stored INLINE in sLdT.Lightmaps (NOT external Lbsp references)!
                        sldt.Lightmaps = new List<ScenarioLightmapBspData>();
                        // Replace sLdT probe lists when populating from per-BSP Lbsp tags to avoid duplicating existing entries
                        bool hasLbspAirprobes = false, hasLbspScenery = false, hasLbspMachine = false;
                        if (sldt.PerPixelLightmapDataReferences != null)
                        {
                            for (int bspIdx = 0; bspIdx < sldt.PerPixelLightmapDataReferences.Count; bspIdx++)
                            {
                                var lref = sldt.PerPixelLightmapDataReferences[bspIdx];
                                if (lref?.LightmapBspData == null) continue;
                                Console.WriteLine($"    [inline Lbsp -> sLdT] {lref.LightmapBspData.Name}");
                                var lbsp = mcc.Deserialize<ScenarioLightmapBspData>(mccStream, (CachedTagGen3)lref.LightmapBspData);

                                // Clear Parts/SubParts on MCC-only *_merged RenderOnly meshes so Xbox 360 doesn't Z-fight
                                HashSet<int> suppressedMeshes = null;
                                if (!mccMergedOnlyMeshIndices.TryGetValue(lref.LightmapBspData.Name, out suppressedMeshes) &&
                                    bspIdx < mccMergedOnlyMeshIndicesByOrder.Count)
                                    suppressedMeshes = mccMergedOnlyMeshIndicesByOrder[bspIdx];
                                if (lbsp.Geometry?.Meshes != null && suppressedMeshes != null && suppressedMeshes.Count > 0)
                                {
                                    foreach (int mi in suppressedMeshes)
                                    {
                                        if (mi >= 0 && mi < lbsp.Geometry.Meshes.Count)
                                        {
                                            lbsp.Geometry.Meshes[mi].Parts?.Clear();
                                            lbsp.Geometry.Meshes[mi].SubParts?.Clear();
                                        }
                                    }
                                }

                                // Convert BSP/Lightmap RenderGeometry resource (this holds the BSP cluster/instance/water VBs & IBs!)
                                if (lbsp.Geometry?.Resource != null)
                                {
                                    var r = ConvertMccRenderGeometryResource(lbsp.Geometry.Resource, lbsp.Geometry);
                                    TrackResource(r);
                                    lbsp.Geometry.Resource = r;
                                }

                                // Promote Airprobes/LightProbes from Lbsp up to sLdT and set ManualBspFlags for Xbox 360!
                                // In MCC, Lbsp is per-BSP so Airprobe.ManualBspFlags is 0; Xbox 360's effect_sample_lightprobes
                                // filters by (entry->bsp_mask & bsp_flags), so 0 would disable all airprobes!
                                if (lbsp.Airprobes != null && lbsp.Airprobes.Count > 0)
                                {
                                    if (!hasLbspAirprobes) { sldt.Airprobes = new(); hasLbspAirprobes = true; }
                                    ushort bspBit = (ushort)(1 << Math.Min(bspIdx, 15));
                                    foreach (var ap in lbsp.Airprobes)
                                    {
                                        if (ap.ManualBspFlags == 0)
                                            ap.ManualBspFlags = bspBit;
                                        sldt.Airprobes.Add(ap);
                                    }
                                }
                                if (lbsp.SceneryLightProbes != null && lbsp.SceneryLightProbes.Count > 0)
                                {
                                    if (!hasLbspScenery) { sldt.SceneryLightProbes = new(); hasLbspScenery = true; }
                                    sldt.SceneryLightProbes.AddRange(lbsp.SceneryLightProbes);
                                }
                                if (lbsp.MachineLightProbes != null && lbsp.MachineLightProbes.Count > 0)
                                {
                                    if (!hasLbspMachine) { sldt.MachineLightProbes = new(); hasLbspMachine = true; }
                                    sldt.MachineLightProbes.AddRange(lbsp.MachineLightProbes);
                                }

                                RemapObjectGraph(mcc, mccStream, lbsp, true);
                                sldt.Lightmaps.Add(lbsp);
                            }
                            sldt.PerPixelLightmapDataReferences.Clear();
                        }
                        if (sldt.Airprobes != null)
                        {
                            foreach (var ap in sldt.Airprobes)
                                if (ap.ManualBspFlags == 0) ap.ManualBspFlags = 1;
                        }
                        RemapObjectGraph(mcc, mccStream, sldt, true);
                    }
                    else if (mccDef is CameraFxSettings cfxs)
                    {
                        // MCC cfxs tags (0x170 bytes) include PC ColorGrading/SSAO blocks that Xbox 360 (0xE4 bytes)
                        // strips, and H3EK outdoor maps often author AutoBrightness ~ -2.84 with ExposureRange.Lower > 0,
                        // running +2 stops (4x) over-exposed on Xbox 360 and blowing out sunlit stone & Needler crystals.
                        bool hasAutoAdjust = (cfxs.Exposure.Flags & CameraFxSettings.FlagsValue.AutoAdjustTarget) != 0;
                        if (hasAutoAdjust && cfxs.Exposure.AutoBrightness > -4.0f && cfxs.Exposure.ExposureRange.Upper <= 2.5f)
                        {
                            float oldBright = cfxs.Exposure.AutoBrightness;
                            var oldRange = cfxs.Exposure.ExposureRange;
                            cfxs.Exposure.AutoBrightness = -4.5f;
                            cfxs.Exposure.ExposureRange = new Bounds<float>(
                                Math.Min(cfxs.Exposure.ExposureRange.Lower, 0.0f),
                                Math.Min(cfxs.Exposure.ExposureRange.Upper, 1.5f));
                            if (cfxs.AutoExposureSensitivity.Value == 0.0f)
                                cfxs.AutoExposureSensitivity.Value = 0.2f;
                            Console.WriteLine($"    [calibrate MCC cfxs -> 360] AutoBrightness {oldBright:F2} -> {cfxs.Exposure.AutoBrightness:F2}, ExpRange [{oldRange.Lower:F2},{oldRange.Upper:F2}] -> [{cfxs.Exposure.ExposureRange.Lower:F2},{cfxs.Exposure.ExposureRange.Upper:F2}]");
                        }
                        RemapObjectGraph(mcc, mccStream, cfxs, true);
                    }
                    else if (mccDef is Sound mccSnd)
                    {
                        // Pull genuine audio from any available MCC/H3EK FMOD sound banks and encode directly
                        // to native Xbox 360 Halo 3 XMA1 + ugh! entries. If no FMOD bank contains the hash,
                        // silence cleanly so unmapped ugh! indices never play corrupted noise.
                        if (!ConvertMccSoundFromFmod(mccSnd, key))
                        {
                            var sr = mccSnd.SoundReference ?? new Sound.SoundCacheFileGestaltReference();
                            sr.PitchRangeCount = 0;
                            sr.PlatformCodecIndex = -1;
                            sr.PitchRangeIndex = -1;
                            sr.LanguageIndex = -1;
                            sr.PlaybackParameterIndex = -1;
                            sr.ScaleIndex = -1;
                            sr.PromotionIndex = -1;
                            sr.CustomPlaybackIndex = -1;
                            sr.ExtraInfoIndex = -1;
                            mccSnd.SoundReference = sr;
                            mccSnd.Resource = null;
                            countSilencedMccSounds++;
                            Console.WriteLine($"  [WARN] MCC-only sound not found in FMOD banks; silenced safely: {key}");
                        }
                    }
                    else
                    {
                        // Generic MCC tag (sddt, hlmt, coll, phmo, bloc, scen, skya, chmt, wind, etc.)
                        RemapObjectGraph(mcc, mccStream, mccDef, true);
                    }
                }
                finally
                {
                    activeOwnerResources.Pop();
                }

                pendingTagWrites.Add((destTag, mccDef, mccOwned));
                countConverted++;
                return destTag;
            };

            // =============================================================================
            // 3. PORT THE SCENARIO (scnr) INTO THE BASE MAP'S GLOBAL SCENARIO SLOT
            // =============================================================================
            Console.WriteLine("\n[3/7] Porting MCC scenario and all dependencies...");
            var mccScnrTag = (CachedTagGen3)mcc.TagCache.FindFirstInGroup("scnr");
            var mccScnr = mcc.Deserialize<Scenario>(mccStream, mccScnrTag);
            var destScnrTag = dest.TagCacheGen3.GlobalInstances[new Tag("scnr")];

            // Map MCC scnr key to the base map's existing global scnr slot
            string baseOrigScnrName = destScnrTag.Name ?? "";
            portedByKey[$"{mccScnrTag.Name}.scnr"] = destScnrTag;
            destScnrTag.Name = mccScnrTag.Name;

            int finalMapId = MapIdOverride ?? mccScnr.MapId;
            mccScnr.MapId = finalMapId;

            // Trim extra unused ZoneSets for single-BSP multiplayer maps to match retail Halo 3
            if (mccScnr.StructureBsps != null && mccScnr.StructureBsps.Count == 1 && mccScnr.ZoneSets != null && mccScnr.ZoneSets.Count > 1)
                mccScnr.ZoneSets = new List<Scenario.ZoneSet> { mccScnr.ZoneSets[0] };

            // Convert MCC little-endian Halo Scripts (HsSyntaxNode.Data) -> Xbox 360 big-endian,
            // remapping all tag DatumHandles (destTag.ID) and StringIds referenced by scripts!
            if (mccScnr.ScriptExpressions != null && mccScnr.ScriptExpressions.Count > 0)
            {
                int remappedScriptTags = 0, remappedScriptSids = 0, swappedScriptExprs = 0;
                foreach (var expr in mccScnr.ScriptExpressions)
                {
                    if (expr == null || expr.Opcode == 0xBABA || expr.Data == null || expr.Data.Length < 4)
                        continue;

                    if (expr.Flags == HsSyntaxNodeFlags.Expression)
                    {
                        switch (expr.ValueType)
                        {
                            case HsType.Sound:
                            case HsType.Effect:
                            case HsType.Damage:
                            case HsType.LoopingSound:
                            case HsType.AnimationGraph:
                            case HsType.DamageEffect:
                            case HsType.ObjectDefinition:
                            case HsType.Bitmap:
                            case HsType.Shader:
                            case HsType.RenderModel:
                            case HsType.StructureDefinition:
                            case HsType.LightmapDefinition:
                            case HsType.CinematicDefinition:
                            case HsType.CinematicSceneDefinition:
                            case HsType.BinkDefinition:
                            case HsType.AnyTag:
                            case HsType.AnyTagNotResolving:
                            {
                                uint mccDatum = BinaryPrimitives.ReadUInt32LittleEndian(expr.Data);
                                uint destDatum = 0xFFFFFFFFu;
                                if (mccDatum != 0xFFFFFFFFu)
                                {
                                    var srcRefTag = mcc.TagCache.GetTag((int)(mccDatum & 0xFFFFu));
                                    if (srcRefTag != null)
                                    {
                                        var dstRefTag = PortTagFromSource(mcc, mccStream, srcRefTag);
                                        if (dstRefTag != null)
                                            destDatum = dstRefTag.ID;
                                    }
                                }
                                BinaryPrimitives.WriteUInt32BigEndian(expr.Data, destDatum);
                                remappedScriptTags++;
                                continue;
                            }

                            case HsType.StringId:
                            case HsType.AiLine when BinaryPrimitives.ReadInt32LittleEndian(expr.Data) != -1:
                            {
                                uint mccSid = BinaryPrimitives.ReadUInt32LittleEndian(expr.Data);
                                var dstSid = RemapStringId(mcc, new StringId(mccSid));
                                BinaryPrimitives.WriteUInt32BigEndian(expr.Data, dstSid.Value);
                                remappedScriptSids++;
                                continue;
                            }
                        }
                    }

                    // Determine byte width to reverse from MCC LE -> Xbox 360 BE
                    int dataSize;
                    if (expr.Flags == HsSyntaxNodeFlags.Expression)
                    {
                        switch (expr.ValueType)
                        {
                            case HsType.Object:
                            case HsType.Unit:
                            case HsType.Vehicle:
                            case HsType.Weapon:
                            case HsType.Device:
                            case HsType.Scenery:
                            case HsType.EffectScenery:
                                dataSize = 2;
                                break;
                            case HsType.Ai:
                                dataSize = 4;
                                break;
                            default:
                                dataSize = ScriptInfo.GetScriptExpressionDataLength(expr);
                                break;
                        }
                    }
                    else if (expr.Flags == HsSyntaxNodeFlags.GlobalsReference)
                    {
                        dataSize = (expr.Data[2] == 0xFF && expr.Data[3] == 0xFF) ? 2 : 4;
                    }
                    else
                    {
                        dataSize = ScriptInfo.GetScriptExpressionDataLength(expr);
                    }

                    if (dataSize > 1 && dataSize <= expr.Data.Length)
                    {
                        Array.Reverse(expr.Data, 0, dataSize);
                        swappedScriptExprs++;
                    }
                }
                Console.WriteLine($"  [convert MCC scripts -> 360 BE] {mccScnr.Scripts?.Count ?? 0} scripts, {mccScnr.ScriptExpressions.Count} exprs (tags={remappedScriptTags}, stringIds={remappedScriptSids}, swapped={swappedScriptExprs}).");
            }

            // Clear MCC-only or non-360 fields if needed, and remap entire Scenario graph
            RemapObjectGraph(mcc, mccStream, mccScnr, true);

            // Auto-sync custom H3EK Globals (matg: custom player bipeds / FP arms / grenades)
            // and MultiplayerGlobals (mulg: custom GameVariantWeapons / GameVariantVehicles)
            // so total-conversion & custom-asset H3EK mods (e.g. H3CE Blood Gulch, Ascension, CE Chief)
            // automatically spawn with their authored custom player models, grenades, and starting weapons!
            bool IsCustomMccTag(CachedTag t)
            {
                if (t == null || string.IsNullOrEmpty(t.Name)) return false;
                string k = $"{t.Name}.{t.Group.Tag}";
                return !destTagIndex.ContainsKey(k) && !retailTagDonor.ContainsKey(k);
            }

            var mccMatgTag = mcc.TagCache.FindFirstInGroup("matg");
            var destMatgTag = dest.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("matg"), out var dmt) ? dmt : null;
            if (mccMatgTag != null && destMatgTag != null)
            {
                try
                {
                    var mccMatg = mcc.Deserialize<Globals>(mccStream, (CachedTagGen3)mccMatgTag);
                    var destMatg = dest.Deserialize<Globals>(destStream, destMatgTag);
                    bool matgModified = false;

                    if (mccMatg.PlayerRepresentation != null && destMatg.PlayerRepresentation != null)
                    {
                        int nRep = Math.Min(mccMatg.PlayerRepresentation.Count, destMatg.PlayerRepresentation.Count);
                        for (int i = 0; i < nRep; i++)
                        {
                            var mp = mccMatg.PlayerRepresentation[i];
                            var dp = destMatg.PlayerRepresentation[i];
                            if (IsCustomMccTag(mp.ThirdPersonUnit))
                            {
                                dp.ThirdPersonUnit = PortTagFromSource(mcc, mccStream, mp.ThirdPersonUnit);
                                dp.ThirdPersonVariant = RemapStringId(mcc, mp.ThirdPersonVariant);
                                matgModified = true;
                                Console.WriteLine($"  [custom H3EK matg] PlayerRepresentation[{i}].ThirdPersonUnit -> {mp.ThirdPersonUnit.Name}");
                            }
                            if (IsCustomMccTag(mp.FirstPersonHands))
                            {
                                dp.FirstPersonHands = PortTagFromSource(mcc, mccStream, mp.FirstPersonHands);
                                matgModified = true;
                                Console.WriteLine($"  [custom H3EK matg] PlayerRepresentation[{i}].FirstPersonHands -> {mp.FirstPersonHands.Name}");
                            }
                            if (IsCustomMccTag(mp.FirstPersonBody))
                            {
                                dp.FirstPersonBody = PortTagFromSource(mcc, mccStream, mp.FirstPersonBody);
                                matgModified = true;
                            }
                        }
                    }

                    if (mccMatg.Grenades != null && destMatg.Grenades != null)
                    {
                        int nGren = Math.Min(mccMatg.Grenades.Count, destMatg.Grenades.Count);
                        for (int i = 0; i < nGren; i++)
                        {
                            var mg = mccMatg.Grenades[i];
                            var dg = destMatg.Grenades[i];
                            if (IsCustomMccTag(mg.Equipment) || IsCustomMccTag(mg.Projectile))
                            {
                                if (mg.Equipment != null) dg.Equipment = PortTagFromSource(mcc, mccStream, mg.Equipment);
                                if (mg.Projectile != null) dg.Projectile = PortTagFromSource(mcc, mccStream, mg.Projectile);
                                if (mg.ThrowingEffect != null) dg.ThrowingEffect = PortTagFromSource(mcc, mccStream, mg.ThrowingEffect);
                                matgModified = true;
                                Console.WriteLine($"  [custom H3EK matg] Grenades[{i}] -> {mg.Equipment?.Name}");
                            }
                        }
                    }

                    if (matgModified)
                        pendingTagWrites.Add((destMatgTag, destMatg, new List<TagResourceReference>()));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  [WARN] Skipped custom matg sync: {ex.Message}");
                }
            }

            var mccMulgTag = mcc.TagCache.FindFirstInGroup("mulg");
            var destMulgTag = (CachedTagGen3)dest.TagCache.FindFirstInGroup("mulg");
            if (mccMulgTag != null && destMulgTag != null)
            {
                try
                {
                    var mccMulg = mcc.Deserialize<MultiplayerGlobals>(mccStream, (CachedTagGen3)mccMulgTag);
                    var destMulg = dest.Deserialize<MultiplayerGlobals>(destStream, destMulgTag);
                    var mU = mccMulg.Universal?.FirstOrDefault();
                    var dU = destMulg.Universal?.FirstOrDefault();
                    bool mulgModified = false;

                    if (mU != null && dU != null)
                    {
                        if (mU.GameVariantWeapons != null && dU.GameVariantWeapons != null)
                        {
                            foreach (var mw in mU.GameVariantWeapons)
                            {
                                if (!IsCustomMccTag(mw.Weapon)) continue;
                                string slotName = mcc.StringTable.GetString(mw.Name) ?? "";
                                var existingSlot = dU.GameVariantWeapons.FirstOrDefault(dw =>
                                    string.Equals(dest.StringTable.GetString(dw.Name) ?? "", slotName, StringComparison.OrdinalIgnoreCase));
                                if (existingSlot != null)
                                {
                                    existingSlot.Weapon = PortTagFromSource(mcc, mccStream, mw.Weapon);
                                    mulgModified = true;
                                    Console.WriteLine($"  [custom H3EK mulg] GameVariantWeapon[{slotName}] -> {mw.Weapon.Name}");
                                }
                                else if (portedByKey.ContainsKey($"{mw.Weapon.Name}.{mw.Weapon.Group.Tag}"))
                                {
                                    dU.GameVariantWeapons.Add(new MultiplayerGlobals.MultiplayerUniversalBlock.GameVariantWeapon
                                    {
                                        Name = RemapStringId(mcc, mw.Name),
                                        RandomChance = mw.RandomChance,
                                        Weapon = PortTagFromSource(mcc, mccStream, mw.Weapon)
                                    });
                                    mulgModified = true;
                                    Console.WriteLine($"  [custom H3EK mulg] +GameVariantWeapon[{slotName}] -> {mw.Weapon.Name}");
                                }
                            }
                        }

                        if (mU.GameVariantVehicles != null && dU.GameVariantVehicles != null)
                        {
                            foreach (var mv in mU.GameVariantVehicles)
                            {
                                if (!IsCustomMccTag(mv.Vehicle)) continue;
                                string slotName = mcc.StringTable.GetString(mv.Name) ?? "";
                                var existingSlot = dU.GameVariantVehicles.FirstOrDefault(dv =>
                                    string.Equals(dest.StringTable.GetString(dv.Name) ?? "", slotName, StringComparison.OrdinalIgnoreCase));
                                if (existingSlot != null)
                                {
                                    existingSlot.Vehicle = PortTagFromSource(mcc, mccStream, mv.Vehicle);
                                    mulgModified = true;
                                    Console.WriteLine($"  [custom H3EK mulg] GameVariantVehicle[{slotName}] -> {mv.Vehicle.Name}");
                                }
                                else if (portedByKey.ContainsKey($"{mv.Vehicle.Name}.{mv.Vehicle.Group.Tag}"))
                                {
                                    dU.GameVariantVehicles.Add(new MultiplayerGlobals.MultiplayerUniversalBlock.GameVariantVehicle
                                    {
                                        Name = RemapStringId(mcc, mv.Name),
                                        Vehicle = PortTagFromSource(mcc, mccStream, mv.Vehicle)
                                    });
                                    mulgModified = true;
                                    Console.WriteLine($"  [custom H3EK mulg] +GameVariantVehicle[{slotName}] -> {mv.Vehicle.Name}");
                                }
                            }
                        }
                    }

                    if (mulgModified)
                        pendingTagWrites.Add((destMulgTag, destMulg, new List<TagResourceReference>()));
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"  [WARN] Skipped custom mulg sync: {ex.Message}");
                }
            }

            // Repair any remaining stripped base-map stub tags (e.g. icicle_06_inch.mode, shade.mode, flood_chips.pmdf,
            // snow decals) that exist in the source MCC map, so reused base container tags (scen/hlmt/vehi/effe)
            // never dereference a NULL/Invalid TagResource at runtime!
            int repairedBaseStubs = 0;
            foreach (int stubIdx in destStrippedStubs.ToList())
            {
                var stubTag = dest.TagCacheGen3.Instances[stubIdx];
                if (stubTag == null || string.IsNullOrEmpty(stubTag.Name)) continue;
                string stubKey = $"{stubTag.Name}.{stubTag.Group.Tag}";
                if (portedByKey.ContainsKey(stubKey)) continue;
                if (!mcc.TagCache.TryGetTag(stubKey, out var mccStubTag) || mccStubTag == null) continue;
                bool hasHealthyDonor = retailTagHasValidResources.TryGetValue(stubKey, out bool hd) && hd;
                string sg = stubTag.Group.Tag.ToString();
                if (!hasHealthyDonor && sg != "mode" && sg != "pmdf" && sg != "bitm") continue;
                if (!hasHealthyDonor && sg == "bitm")
                {
                    try
                    {
                        var checkBm = mcc.Deserialize<Bitmap>(mccStream, (CachedTagGen3)mccStubTag);
                        if (checkBm?.Images == null || checkBm.Images.Count == 0 || checkBm.HardwareTextures == null || checkBm.HardwareTextures.Count == 0)
                            continue;
                    }
                    catch { continue; }
                }
                PortTagFromSource(mcc, mccStream, mccStubTag);
                repairedBaseStubs++;
            }
            if (repairedBaseStubs > 0)
                Console.WriteLine($"  Repaired {repairedBaseStubs} stripped base-map stub tag(s) in-place.");

            // Upgrade player biped animation graphs (masterchief / elite / dervish) when the base retail 360 map
            // (e.g. chill.map) is missing vehicle seat modes required by vehicles on this map (Warthog, Scorpion,
            // Wraith, Chopper, Prowler/Mauler, Elephant/Behemoth, Spectre, etc.). Halo 3's unit_can_enter_seat()
            // rejects entering ANY vehicle seat whose Label is absent from the player biped's jmad.Modes!
            {
                var pendingDefsByTagIdx = new Dictionary<int, object>();
                foreach (var pw in pendingTagWrites)
                    if (pw.Tag != null && pw.Definition != null)
                        pendingDefsByTagIdx[pw.Tag.Index] = pw.Definition;

                // Collect every Vehicle tag reachable from Scenario palettes, Forge palettes, mulg, and ported tags
                var reachableVehiTags = new HashSet<int>();
                var vehiQueue = new Queue<CachedTag>();
                void EnqueueVehi(CachedTag t)
                {
                    if (t != null && t.Group.Tag.ToString() == "vehi" && reachableVehiTags.Add(t.Index))
                        vehiQueue.Enqueue(t);
                }
                if (mccScnr.VehiclePalette != null)
                    foreach (var p in mccScnr.VehiclePalette) EnqueueVehi(p?.Object);
                if (mccScnr.SandboxVehicles != null)
                    foreach (var p in mccScnr.SandboxVehicles) EnqueueVehi(p?.Object);
                foreach (var pw in pendingTagWrites)
                    if (pw.Tag != null && pw.Tag.Group.Tag.ToString() == "vehi") EnqueueVehi(pw.Tag);
                if (dest.TagCacheGen3.TryGetTag(@"multiplayer\multiplayer_globals.mulg", out var checkMulgTag) && checkMulgTag != null)
                {
                    try
                    {
                        var checkMulg = pendingDefsByTagIdx.TryGetValue(checkMulgTag.Index, out var pm)
                            ? pm as MultiplayerGlobals
                            : dest.Deserialize<MultiplayerGlobals>(destStream, (CachedTagGen3)checkMulgTag);
                        if (checkMulg?.Universal != null)
                            foreach (var u in checkMulg.Universal)
                                if (u?.GameVariantVehicles != null)
                                    foreach (var gv in u.GameVariantVehicles) EnqueueVehi(gv?.Vehicle);
                    }
                    catch { }
                }

                var requiredSeatLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (vehiQueue.Count > 0)
                {
                    var vt = vehiQueue.Dequeue();
                    Vehicle vDef = null;
                    try
                    {
                        vDef = pendingDefsByTagIdx.TryGetValue(vt.Index, out var pv)
                            ? pv as Vehicle
                            : dest.Deserialize<Vehicle>(destStream, (CachedTagGen3)vt);
                    }
                    catch { }
                    if (vDef == null) continue;
                    if (vDef.Seats != null)
                    {
                        foreach (var seat in vDef.Seats)
                        {
                            if (seat.Flags.HasFlag(Unit.UnitSeatFlags.InvalidForPlayer)) continue;
                            string lbl = dest.StringTable.GetString(seat.Label);
                            if (!string.IsNullOrEmpty(lbl)) requiredSeatLabels.Add(lbl);
                        }
                    }
                    if (vDef.Attachments != null)
                        foreach (var att in vDef.Attachments) EnqueueVehi(att?.Type);
                    if (vDef.Model != null)
                    {
                        try
                        {
                            var hlmt = pendingDefsByTagIdx.TryGetValue(vDef.Model.Index, out var ph)
                                ? ph as Model
                                : dest.Deserialize<Model>(destStream, (CachedTagGen3)vDef.Model);
                            if (hlmt?.Variants != null)
                                foreach (var vr in hlmt.Variants)
                                    if (vr?.Objects != null)
                                        foreach (var vo in vr.Objects) EnqueueVehi(vo?.ChildObject);
                        }
                        catch { }
                    }
                }

                const string mcJmadKey = @"objects\characters\masterchief\masterchief.jmad";
                const string elJmadKey = @"objects\characters\elite\elite.jmad";
                const string dvJmadKey = @"objects\characters\dervish\dervish.jmad";

                if (requiredSeatLabels.Count > 0 &&
                    destTagIndex.TryGetValue(mcJmadKey, out var destMcJmadTag) &&
                    destTagIndex.TryGetValue(elJmadKey, out var destElJmadTag) &&
                    destTagIndex.TryGetValue(dvJmadKey, out var destDvJmadTag) &&
                    !pendingDefsByTagIdx.ContainsKey(destMcJmadTag.Index) &&
                    !pendingDefsByTagIdx.ContainsKey(destElJmadTag.Index) &&
                    !pendingDefsByTagIdx.ContainsKey(destDvJmadTag.Index))
                {
                    var baseMcJmad = dest.Deserialize<ModelAnimationGraph>(destStream, destMcJmadTag);
                    var baseMcModeNames = new HashSet<string>(
                        baseMcJmad.Modes?.Select(m => dest.StringTable.GetString(m.Name) ?? "") ?? Enumerable.Empty<string>(),
                        StringComparer.OrdinalIgnoreCase);

                    var missingSeatLabels = requiredSeatLabels.Where(l => !baseMcModeNames.Contains(l)).ToHashSet(StringComparer.OrdinalIgnoreCase);
                    if (missingSeatLabels.Count > 0)
                    {
                        // Pick the retail 360 multiplayer donor map (e.g. shrine.map) whose masterchief/elite/dervish
                        // jmads cover the most missing vehicle seat modes while keeping all MP weapon animations intact.
                        GameCacheGen3 bestMpDonor = null;
                        int bestCovered = 0, bestModeCount = 0;
                        foreach (var kv in donorCaches)
                        {
                            string mapFile = Path.GetFileNameWithoutExtension(kv.Key);
                            // Skip campaign maps (005_intro .. 130_epilogue) so MP weapon/gametype anims are preserved
                            if (mapFile.Length >= 4 && char.IsDigit(mapFile[0]) && char.IsDigit(mapFile[1]) && char.IsDigit(mapFile[2]) && mapFile[3] == '_')
                                continue;
                            var dc = kv.Value;
                            if (!dc.TagCache.TryGetTag(mcJmadKey, out var dMc) || dMc == null) continue;
                            if (!dc.TagCache.TryGetTag(elJmadKey, out var dEl) || dEl == null) continue;
                            if (!dc.TagCache.TryGetTag(dvJmadKey, out var dDv) || dDv == null) continue;
                            if (donorValidResourceTags.TryGetValue(dc, out var vr) &&
                                (!vr.Contains(dMc.Index) || !vr.Contains(dEl.Index) || !vr.Contains(dDv.Index)))
                                continue;
                            try
                            {
                                var ds = GetDonorStream(kv.Key);
                                var dm = dc.Deserialize<ModelAnimationGraph>(ds, (CachedTagGen3)dMc);
                                if (dm?.Modes == null || dm.SkeletonNodes?.Count != baseMcJmad.SkeletonNodes?.Count) continue;
                                int covered = 0;
                                foreach (var m in dm.Modes)
                                {
                                    string mn = dc.StringTable.GetString(m.Name) ?? "";
                                    if (missingSeatLabels.Contains(mn)) covered++;
                                }
                                if (covered > bestCovered || (covered == bestCovered && covered > 0 && dm.Modes.Count > bestModeCount))
                                {
                                    bestCovered = covered;
                                    bestModeCount = dm.Modes.Count;
                                    bestMpDonor = dc;
                                }
                            }
                            catch { }
                        }

                        if (bestMpDonor != null && bestCovered > 0)
                        {
                            var donorStream = GetDonorStream(bestMpDonor.CacheFile.FullName);
                            Console.WriteLine($"  Upgrading player biped jmads from {Path.GetFileName(bestMpDonor.CacheFile.FullName)} (+{bestCovered} missing vehicle seat modes, preserving base modes)...");

                            // Helper: merge any Mode present in baseJmad (already in dest's StringId/Resource space,
                            // e.g. shade_d from chill.map) that is missing from upgradedJmad.
                            Dictionary<int, int> MergeMissingBaseModes(
                                ModelAnimationGraph upgradedJmad,
                                ModelAnimationGraph baseJmad,
                                Dictionary<int, int> parentGraph0AnimRemap)
                            {
                                var animRemap = new Dictionary<int, int>();
                                if (upgradedJmad?.Modes == null || baseJmad?.Modes == null) return animRemap;
                                if (upgradedJmad.SkeletonNodes?.Count != baseJmad.SkeletonNodes?.Count) return animRemap;

                                var existingModes = new HashSet<string>(
                                    upgradedJmad.Modes.Select(m => dest.StringTable.GetString(m.Name) ?? ""),
                                    StringComparer.OrdinalIgnoreCase);

                                var rgRemap = new Dictionary<int, int>();
                                short CopyBaseAnim(short oldIdx)
                                {
                                    if (oldIdx < 0 || baseJmad.Animations == null || oldIdx >= baseJmad.Animations.Count) return oldIdx;
                                    if (animRemap.TryGetValue(oldIdx, out int mapped)) return (short)mapped;
                                    var anim = baseJmad.Animations[oldIdx];
                                    int newIdx = upgradedJmad.Animations.Count;
                                    animRemap[oldIdx] = newIdx;
                                    upgradedJmad.Animations.Add(anim);

                                    if (anim.AnimationData != null)
                                    {
                                        short oldRg = anim.AnimationData.ResourceGroupIndex;
                                        if (oldRg >= 0 && baseJmad.ResourceGroups != null && oldRg < baseJmad.ResourceGroups.Count)
                                        {
                                            if (!rgRemap.TryGetValue(oldRg, out int newRg))
                                            {
                                                newRg = upgradedJmad.ResourceGroups.Count;
                                                rgRemap[oldRg] = newRg;
                                                upgradedJmad.ResourceGroups.Add(baseJmad.ResourceGroups[oldRg]);
                                            }
                                            anim.AnimationData.ResourceGroupIndex = (short)newRg;
                                        }
                                        if (anim.AnimationData.BlendScreen >= 0 && baseJmad.BlendScreens != null && anim.AnimationData.BlendScreen < baseJmad.BlendScreens.Count)
                                        {
                                            var bbs = baseJmad.BlendScreens[anim.AnimationData.BlendScreen];
                                            int foundBs = upgradedJmad.BlendScreens.FindIndex(x => x.Label == bbs.Label);
                                            if (foundBs < 0)
                                            {
                                                foundBs = upgradedJmad.BlendScreens.Count;
                                                upgradedJmad.BlendScreens.Add(bbs);
                                            }
                                            anim.AnimationData.BlendScreen = (sbyte)foundBs;
                                        }
                                        if (anim.AnimationData.SoundEvents != null && baseJmad.SoundReferences != null)
                                        {
                                            foreach (var se in anim.AnimationData.SoundEvents)
                                            {
                                                if (se.Sound < 0 || se.Sound >= baseJmad.SoundReferences.Count) continue;
                                                var sr = baseJmad.SoundReferences[se.Sound];
                                                int idx = upgradedJmad.SoundReferences.FindIndex(x => x.Reference?.Index == sr.Reference?.Index && x.Flags == sr.Flags);
                                                if (idx < 0)
                                                {
                                                    idx = upgradedJmad.SoundReferences.Count;
                                                    upgradedJmad.SoundReferences.Add(sr);
                                                }
                                                se.Sound = (short)idx;
                                            }
                                        }
                                        if (anim.AnimationData.EffectEvents != null && baseJmad.EffectReferences != null)
                                        {
                                            foreach (var ee in anim.AnimationData.EffectEvents)
                                            {
                                                if (ee.Effect < 0 || ee.Effect >= baseJmad.EffectReferences.Count) continue;
                                                var er = baseJmad.EffectReferences[ee.Effect];
                                                int idx = upgradedJmad.EffectReferences.FindIndex(x => x.Reference?.Index == er.Reference?.Index && x.Flags == er.Flags);
                                                if (idx < 0)
                                                {
                                                    idx = upgradedJmad.EffectReferences.Count;
                                                    upgradedJmad.EffectReferences.Add(er);
                                                }
                                                ee.Effect = (short)idx;
                                            }
                                        }
                                        if (anim.AnimationData.ParentAnimation >= 0)
                                            anim.AnimationData.ParentAnimation = CopyBaseAnim(anim.AnimationData.ParentAnimation);
                                        if (anim.AnimationData.NextAnimation >= 0)
                                            anim.AnimationData.NextAnimation = CopyBaseAnim(anim.AnimationData.NextAnimation);
                                    }
                                    return (short)newIdx;
                                }

                                bool RemapEntry(short graphIdx, ref short animIdx)
                                {
                                    if (animIdx < 0) return true;
                                    if (graphIdx == -1) { animIdx = CopyBaseAnim(animIdx); return true; }
                                    if (graphIdx == 0 && parentGraph0AnimRemap != null && parentGraph0AnimRemap.TryGetValue(animIdx, out int mapped))
                                    {
                                        animIdx = (short)mapped;
                                        return true;
                                    }
                                    return false;
                                }

                                foreach (var bm in baseJmad.Modes)
                                {
                                    string mn = dest.StringTable.GetString(bm.Name) ?? "";
                                    if (string.IsNullOrEmpty(mn) || existingModes.Contains(mn)) continue;
                                    bool ok = true;
                                    if (bm.WeaponClass != null)
                                    {
                                        foreach (var wc in bm.WeaponClass)
                                        {
                                            if (wc?.WeaponType == null) continue;
                                            foreach (var wt in wc.WeaponType)
                                            {
                                                var set = wt?.Set;
                                                if (set == null) continue;
                                                if (set.Actions != null)
                                                    foreach (var a in set.Actions) { short ai = a.Animation; if (!RemapEntry(a.GraphIndex, ref ai)) ok = false; a.Animation = ai; }
                                                if (set.Overlays != null)
                                                    foreach (var a in set.Overlays) { short ai = a.Animation; if (!RemapEntry(a.GraphIndex, ref ai)) ok = false; a.Animation = ai; }
                                                if (set.DeathAndDamage != null)
                                                    foreach (var dd in set.DeathAndDamage)
                                                        if (dd?.Directions != null)
                                                            foreach (var dir in dd.Directions)
                                                                if (dir?.Regions != null)
                                                                    foreach (var reg in dir.Regions) { short ai = reg.Animation; if (!RemapEntry(reg.GraphIndex, ref ai)) ok = false; reg.Animation = ai; }
                                                if (set.Transitions != null)
                                                    foreach (var tr in set.Transitions)
                                                        if (tr?.Destinations != null)
                                                            foreach (var dst in tr.Destinations) { short ai = dst.Animation; if (!RemapEntry(dst.GraphIndex, ref ai)) ok = false; dst.Animation = ai; }
                                            }
                                        }
                                    }
                                    if (ok)
                                    {
                                        upgradedJmad.Modes.Add(bm);
                                        existingModes.Add(mn);
                                    }
                                }
                                return animRemap;
                            }

                            Dictionary<int, int> UpgradePlayerJmad(string jKey, CachedTagGen3 destJTag, Dictionary<int, int> parentAnimRemap)
                            {
                                var baseJ = dest.Deserialize<ModelAnimationGraph>(destStream, destJTag);
                                bestMpDonor.TagCache.TryGetTag(jKey, out var donorJTag);
                                var owned = new List<TagResourceReference>();
                                activeOwnerResources.Push(owned);
                                ModelAnimationGraph upgraded;
                                try
                                {
                                    upgraded = bestMpDonor.Deserialize<ModelAnimationGraph>(donorStream, (CachedTagGen3)donorJTag);
                                    RemapObjectGraph(bestMpDonor, donorStream, upgraded, false);
                                }
                                finally
                                {
                                    activeOwnerResources.Pop();
                                }
                                var animRemap = MergeMissingBaseModes(upgraded, baseJ, parentAnimRemap);
                                SortAnimationGraphLookupTables(upgraded);
                                portedByKey[jKey] = destJTag;
                                pendingTagWrites.Add((destJTag, upgraded, owned));
                                return animRemap;
                            }

                            // Upgrade elite.jmad first so dervish.jmad can remap inherited base-map modes (e.g. shade_d)!
                            var eliteAnimRemap = UpgradePlayerJmad(elJmadKey, destElJmadTag, null);
                            UpgradePlayerJmad(dvJmadKey, destDvJmadTag, eliteAnimRemap);
                            UpgradePlayerJmad(mcJmadKey, destMcJmadTag, null);
                        }
                    }
                }

                // =========================================================================
                // UPGRADE SHARED SHADERS (glvs / glps / rmt2) FROM RETAIL 360 DONORS:
                // 2007 disc-1 base maps (e.g. chill.map) only compile the glvs/glps/rmt2
                // permutations used on that disc-1 map. For example, chill.map's
                // shaders\terrain_shared_vertex_shaders.glvs has 24 shaders and is MISSING
                // all 9 PRT vertex shaders (ep6/ep7/ep8 for World/Rigid/Skinned) that Bungie
                // added in DLC maps (e.g. sandbox.map / chillout.map, 33 shaders). When a
                // DLC Forge object using a terrain shader + Ambient/Linear/Quadratic PRT
                // (e.g. sand_slant_cube with stone_box_objects.rmtr) renders, ep1 (albedo)
                // succeeds while ep6 (static_prt_ambient) fails glvs lookup (-1) and skips
                // the lighting pass, leaving flat unlit full-bright albedo pixels on screen!
                // Union-merge every missing compiled shader slot across all retail 360 donors.
                // =========================================================================
                {
                    var pendingMap = new Dictionary<int, int>();
                    for (int pi = 0; pi < pendingTagWrites.Count; pi++)
                        if (pendingTagWrites[pi].Tag != null)
                            pendingMap[pendingTagWrites[pi].Tag.Index] = pi;

                    int glvsUpgraded = 0, glvsShadersAdded = 0;
                    foreach (var destGlvsObj in dest.TagCache.TagTable)
                    {
                        if (destGlvsObj == null || destGlvsObj.Group.Tag != "glvs" || string.IsNullOrEmpty(destGlvsObj.Name))
                            continue;
                        var destGlvsTag = (CachedTagGen3)destGlvsObj;
                        string gKey = $"{destGlvsTag.Name}.glvs";
                        GlobalVertexShader destGlvs;
                        bool wasPending = pendingMap.TryGetValue(destGlvsTag.Index, out int pendIdx) &&
                                          pendingTagWrites[pendIdx].Definition is GlobalVertexShader;
                        if (wasPending)
                            destGlvs = (GlobalVertexShader)pendingTagWrites[pendIdx].Definition;
                        else
                        {
                            try { destGlvs = dest.Deserialize<GlobalVertexShader>(destStream, destGlvsTag); }
                            catch { continue; }
                        }
                        if (destGlvs?.VertexTypes == null || destGlvs.CompiledShaders == null) continue;

                        int addedForThisTag = 0;
                        foreach (var kv in donorCaches)
                        {
                            var donor = kv.Value;
                            if (!donor.TagCache.TryGetTag(gKey, out var donorGlvsObj) || donorGlvsObj == null) continue;
                            GlobalVertexShader donorGlvs;
                            var dStream = GetDonorStream(kv.Key);
                            try { donorGlvs = donor.Deserialize<GlobalVertexShader>(dStream, (CachedTagGen3)donorGlvsObj); }
                            catch { continue; }
                            if (donorGlvs?.VertexTypes == null || donorGlvs.CompiledShaders == null) continue;

                            var shaderRemap = new Dictionary<int, int>();
                            int ImportDonorVs(int donorIdx)
                            {
                                if (donorIdx < 0 || donorIdx >= donorGlvs.CompiledShaders.Count) return -1;
                                if (shaderRemap.TryGetValue(donorIdx, out int mapped)) return mapped;
                                var shader = donorGlvs.CompiledShaders[donorIdx];
                                RemapObjectGraph(donor, dStream, shader, false);
                                int newIdx = destGlvs.CompiledShaders.Count;
                                destGlvs.CompiledShaders.Add(shader);
                                shaderRemap[donorIdx] = newIdx;
                                addedForThisTag++;
                                return newIdx;
                            }

                            while (destGlvs.VertexTypes.Count < donorGlvs.VertexTypes.Count)
                                destGlvs.VertexTypes.Add(new GlobalVertexShader.VertexTypeShaders { EntryPoints = new List<GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock>() });

                            for (int vt = 0; vt < donorGlvs.VertexTypes.Count; vt++)
                            {
                                var dEps = donorGlvs.VertexTypes[vt].EntryPoints;
                                var tEps = destGlvs.VertexTypes[vt].EntryPoints;
                                if (dEps == null || tEps == null) continue;
                                while (tEps.Count < dEps.Count)
                                    tEps.Add(new GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock { ShaderIndex = -1, CategoryDependency = new List<GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock.CategoryDependencyBlock>() });

                                for (int ep = 0; ep < dEps.Count; ep++)
                                {
                                    var dEp = dEps[ep];
                                    var tEp = tEps[ep];
                                    if (tEp.ShaderIndex < 0 && dEp.ShaderIndex >= 0)
                                        tEp.ShaderIndex = ImportDonorVs(dEp.ShaderIndex);

                                    if (dEp.CategoryDependency != null && dEp.CategoryDependency.Count > 0)
                                    {
                                        if (tEp.CategoryDependency == null)
                                            tEp.CategoryDependency = new List<GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock.CategoryDependencyBlock>();
                                        foreach (var dCat in dEp.CategoryDependency)
                                        {
                                            var tCat = tEp.CategoryDependency.FirstOrDefault(c => c.DefinitionCategoryIndex == dCat.DefinitionCategoryIndex);
                                            if (tCat == null)
                                            {
                                                tCat = new GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock.CategoryDependencyBlock
                                                {
                                                    DefinitionCategoryIndex = dCat.DefinitionCategoryIndex,
                                                    OptionDependency = new List<GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock.CategoryDependencyBlock.GlobalShaderOptionDependency>()
                                                };
                                                tEp.CategoryDependency.Add(tCat);
                                            }
                                            if (dCat.OptionDependency != null)
                                            {
                                                while (tCat.OptionDependency.Count < dCat.OptionDependency.Count)
                                                    tCat.OptionDependency.Add(new GlobalVertexShader.VertexTypeShaders.GlobalShaderEntryPointBlock.CategoryDependencyBlock.GlobalShaderOptionDependency { CompiledShaderIndex = -1 });
                                                for (int oi = 0; oi < dCat.OptionDependency.Count; oi++)
                                                {
                                                    if (tCat.OptionDependency[oi].CompiledShaderIndex < 0 && dCat.OptionDependency[oi].CompiledShaderIndex >= 0)
                                                        tCat.OptionDependency[oi].CompiledShaderIndex = ImportDonorVs(dCat.OptionDependency[oi].CompiledShaderIndex);
                                                }
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (addedForThisTag > 0)
                        {
                            glvsUpgraded++;
                            glvsShadersAdded += addedForThisTag;
                            if (!wasPending)
                            {
                                pendingMap[destGlvsTag.Index] = pendingTagWrites.Count;
                                pendingTagWrites.Add((destGlvsTag, destGlvs, new List<TagResourceReference>()));
                            }
                            Console.WriteLine($"  Upgraded {gKey} (+{addedForThisTag} missing compiled vertex shaders -> {destGlvs.CompiledShaders.Count} total).");
                        }
                    }

                    int glpsUpgraded = 0, glpsShadersAdded = 0;
                    foreach (var destGlpsObj in dest.TagCache.TagTable)
                    {
                        if (destGlpsObj == null || destGlpsObj.Group.Tag != "glps" || string.IsNullOrEmpty(destGlpsObj.Name))
                            continue;
                        var destGlpsTag = (CachedTagGen3)destGlpsObj;
                        string gKey = $"{destGlpsTag.Name}.glps";
                        GlobalPixelShader destGlps;
                        bool wasPending = pendingMap.TryGetValue(destGlpsTag.Index, out int pendIdx) &&
                                          pendingTagWrites[pendIdx].Definition is GlobalPixelShader;
                        if (wasPending)
                            destGlps = (GlobalPixelShader)pendingTagWrites[pendIdx].Definition;
                        else
                        {
                            try { destGlps = dest.Deserialize<GlobalPixelShader>(destStream, destGlpsTag); }
                            catch { continue; }
                        }
                        if (destGlps?.EntryPoints == null || destGlps.CompiledShaders == null) continue;

                        int addedForThisTag = 0;
                        foreach (var kv in donorCaches)
                        {
                            var donor = kv.Value;
                            if (!donor.TagCache.TryGetTag(gKey, out var donorGlpsObj) || donorGlpsObj == null) continue;
                            GlobalPixelShader donorGlps;
                            var dStream = GetDonorStream(kv.Key);
                            try { donorGlps = donor.Deserialize<GlobalPixelShader>(dStream, (CachedTagGen3)donorGlpsObj); }
                            catch { continue; }
                            if (donorGlps?.EntryPoints == null || donorGlps.CompiledShaders == null) continue;

                            var shaderRemap = new Dictionary<int, int>();
                            int ImportDonorPs(int donorIdx)
                            {
                                if (donorIdx < 0 || donorIdx >= donorGlps.CompiledShaders.Count) return -1;
                                if (shaderRemap.TryGetValue(donorIdx, out int mapped)) return mapped;
                                var shader = donorGlps.CompiledShaders[donorIdx];
                                RemapObjectGraph(donor, dStream, shader, false);
                                int newIdx = destGlps.CompiledShaders.Count;
                                destGlps.CompiledShaders.Add(shader);
                                shaderRemap[donorIdx] = newIdx;
                                addedForThisTag++;
                                return newIdx;
                            }

                            while (destGlps.EntryPoints.Count < donorGlps.EntryPoints.Count)
                                destGlps.EntryPoints.Add(new GlobalPixelShader.EntryPointBlock { DefaultCompiledShaderIndex = -1, CategoryDependency = new List<GlobalPixelShader.EntryPointBlock.CategoryDependencyBlock>() });

                            for (int ep = 0; ep < donorGlps.EntryPoints.Count; ep++)
                            {
                                var dEp = donorGlps.EntryPoints[ep];
                                var tEp = destGlps.EntryPoints[ep];
                                if (tEp.DefaultCompiledShaderIndex < 0 && dEp.DefaultCompiledShaderIndex >= 0)
                                    tEp.DefaultCompiledShaderIndex = ImportDonorPs(dEp.DefaultCompiledShaderIndex);

                                if (dEp.CategoryDependency != null && dEp.CategoryDependency.Count > 0)
                                {
                                    if (tEp.CategoryDependency == null)
                                        tEp.CategoryDependency = new List<GlobalPixelShader.EntryPointBlock.CategoryDependencyBlock>();
                                    foreach (var dCat in dEp.CategoryDependency)
                                    {
                                        var tCat = tEp.CategoryDependency.FirstOrDefault(c => c.DefinitionCategoryIndex == dCat.DefinitionCategoryIndex);
                                        if (tCat == null)
                                        {
                                            tCat = new GlobalPixelShader.EntryPointBlock.CategoryDependencyBlock
                                            {
                                                DefinitionCategoryIndex = dCat.DefinitionCategoryIndex,
                                                OptionDependency = new List<GlobalPixelShader.EntryPointBlock.CategoryDependencyBlock.GlobalShaderOptionDependency>()
                                            };
                                            tEp.CategoryDependency.Add(tCat);
                                        }
                                        if (dCat.OptionDependency != null)
                                        {
                                            while (tCat.OptionDependency.Count < dCat.OptionDependency.Count)
                                                tCat.OptionDependency.Add(new GlobalPixelShader.EntryPointBlock.CategoryDependencyBlock.GlobalShaderOptionDependency { CompiledShaderIndex = -1 });
                                            for (int oi = 0; oi < dCat.OptionDependency.Count; oi++)
                                            {
                                                if (tCat.OptionDependency[oi].CompiledShaderIndex < 0 && dCat.OptionDependency[oi].CompiledShaderIndex >= 0)
                                                    tCat.OptionDependency[oi].CompiledShaderIndex = ImportDonorPs(dCat.OptionDependency[oi].CompiledShaderIndex);
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        if (addedForThisTag > 0)
                        {
                            glpsUpgraded++;
                            glpsShadersAdded += addedForThisTag;
                            if (!wasPending)
                            {
                                pendingMap[destGlpsTag.Index] = pendingTagWrites.Count;
                                pendingTagWrites.Add((destGlpsTag, destGlps, new List<TagResourceReference>()));
                            }
                            Console.WriteLine($"  Upgraded {gKey} (+{addedForThisTag} missing compiled pixel shaders -> {destGlps.CompiledShaders.Count} total).");
                        }
                    }

                    // Also upgrade any rmt2 whose ValidEntryPoints mask is a strict subset of a retail 360 donor's rmt2
                    int rmt2Upgraded = 0;
                    foreach (var destRmt2Obj in dest.TagCache.TagTable.ToList())
                    {
                        if (destRmt2Obj == null || destRmt2Obj.Group.Tag != "rmt2" || string.IsNullOrEmpty(destRmt2Obj.Name))
                            continue;
                        var destRmt2Tag = (CachedTagGen3)destRmt2Obj;
                        string rKey = $"{destRmt2Tag.Name}.rmt2";
                        RenderMethodTemplate destRmt2;
                        bool wasPending = pendingMap.TryGetValue(destRmt2Tag.Index, out int pendIdx) &&
                                          pendingTagWrites[pendIdx].Definition is RenderMethodTemplate;
                        if (wasPending)
                            destRmt2 = (RenderMethodTemplate)pendingTagWrites[pendIdx].Definition;
                        else
                        {
                            try { destRmt2 = dest.Deserialize<RenderMethodTemplate>(destStream, destRmt2Tag); }
                            catch { continue; }
                        }
                        if (destRmt2 == null) continue;
                        uint curMask = (uint)destRmt2.ValidEntryPoints;

                        GameCacheGen3 bestDonor = null;
                        CachedTagGen3 bestDonorTag = null;
                        uint bestMask = curMask;
                        foreach (var kv in donorCaches)
                        {
                            var donor = kv.Value;
                            if (!donor.TagCache.TryGetTag(rKey, out var dTagObj) || dTagObj == null) continue;
                            try
                            {
                                var dRmt2 = donor.Deserialize<RenderMethodTemplate>(GetDonorStream(kv.Key), (CachedTagGen3)dTagObj);
                                uint dMask = (uint)dRmt2.ValidEntryPoints;
                                // Require strict superset of bestMask
                                if ((dMask & ~bestMask) != 0 && (bestMask & ~dMask) == 0)
                                {
                                    bestMask = dMask;
                                    bestDonor = donor;
                                    bestDonorTag = (CachedTagGen3)dTagObj;
                                }
                            }
                            catch { }
                        }
                        if (bestDonor != null && bestDonorTag != null)
                        {
                            var dStream = GetDonorStream(bestDonor.CacheFile.FullName);
                            var upRmt2 = bestDonor.Deserialize<RenderMethodTemplate>(dStream, bestDonorTag);
                            // Also upgrade its pixl & vtsh in-place so entry points match upRmt2
                            if (upRmt2.PixelShader != null && destRmt2.PixelShader != null)
                            {
                                var upPixl = bestDonor.Deserialize<PixelShader>(dStream, (CachedTagGen3)upRmt2.PixelShader);
                                RemapObjectGraph(bestDonor, dStream, upPixl, false);
                                var dPixlTag = (CachedTagGen3)destRmt2.PixelShader;
                                if (pendingMap.TryGetValue(dPixlTag.Index, out int pIdx))
                                    pendingTagWrites[pIdx] = (dPixlTag, upPixl, pendingTagWrites[pIdx].OwnedResources);
                                else
                                {
                                    pendingMap[dPixlTag.Index] = pendingTagWrites.Count;
                                    pendingTagWrites.Add((dPixlTag, upPixl, new List<TagResourceReference>()));
                                }
                            }
                            if (upRmt2.VertexShader != null && destRmt2.VertexShader != null)
                            {
                                var upVtsh = bestDonor.Deserialize<VertexShader>(dStream, (CachedTagGen3)upRmt2.VertexShader);
                                RemapObjectGraph(bestDonor, dStream, upVtsh, false);
                                var dVtshTag = (CachedTagGen3)destRmt2.VertexShader;
                                if (pendingMap.TryGetValue(dVtshTag.Index, out int vIdx))
                                    pendingTagWrites[vIdx] = (dVtshTag, upVtsh, pendingTagWrites[vIdx].OwnedResources);
                                else
                                {
                                    pendingMap[dVtshTag.Index] = pendingTagWrites.Count;
                                    pendingTagWrites.Add((dVtshTag, upVtsh, new List<TagResourceReference>()));
                                }
                            }
                            RemapObjectGraph(bestDonor, dStream, upRmt2, false);
                            if (wasPending)
                                pendingTagWrites[pendIdx] = (destRmt2Tag, upRmt2, pendingTagWrites[pendIdx].OwnedResources);
                            else
                            {
                                pendingMap[destRmt2Tag.Index] = pendingTagWrites.Count;
                                pendingTagWrites.Add((destRmt2Tag, upRmt2, new List<TagResourceReference>()));
                            }
                            rmt2Upgraded++;
                        }
                    }
                    if (rmt2Upgraded > 0)
                        Console.WriteLine($"  Upgraded {rmt2Upgraded} rmt2 shader templates with missing entry points from retail 360 donors.");
                }
            }

            Console.WriteLine($"  Porting stats: {countReused} reused from base, {countDonor} copied from retail 360 donors, {countConverted} converted from MCC, {countFallback} MCC fallbacks.");

            // =============================================================================
            // 4. BATCH-SERIALIZE ALL TAGS, BIND RESOURCES, AND FLUSH ZONE / PLAY / HEADER ONCE
            // =============================================================================
            Console.WriteLine($"\n[4/7] Batch-serializing {pendingTagWrites.Count + 1} tags in one pass...");
            // Restore zone & play tags into GlobalInstances
            if (savedZoneTag != null) dest.TagCacheGen3.GlobalInstances[new Tag("zone")] = savedZoneTag;
            if (savedPlayTag != null) dest.TagCacheGen3.GlobalInstances[new Tag("play")] = savedPlayTag;

            // Pre-grow TagSection once so all pending tags + zone + play fit without repeated file shifts
            dest.ResizeSection(destStream, CacheFileSectionType.TagSection, 24 * 1024 * 1024);

            // Suppress per-tag WriteMapHeader & per-tag zone re-serialization during batch write
            var bindingField = typeof(GameCacheGen3).GetField("_isBindingResourceOwners", BindingFlags.Instance | BindingFlags.NonPublic);
            bindingField?.SetValue(dest, true);
            try
            {
                foreach (var item in pendingTagWrites)
                    dest.Serialize(destStream, item.Tag, item.Definition);
                if (destUghDirty && destUghTag != null && destUgh != null)
                {
                    dest.Serialize(destStream, destUghTag, destUgh);
                    Console.WriteLine($"  Merged {countMergedSounds} donor snd! + converted {countConvertedMccSounds} MCC FMOD -> XMA1 snd! into dest ugh! (Codecs={destUgh.PlatformCodecs?.Count}, PitchRanges={destUgh.PitchRanges?.Count}, Perms={destUgh.Permutations?.Count}, Chunks={destUgh.PermutationChunks?.Count}).");
                }
                if (countSilencedMccSounds > 0)
                    Console.WriteLine($"  Silenced {countSilencedMccSounds} MCC-only snd! tags not found in available FMOD banks.");
                dest.Serialize(destStream, destScnrTag, mccScnr);
            }
            finally
            {
                bindingField?.SetValue(dest, false);
            }

            // Bind all resource owners, sanitize interops, rebuild retail-accurate ZoneManifests, and sign new ResourcePages!
            var rg = dest.ResourceCacheGen3.ResourceGestalt;
            var rl = dest.ResourceCacheGen3.ResourceLayoutTable;
            if (rg != null && rl != null)
            {
                foreach (var item in pendingTagWrites)
                {
                    foreach (var rref in item.OwnedResources)
                    {
                        if (rref == null || rref.Gen3ResourceID == DatumHandle.None) continue;
                        int idx = rref.Gen3ResourceID.Index;
                        if (idx >= 0 && idx < rg.TagResources.Count && rg.TagResources[idx] != null)
                            rg.TagResources[idx].ParentTag = item.Tag;
                    }
                    // Mark EVERY ported tag active in GlobalZoneManifests.ActiveResourceOwners (not just direct
                    // resource owners!) — Halo 3's object_new() checks scenario_active_zone_is_tag_available()
                    // against ActiveResourceOwners before spawning any scen/vehi/weap/bloc/mach/eqip/proj/sky!
                    if (item.Tag != null && rg.GlobalZoneManifests != null)
                    {
                        int ownerIdx = item.Tag.Index;
                        int word = ownerIdx >> 5;
                        int mask = 1 << (ownerIdx & 31);
                        foreach (var m in rg.GlobalZoneManifests)
                        {
                            if (m == null) continue;
                            if (m.ActiveResourceOwners?.BitFields != null)
                            {
                                while (m.ActiveResourceOwners.BitFields.Count <= word)
                                    m.ActiveResourceOwners.BitFields.Add(new TagBlockBitVector.BitField());
                                m.ActiveResourceOwners.BitFields[word].Bits |= (TagBlockBitVector.BitField.BitVector)mask;
                            }
                            if (m.TopLevelResourceOwners?.BitFields != null)
                            {
                                while (m.TopLevelResourceOwners.BitFields.Count <= word)
                                    m.TopLevelResourceOwners.BitFields.Add(new TagBlockBitVector.BitField());
                                m.TopLevelResourceOwners.BitFields[word].Bits |= (TagBlockBitVector.BitField.BitVector)mask;
                            }
                        }
                    }
                }

                // Safety sweep: ensure all InteropLocations reference CacheAddressType.Definition (guards against TagTool ResourceSerializer bug)
                int fixedInterops = 0;
                for (int i = 0; i < rg.TagResources.Count; i++)
                {
                    var tr = rg.TagResources[i];
                    if (tr == null) continue;
                    if (tr.ResourceTypeIndex >= 6)
                    {
                        tr.ResourceTypeIndex = -1;
                        tr.SegmentIndex = -1;
                        tr.ParentTag = null;
                        tr.Flags = ResourceData.ResourceDataFlags.Invalid;
                        continue;
                    }
                    if (tr.InteropLocations != null)
                    {
                        foreach (var loc in tr.InteropLocations)
                        {
                            if (loc.Address.Type != CacheAddressType.Definition)
                            {
                                loc.Address = new CacheAddress(CacheAddressType.Definition, loc.Address.Offset);
                                fixedInterops++;
                            }
                        }
                    }
                }
                while (rg.ResourceDefinitions.Count > 6)
                    rg.ResourceDefinitions.RemoveAt(rg.ResourceDefinitions.Count - 1);
                if (fixedInterops > 0)
                    Console.WriteLine($"  Fixed {fixedInterops} InteropLocations (CacheAddressType.Data -> Definition).");

                // Rebuild retail-accurate ZoneManifests cleanly from the base map (keeps pool compact, excludes snd! from required bits, keeps OptionalResourceBits = 0)
                var baseCache = (GameCacheGen3)GameCache.Open(new FileInfo(BaseRetailMapPath));
                baseCache.ResourceCacheGen3.LoadResourceCache();
                var baseRg = baseCache.ResourceCacheGen3.ResourceGestalt;
                string baseStem = Path.GetFileNameWithoutExtension(BaseRetailMapPath);
                int oldResCount = baseRg.TagResources.Count;
                int totalRes = rg.TagResources.Count;
                int wordCount = (totalRes + 31) >> 5;

                void ResetBitVectorFrom(TagBlockBitVector dstBv, TagBlockBitVector srcBv, Func<int, bool> keepOldBit)
                {
                    if (dstBv == null) return;
                    dstBv.BitFields = new List<TagBlockBitVector.BitField>();
                    for (int w = 0; w < wordCount; w++)
                        dstBv.BitFields.Add(new TagBlockBitVector.BitField());
                    if (srcBv?.BitFields != null)
                    {
                        for (int i = 0; i < oldResCount; i++)
                        {
                            int w = i >> 5, b = i & 31;
                            if (w < srcBv.BitFields.Count && (((int)srcBv.BitFields[w].Bits >> b) & 1) != 0 && keepOldBit(i))
                                dstBv.BitFields[w].Bits |= (TagBlockBitVector.BitField.BitVector)(1 << b);
                        }
                    }
                }

                void SetManifestBit(TagBlockBitVector dstBv, int bitIdx)
                {
                    if (dstBv?.BitFields == null) return;
                    int w = bitIdx >> 5, b = bitIdx & 31;
                    while (dstBv.BitFields.Count <= w) dstBv.BitFields.Add(new TagBlockBitVector.BitField());
                    dstBv.BitFields[w].Bits |= (TagBlockBitVector.BitField.BitVector)(1 << b);
                }

                // Build the set of all tag indices reachable from the ported MCC scenario so their
                // resources are NEVER dropped (even if reused from the base map under levels\...).
                var portedTagIndices = new HashSet<int>();
                foreach (var t in portedByKey.Values)
                    if (t != null) portedTagIndices.Add(t.Index);

                // Derive the base map's own level folder (e.g. "levels\dlc\sandbox\") dynamically
                string baseScnrDir = "";
                int baseDirSlash = baseOrigScnrName.LastIndexOf('\\');
                if (baseDirSlash > 0) baseScnrDir = baseOrigScnrName.Substring(0, baseDirSlash + 1);

                bool IsCoreMpBasePrefix(string n)
                {
                    return n.StartsWith("objects\\characters\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("objects\\weapons\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("objects\\equipment\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("objects\\multi\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("objects\\powerups\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("objects\\bitmaps\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("ui\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("fx\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("shaders\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("rasterizer\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("globals\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("camera\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("sound\\", StringComparison.OrdinalIgnoreCase) ||
                           n.StartsWith("levels\\shared\\", StringComparison.OrdinalIgnoreCase);
                }

                bool KeepBaseOldResource(int i)
                {
                    var tr = rg.TagResources[i];
                    if (tr?.ParentTag == null) return false;
                    string g = tr.ParentTag.Group.Tag.ToString();
                    // Exclude only the base map's own BSP, lightmap, and sounds (which are streamed).
                    // Keep all other base-map required resources intact: the base map packs core MP runtime
                    // resources (objects\multi, objects\equipment, fx\particles, ui\chud) into the same monolithic
                    // local page anyway, so clearing individual bits saves 0 bytes while risking NULL-resource crashes
                    // whenever a ported map reuses base-map shaders/gear/vehicles whose child tags weren't re-walked.
                    if (g == "sbsp" || g == "sLdT" || g == "snd!") return false;
                    return true;
                }

                bool KeepBaseOldSoundResource(int i)
                {
                    var tr = rg.TagResources[i];
                    if (tr?.ParentTag == null) return false;
                    if (tr.ParentTag.Group.Tag.ToString() != "snd!") return false;
                    string n = tr.ParentTag.Name ?? "";
                    if (portedTagIndices.Contains(tr.ParentTag.Index)) return true;
                    if (!string.IsNullOrEmpty(baseScnrDir) &&
                        (n.StartsWith(baseScnrDir, StringComparison.OrdinalIgnoreCase) ||
                         n.StartsWith("sound\\" + baseScnrDir, StringComparison.OrdinalIgnoreCase)))
                        return false;
                    return true;
                }

                void RebuildManifest(ResourceGestalt.ZoneManifest dstM, ResourceGestalt.ZoneManifest srcM, bool isBspManifest)
                {
                    if (dstM == null || srcM == null) return;
                    ResetBitVectorFrom(dstM.RequiredResourceBits, srcM.RequiredResourceBits, KeepBaseOldResource);
                    ResetBitVectorFrom(dstM.OptionalResourceBits, srcM.OptionalResourceBits, _ => false);
                    ResetBitVectorFrom(dstM.DeferredResourceBits, srcM.DeferredResourceBits, KeepBaseOldResource);
                    ResetBitVectorFrom(dstM.StreamedResourceBits, srcM.StreamedResourceBits, KeepBaseOldSoundResource);

                    // Ensure every reused base resource owned by a ported scenario tag is marked required
                    // in the global manifest, even if the base map had only placed it in a BSP/optional manifest.
                    if (!isBspManifest)
                    {
                        for (int i = 0; i < oldResCount; i++)
                        {
                            var tr = rg.TagResources[i];
                            if (tr == null || tr.ResourceTypeIndex < 0 || tr.ParentTag == null) continue;
                            if (!tr.Flags.HasFlag(ResourceData.ResourceDataFlags.HasPageableData)) continue;
                            if (!portedTagIndices.Contains(tr.ParentTag.Index)) continue;
                            string g = tr.ParentTag.Group.Tag.ToString();
                            if (g == "snd!")
                            {
                                SetManifestBit(dstM.StreamedResourceBits, i);
                                continue;
                            }
                            if (g == "sbsp" || g == "sLdT") continue;
                            SetManifestBit(dstM.RequiredResourceBits, i);
                        }
                    }

                    for (int i = oldResCount; i < totalRes; i++)
                    {
                        var tr = rg.TagResources[i];
                        if (tr == null || tr.ResourceTypeIndex < 0 || tr.ParentTag == null) continue;
                        if (!tr.Flags.HasFlag(ResourceData.ResourceDataFlags.HasPageableData)) continue;
                        string g = tr.ParentTag.Group.Tag.ToString();
                        if (g == "snd!")
                        {
                            if (!isBspManifest)
                                SetManifestBit(dstM.StreamedResourceBits, i);
                            continue;
                        }
                        if (isBspManifest)
                        {
                            if (g == "sbsp" || g == "sLdT")
                                SetManifestBit(dstM.RequiredResourceBits, i);
                        }
                        else
                        {
                            if (g != "sbsp" && g != "sLdT")
                                SetManifestBit(dstM.RequiredResourceBits, i);
                        }
                    }
                }

                if (rg.GlobalZoneManifests?.Count > 0 && baseRg.GlobalZoneManifests?.Count > 0)
                    RebuildManifest(rg.GlobalZoneManifests[0], baseRg.GlobalZoneManifests[0], isBspManifest: false);
                if (rg.DefaultBspZoneManifests?.Count > 0 && baseRg.DefaultBspZoneManifests?.Count > 0)
                    RebuildManifest(rg.DefaultBspZoneManifests[0], baseRg.DefaultBspZoneManifests[0], isBspManifest: true);
                if (rg.StaticBspZoneManifests?.Count > 0 && baseRg.StaticBspZoneManifests?.Count > 0)
                    RebuildManifest(rg.StaticBspZoneManifests[0], baseRg.StaticBspZoneManifests[0], isBspManifest: true);
                if (rg.DynamicBspZoneManifests?.Count > 0 && baseRg.DynamicBspZoneManifests?.Count > 0)
                    RebuildManifest(rg.DynamicBspZoneManifests[0], baseRg.DynamicBspZoneManifests[0], isBspManifest: true);
                if (rg.DvdAlwaysStreamingZoneManifests?.Count > 0 && baseRg.DvdAlwaysStreamingZoneManifests?.Count > 0)
                {
                    var dstDvd = rg.DvdAlwaysStreamingZoneManifests[0];
                    var srcDvd = baseRg.DvdAlwaysStreamingZoneManifests[0];
                    ResetBitVectorFrom(dstDvd.RequiredResourceBits, srcDvd.RequiredResourceBits, KeepBaseOldResource);
                    ResetBitVectorFrom(dstDvd.StreamedResourceBits, srcDvd.StreamedResourceBits, KeepBaseOldSoundResource);
                    for (int i = oldResCount; i < totalRes; i++)
                    {
                        var tr = rg.TagResources[i];
                        if (tr == null || tr.ResourceTypeIndex < 0 || tr.ParentTag == null) continue;
                        if (!tr.Flags.HasFlag(ResourceData.ResourceDataFlags.HasPageableData)) continue;
                        if (tr.ParentTag.Group.Tag.ToString() == "snd!")
                            SetManifestBit(dstDvd.StreamedResourceBits, i);
                    }
                }

                // Only prune dead base-map level OptionalPages (e.g. levels\multi\chill\*) when the ported map
                // does NOT reuse any tags from that base-map level directory (so Lockout reusing chill shaders keeps them).
                bool reusesBaseScnrDir = !string.IsNullOrEmpty(baseScnrDir) &&
                    portedByKey.Keys.Any(k => k.StartsWith(baseScnrDir, StringComparison.OrdinalIgnoreCase));
                int prunedBaseOptPages = 0;
                if (!reusesBaseScnrDir && !string.IsNullOrEmpty(baseScnrDir))
                {
                    for (int i = 0; i < oldResCount; i++)
                    {
                        var tr = rg.TagResources[i];
                        if (tr?.ParentTag == null || tr.SegmentIndex < 0 || tr.SegmentIndex >= rl.Sections.Count) continue;
                        if (portedTagIndices.Contains(tr.ParentTag.Index)) continue;
                        string n = tr.ParentTag.Name ?? "";
                        if (!n.StartsWith(baseScnrDir, StringComparison.OrdinalIgnoreCase)) continue;
                        if (IsCoreMpBasePrefix(n)) continue;
                        var sec = rl.Sections[tr.SegmentIndex];
                        if (sec.OptionalPageIndex >= 0 && sec.OptionalPageIndex < rl.Pages.Count &&
                            rl.Pages[sec.OptionalPageIndex].SharedCacheIndex == -1)
                        {
                            sec.OptionalPageIndex = -1;
                            sec.OptionalSegmentOffset = -1;
                            sec.OptionalSizeIndex = -1;
                            tr.Flags &= ~ResourceData.ResourceDataFlags.HasOptionalData;
                            prunedBaseOptPages++;
                        }
                    }
                }
                if (prunedBaseOptPages > 0)
                    Console.WriteLine($"  Pruned {prunedBaseOptPages} unused base-level local OptionalPages to free LRU texture pool.");

                // Populate rg.PredictionTable for all newly ported BSP clusters, models, and objects so Halo 3's
                // main_render demand collector requests and loads their high-res OptionalPages (mip 0) at full native res!
                if (rg.PredictionTable != null)
                {
                    var ptTable = rg.PredictionTable;
                    if (ptTable.PredictionQuanta == null) ptTable.PredictionQuanta = new List<ResourceGestalt.ResourcePredictionTable.PredictionQuantum>();
                    if (ptTable.PredictionAtoms == null) ptTable.PredictionAtoms = new List<ResourceGestalt.ResourcePredictionTable.PredictionAtom>();
                    if (ptTable.PredictionMoleculeAtoms == null) ptTable.PredictionMoleculeAtoms = new List<ResourceGestalt.ResourcePredictionTable.PredictionMoleculeAtom>();
                    if (ptTable.PredictionMolecules == null) ptTable.PredictionMolecules = new List<ResourceGestalt.ResourcePredictionTable.PredictionMolecule>();
                    if (ptTable.PredictionMoleculeKeys == null) ptTable.PredictionMoleculeKeys = new List<ResourceGestalt.ResourcePredictionTable.PredictionMoleculeKey>();

                    var defByTagIndex = new Dictionary<int, object>();
                    foreach (var item in pendingTagWrites)
                        if (item.Tag != null && item.Definition != null)
                            defByTagIndex[item.Tag.Index] = item.Definition;

                    T GetTagDef<T>(CachedTag tag) where T : class
                    {
                        if (tag == null) return null;
                        if (defByTagIndex.TryGetValue(tag.Index, out var obj))
                            return obj as T;
                        try
                        {
                            var loaded = dest.Deserialize<T>(destStream, (CachedTagGen3)tag);
                            defByTagIndex[tag.Index] = loaded;
                            return loaded;
                        }
                        catch { return null; }
                    }

                    var bitmOptRes = new Dictionary<int, List<int>>();
                    for (int i = 0; i < rg.TagResources.Count; i++)
                    {
                        var tr = rg.TagResources[i];
                        if (tr?.ParentTag == null || tr.ParentTag.Group.Tag.ToString() != "bitm") continue;
                        if (tr.SegmentIndex < 0 || tr.SegmentIndex >= rl.Sections.Count) continue;
                        var sec = rl.Sections[tr.SegmentIndex];
                        if (sec.OptionalPageIndex < 0 || !tr.Flags.HasFlag(ResourceData.ResourceDataFlags.HasOptionalData)) continue;
                        if (!bitmOptRes.TryGetValue(tr.ParentTag.Index, out var list))
                            bitmOptRes[tr.ParentTag.Index] = list = new List<int>();
                        list.Add(i);
                    }

                    var rmBitmCache = new Dictionary<int, HashSet<int>>();
                    HashSet<int> GetShaderBitms(CachedTag rmTag)
                    {
                        if (rmTag == null) return null;
                        if (rmBitmCache.TryGetValue(rmTag.Index, out var cached)) return cached;
                        var set = new HashSet<int>();
                        rmBitmCache[rmTag.Index] = set;
                        var rm = GetTagDef<RenderMethod>(rmTag);
                        if (rm?.ShaderProperties != null)
                        {
                            foreach (var sp in rm.ShaderProperties)
                            {
                                if (sp?.TextureConstants == null) continue;
                                foreach (var tc in sp.TextureConstants)
                                    if (tc?.Bitmap != null && tc.Bitmap.Group.Tag.ToString() == "bitm")
                                        set.Add(tc.Bitmap.Index);
                            }
                        }
                        return set;
                    }

                    List<int> BitmsToOptRes(IEnumerable<int> bitmIndices)
                    {
                        var res = new HashSet<int>();
                        foreach (int bi in bitmIndices)
                            if (bitmOptRes.TryGetValue(bi, out var list))
                                foreach (int r in list) res.Add(r);
                        return res.OrderBy(x => x).ToList();
                    }

                    var atomDedup = new Dictionary<string, int>();
                    int AddPredAtom(List<int> sortedRes)
                    {
                        if (sortedRes == null || sortedRes.Count == 0) return -1;
                        string keyStr = string.Join(",", sortedRes);
                        if (atomDedup.TryGetValue(keyStr, out int existing)) return existing;
                        if (ptTable.PredictionQuanta.Count + sortedRes.Count > 31000) return -1;
                        int firstQ = ptTable.PredictionQuanta.Count;
                        foreach (int rIdx in sortedRes)
                        {
                            var tr = rg.TagResources[rIdx];
                            ushort optSalt = (ushort)((~tr.ResourceSalt) | 0x8000);
                            ushort optIdx = (ushort)(rIdx << 1);
                            ptTable.PredictionQuanta.Add(new ResourceGestalt.ResourcePredictionTable.PredictionQuantum
                            {
                                InternalResourceHandle = new DatumHandle(((uint)optSalt << 16) | optIdx)
                            });
                        }
                        int atomIdx = ptTable.PredictionAtoms.Count;
                        ptTable.PredictionAtoms.Add(new ResourceGestalt.ResourcePredictionTable.PredictionAtom
                        {
                            IndexSalt = (ushort)((atomIdx + 1) & 0x7FFF),
                            PredictionQuantumCount = (short)sortedRes.Count,
                            FirstPredictionQuantumIndex = firstQ
                        });
                        atomDedup[keyStr] = atomIdx;
                        return atomIdx;
                    }

                    // Remove stale base-map scenario cluster molecules (destScnrTag.ID, bspIdx, clusterIdx) from
                    // PredictionTable! The ported map reuses destScnrTag.ID, so leaving chill.map's old 35 (scnr.ID, 0, ci)
                    // molecules caused Halo 3 to predict 40-60 unused chill.map textures into the LRUV cache on every cluster!
                    int destScnrKeyA = unchecked((int)destScnrTag.ID);
                    int removedStaleScnrMols = 0;
                    if (ptTable.PredictionMoleculeKeys.Count == ptTable.PredictionMolecules.Count)
                    {
                        for (int ki = ptTable.PredictionMoleculeKeys.Count - 1; ki >= 0; ki--)
                        {
                            if (ptTable.PredictionMoleculeKeys[ki].IndexA == destScnrKeyA)
                            {
                                ptTable.PredictionMoleculeKeys.RemoveAt(ki);
                                ptTable.PredictionMolecules.RemoveAt(ki);
                                removedStaleScnrMols++;
                            }
                        }
                    }
                    if (removedStaleScnrMols > 0)
                        Console.WriteLine($"  Removed {removedStaleScnrMols} stale base-map scnr PredictionMolecules to free LRUV texture cache.");

                    var existingPredKeys = new HashSet<(int, int, int)>();
                    foreach (var k in ptTable.PredictionMoleculeKeys)
                        existingPredKeys.Add((k.IndexA, k.IndexB, k.IndexC));

                    int addedPredMols = 0;
                    void AddPredMolecule(CachedTag ownerTag, int valB, int valC, List<int> atomIndices)
                    {
                        if (ownerTag == null || atomIndices == null || atomIndices.Count == 0) return;
                        if (ptTable.PredictionMoleculeKeys.Count >= 7800) return;
                        if (ptTable.PredictionMoleculeAtoms.Count + atomIndices.Count > 31000) return;
                        int keyA = unchecked((int)((CachedTagGen3)ownerTag).ID);
                        if (!existingPredKeys.Add((keyA, valB, valC))) return;

                        int firstMolAtom = ptTable.PredictionMoleculeAtoms.Count;
                        foreach (int aIdx in atomIndices)
                        {
                            var atom = ptTable.PredictionAtoms[aIdx];
                            ptTable.PredictionMoleculeAtoms.Add(new ResourceGestalt.ResourcePredictionTable.PredictionMoleculeAtom
                            {
                                PredictionAtomHandle = new DatumHandle(((uint)atom.IndexSalt << 16) | (ushort)aIdx)
                            });
                        }
                        ptTable.PredictionMolecules.Add(new ResourceGestalt.ResourcePredictionTable.PredictionMolecule
                        {
                            PredictionAtomCount = (short)atomIndices.Count,
                            FirstPredictionAtomIndex = (short)firstMolAtom,
                            PredictionQuantumCount = 0,
                            FirstPredictionQuantumIndex = -1
                        });
                        ptTable.PredictionMoleculeKeys.Add(new ResourceGestalt.ResourcePredictionTable.PredictionMoleculeKey
                        {
                            IndexA = keyA,
                            IndexB = valB,
                            IndexC = valC
                        });
                        addedPredMols++;
                    }

                    // Collect skybox and BSP decorator set / cubemap bitmaps so every BSP cluster predicts them.
                    // (Do NOT dump the entire DecalPalette here: DecalSystem tags already have their own per-cluster
                    // (decs.ID, 17, 0) molecules predicted by main_render_predict_scenario_tags — putting all decals in
                    // globalBspAtom inflated every single cluster's LRUV OptionalPage demand by +50 MB!)
                    var globalBspBitms = new HashSet<int>();
                    if (mccScnr.SkyReferences != null)
                    {
                        foreach (var sr in mccScnr.SkyReferences)
                        {
                            var skyObj = GetTagDef<GameObject>(sr?.SkyObject);
                            var hlmt = GetTagDef<Model>(skyObj?.Model);
                            var mode = GetTagDef<RenderModel>(hlmt?.RenderModel);
                            if (mode?.Materials != null)
                                foreach (var mat in mode.Materials)
                                    if (mat?.RenderMethod != null)
                                        foreach (int b in GetShaderBitms(mat.RenderMethod)) globalBspBitms.Add(b);
                        }
                    }
                    if (mccScnr.StructureBsps != null)
                    {
                        foreach (var bspRef in mccScnr.StructureBsps)
                        {
                            if (bspRef?.StructureBsp == null) continue;
                            var sbspDec = GetTagDef<ScenarioStructureBsp>(bspRef.StructureBsp);
                            if (sbspDec?.Decorators != null)
                            {
                                foreach (var dRef in sbspDec.Decorators)
                                {
                                    var dctr = GetTagDef<DecoratorSet>(dRef?.Instance);
                                    if (dctr?.Texture != null && dctr.Texture.Group.Tag.ToString() == "bitm")
                                        globalBspBitms.Add(dctr.Texture.Index);
                                }
                            }
                            if (bspRef.Cubemap != null && bspRef.Cubemap.Group.Tag.ToString() == "bitm")
                                globalBspBitms.Add(bspRef.Cubemap.Index);
                        }
                    }
                    int globalBspAtom = AddPredAtom(BitmsToOptRes(globalBspBitms));

                    // Precompute per-DecalPalette prediction atoms so each BSP cluster predicts ONLY the decals
                    // actually placed inside that cluster (via sbsp.Clusters[ci].RuntimeDecalStartIndex / Count).
                    // Note: main_render.cpp skips main_render_predict_scenario_tags once a BSP cluster molecule exists,
                    // so per-cluster decal atoms MUST be included inside (sbsp.ID, ci, 0) for decals to stream Mip 0!
                    var decalPalAtoms = new int[mccScnr.DecalPalette?.Count ?? 0];
                    for (int dpi = 0; dpi < decalPalAtoms.Length; dpi++)
                    {
                        decalPalAtoms[dpi] = -1;
                        var dTag = mccScnr.DecalPalette[dpi]?.Instance;
                        if (dTag == null) continue;
                        var ds = GetTagDef<DecalSystem>(dTag);
                        if (ds?.Decal == null) continue;
                        var dBitms = new HashSet<int>();
                        foreach (var d in ds.Decal)
                            if (d?.RenderMethod?.ShaderProperties != null)
                                foreach (var sp in d.RenderMethod.ShaderProperties)
                                    if (sp?.TextureConstants != null)
                                        foreach (var tc in sp.TextureConstants)
                                            if (tc?.Bitmap != null && tc.Bitmap.Group.Tag.ToString() == "bitm")
                                                dBitms.Add(tc.Bitmap.Index);
                        decalPalAtoms[dpi] = AddPredAtom(BitmsToOptRes(dBitms));
                    }

                    // 1. BSP per-cluster molecules: (sbsp.ID, clusterIdx, 0)
                    if (mccScnr.StructureBsps != null)
                    {
                        foreach (var bspRef in mccScnr.StructureBsps)
                        {
                            if (bspRef?.StructureBsp == null) continue;
                            var sbsp = GetTagDef<ScenarioStructureBsp>(bspRef.StructureBsp);
                            if (sbsp == null) continue;
                            var matAtoms = new int[sbsp.Materials?.Count ?? 0];
                            for (int mi = 0; mi < matAtoms.Length; mi++)
                            {
                                var bset = GetShaderBitms(sbsp.Materials[mi]?.RenderMethod);
                                matAtoms[mi] = bset != null ? AddPredAtom(BitmsToOptRes(bset)) : -1;
                            }
                            var allBspMatAtoms = matAtoms.Where(a => a >= 0).Distinct().ToList();
                            if (globalBspAtom >= 0) allBspMatAtoms.Add(globalBspAtom);

                            int clusterCount = sbsp.Clusters?.Count ?? 0;
                            for (int ci = 0; ci < clusterCount; ci++)
                            {
                                // Predict exact per-cluster materials (mesh parts + InstanceBuckets parts) AND per-cluster
                                // placed decals (RuntimeDecalStartIndex .. + RuntimeDecalCount), matching Halo 3's
                                // predict_structure_cluster_resources without flooding the LRUV cache with whole-map bloat!
                                var cSet = new HashSet<int>();
                                if (globalBspAtom >= 0) cSet.Add(globalBspAtom);
                                var cl = sbsp.Clusters[ci];
                                if (cl.MeshIndex >= 0 && sbsp.Geometry?.Meshes != null && cl.MeshIndex < sbsp.Geometry.Meshes.Count)
                                {
                                    var mesh = sbsp.Geometry.Meshes[cl.MeshIndex];
                                    if (mesh?.Parts != null)
                                        foreach (var part in mesh.Parts)
                                            if (part.MaterialIndex >= 0 && part.MaterialIndex < matAtoms.Length && matAtoms[part.MaterialIndex] >= 0)
                                                cSet.Add(matAtoms[part.MaterialIndex]);
                                    if (mesh?.InstanceBuckets != null)
                                    {
                                        foreach (var bucket in mesh.InstanceBuckets)
                                        {
                                            if (bucket.MeshIndex < 0 || bucket.MeshIndex >= sbsp.Geometry.Meshes.Count) continue;
                                            var bMesh = sbsp.Geometry.Meshes[bucket.MeshIndex];
                                            if (bMesh?.Parts != null)
                                                foreach (var part in bMesh.Parts)
                                                    if (part.MaterialIndex >= 0 && part.MaterialIndex < matAtoms.Length && matAtoms[part.MaterialIndex] >= 0)
                                                        cSet.Add(matAtoms[part.MaterialIndex]);
                                        }
                                    }
                                }
                                if (cl.RuntimeDecalStartIndex >= 0 && cl.RuntimeDecalCount > 0 && sbsp.RuntimeDecals != null)
                                {
                                    int endDec = Math.Min(cl.RuntimeDecalStartIndex + cl.RuntimeDecalCount, sbsp.RuntimeDecals.Count);
                                    for (int di = cl.RuntimeDecalStartIndex; di < endDec; di++)
                                    {
                                        int palIdx = sbsp.RuntimeDecals[di].PaletteIndex;
                                        if (palIdx >= 0 && palIdx < decalPalAtoms.Length && decalPalAtoms[palIdx] >= 0)
                                            cSet.Add(decalPalAtoms[palIdx]);
                                    }
                                }
                                List<int> clusterAtoms = cSet.Take(160).ToList();
                                AddPredMolecule(bspRef.StructureBsp, ci, 0, clusterAtoms);
                            }
                        }
                    }

                    // 2. Newly ported RenderModels (mode) and GameObjects (scen, bloc, vehi, weap, eqip, bipd, etc.)
                    foreach (var item in pendingTagWrites)
                    {
                        if (item.Tag == null || item.Definition == null) continue;
                        if (item.Definition is RenderModel mode && mode.Materials != null)
                        {
                            var bset = new HashSet<int>();
                            foreach (var m in mode.Materials)
                                if (m?.RenderMethod != null)
                                    foreach (int b in GetShaderBitms(m.RenderMethod)) bset.Add(b);
                            int a = AddPredAtom(BitmsToOptRes(bset));
                            if (a >= 0) AddPredMolecule(item.Tag, 0, 0, new List<int> { a });
                        }
                        else if (item.Definition is GameObject gobj && gobj.Model != null)
                        {
                            var bset = new HashSet<int>();
                            var hlmt = GetTagDef<Model>(gobj.Model);
                            var gmode = GetTagDef<RenderModel>(hlmt?.RenderModel);
                            if (gmode?.Materials != null)
                                foreach (var m in gmode.Materials)
                                    if (m?.RenderMethod != null)
                                        foreach (int b in GetShaderBitms(m.RenderMethod)) bset.Add(b);
                            // Include FirstPerson weapon models so FP weapons (Automag, Silenced SMG, etc.) stream Mip 0!
                            if (gobj is Weapon weap && weap.FirstPerson != null)
                            {
                                foreach (var fp in weap.FirstPerson)
                                {
                                    if (fp?.FirstPersonModel == null) continue;
                                    var fpMode = GetTagDef<RenderModel>(fp.FirstPersonModel);
                                    if (fpMode?.Materials != null)
                                    {
                                        var fpSet = new HashSet<int>();
                                        foreach (var m in fpMode.Materials)
                                            if (m?.RenderMethod != null)
                                                foreach (int b in GetShaderBitms(m.RenderMethod))
                                                {
                                                    fpSet.Add(b);
                                                    bset.Add(b);
                                                }
                                        int fpA = AddPredAtom(BitmsToOptRes(fpSet));
                                        if (fpA >= 0) AddPredMolecule(fp.FirstPersonModel, 0, 0, new List<int> { fpA });
                                    }
                                }
                            }
                            int a = AddPredAtom(BitmsToOptRes(bset));
                            if (a >= 0)
                            {
                                var aList = new List<int> { a };
                                AddPredMolecule(item.Tag, 17, 0, aList);
                                AddPredMolecule(item.Tag, 16, 0, aList);
                                AddPredMolecule(item.Tag, 0, 0, aList);
                            }
                        }
                        else if (item.Definition is DecalSystem decs && decs.Decal != null)
                        {
                            var bset = new HashSet<int>();
                            foreach (var d in decs.Decal)
                                if (d?.RenderMethod?.ShaderProperties != null)
                                    foreach (var sp in d.RenderMethod.ShaderProperties)
                                        if (sp?.TextureConstants != null)
                                            foreach (var tc in sp.TextureConstants)
                                                if (tc?.Bitmap != null && tc.Bitmap.Group.Tag.ToString() == "bitm")
                                                    bset.Add(tc.Bitmap.Index);
                            int a = AddPredAtom(BitmsToOptRes(bset));
                            if (a >= 0) AddPredMolecule(item.Tag, 17, 0, new List<int> { a });
                        }
                    }
                    Console.WriteLine($"  Updated PredictionTable: +{addedPredMols} molecules (Keys={ptTable.PredictionMoleculeKeys.Count}, Atoms={ptTable.PredictionAtoms.Count}, Quanta={ptTable.PredictionQuanta.Count}).");
                }

                void ClearManifestList(List<ResourceGestalt.ZoneManifest> list)
                {
                    if (list == null) return;
                    foreach (var m in list)
                    {
                        if (m == null) continue;
                        ResetBitVectorFrom(m.RequiredResourceBits, null, _ => false);
                        ResetBitVectorFrom(m.OptionalResourceBits, null, _ => false);
                        ResetBitVectorFrom(m.DeferredResourceBits, null, _ => false);
                        ResetBitVectorFrom(m.StreamedResourceBits, null, _ => false);
                    }
                }
                ClearManifestList(rg.ExpectedZoneManifests);
                ClearManifestList(rg.FullyPopulatedZoneManifests);

                // Ensure every tag reachable from the ported scenario (including reused base-map tags) is active
                // in GlobalZoneManifests[0].ActiveResourceOwners so object_new() never rejects any placed object/sky.
                int tagWordCount = (dest.TagCache.Count + 31) >> 5;
                if (rg.GlobalZoneManifests?.Count > 0 && rg.GlobalZoneManifests[0] != null)
                {
                    var gm = rg.GlobalZoneManifests[0];
                    foreach (int tIdx in portedTagIndices)
                    {
                        SetManifestBit(gm.ActiveResourceOwners, tIdx);
                        SetManifestBit(gm.TopLevelResourceOwners, tIdx);
                    }
                }

                // Pad every ZoneManifest's resource bitvectors to wordCount and tag-owner bitvectors to tagWordCount
                // so Halo 3's cache_file_tag_resource_bit_vector_or() never reads past the end of any TagBlock.
                void PadBitVector(TagBlockBitVector bv, int minWords)
                {
                    if (bv == null) return;
                    if (bv.BitFields == null) bv.BitFields = new List<TagBlockBitVector.BitField>();
                    while (bv.BitFields.Count < minWords)
                        bv.BitFields.Add(new TagBlockBitVector.BitField());
                }
                var allManifestLists = new List<ResourceGestalt.ZoneManifest>[]
                {
                    rg.DesignerZoneManifests, rg.GlobalZoneManifests, rg.HsZoneManifests,
                    rg.UnattachedDesignerZoneManifests, rg.DvdForbiddenZoneManifests, rg.DvdAlwaysStreamingZoneManifests,
                    rg.DefaultBspZoneManifests, rg.StaticBspZoneManifests, rg.DynamicBspZoneManifests,
                    rg.CinematicZoneManifests, rg.ZonesOnlyZoneSetManifests, rg.ExpectedZoneManifests,
                    rg.FullyPopulatedZoneManifests
                };
                foreach (var list in allManifestLists)
                {
                    if (list == null) continue;
                    foreach (var m in list)
                    {
                        if (m == null) continue;
                        if (m.RequiredResourceBits?.BitFields?.Count > 0) PadBitVector(m.RequiredResourceBits, wordCount);
                        if (m.OptionalResourceBits?.BitFields?.Count > 0) PadBitVector(m.OptionalResourceBits, wordCount);
                        if (m.DeferredResourceBits?.BitFields?.Count > 0) PadBitVector(m.DeferredResourceBits, wordCount);
                        if (m.StreamedResourceBits?.BitFields?.Count > 0) PadBitVector(m.StreamedResourceBits, wordCount);
                        if (m.ActiveResourceOwners?.BitFields?.Count > 0) PadBitVector(m.ActiveResourceOwners, tagWordCount);
                        if (m.TopLevelResourceOwners?.BitFields?.Count > 0) PadBitVector(m.TopLevelResourceOwners, tagWordCount);
                    }
                }

                // Sign all newly written local ResourcePages with Halo 3's authentic salted SHA-1 (loaded dynamically from user's default.xex)
                byte[] hashSalt = LoadHalo3HashSaltFromXex(DefaultXexPath);
                var secTable = dest.BaseMapFile.Header.GetSectionTable();
                var verifyPage = rl.Pages.FirstOrDefault(p => p.SharedCacheIndex == -1 && p.CodecIndex == ResourcePage.CompressionCodec.None && p.XboxFlags.HasFlag(ResourcePage.XboxPageFlags.AllChecksumsValid) && p.CompressedBlockSize > 0);
                if (verifyPage != null)
                {
                    uint vOff = secTable.GetOffset(CacheFileSectionType.ResourceSection, verifyPage.BlockIndex);
                    byte[] vBuf = new byte[verifyPage.CompressedBlockSize];
                    destStream.Position = vOff;
                    destStream.ReadExactly(vBuf, 0, vBuf.Length);
                    int vChunk = Math.Min(vBuf.Length, 0x400);
                    if (!ComputeSaltedSha1(hashSalt, vBuf, 0, vChunk).SequenceEqual(verifyPage.Checksum.FirstChunkHash))
                        throw new InvalidOperationException("Halo 3 default.xex hash salt self-verification failed!");
                }

                int signedPages = 0;
                for (int i = 0; i < rl.Pages.Count; i++)
                {
                    var p = rl.Pages[i];
                    if (p.SharedCacheIndex != -1 || p.BlockIndex == uint.MaxValue || p.CompressedBlockSize == 0)
                        continue;
                    if (p.XboxFlags.HasFlag(ResourcePage.XboxPageFlags.AllChecksumsValid))
                        continue;

                    uint pOff = secTable.GetOffset(CacheFileSectionType.ResourceSection, p.BlockIndex);
                    byte[] pBuf = new byte[p.CompressedBlockSize];
                    destStream.Position = pOff;
                    destStream.ReadExactly(pBuf, 0, pBuf.Length);
                    int pChunk = Math.Min(pBuf.Length, 0x400);

                    p.Checksum.EntireBufferHash = ComputeSaltedSha1(hashSalt, pBuf, 0, pBuf.Length);
                    p.Checksum.FirstChunkHash = ComputeSaltedSha1(hashSalt, pBuf, 0, pChunk);
                    p.Checksum.LastChunkHash = ComputeSaltedSha1(hashSalt, pBuf, pBuf.Length - pChunk, pChunk);
                    p.XboxFlags |= ResourcePage.XboxPageFlags.AllChecksumsValid;
                    signedPages++;
                }
                Console.WriteLine($"  Signed {signedPages} local resource pages with Halo 3 salted SHA-1 + AllChecksumsValid.");

                // Ensure Halo 3's optional resource cache (Mip 0 streaming) is ALWAYS enabled on map load
                // (cache_file_tag_resource_runtime.cpp checks manager->m_buffer.m_size >= gestalt->optional_resource_size).
                rg.MinimumCompletePageableDataSize = 1;

                bindingField?.SetValue(dest, true);
                try
                {
                    if (savedPlayTag != null)
                        dest.Serialize(destStream, savedPlayTag, rl);
                    if (savedZoneTag != null)
                        dest.Serialize(destStream, savedZoneTag, rg);
                }
                finally
                {
                    bindingField?.SetValue(dest, false);
                }
            }

            // Update CacheFileHeaderHalo3 metadata
            var destHeader = (CacheFileHeaderHalo3)dest.BaseMapFile.Header;
            destHeader.Name = mapStem;
            destHeader.TagPath = destScnrTag.Name;
            destHeader.ScenarioType = (ScenarioType)(short)mccScnr.MapType;

            Console.WriteLine("[5/7] Flushing tag tables, string table, and final map header checksum...");
            destStream.Dispose();
            dest.SaveTagNames();

            // Close streams cleanly
            mccStream.Dispose();
            foreach (var st in donorStreams.Values) st.Dispose();

            // =============================================================================
            // 6. GENERATE BIG-ENDIAN XBOX 360 .MAPINFO BLF (Halo 3 Reloaded MODDING.md)
            // =============================================================================
            Console.WriteLine("\n[6/7] Generating Xbox 360 big-endian .mapinfo BLF...");
            string mccMapDirForInfo = Path.GetDirectoryName(MccMapPath) ?? "";
            string[] mccMapInfoCandidates = new[]
            {
                Path.ChangeExtension(MccMapPath, ".mapinfo"),
                Path.Combine(mccMapDirForInfo, "info", mapStem + ".mapinfo")
            };
            string mccMapInfoPath = mccMapInfoCandidates.FirstOrDefault(File.Exists) ?? mccMapInfoCandidates[0];
            string displayName = char.ToUpperInvariant(mapStem[0]) + mapStem.Substring(1);
            string displayDesc = $"Converted from Halo: MCC ({mapStem}).";
            BlfScenario.GameEngineTeams teams = new BlfScenario.GameEngineTeams
            {
                NoGametypeTeamCount = 0,
                CtfTeamCount = 2,
                SlayerTeamCount = 8,
                OddballTeamCount = 8,
                KingTeamCount = 8,
                SandboxTeamCount = 8,
                VipTeamCount = 8,
                JuggernautTeamCount = 8,
                TerritoriesTeamCount = 4,
                AssaultTeamCount = 2,
                InfectionTeamCount = 8
            };

            if (File.Exists(mccMapInfoPath))
            {
                var mccBlf = new Blf(CacheVersion.Halo3Retail, CachePlatform.MCC);
                using (var fs = File.OpenRead(mccMapInfoPath))
                using (var er = new EndianReader(fs, EndianFormat.LittleEndian))
                {
                    if (mccBlf.Read(er) && mccBlf.Scenario != null)
                    {
                        if (mccBlf.Scenario.Names != null && mccBlf.Scenario.Names.Length > 0 && !string.IsNullOrWhiteSpace(mccBlf.Scenario.Names[0]?.Name))
                        {
                            displayName = mccBlf.Scenario.Names[0].Name.Trim();
                            // Ensure uppercase first letter so Halo 3's case-sensitive UI map list sorts alphabetically
                            if (displayName.Length > 0 && char.IsLower(displayName[0]))
                                displayName = char.ToUpperInvariant(displayName[0]) + displayName.Substring(1);
                        }
                        if (mccBlf.Scenario.Descriptions != null && mccBlf.Scenario.Descriptions.Length > 0 && !string.IsNullOrWhiteSpace(mccBlf.Scenario.Descriptions[0]?.Name))
                            displayDesc = mccBlf.Scenario.Descriptions[0].Name;
                        if (mccBlf.Scenario.GameEngineTeamCounts != null)
                            teams = mccBlf.Scenario.GameEngineTeamCounts;
                    }
                }
            }

            // Start from a known-valid retail Xbox 360 .mapinfo BLF (exact 20,113-byte framing) and patch the levl chunk cleanly!
            string retailTemplateMapInfo = Path.Combine(DiscMapsDir, "info", "riverworld.mapinfo");
            if (!File.Exists(retailTemplateMapInfo))
            {
                string infoDir = Path.Combine(DiscMapsDir, "info");
                if (Directory.Exists(infoDir))
                    retailTemplateMapInfo = Directory.GetFiles(infoDir, "*.mapinfo").FirstOrDefault() ?? retailTemplateMapInfo;
            }
            var outBlf = new Blf(CacheVersion.Halo3Retail, CachePlatform.Original);
            using (var fs = File.OpenRead(retailTemplateMapInfo))
            using (var er = new EndianReader(fs, EndianFormat.BigEndian))
            {
                if (!outBlf.Read(er) || outBlf.Scenario == null)
                    throw new InvalidOperationException($"Failed to read template retail mapinfo: {retailTemplateMapInfo}");
            }

            outBlf.Scenario.MapId = finalMapId;
            outBlf.Scenario.MapFlags = BlfScenario.BlfScenarioFlags.Visible
                                     | BlfScenario.BlfScenarioFlags.GeneratesFilm
                                     | (mccScnr.MapType == ScenarioMapType.SinglePlayer
                                         ? BlfScenario.BlfScenarioFlags.IsCampaign
                                         : BlfScenario.BlfScenarioFlags.IsMultiplayer);
            outBlf.Scenario.ScenarioPath = mapStem;      // plain stem (MODDING.md)
            outBlf.Scenario.ImageFileBase = mapStem;     // plain stem (MODDING.md)
            outBlf.Scenario.SortOrder = 0;
            outBlf.Scenario.GameEngineTeamCounts = teams;
            for (int i = 0; i < outBlf.Scenario.Names.Length; i++)
                outBlf.Scenario.Names[i].Name = displayName;
            for (int i = 0; i < outBlf.Scenario.Descriptions.Length; i++)
                outBlf.Scenario.Descriptions[i].Name = displayDesc;

            using (var fs = File.Create(outMapInfoPath))
            using (var ew = new EndianWriter(fs, EndianFormat.BigEndian))
            {
                outBlf.Write(ew);
            }
            Console.WriteLine($"  Wrote {outMapInfoPath} ({new FileInfo(outMapInfoPath).Length} bytes, MapId={finalMapId}, Name=\"{displayName}\")");

            // =============================================================================
            // 7. COPY PREVIEW IMAGE PNG/JPG (IF PRESENT IN H3EK)
            // =============================================================================
            Console.WriteLine("[7/7] Checking for preview image...");
            string mccImgRoot = Path.GetDirectoryName(MccMapPath) ?? "";
            string[] candidateImages = new[]
            {
                Path.Combine(mccImgRoot, "assets", "assets", "maps", "small", mapStem + ".png"),
                Path.Combine(mccImgRoot, "assets", "assets", "maps", "large", mapStem + ".png"),
                Path.Combine(mccImgRoot, "images", mapStem + ".png"),
                Path.ChangeExtension(MccMapPath, ".png"),
                Path.Combine(mccImgRoot, "assets", "assets", "maps", "small", mapStem + ".jpg"),
                Path.Combine(mccImgRoot, "assets", "assets", "maps", "large", mapStem + ".jpg"),
                Path.Combine(mccImgRoot, "images", mapStem + ".jpg"),
                Path.ChangeExtension(MccMapPath, ".jpg"),
                Path.ChangeExtension(MccMapPath, ".jpeg")
            };
            string foundImg = candidateImages.FirstOrDefault(File.Exists);
            if (foundImg != null)
            {
                string destImgExt = Path.GetExtension(foundImg).ToLowerInvariant();
                string finalOutImgPath = Path.Combine(OutputDir, "images", mapStem + destImgExt);
                File.Copy(foundImg, finalOutImgPath, overwrite: true);
                Console.WriteLine($"  Copied preview image: {foundImg} -> {finalOutImgPath}");
            }
            else
            {
                Console.WriteLine("  No preview PNG/JPG found alongside source map (optional).");
            }

            // Final sanity verification: reopen the output .map with TagTool to verify structure
            var verify = (GameCacheGen3)GameCache.Open(new FileInfo(outMapPath));
            var vh = (CacheFileHeaderHalo3)verify.BaseMapFile.Header;
            ulong tagEnd = vh.ExpectedBaseAddress.Value + vh.TotalTagsSize;
            Console.WriteLine("\n======================================================================");
            Console.WriteLine($"DONE in {stopwatch.Elapsed.TotalSeconds:F1}s!");
            Console.WriteLine($"  Output .map     : {outMapPath} ({new FileInfo(outMapPath).Length:N0} bytes)");
            Console.WriteLine($"  Header Name     : {vh.Name}");
            Console.WriteLine($"  Header TagPath  : {vh.TagPath}");
            Console.WriteLine($"  Tag Memory      : 0x{vh.ExpectedBaseAddress.Value:X8} .. 0x{tagEnd:X8} (size 0x{vh.TotalTagsSize:X})");
            Console.WriteLine($"  Tags / Resources: {verify.TagCacheGen3.Instances.Count} tags");
            Console.WriteLine($"  Output .mapinfo : {outMapInfoPath}");
            Console.WriteLine("======================================================================");
        }
    }
}
