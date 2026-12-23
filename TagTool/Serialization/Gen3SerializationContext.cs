using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TagTool.Cache;
using TagTool.Cache.Gen3;
using TagTool.Common;
using TagTool.IO;
using TagTool.Tags;

namespace TagTool.Serialization
{
    public class Gen3SerializationContext : ISerializationContext
    {
        private const int DefaultBlockAlign = 4;

        public GameCacheGen3 GameCache { get; private set; }
        public CachedTagGen3 Tag { get; private set; }
        public Stream Stream;

        private readonly List<PointerFixup> _pointerFixups = new List<PointerFixup>();
        private readonly List<TagResourceReference> _referencedResources = new List<TagResourceReference>();

        public IReadOnlyList<TagResourceReference> ReferencedResources => _referencedResources;

        public Gen3SerializationContext(Stream stream, GameCacheGen3 gameCache, CachedTagGen3 tag)
        {
            GameCache = gameCache;
            Tag = tag;
            Stream = stream;
        }

        public uint AddressToOffset(uint currentOffset, uint address)
        {
            return GameCache.TagAddressToOffset(address);
        }

        public EndianReader BeginDeserialize(TagStructureInfo info)
        {
            var reader = new EndianReader(Stream, GameCache.BaseMapFile.EndianFormat);
            reader.SeekTo(Tag.Offset);
            return reader;
        }

        public void BeginSerialize(TagStructureInfo info)
        {
            GameCache.EnsureWritable();
            _pointerFixups.Clear();
            _referencedResources.Clear();
        }

        public IDataBlock CreateBlock()
        {
            return new Gen3DataBlock(this, GameCache.Endianness);
        }

        public void EndDeserialize(TagStructureInfo info, object obj)
        {
        }

        public void EndSerialize(TagStructureInfo info, byte[] data, uint mainStructOffset)
        {
            GameCache.WriteSerializedTag(Stream, Tag, data, mainStructOffset, _pointerFixups, _referencedResources);
            _pointerFixups.Clear();
        }

        public CachedTag GetTagByIndex(int index)
        {
            var tag = GameCache.TagCache.GetTag((uint)index);

            var group = (tag != null) ? tag.Group : new TagGroup();

            if (index == -1 || group.IsNull())
                return null;

            return tag;
        }

        public CachedTag GetTagByName(TagGroup group, string name)
        {
            return GameCache.TagCache.GetTag(name, group.Tag);
        }

        public void AddResourceBlock(int count, CacheAddress address, IList block)
        {
            throw new NotImplementedException();
        }

        public void AddTagReference(CachedTag referencedTag)
        {
        }

        public struct PointerFixup
        {
            public uint WriteOffset;
            public uint TargetOffset;
        }

        private class Gen3DataBlock : IDataBlock
        {
            private readonly Gen3SerializationContext _context;
            private readonly List<PointerFixup> _fixups = new List<PointerFixup>();
            private uint _align = DefaultBlockAlign;

            public Gen3DataBlock(Gen3SerializationContext context, EndianFormat format)
            {
                _context = context;
                Stream = new MemoryStream();
                Writer = new EndianWriter(Stream, format);
            }

            public MemoryStream Stream { get; private set; }
            public EndianWriter Writer { get; private set; }

            public void WritePointer(uint targetOffset, Type type)
            {
                _fixups.Add(new PointerFixup
                {
                    WriteOffset = (uint)Stream.Position,
                    TargetOffset = targetOffset
                });

                // Placeholder; patched with the final virtual address in EndSerialize
                Writer.Write(0u);
            }

            public object PreSerialize(TagFieldAttribute info, object obj)
            {
                if (obj is TagResourceReference resRef && resRef.Gen3ResourceID != DatumHandle.None)
                {
                    _context._referencedResources.Add(resRef);
                }

                return obj;
            }

            public void SuggestAlignment(uint align)
            {
                _align = Math.Max(_align, align);
            }

            public uint Finalize(Stream outStream)
            {
                StreamUtil.Align(outStream, (int)_align);
                var dataOffset = (uint)outStream.Position;
                outStream.Write(Stream.GetBuffer(), 0, (int)Stream.Length);
                StreamUtil.Align(outStream, DefaultBlockAlign);

                foreach (var fixup in _fixups)
                {
                    _context._pointerFixups.Add(new PointerFixup
                    {
                        WriteOffset = dataOffset + fixup.WriteOffset,
                        TargetOffset = fixup.TargetOffset
                    });
                }

                Writer.Close();
                Stream = null;
                Writer = null;
                return dataOffset;
            }

            public void AddTagReference(CachedTag referencedTag, bool isShort)
            {
            }
        }
    }
}
