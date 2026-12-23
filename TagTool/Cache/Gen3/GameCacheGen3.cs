using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TagTool.Audio.Bank;
using TagTool.BlamFile;
using TagTool.Cache.CacheFile;
using TagTool.Cache.Gen3;
using TagTool.Cache.Resources;
using TagTool.Common;
using TagTool.Common.Logging;
using TagTool.IO;
using TagTool.Serialization;
using TagTool.Tags;
using TagTool.Tags.Definitions;
using static TagTool.Tags.Definitions.Globals;

namespace TagTool.Cache
{
    public class GameCacheGen3 : GameCache
    {
        public MapFile BaseMapFile;
        public FileInfo CacheFile;
        public string NetworkKey;

        public StringTableGen3 StringTableGen3;
        public TagCacheGen3 TagCacheGen3;
        public ResourceCacheGen3 ResourceCacheGen3;

        public override TagCache TagCache => TagCacheGen3;
        public override StringTable StringTable => StringTableGen3;
        public override ResourceCache ResourceCache => ResourceCacheGen3;

        /// <summary>
        /// Alignment of sections in the cache
        /// </summary>
        public readonly int SectionAlign = 0x1000;

        /// <summary>
        /// Alignment for Halo 3 top-down TagSection prepends (64 KB virtual page / partition alignment).
        /// </summary>
        public readonly int TagSectionAlign = 0x10000;

        /// <summary>
        /// Alignment of resource pages in the resource section.
        /// </summary>
        public readonly int PageAlign = 0x800;

        private const uint Halo3TagMemoryTop = 0xBFC00000u;
        private const uint Halo3MaxTagMemory = 0x1FC00000u;

        /// <summary>
        /// Prepended free-space window [start, end) relative to the start of TagSection.
        /// </summary>
        private int _tagSectionFreeStart;
        private int _tagSectionFreeEnd;

        /// <summary>
        /// High-water write cursor (relative to the start of ResourceSection) to allow slack reuse between resizes.
        /// </summary>
        private int _resourceSectionCursor;
        private bool _isBindingResourceOwners;
        private readonly byte[] _originalHeaderBytes;

        public bool IsWritable =>
            Platform == CachePlatform.Original &&
            (Version == CacheVersion.Halo3Retail || Version == CacheVersion.Halo3DLC || Version == CacheVersion.Halo3ODST);

        internal void EnsureWritable()
        {
            if (!IsWritable)
                throw new NotSupportedException($"Writing to Gen3 cache {Version} ({Platform}) is not supported. Only Halo 3 / ODST Xbox 360 caches are supported.");
        }

        public uint TagAddressToOffset(uint address)
        {
            var sectionTable = BaseMapFile.Header.GetSectionTable();
            var tagsOffset = BaseMapFile.Header.GetTagsOffset();
            var expectedBaseAddress = BaseMapFile.Header.GetExpectedBaseAddress();

            if (Version == CacheVersion.Halo3Beta)
                return (uint)(address - (expectedBaseAddress - tagsOffset));

            ulong tagDataSectionOffset = sectionTable.GetSectionOffset(CacheFileSectionType.TagSection);

            if (Platform == CachePlatform.MCC)
            {
                ulong bucketOffset = 0;
                if (Version >= CacheVersion.HaloReach)
                    bucketOffset = address >> 28 << 28;

                return (uint)((address << 2) - expectedBaseAddress + tagDataSectionOffset + bucketOffset);
            }
            else
            {
                return (uint)(address - expectedBaseAddress + tagDataSectionOffset);
            }
        }

        public uint TagOffsetToAddress(uint fileOffset)
        {
            EnsureWritable();
            var sectionTable = BaseMapFile.Header.GetSectionTable();
            ulong expectedBaseAddress = BaseMapFile.Header.GetExpectedBaseAddress();
            ulong tagDataSectionOffset = sectionTable.GetSectionOffset(CacheFileSectionType.TagSection);
            return (uint)(fileOffset - tagDataSectionOffset + expectedBaseAddress);
        }

        public Dictionary<string, GameCacheGen3> SharedCacheFiles { get; } = new Dictionary<string, GameCacheGen3>();

