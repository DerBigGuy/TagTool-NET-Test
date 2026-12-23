using System;
using System.Collections.Generic;
using System.IO;
using TagTool.Commands.Common;

namespace TagTool.Commands.Porting
{
    public class SetCacheCommand : Command
    {
        private const string ConfigFileName = "cache_dir.txt";
        private static string _cachedDirectory;
        private static bool _loaded;

        public SetCacheCommand() : base(
            true,
            "SetCache",
            "Links a maps/cache folder as the default destination for ConvertMccMap.",
            "SetCache [<mapsDir> | --clear]",
            "Sets or displays the persistent maps/cache directory that ConvertMccMap sends converted\n" +
            ".map, info\\*.mapinfo, and images\\*.png files to when no explicit output directory is passed.\n\n" +
            "Examples:\n" +
            "  SetCache \"workingdir/maps\"\n" +
            "  SetCache \"C:\\Users\\You\\AppData\\Local\\halo3\\mods\\maps\"\n" +
            "  SetCache              (shows the currently linked maps/cache directory)\n" +
            "  SetCache --clear      (clears the linked directory and reverts to default output)\n")
        {
        }

        private static string GetPrimaryConfigPath()
        {
            return Path.Combine(DirectoryPaths.Base, ConfigFileName);
        }

        private static string GetFallbackConfigPath()
        {
            string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return Path.Combine(localAppData, "TagTool", ConfigFileName);
        }

        public static string GetConfiguredCacheDirectory()
        {
            if (!_loaded)
            {
                _loaded = true;
                _cachedDirectory = null;
                foreach (string cfg in new[] { GetPrimaryConfigPath(), GetFallbackConfigPath() })
                {
                    try
                    {
                        if (File.Exists(cfg))
                        {
                            string line = File.ReadAllText(cfg).Trim().Trim('"');
                            if (!string.IsNullOrWhiteSpace(line))
                            {
                                _cachedDirectory = Path.GetFullPath(line);
                                break;
                            }
                        }
                    }
                    catch
                    {
                        // Ignore unreadable config locations
                    }
                }
            }
            return _cachedDirectory;
        }

        public static string SetConfiguredCacheDirectory(string rawPath)
        {
            string cleaned = rawPath.Trim().Trim('"');
            if (string.IsNullOrWhiteSpace(cleaned))
                throw new ArgumentException("Maps/cache directory path cannot be empty.");

            string fullPath = Path.GetFullPath(cleaned);
            Directory.CreateDirectory(fullPath);

            bool saved = false;
            foreach (string cfg in new[] { GetPrimaryConfigPath(), GetFallbackConfigPath() })
            {
                try
                {
                    string dir = Path.GetDirectoryName(cfg);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);
                    File.WriteAllText(cfg, fullPath + Environment.NewLine);
                    saved = true;
                    break;
                }
                catch
                {
                    // Try fallback path
                }
            }

            if (!saved)
                Console.WriteLine("  [WARN] Could not persist cache_dir.txt to disk; setting applies to this session only.");

            _cachedDirectory = fullPath;
            _loaded = true;
            return fullPath;
        }

        public static void ClearConfiguredCacheDirectory()
        {
            foreach (string cfg in new[] { GetPrimaryConfigPath(), GetFallbackConfigPath() })
            {
                try
                {
                    if (File.Exists(cfg))
                        File.Delete(cfg);
                }
                catch
                {
                    // Ignore delete failure
                }
            }
            _cachedDirectory = null;
            _loaded = true;
        }

        public override object Execute(List<string> args)
        {
            if (args.Count == 0)
            {
                string current = GetConfiguredCacheDirectory();
                if (string.IsNullOrWhiteSpace(current))
                    Console.WriteLine("No maps/cache folder is currently linked. Use: SetCache \"<path/to/maps>\"");
                else
                    Console.WriteLine($"Current linked maps/cache folder: {current}");
                return true;
            }

            string first = args[0].Trim().Trim('"');
            if (first.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("-h", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("/?", StringComparison.OrdinalIgnoreCase))
            {
                Console.WriteLine(Usage);
                Console.WriteLine();
                Console.WriteLine(HelpMessage);
                return true;
            }

            if (first.Equals("--clear", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("clear", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("reset", StringComparison.OrdinalIgnoreCase))
            {
                ClearConfiguredCacheDirectory();
                Console.WriteLine("Cleared linked maps/cache folder. ConvertMccMap will use its default output directory.");
                return true;
            }

            // Support unquoted paths with spaces if user passed multiple tokens
            string targetPath = args.Count == 1 ? first : string.Join(" ", args).Trim().Trim('"');

            try
            {
                string fullPath = SetConfiguredCacheDirectory(targetPath);
                Console.WriteLine($"Linked maps/cache folder set to: {fullPath}");
                Console.WriteLine("ConvertMccMap will send converted .map, info\\*.mapinfo, and images\\*.png files here.");
                return true;
            }
            catch (Exception ex)
            {
                return new TagToolError(CommandError.CustomError, $"Failed to set maps/cache folder: {ex.Message}");
            }
        }
    }
}
