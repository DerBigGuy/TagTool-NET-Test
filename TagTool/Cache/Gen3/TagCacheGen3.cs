using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using TagTool.BlamFile;
using TagTool.Cache.CacheFile;
using TagTool.Common;
using TagTool.IO;
using TagTool.Serialization;
using TagTool.Tags;

namespace TagTool.Cache.Gen3
{
    public class TagCacheGen3 : TagCache
    {
        public CacheFileTagsHeader Header;

        public List<TagGroupGen3> Groups;

        public List<CachedTagGen3> Instances;

        /// <summary>
        /// Globals tag instances in the cache file.
        /// </summary>
        public Dictionary<Tag, CachedTagGen3> GlobalInstances;

        public string TagsKey = "";

        private readonly StringTableGen3 _stringTable;
        private bool _groupsDirty;
        private bool _instancesDirty;
        private bool _tagsHeaderDirty;
        private ushort _nextSalt = 0x8001;

        public override IEnumerable<CachedTag> TagTable { get => Instances; }

        public override CachedTag GetTag(uint ID)
        {
            if (ID == uint.MaxValue)
                return null;
            return GetTag((int)(ID & 0xFFFF));
        }

        public override CachedTag GetTag(int index)
        {
            if (index >= 0 && index < Instances.Count)
                return Instances[index];
            else
                return null;
        }

        public override CachedTag GetTag(string name, Tag groupTag)
        {
            foreach (var tag in Instances)
            {
                if (tag != null && groupTag == tag.Group.Tag && name == tag.Name)
                    return tag;
            }
            return null;
        }

        private ushort AllocateSalt()
        {
            ushort salt = _nextSalt++;
            if (salt == 0 || salt == 0xFFFF)
            {
                _nextSalt = 0x8001;
                salt = _nextSalt++;
            }
            return salt;
        }

        public int GetOrAddGroupIndex(TagGroup type)
        {
            if (type == null || type.IsNull())
                return -1;

            for (int i = 0; i < Groups.Count; i++)
            {
                if (Groups[i].Tag == type.Tag)
                    return i;
            }

            string groupName = type.ToString();
            if (_stringTable != null && !string.IsNullOrEmpty(groupName))
                _stringTable.GetOrAddString(groupName);

            var gen3Group = type is TagGroupGen3 existing
                ? existing
                : new TagGroupGen3(type.Tag, type.ParentTag, type.GrandParentTag, groupName);

            Groups.Add(gen3Group);
            _groupsDirty = true;
            return Groups.Count - 1;
        }

        public override CachedTag AllocateTag(TagGroup type, string name = null)
        {
            int groupIndex = GetOrAddGroupIndex(type);
            var tagGroup = groupIndex == -1 ? new TagGroupGen3() : Groups[groupIndex];
            int index = Instances.Count;
            uint id = groupIndex == -1
                ? uint.MaxValue
                : (((uint)AllocateSalt() << 16) | (uint)(ushort)index);

            var tag = new CachedTagGen3(groupIndex, id, 0, index, tagGroup)
            {
                Name = name
            };
            Instances.Add(tag);
            _instancesDirty = true;
            return tag;
        }

        public CachedTagGen3 AllocateTagAt(int tagIndex, TagGroup type, string name = null)
        {
            while (Instances.Count <= tagIndex)
            {
                int i = Instances.Count;
                Instances.Add(new CachedTagGen3(-1, uint.MaxValue, 0, i, new TagGroupGen3()));
                _instancesDirty = true;
            }

            int groupIndex = GetOrAddGroupIndex(type);
            var tagGroup = groupIndex == -1 ? new TagGroupGen3() : Groups[groupIndex];
            uint id = groupIndex == -1
                ? uint.MaxValue
                : (((uint)AllocateSalt() << 16) | (uint)(ushort)tagIndex);

            var tag = new CachedTagGen3(groupIndex, id, 0, tagIndex, tagGroup)
            {
                Name = name
            };
            Instances[tagIndex] = tag;
            _instancesDirty = true;
            return tag;
        }