        public GameCacheGen3(MapFile mapFile, FileInfo file)
        {
            BaseMapFile = mapFile;
            Version = BaseMapFile.Version;
            CacheFile = file;
            Platform = BaseMapFile.Platform;
            Endianness = BaseMapFile.EndianFormat;

            Deserializer = new TagDeserializer(Version, Platform);
            Serializer = new TagSerializer(Version, Platform, Endianness);

            var sectionTable = BaseMapFile.Header.GetSectionTable();
            if (sectionTable != null)
            {
                _tagSectionFreeStart = 0;
                _tagSectionFreeEnd = 0;
                _resourceSectionCursor = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.ResourceSection].Size;
            }

            DisplayName = mapFile.Header.GetName() + ".map";

            Directory = file.Directory;

            using (var cacheStream = OpenCacheRead())
            using (var reader = new EndianReader(cacheStream, Endianness))
            {
                if (IsWritable && cacheStream.Length >= 0x3000)
                {
                    _originalHeaderBytes = new byte[0x3000];
                    cacheStream.Position = 0;
                    cacheStream.ReadExactly(_originalHeaderBytes, 0, 0x3000);
                }

                StringTableGen3 = new StringTableGen3(reader, BaseMapFile);
                TagCacheGen3 = new TagCacheGen3(reader, BaseMapFile, StringTableGen3, Platform);
                ResourceCacheGen3 = new ResourceCacheGen3(this);
            }

            // unused but kept for future uses
            switch (Version)
            {
                case CacheVersion.Halo3Beta:
                case CacheVersion.Halo3Retail:
                case CacheVersion.Halo3ODST:
                    NetworkKey = "";
                    break;
                case CacheVersion.HaloReach:
                    NetworkKey = "SneakerNetReigns";
                    break;
            }
        }

        #region Serialization

        public override object Deserialize(Stream stream, CachedTag instance, Type type) =>
            Deserialize(new Gen3SerializationContext(stream, this, (CachedTagGen3)instance), type);

        public override void Serialize(Stream stream, CachedTag instance, object definition)
        {
            if (typeof(CachedTagGen3) == instance.GetType())
                Serialize(stream, (CachedTagGen3)instance, definition);
            else
                throw new Exception($"Try to serialize a {instance.GetType()} into a Gen 3 Game Cache");
        }

        public void Serialize(Stream stream, CachedTagGen3 instance, object definition)
        {
            EnsureWritable();
            stream.Flush();
            var context = new Gen3SerializationContext(stream, this, instance);
            Serializer.Serialize(context, definition);
        }

        internal void WriteSerializedTag(
            Stream stream,
            CachedTagGen3 tag,
            byte[] data,
            uint mainStructOffset,
            List<Gen3SerializationContext.PointerFixup> pointerFixups,
            List<TagResourceReference> referencedResources)
        {
            EnsureWritable();
            stream.Flush();

            int alignedSize = (data.Length + 0xF) & ~0xF;
            uint blobFileOffset;

            if (tag.AllocatedFileOffset != 0 && alignedSize <= tag.AllocatedSize)
            {
                blobFileOffset = tag.AllocatedFileOffset;
            }
            else
            {
                blobFileOffset = AllocateTagSectionSpace(stream, alignedSize, 16);
                tag.AllocatedFileOffset = blobFileOffset;
                tag.AllocatedSize = alignedSize;
            }

            uint blobVirtualAddress = TagOffsetToAddress(blobFileOffset);

            // Patch all internal pointers in-memory before writing to disk
            if (pointerFixups != null && pointerFixups.Count > 0)
            {
                using var mem = new MemoryStream(data, writable: true);
                using var fixupWriter = new EndianWriter(mem, Endianness);
                foreach (var fixup in pointerFixups)
                {
                    mem.Position = fixup.WriteOffset;
                    fixupWriter.Write(blobVirtualAddress + fixup.TargetOffset);
                }
            }

            stream.Position = blobFileOffset;
            stream.Write(data, 0, data.Length);
            int padLength = tag.AllocatedSize - data.Length;
            if (padLength > 0)
                StreamUtil.Fill(stream, 0, padLength);

            tag.Offset = blobFileOffset + mainStructOffset;
            tag.Size = data.Length;

            // Write/update the tag instance table entry (and flush tag groups/instances/header if new tags were allocated)
            TagCacheGen3.WriteTagInstanceEntry(stream, this, tag);

            stream.Flush();

            // Bind newly created resources (whose ParentTag was not yet assigned) to this tag and flush zone
            if (!_isBindingResourceOwners && referencedResources != null && referencedResources.Count > 0)
            {
                bool isResourceMetadataTag =
                    (TagCacheGen3.GlobalInstances.TryGetValue(new Tag("zone"), out var zoneTag) && zoneTag == tag) ||
                    (TagCacheGen3.GlobalInstances.TryGetValue(new Tag("play"), out var playTag) && playTag == tag);

                if (!isResourceMetadataTag)
                {
                    _isBindingResourceOwners = true;
                    try
                    {
                        ResourceCacheGen3.BindResourceOwners(stream, tag, referencedResources);
                    }
                    finally
                    {
                        _isBindingResourceOwners = false;
                    }
                }
            }

            if (!_isBindingResourceOwners)
                WriteMapHeader(stream);
        }

