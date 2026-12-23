using TagTool.Cache;
using TagTool.Commands.Common;
using System.Collections.Generic;

namespace TagTool.Commands.Tags
{
    class SaveTagNamesCommand : Command
    {
        public GameCache Cache { get; }

        public SaveTagNamesCommand(GameCache cache) :
            base(true,

                "SaveTagNames",
                "Saves the current tag names to the cache or specified csv file.",

                "SaveTagNames [csv path]",

                "Saves the current tag names to the cache or specified csv file.")
        {
            Cache = cache;
        }

        public override object Execute(List<string> args)
        {
            if (args.Count > 1)
                return new TagToolError(CommandError.ArgCount);

            string path = args.Count == 1 ? args[0] : null;
            if (Cache is GameCacheHaloOnlineBase hoCache)
                hoCache.SaveTagNames(path);
            else if (Cache is GameCacheGen3 gen3Cache)
                gen3Cache.SaveTagNames(path);
            else
                return new TagToolError(CommandError.CacheUnsupported);

            return true;
        }
    }
}