        public void NullTag(Stream stream, GameCacheGen3 cache, CachedTagGen3 tag)
        {
            if (tag == null)
                throw new ArgumentNullException(nameof(tag));

            tag.GroupIndex = -1;
            tag.Group = new TagGroupGen3();
            tag.ID = uint.MaxValue;
            tag.Offset = 0;
            tag.Size = 0;
            tag.AllocatedFileOffset = 0;
            tag.AllocatedSize = 0;
            tag.Name = null;

            WriteTagInstanceEntry(stream, cache, tag);
            cache.WriteMapHeader(stream);
        }

        internal void ShiftTagOffsets(int delta)
        {
            if (delta == 0)
                return;

            for (int i = 0; i < Instances.Count; i++)
            {
                var tag = Instances[i];
                if (tag == null)
                    continue;

                if (tag.Offset != 0)
                    tag.Offset = (uint)(tag.Offset + delta);
                if (tag.AllocatedFileOffset != 0)
                    tag.AllocatedFileOffset = (uint)(tag.AllocatedFileOffset + delta);
            }
        }

        internal void FlushTagTables(Stream stream, GameCacheGen3 cache)
        {
            if (!_groupsDirty && !_instancesDirty && !_tagsHeaderDirty)
                return;

            var writer = new EndianWriter(stream, cache.Endianness);

            if (_groupsDirty)
            {
                // Persist any newly added group name string_ids before writing tag groups
                cache.SaveStringSection(stream);

                int groupsByteSize = Groups.Count * 16;
                uint newGroupsFileOffset = cache.AllocateTagSectionSpace(stream, groupsByteSize, 16);
                uint newGroupsVirtualAddr = cache.TagOffsetToAddress(newGroupsFileOffset);

                stream.Position = newGroupsFileOffset;
                for (int i = 0; i < Groups.Count; i++)
                {
                    var group = Groups[i];
                    writer.Write(group.Tag.Value);
                    writer.Write(group.ParentTag.Value);
                    writer.Write(group.GrandParentTag.Value);
                    var nameId = _stringTable != null && !string.IsNullOrEmpty(group.Name)
                        ? _stringTable.GetStringId(group.Name)
                        : StringId.Empty;
                    writer.Write(nameId == StringId.Invalid ? 0u : nameId.Value);
                }

                Header.TagGroups.Count = Groups.Count;
                Header.TagGroups.Address = new PlatformUnsignedValue(newGroupsVirtualAddr);
                _groupsDirty = false;
                _tagsHeaderDirty = true;
            }

            if (_instancesDirty)
            {
                int instancesByteSize = Instances.Count * 8;
                uint newInstancesFileOffset = cache.AllocateTagSectionSpace(stream, instancesByteSize, 16);
                uint newInstancesVirtualAddr = cache.TagOffsetToAddress(newInstancesFileOffset);

                stream.Position = newInstancesFileOffset;
                for (int i = 0; i < Instances.Count; i++)
                {
                    var tag = Instances[i];
                    if (tag == null || tag.GroupIndex < 0)
                    {
                        writer.Write((short)-1);
                        writer.Write((short)-1);
                        writer.Write(0u);
                    }
                    else
                    {
                        writer.Write((short)tag.GroupIndex);
                        writer.Write((short)(tag.ID >> 16));
                        uint vaddr = tag.Offset != 0 ? cache.TagOffsetToAddress(tag.Offset) : 0u;
                        writer.Write(vaddr);
                    }
                }

                Header.TagInstances.Count = Instances.Count;
                Header.TagInstances.Address = new PlatformUnsignedValue(newInstancesVirtualAddr);
                _instancesDirty = false;
                _tagsHeaderDirty = true;
            }

            if (_tagsHeaderDirty)
            {
                uint tagsHeaderFileOffset = cache.TagAddressToOffset((uint)cache.BaseMapFile.Header.GetTagsHeaderWhenLoaded());
                stream.Position = tagsHeaderFileOffset;
                var dataContext = new DataSerializationContext(writer);
                cache.Serializer.Serialize(dataContext, Header);
                _tagsHeaderDirty = false;
            }

            stream.Flush();
        }