        //
        // private methods for internal use
        //

        private T Deserialize<T>(ISerializationContext context) =>
            Deserializer.Deserialize<T>(context);

        private object Deserialize(ISerializationContext context, Type type) =>
            Deserializer.Deserialize(context, type);

        //
        // public methods specific to gen3
        //

        public T Deserialize<T>(Stream stream, CachedTagGen3 instance) =>
            Deserialize<T>(new Gen3SerializationContext(stream, this, instance));

        public object Deserialize(Stream stream, CachedTagGen3 instance) =>
            Deserialize(new Gen3SerializationContext(stream, this, instance), TagCache.TagDefinitions.GetTagDefinitionType(instance.Group));

        #endregion

        public override Stream OpenCacheRead()
        {
            return CacheFile.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }

        public override Stream OpenCacheReadWrite()
        {
            return CacheFile.Open(FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        }

        public override Stream OpenCacheWrite()
        {
            return CacheFile.Open(FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        }

        public void WriteMapHeader(Stream stream)
        {
            EnsureWritable();
            stream.Flush();

            if (stream.Length > 0x3000)
            {
                uint checksum = Halo3Checksum.ComputeRealtimeChecksum(stream, 0x3000, stream.Length - 0x3000);
                BaseMapFile.Header.SetRealtimeChecksum(checksum);
            }

            using var headerMem = new MemoryStream(0x3000);
            var memWriter = new EndianWriter(headerMem, Endianness);
            BaseMapFile.Write(memWriter);
            memWriter.Flush();

            byte[] headerBytes = headerMem.ToArray();
            RestoreOriginalHeaderPadding(headerBytes);

            stream.Position = 0;
            stream.Write(headerBytes, 0, headerBytes.Length);
            stream.Flush();
        }

        private void RestoreOriginalHeaderPadding(byte[] headerBytes)
        {
            if (_originalHeaderBytes == null || _originalHeaderBytes.Length != 0x3000 || headerBytes.Length != 0x3000)
                return;

            void CopyRange(int offset, int length)
            {
                Buffer.BlockCopy(_originalHeaderBytes, offset, headerBytes, offset, length);
            }

            switch (Version)
            {
                case CacheVersion.Halo3Retail:
                    CopyRange(0x0169, 0x3); // Pad1
                    CopyRange(0x032C, 0x4); // Pad2
                    CopyRange(0x27CD, 0x3); // SharedResourceUsage.Padding
                    for (int i = 0; i < 4; i++)
                        CopyRange(0x27D0 + i * 0xAC + 1, 0x3); // InsertionPointUsages[i].Padding
                    CopyRange(0x2A78, 0x584); // Trailing Padding
                    break;
                case CacheVersion.Halo3DLC:
                    CopyRange(0x0171, 0x3); // Pad1
                    CopyRange(0x032C, 0x4); // Pad2
                    CopyRange(0x2AB4, 0x548); // Trailing Padding
                    break;
                case CacheVersion.Halo3ODST:
                    CopyRange(0x0169, 0x3); // Pad1
                    CopyRange(0x032C, 0x4); // Pad2
                    CopyRange(0x2E1C, 0x1E0); // Trailing Padding
                    break;
            }
        }

        public override void SaveStrings()
        {
            EnsureWritable();
            using var stream = OpenCacheReadWrite();
            SaveStringSection(stream);
        }

        public void SaveStrings(Stream stream)
        {
            EnsureWritable();
            SaveStringSection(stream);
        }

        public void SaveTagNames(string csvPath = null)
        {
            EnsureWritable();
            using (var stream = OpenCacheReadWrite())
            {
                TagCacheGen3.FlushTagTables(stream, this);
                SaveStringSection(stream);
            }

            if (!string.IsNullOrEmpty(csvPath))
            {
                using var writer = new StreamWriter(File.Open(csvPath, FileMode.Create, FileAccess.Write));
                foreach (var tag in TagCacheGen3.Instances)
                {
                    if (tag != null && tag.GroupIndex >= 0 && !string.IsNullOrEmpty(tag.Name))
                        writer.WriteLine($"0x{tag.Index:X8},{tag.Name}");
                }
            }
        }

        internal void SaveStringSection(Stream stream)
        {
            EnsureWritable();
            stream.Flush();

            var sectionTable = BaseMapFile.Header.GetSectionTable();
            if (sectionTable == null)
                throw new InvalidOperationException("Cache file does not have a section table.");

            // Build StringID index + data buffers
            var stringIdDataStream = new MemoryStream();
            var stringIdIndexStream = new MemoryStream();
            using (var indexWriter = new EndianWriter(stringIdIndexStream, Endianness))
            {
                for (int i = 0; i < StringTableGen3.Count; i++)
                {
                    string s = StringTableGen3[i];
                    if (s == null || s == "<null>")
                    {
                        indexWriter.Write(-1);
                    }
                    else
                    {
                        indexWriter.Write((int)stringIdDataStream.Position);
                        byte[] ascii = Encoding.ASCII.GetBytes(s);
                        stringIdDataStream.Write(ascii, 0, ascii.Length);
                        stringIdDataStream.WriteByte(0);
                    }
                }
            }

            // Build DebugTagName data + index buffers
            var tagNameDataStream = new MemoryStream();
            var tagNameIndexStream = new MemoryStream();
            using (var tagIndexWriter = new EndianWriter(tagNameIndexStream, Endianness))
            {
                for (int i = 0; i < TagCacheGen3.Instances.Count; i++)
                {
                    var tag = TagCacheGen3.Instances[i];
                    if (tag == null || tag.GroupIndex < 0 || string.IsNullOrEmpty(tag.Name))
                    {
                        tagIndexWriter.Write(-1);
                    }
                    else
                    {
                        tagIndexWriter.Write((int)tagNameDataStream.Position);
                        byte[] ascii = Encoding.ASCII.GetBytes(tag.Name);
                        tagNameDataStream.Write(ascii, 0, ascii.Length);
                        tagNameDataStream.WriteByte(0);
                    }
                }
            }

            byte[] stringIdIndexBytes = stringIdIndexStream.ToArray();
            byte[] stringIdDataBytes = stringIdDataStream.ToArray();
            byte[] tagNameDataBytes = tagNameDataStream.ToArray();
            byte[] tagNameIndexBytes = tagNameIndexStream.ToArray();

            static int Align16(int v) => (v + 0xF) & ~0xF;

            int relStringIdIndex = 0;
            int relStringIdData = Align16(relStringIdIndex + stringIdIndexBytes.Length);
            int relTagNameData = Align16(relStringIdData + stringIdDataBytes.Length);
            int relTagNameIndex = Align16(relTagNameData + tagNameDataBytes.Length);
            int totalNeeded = Align16(relTagNameIndex + tagNameIndexBytes.Length);

            int currentSize = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.StringSection].Size;
            if (totalNeeded > currentSize)
            {
                ResizeSection(stream, CacheFileSectionType.StringSection, totalNeeded - currentSize);
                currentSize = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.StringSection].Size;
            }

            int baseVirtual = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.StringSection].Offset;
            uint sectionFileOffset = sectionTable.GetSectionOffset(CacheFileSectionType.StringSection);

