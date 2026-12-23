using System;
using System.Collections.Generic;
using TagTool.Cache;
using TagTool.Cache.Gen3;
using TagTool.Commands.Common;
using TagTool.Cache.HaloOnline;

namespace TagTool.Commands.Tags
{
    class GetTagInfoCommand : Command
    {
        private GameCache Cache { get; }

        public GetTagInfoCommand(GameCache cache)
            : base(true,

            "GetTagInfo",
            "Displays detailed information about a tag.",

            "GetTagInfo <tag>",

            "Displays detailed information about a tag.")
        {
            Cache = cache;
        }

        public override object Execute(List<string> args)
        {
            if (args.Count != 1)
                return new TagToolError(CommandError.ArgCount);
            if (!Cache.TagCache.TryGetTag(args[0], out var tag))
                return new TagToolError(CommandError.TagInvalid);

            Console.WriteLine("Information for tag {0:X8}:", tag.Index);
            Console.Write("- Groups:        {0}", tag.Group.Tag);

            if (tag.Group.ParentTag.Value != -1)
                Console.Write(" -> {0}", tag.Group.ParentTag);
            if (tag.Group.GrandParentTag.Value != -1)
                Console.Write(" -> {0}", tag.Group.GrandParentTag);

            Console.WriteLine();

            if (tag is CachedTagHaloOnline hoTag)
            {
                Console.WriteLine("- Header Cache offset: 0x{0:X}", hoTag.HeaderOffset);
                Console.WriteLine("- Total size:    0x{0:X}", hoTag.TotalSize);
                Console.WriteLine("- Header size:    0x{0:X}", hoTag.CalculateHeaderSize());
                Console.WriteLine("- Dependency Count:    0x{0:X}", hoTag.Dependencies.Count);
                Console.WriteLine("- Definition offset (relative to header offset): 0x{0:X}", tag.DefinitionOffset);
                Console.WriteLine();
                Console.WriteLine("Use \"TagDependency List {0:X}\" to list this tag's dependencies.", tag.Index);
            }
            else if (tag is CachedTagGen3 gen3Tag)
            {
                Console.WriteLine("- Datum ID:      0x{0:X8}", gen3Tag.ID);
                Console.WriteLine("- Group Index:   {0}", gen3Tag.GroupIndex);
                Console.WriteLine("- File Offset:   0x{0:X8}", gen3Tag.Offset);
                if (Cache is GameCacheGen3 gen3Cache && gen3Cache.IsWritable && gen3Tag.Offset != 0)
                    Console.WriteLine("- Virtual Addr:  0x{0:X8}", gen3Cache.TagOffsetToAddress(gen3Tag.Offset));
                if (gen3Tag.Size > 0)
                    Console.WriteLine("- Last Saved Size: 0x{0:X}", gen3Tag.Size);
            }

            return true;
        }
    }
}