        internal void WriteTagInstanceEntry(Stream stream, GameCacheGen3 cache, CachedTagGen3 tag)
        {
            if (tag.Index < 0 || tag.Index >= Instances.Count)
                throw new ArgumentOutOfRangeException(nameof(tag), $"Tag index {tag.Index} is out of range.");

            // Ensure group index is assigned for non-null tags
            if (tag.Group != null && !tag.Group.IsNull() && tag.GroupIndex < 0)
                tag.GroupIndex = GetOrAddGroupIndex(tag.Group);

            if (_groupsDirty || _instancesDirty || _tagsHeaderDirty)
            {
                FlushTagTables(stream, cache);
                return;
            }

            uint instancesFileOffset = cache.TagAddressToOffset((uint)Header.TagInstances.Address.Value);
            stream.Position = instancesFileOffset + (long)tag.Index * 8L;
            var writer = new EndianWriter(stream, cache.Endianness);
            if (tag.GroupIndex < 0)
            {
                writer.Write((short)-1);
                writer.Write((short)-1);
                writer.Write(0u);
            }
            else
            {
                writer.Write((short)tag.GroupIndex);
                writer.Write((short)(tag.ID >> 16));
                uint vaddr = tag.Offset != 0 ? cache.TagOffsetToAddress(tag.Offset) : 0u;
                writer.Write(vaddr);
            }
            stream.Flush();
        }

        public override CachedTag CreateCachedTag(int index, TagGroup group, string name = null)
        {
            var gen3Group = group is TagGroupGen3 existing
                ? existing
                : new TagGroupGen3(group.Tag, group.ParentTag, group.GrandParentTag, group.ToString());
            return new CachedTagGen3(index, gen3Group, name);
        }

        public override CachedTag CreateCachedTag()
        {
            return new CachedTagGen3(-1, new TagGroupGen3(), null);
        }

        public TagCacheGen3(EndianReader reader, MapFile baseMapFile, StringTableGen3 stringTable, CachePlatform platform)
        {
            Version = baseMapFile.Version;
            CachePlatform = baseMapFile.Platform;
            _stringTable = stringTable;

            TagDefinitions = new TagDefinitionsGen3();
            Groups = new List<TagGroupGen3>();
            Instances = new List<CachedTagGen3>();
            GlobalInstances = new Dictionary<Tag, CachedTagGen3>();

            var indexOffset = baseMapFile.Header.GetDebugTagNameIndexOffset();
            var dataOffset = baseMapFile.Header.GetDebugTagNameDataOffset();
            var dataSize = baseMapFile.Header.GetDebugTagNameDataSize();
            var tagsOffset = baseMapFile.Header.GetTagsOffset();

            var sectionTable = baseMapFile.Header.GetSectionTable();
            var expectedBaseAddress = baseMapFile.Header.GetExpectedBaseAddress();

            if (CachePlatform == CachePlatform.Original)
            {
                TagsKey = Version switch
                {
                    CacheVersion.HaloReachAlpha or
                    CacheVersion.HaloReachPreBeta or
                    CacheVersion.HaloReachBeta => "rs&m*l#/t%_()e;[",
                    CacheVersion.HaloReach => "LetsAllPlayNice!",
                    _ => "",
                };
            }
            else
                TagsKey = "";

            uint sectionOffset;

            uint debugTagNameIndexOffset;
            uint debugTagNameDataOffset;
            ulong tagDataSectionOffset;

            if (Version > CacheVersion.Halo3Epsilon)
            {
                sectionOffset = sectionTable.GetSectionOffset(CacheFileSectionType.TagSection);

                // means no tags
                if (sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.TagSection].Size == 0)
                    return;

                debugTagNameIndexOffset = sectionTable.GetOffset(CacheFileSectionType.StringSection, indexOffset);
                debugTagNameDataOffset = sectionTable.GetOffset(CacheFileSectionType.StringSection, dataOffset);

                tagDataSectionOffset = expectedBaseAddress - sectionOffset;
            }
            else
            {
                debugTagNameIndexOffset = indexOffset;
                debugTagNameDataOffset = dataOffset;
                tagDataSectionOffset = expectedBaseAddress - tagsOffset;
            }

            var tagTableHeaderOffset = baseMapFile.Header.GetTagsHeaderWhenLoaded() - tagDataSectionOffset;

            reader.SeekTo((long)tagTableHeaderOffset);

            var dataContext = new DataSerializationContext(reader);
            var deserializer = new TagDeserializer(Version, CachePlatform);