            // Write the rebuilt string section cleanly
            byte[] sectionBuffer = new byte[currentSize];
            Buffer.BlockCopy(stringIdIndexBytes, 0, sectionBuffer, relStringIdIndex, stringIdIndexBytes.Length);
            Buffer.BlockCopy(stringIdDataBytes, 0, sectionBuffer, relStringIdData, stringIdDataBytes.Length);
            Buffer.BlockCopy(tagNameDataBytes, 0, sectionBuffer, relTagNameData, tagNameDataBytes.Length);
            Buffer.BlockCopy(tagNameIndexBytes, 0, sectionBuffer, relTagNameIndex, tagNameIndexBytes.Length);

            stream.Position = sectionFileOffset;
            stream.Write(sectionBuffer, 0, sectionBuffer.Length);

            // Update all 8 StringSection header fields
            BaseMapFile.Header.SetStringIdCount(StringTableGen3.Count);
            BaseMapFile.Header.SetStringIdDataCount(stringIdDataBytes.Length);
            BaseMapFile.Header.SetStringIdIndexOffset((uint)(baseVirtual + relStringIdIndex));
            BaseMapFile.Header.SetStringIdDataOffset((uint)(baseVirtual + relStringIdData));

            BaseMapFile.Header.SetDebugTagNameCount(TagCacheGen3.Instances.Count);
            BaseMapFile.Header.SetDebugTagNameDataOffset((uint)(baseVirtual + relTagNameData));
            BaseMapFile.Header.SetDebugTagNameDataSize(tagNameDataBytes.Length);
            BaseMapFile.Header.SetDebugTagNameIndexOffset((uint)(baseVirtual + relTagNameIndex));

