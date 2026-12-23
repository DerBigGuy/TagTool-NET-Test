using System;
using System.Collections;
using System.IO;
using System.Linq;
using TagTool.Cache.HaloOnline;
using TagTool.Scripting;
using TagTool.Tags;
using TagTool.Tags.Definitions;

namespace TagTool.Cache.Utils
{
    public static class TagReplacer
    {
        /// <summary>
        /// Replaces all references to <paramref name="tag"/> with <paramref name="replacementTag"/>
        /// </summary>
        public static void ReplaceTag(GameCache cache, Stream cacheStream, CachedTag tag, CachedTag replacementTag)
        {
            if (cache is GameCacheHaloOnlineBase hoCache)
            {
                CachedTag[] dependentTags = hoCache.TagCache
                    .NonNull()
                    .Cast<CachedTagHaloOnline>()
                    .Where(x => x.Dependencies.Contains(tag.Index))
                    .ToArray();

                if (dependentTags.Length == 0)
                {
                    Console.WriteLine($"No references to '{tag}' were found!");
                    return;
                }

                for (int i = 0; i < dependentTags.Length; i++)
                {
                    CachedTag dependentTag = dependentTags[i];
                    Console.WriteLine($"{dependentTag}");

                    object definition = cache.Deserialize(cacheStream, dependentTag);
                    bool changed = false;
                    definition = ReplaceTagReferences(cache, definition, tag, replacementTag, ref changed);
                    cache.Serialize(cacheStream, dependentTag, definition);

                    if (i < dependentTags.Length - 1)
                        Console.WriteLine();
                }
            }
            else
            {
                bool anyReplaced = false;
                foreach (var candidate in cache.TagCache.NonNull())
                {
                    if (candidate == null || candidate.Group.IsNull() || candidate.Group.Tag == "zone" || candidate.Group.Tag == "play")
                        continue;

                    var defType = cache.TagCache.TagDefinitions.GetTagDefinitionType(candidate.Group);
                    if (defType == null)
                        continue;

                    object definition = cache.Deserialize(cacheStream, candidate);
                    bool changed = false;
                    definition = ReplaceTagReferences(cache, definition, tag, replacementTag, ref changed);
                    if (changed)
                    {
                        Console.WriteLine($"{candidate}");
                        cache.Serialize(cacheStream, candidate, definition);
                        anyReplaced = true;
                    }
                }

                if (!anyReplaced)
                    Console.WriteLine($"No references to '{tag}' were found!");
            }
        }

        private static object ReplaceTagReferences(GameCache cache, object data, CachedTag tag, CachedTag replacementTag, ref bool changed, string path = "")
        {
            switch (data)
            {
                case null:
                case byte[] _:
                    break;
                case CachedTag tagRef:
                    if (tagRef == tag)
                    {
                        Console.WriteLine($"  {path} = {replacementTag?.ToString() ?? "null"}");
                        changed = true;
                        return replacementTag;
                    }
                    break;
                case IList collection:
                    for (int i = 0; i < collection.Count; i++)
                    {
                        collection[i] = ReplaceTagReferences(cache, collection[i], tag, replacementTag, ref changed, $"{path}[{i}]");
                    }
                    break;
                case TagStructure tagStruct:
                    {
                        foreach (var field in tagStruct.GetTagFieldEnumerable(cache.Version, cache.Platform))
                        {
                            string fieldPath = path == "" ? field.Name : $"{path}.{field.Name}";
                            object fieldValue = field.GetValue(tagStruct);
                            fieldValue = ReplaceTagReferences(cache, fieldValue, tag, replacementTag, ref changed, fieldPath);
                            field.SetValue(tagStruct, fieldValue);
                        }

                        if (tagStruct is Scenario scenario)
                            data = ReplaceScriptTagReferences(scenario, tag, replacementTag, ref changed);
                    }
                    break;

            }
            return data;
        }

        private static Scenario ReplaceScriptTagReferences(Scenario scenario, CachedTag tag, CachedTag replacementTag, ref bool changed)
        {
            foreach (HsSyntaxNode node in scenario.ScriptExpressions)
            {
                if (node.Flags.HasFlag(HsSyntaxNodeFlags.Primitive)
                    && node.ValueType >= HsType.Sound
                    && node.ValueType <= HsType.AnyTagNotResolving)
                {
                    int srcTagIndex = BitConverter.ToInt32(node.Data, 0);
                    if (srcTagIndex == tag.Index)
                    {
                        int exprIndex = scenario.ScriptExpressions.IndexOf(node);
                        Console.WriteLine($"  ScriptExpressions[{exprIndex}].Data = {replacementTag?.ToString() ?? "null"}");
                        node.Data = BitConverter.GetBytes(replacementTag?.Index ?? -1);
                        changed = true;
                    }
                }
            }
            return scenario;
        }
    }
}