            Header = deserializer.Deserialize<CacheFileTagsHeader>(dataContext);

            var tagGroupsOffset = Header.TagGroups.Address.Value - tagDataSectionOffset;
            var tagInstancesOffset = Header.TagInstances.Address.Value - tagDataSectionOffset;
            var globalIndicesOffset = Header.GlobalTagIndices.Address.Value - tagDataSectionOffset;


            #region Read Tag Groups

            reader.SeekTo((long)tagGroupsOffset);

            for (int i = 0; i < Header.TagGroups.Count; i++)
            {
                var group = new TagGroupGen3()
                {
                    Tag = reader.ReadTag(),
                    ParentTag = reader.ReadTag(),
                    GrandParentTag = reader.ReadTag(),
                    Name = stringTable.GetString(new StringId(reader.ReadUInt32()))
                };
                Groups.Add(group);
                if (!TagDefinitions.TagDefinitionExists(group))
                    Debug.WriteLine($"Warning: tag definition for {group.Tag} : {group.Name} does not exists!");
            }

            #endregion

            #region Read Tags Info

            reader.SeekTo((long)tagInstancesOffset);

            ushort maxSalt = 0x8000;
            for (int i = 0; i < Header.TagInstances.Count; i++)
            {
                var groupIndex = reader.ReadInt16();
                var tagGroup = groupIndex == -1 ? new TagGroupGen3() : Groups[groupIndex];
                short rawSalt = reader.ReadInt16();
                uint ID = groupIndex == -1 ? uint.MaxValue : (uint)(((ushort)rawSalt << 16) | i);
                if (groupIndex != -1)
                {
                    ushort uSalt = (ushort)rawSalt;
                    if (uSalt > maxSalt && uSalt < 0xFFFE)
                        maxSalt = uSalt;
                }

                uint offset;

                if (platform == CachePlatform.MCC)
                {
                    ulong tagAddress = reader.ReadUInt32();

                    ulong bucketOffset = 0;
                    if (Version >= CacheVersion.HaloReach)
                        bucketOffset = tagAddress >> 28 << 28;

                    offset = tagAddress == 0 ? 0u : (uint)(((tagAddress << 2) - tagDataSectionOffset) + bucketOffset);
                }
                else
                {
                    uint rawAddress = reader.ReadUInt32();
                    offset = rawAddress == 0 ? 0u : (uint)(rawAddress - tagDataSectionOffset);
                }

                CachedTagGen3 tag = new CachedTagGen3(groupIndex, ID, offset, i, tagGroup);
                Instances.Add(tag);
            }
            _nextSalt = (ushort)(maxSalt + 1);
            if (_nextSalt == 0 || _nextSalt == 0xFFFF)
                _nextSalt = 0x8001;

            #endregion

            #region Read Indices

            int debugTagNameCount = baseMapFile.Header.GetDebugTagNameCount();
            if (debugTagNameCount > 0 && dataSize > 0)
            {
                reader.SeekTo(debugTagNameIndexOffset);

                int countToRead = Math.Min(debugTagNameCount, Header.TagInstances.Count);
                var stringOffsets = new int[countToRead];

                for (int i = 0; i < countToRead; i++)
                    stringOffsets[i] = reader.ReadInt32();

                #endregion

                #region Read Names

                reader.SeekTo(debugTagNameDataOffset);

                StringBuffer tagNames = (TagsKey == "" || TagsKey == null)
                    ? new StringBuffer(reader.ReadBytes(dataSize))
                    : new StringBuffer(reader.DecryptAesSegment(dataSize, TagsKey));

                for (int i = 0; i < stringOffsets.Length; i++)
                {
                    if (stringOffsets[i] == -1)
                    {
                        Instances[i].Name = null;
                        continue;
                    }

                    Instances[i].Name = tagNames.GetString(stringOffsets[i]).Replace(' ', '_');
                }
            }

            #endregion

            #region Read Global Tags

            reader.SeekTo((long)globalIndicesOffset);

            for (int i = 0; i < Header.GlobalTagIndices.Count; i++)
            {
                var tag = reader.ReadTag();
                var ID = reader.ReadUInt32();
                GlobalInstances[tag] = (CachedTagGen3)GetTag(ID);
            }

            #endregion

        }
    }

}