            WriteMapHeader(stream);
        }

        internal uint AllocateTagSectionSpace(Stream stream, int size, int alignment = 16)
        {
            EnsureWritable();
            var sectionTable = BaseMapFile.Header.GetSectionTable();
            int alignedPos = (_tagSectionFreeStart + alignment - 1) & ~(alignment - 1);
            int endPos = alignedPos + size;

            if (endPos > _tagSectionFreeEnd)
            {
                int guard = Math.Max(alignment, 0x10);
                ResizeSection(stream, CacheFileSectionType.TagSection, size + guard);
                alignedPos = (_tagSectionFreeStart + alignment - 1) & ~(alignment - 1);
                endPos = alignedPos + size;
            }

            _tagSectionFreeStart = endPos;
            return sectionTable.GetSectionOffset(CacheFileSectionType.TagSection) + (uint)alignedPos;
        }

        internal (uint BlockIndex, uint FileOffset) AllocateResourceSectionSpace(Stream stream, int size, int alignment = 0x1000)
        {
            EnsureWritable();
            var sectionTable = BaseMapFile.Header.GetSectionTable();
            int alignedPos = (_resourceSectionCursor + alignment - 1) & ~(alignment - 1);
            int endPos = alignedPos + size;
            int currentSectionSize = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.ResourceSection].Size;

            if (endPos > currentSectionSize)
            {
                ResizeSection(stream, CacheFileSectionType.ResourceSection, endPos - currentSectionSize);
            }

            _resourceSectionCursor = endPos;
            var bounds = sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.ResourceSection];
            uint blockIndex = (uint)(bounds.Offset + alignedPos);
            uint fileOffset = sectionTable.GetSectionOffset(CacheFileSectionType.ResourceSection) + (uint)alignedPos;
            return (blockIndex, fileOffset);
        }

        public void ResizeSection(CacheFileSectionType type, int requestedAdditionalSpace)
        {
            using var stream = OpenCacheReadWrite();
            ResizeSection(stream, type, requestedAdditionalSpace);
        }

        public int ResizeSection(Stream stream, CacheFileSectionType type, int requestedAdditionalSpace)
        {
            EnsureWritable();
            if (requestedAdditionalSpace <= 0)
                return 0;

            var sectionTable = BaseMapFile.Header.GetSectionTable();
            if (sectionTable == null)
                throw new InvalidOperationException("Cache file does not have a section table.");

            int sectionIdx = (int)type;
            var section = sectionTable.OriginalSectionBounds[sectionIdx];
            int align = type == CacheFileSectionType.TagSection ? TagSectionAlign : SectionAlign;
            int shiftAmount = (requestedAdditionalSpace + align - 1) & ~(align - 1);

            long oldSectionSize = section.Size;

            if (oldSectionSize == 0 || sectionTable.SectionOffsets[sectionIdx] == -1)
            {
                // Initialize previously absent section at the 4KB-aligned end of the map file
                long oldFileLength = stream.Length;
                long alignedEnd = (oldFileLength + SectionAlign - 1) & ~(long)(SectionAlign - 1);
                long newFileLength = alignedEnd + shiftAmount;

                stream.SetLength(newFileLength);
                stream.Position = oldFileLength;
                StreamUtil.Fill(stream, 0, (int)(newFileLength - oldFileLength));

                section.Offset = 0;
                section.Size = shiftAmount;
                sectionTable.SectionOffsets[sectionIdx] = (int)alignedEnd;

                if (type == CacheFileSectionType.TagSection)
                {
                    ulong newBaseAddress = Halo3TagMemoryTop - (ulong)shiftAmount;
                    BaseMapFile.Header.SetTagsOffset(0);
                    BaseMapFile.Header.SetExpectedBaseAddress(newBaseAddress);
                    BaseMapFile.Header.SetTotalTagsSize((uint)shiftAmount);
                    ExpandHeadPartition(Halo3TagMemoryTop, newBaseAddress, shiftAmount);
                    _tagSectionFreeStart = 0x10;
                    _tagSectionFreeEnd = shiftAmount;
                }
            }
            else if (type == CacheFileSectionType.TagSection)
            {
                // Halo 3 Xbox 360 maps tag memory top-down ending at 0xBFC00000:
                // cache_file_header_verify() requires ExpectedBaseAddress + TotalTagsSize == 0xBFC00000.
                // Prepend shiftAmount bytes at TagSection start and decrement ExpectedBaseAddress by shiftAmount
                // so every existing tag virtual address stays identical while preserving the 0xBFC00000 ceiling.
                ulong oldBaseAddress = BaseMapFile.Header.GetExpectedBaseAddress();
                if ((ulong)shiftAmount >= oldBaseAddress || oldSectionSize + shiftAmount > Halo3MaxTagMemory)
                    throw new InvalidOperationException($"Growing TagSection by 0x{shiftAmount:X} bytes would exceed Halo 3's tag memory limit (0x{Halo3MaxTagMemory:X}).");

                long tagSectionStart = sectionTable.GetSectionOffset(CacheFileSectionType.TagSection);
                long oldFileLength = stream.Length;

                ShiftFileRange(stream, tagSectionStart, oldFileLength - tagSectionStart, shiftAmount);

                // Zero-fill prepended tag region
                stream.Position = tagSectionStart;
                StreamUtil.Fill(stream, 0, shiftAmount);

                section.Size += shiftAmount;
                ulong newBaseAddress = oldBaseAddress - (ulong)shiftAmount;

                // Note: header.TagsOffset is the unadjusted section offset (OriginalSectionBounds[TagSection].Offset);
                // Halo 3 computes file_offset = header.TagsOffset + SectionOffsets[TagSection], so neither changes here.
                BaseMapFile.Header.SetExpectedBaseAddress(newBaseAddress);
                BaseMapFile.Header.SetTotalTagsSize((uint)section.Size);
                ExpandHeadPartition(oldBaseAddress, newBaseAddress, shiftAmount);

                // Update SectionOffsets for every other section physically located after tagSectionStart
                for (int i = 0; i < (int)CacheFileSectionType.Count; i++)
                {
                    if (i == sectionIdx)
                        continue;

                    if (sectionTable.OriginalSectionBounds[i].Size <= 0 || sectionTable.SectionOffsets[i] == -1)
                        continue;

                    long otherStart = sectionTable.GetSectionOffset((CacheFileSectionType)i);
                    if (otherStart >= tagSectionStart)
                    {
                        sectionTable.SectionOffsets[i] += shiftAmount;
                    }
                }

                // All existing tag bytes shifted forward on disk by +shiftAmount while virtual addresses stayed fixed
                TagCacheGen3?.ShiftTagOffsets(shiftAmount);

                _tagSectionFreeStart = 0x10;
                _tagSectionFreeEnd = shiftAmount;
            }
            else
            {
                long sectionStart = sectionTable.GetSectionOffset(type);
                long sectionEnd = sectionStart + oldSectionSize;
                long oldFileLength = stream.Length;

                // Shift everything physically after this section forward by shiftAmount bytes
                if (oldFileLength > sectionEnd)
                {
                    ShiftFileRange(stream, sectionEnd, oldFileLength - sectionEnd, shiftAmount);
                }
                else
                {
                    stream.SetLength(sectionEnd + shiftAmount);
                }

                // Zero-fill newly allocated section tail
                stream.Position = sectionEnd;
                StreamUtil.Fill(stream, 0, shiftAmount);

                section.Size += shiftAmount;

                // Update SectionOffsets for every other section physically located at or after sectionEnd
                for (int i = 0; i < (int)CacheFileSectionType.Count; i++)
                {
                    if (i == sectionIdx)
                        continue;

                    if (sectionTable.OriginalSectionBounds[i].Size <= 0 || sectionTable.SectionOffsets[i] == -1)
                        continue;

                    long otherStart = sectionTable.GetSectionOffset((CacheFileSectionType)i);
                    if (otherStart >= sectionEnd)
                    {
                        sectionTable.SectionOffsets[i] += shiftAmount;

                        // Do NOT modify header.TagsOffset here: Halo 3 adds SectionOffsets[TagSection] to TagsOffset.
                        if ((CacheFileSectionType)i == CacheFileSectionType.TagSection)
                        {
                            TagCacheGen3?.ShiftTagOffsets(shiftAmount);
                        }
                    }
                }
            }

            BaseMapFile.Header.SetSize((uint)stream.Length);
            WriteMapHeader(stream);
            return shiftAmount;
        }

        private void ExpandHeadPartition(ulong oldBaseAddress, ulong newBaseAddress, int shiftAmount)
        {
            var partitions = BaseMapFile.Header.GetPartitions();
            if (partitions == null || partitions.Length == 0)
                return;

            // Case 1: Partitions[0] (tag_post_link_buffer, RW) is already active at oldBaseAddress.
            if (partitions[0].Size.Value > 0 && partitions[0].VirtualAddress.Value == oldBaseAddress)
            {
                partitions[0].VirtualAddress = new PlatformUnsignedValue(newBaseAddress);
                partitions[0].Size = new PlatformSignedValue(partitions[0].Size.Value + shiftAmount);
                return;
            }

            // Case 2: Standard retail Halo 3 map — Partitions[0] is empty (Size == 0) and Partitions[1]
            // starts at oldBaseAddress. Activate Partitions[0] as [newBaseAddress, oldBaseAddress) so
            // Partitions[0..5] stay strictly contiguous and Partitions[1..5] remain untouched.
            if (partitions.Length > 1 &&
                partitions[0].Size.Value == 0 &&
                partitions[1].VirtualAddress.Value == oldBaseAddress)
            {
                partitions[0].VirtualAddress = new PlatformUnsignedValue(newBaseAddress);
                partitions[0].Size = new PlatformSignedValue(shiftAmount);
                return;
            }

            // Case 3: Fallback — expand the first partition starting at oldBaseAddress downwards.
            for (int i = 0; i < partitions.Length; i++)
            {
                if (partitions[i].VirtualAddress.Value == oldBaseAddress)
                {
                    partitions[i].VirtualAddress = new PlatformUnsignedValue(newBaseAddress);
                    partitions[i].Size = new PlatformSignedValue(partitions[i].Size.Value + shiftAmount);
                    return;
                }
            }

            // Case 4: Fallback — first non-empty partition, or Partitions[0] if all are empty.
            int targetIdx = 0;
            for (int i = 0; i < partitions.Length; i++)
            {
                if (partitions[i].Size.Value > 0)
                {
                    targetIdx = i;
                    break;
                }
            }

            var target = partitions[targetIdx];
            target.VirtualAddress = new PlatformUnsignedValue(newBaseAddress);
            target.Size = new PlatformSignedValue(target.Size.Value + shiftAmount);
        }

        private static void ShiftFileRange(Stream stream, long sourceOffset, long byteCount, long shiftAmount)
        {
            if (byteCount <= 0 || shiftAmount <= 0)
                return;

            stream.SetLength(Math.Max(stream.Length, sourceOffset + byteCount + shiftAmount));

            const int chunkSize = 4 * 1024 * 1024;
            byte[] buffer = new byte[(int)Math.Min(chunkSize, byteCount)];
            long remaining = byteCount;

            // Copy backwards so overlapping source/destination ranges never corrupt
            while (remaining > 0)
            {
                int toCopy = (int)Math.Min(buffer.Length, remaining);
                long readPos = sourceOffset + remaining - toCopy;
                long writePos = readPos + shiftAmount;

                stream.Position = readPos;
                stream.ReadExactly(buffer, 0, toCopy);

                stream.Position = writePos;
                stream.Write(buffer, 0, toCopy);

                remaining -= toCopy;
            }
        }

        public override void LoadLocaleTables(Stream stream)
        {
            var sectionTable = BaseMapFile.Header.GetSectionTable();

            if (LocaleTables != null)
                return;

            if (TagCacheGen3.Instances.Count == 0 || sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.LocalizationSection].Size == 0)
                return;

            //Allow caches to open even if Globals cannot deserialize
            try
            {
                var matg = Deserialize<Globals>(stream, TagCacheGen3.GlobalInstances["matg"]);

                string localesKey = "";
                switch (Version)
                {
                    case CacheVersion.HaloReach when Platform == CachePlatform.Original:
                        localesKey = "BungieHaloReach!";
                        break;
                }

                LanguagePack[] languagePacks = Platform == CachePlatform.MCC ? matg.LanguagePacksMCC : matg.LanguagePacks;

                LocaleTables = CacheFileLocaleTables.Load(new EndianReader(stream, Endianness), sectionTable, localesKey, languagePacks);
            }
            catch
            {
                Log.Warning("Failed to build locales table (Invalid Globals definition?)");
            }
        }

        public override void LoadSoundBanks()
        {
            if (SoundBanks != null || Platform != CachePlatform.MCC)
                return;

            var game = Version.ToString().ToLower().Replace("retail", "");

            var directories = new List<DirectoryInfo>();
            //check if this is a mod
            if (CacheFile.Directory.FullName.Contains("steamapps\\workshop\\content"))
            {
                string root = CacheFile.Directory.FullName.Split(new string[] { "workshop" }, StringSplitOptions.None)[0];

                DirectoryInfo mainDirectory = new DirectoryInfo(Path.Combine(root, "common\\Halo The Master Chief Collection", game, "fmod\\pc"));
                if (mainDirectory.Exists)
                    directories.Add(mainDirectory);
                else
                    Log.Warning("Failed to find main mcc sound banks!");
            }

            DirectoryInfo localDirectory = new DirectoryInfo(Path.Combine(CacheFile.Directory.FullName, "..", "fmod\\pc"));
            if (localDirectory.Exists)
                directories.Add(localDirectory);
            else
            {
                localDirectory = new DirectoryInfo(Path.Combine(CacheFile.Directory.FullName, "..", game, "fmod\\pc"));
                if (localDirectory.Exists)
                    directories.Add(localDirectory);
            }

            if (directories.Count == 0)
                Log.Warning("Failed to load any FMOD sound banks!");

            SoundBanks = new SoundBankCache(directories);
        }
    }
}
