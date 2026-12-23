using TagTool.Common;
using TagTool.Tags;

namespace TagTool.Cache.Gen3.Headers
{
    [TagStructure(Size = 0x3000, MinVersion = CacheVersion.Halo3DLC, MaxVersion = CacheVersion.Halo3DLC, Platform = CachePlatform.Original)]
    public class CacheFileHeaderHalo3DLC : CacheFileHeader
    {
        //
        // Header definition
        //

        public Tag HeaderSignature;

        public CacheFileVersion Version;
        public uint Size;
        public int CompressedFilePadding;

        public PlatformUnsignedValue TagsHeaderWhenLoaded;

        public uint TagsOffset;
        public uint TotalTagsSize;

        [TagField(Length = 256)]
        public string Path;

        [TagField(Length = 32)]
        public string BuildNumber;

        public ScenarioType ScenarioType;
        public short SharedCacheFileType;

        public uint Checksum;

        public bool Uncompressed;
        public bool Tracked;
        public bool ValidSharedResourceUsage;
        public byte HeaderFlags;

        public LastModificationDate SlotModificationDate;

        public int LowDetailTextureNumber;
        public uint LowDetailTextureOffset;
        public uint LowDetailTextureByteCount;

        public uint StringIdOffset;
        public int StringIdCount;

        public int StringIdDataCount;
        public uint StringIdIndexOffset;
        public uint StringIdDataOffset;

        public CacheFileSharedFileType SharedMapUsage;

        [TagField(Length = 0x3, Flags = TagFieldFlags.Padding)]
        public byte[] Pad1;

        public LastModificationDate CreationDate;

        [TagField(Length = (int)SharedResourceDatabaseType.Count)]
        public SharedModificationDate[] SharedCreationDate;

        [TagField(Length = 32)]
        public string Name;

        public GameLanguage Language;

        [TagField(Length = 256)]
        public string TagPath;

        public int MinorVersionNumber;

        public int DebugTagNameCount;
        public uint DebugTagNameDataOffset;
        public int DebugTagNameDataSize;
        public uint DebugTagNameIndexOffset;

        public uint RealtimeChecksum;

        public FileCreator CreatorName;

        public PlatformUnsignedValue ExpectedBaseAddress;

        public uint XDKVersion;

        [TagField(Length = (int)CacheFilePartitionTypeDLC.Count)]
        public CacheFilePartition[] Partitions;

        public uint ContentHashMask;

        [TagField(Length = 0x4, Flags = TagFieldFlags.Padding)]
        public byte[] Pad2;

        public ulong SignatureMarker;

        [TagField(Length = 0x3)]
        public SharedNetworkRequestHash[] ContentHashes;

        public RSASignature RSASignature;

        [TagField(Length = 0x3C)]
        public byte[] Unknown1;

        public CacheFileSectionTable SectionTable;

        public SharedResourceUsage SharedResourceUsage;

        [TagField(Length = 0x548, Flags = TagFieldFlags.Padding)]
        public byte[] Padding;

        public Tag FooterSignature;


        //
        // overrides
        //

        public override Tag GetHeaderSignature() => HeaderSignature;
        public override Tag GetFooterSignature() => FooterSignature;
        public override ulong GetTagsHeaderWhenLoaded() => TagsHeaderWhenLoaded.Value;
        public override ulong GetExpectedBaseAddress() => ExpectedBaseAddress.Value;
        public override uint GetSize() => Size;
        public override string GetName() => Name;
        public override string GetBuildNumber() => BuildNumber;
        public override string GetTagPath() => TagPath;
        public override ScenarioType GetScenarioType() => ScenarioType;
        public override CacheFileSharedType GetSharedCacheFileType() => CacheFileSharedType.None;
        public override int GetStringIdCount() => StringIdCount;
        public override int GetStringIdDataCount() => StringIdDataCount;
        public override uint GetStringIdIndexOffset() => StringIdIndexOffset;
        public override uint GetStringIdDataOffset() => StringIdDataOffset;
        public override int GetDebugTagNameCount() => DebugTagNameCount;
        public override uint GetDebugTagNameDataOffset() => DebugTagNameDataOffset;
        public override int GetDebugTagNameDataSize() => DebugTagNameDataSize;
        public override uint GetDebugTagNameIndexOffset() => DebugTagNameIndexOffset;
        public override uint GetTagsOffset() => TagsOffset;
        public override uint GetTotalTagsSize() => TotalTagsSize;
        public override CacheFilePartition[] GetPartitions() => Partitions;
        public override bool GetCompression() => Uncompressed;
        public override CacheFileSectionTable GetSectionTable() => SectionTable;

        public override void SetSize(uint size) => Size = size;
        public override void SetTagsHeaderWhenLoaded(ulong address) => TagsHeaderWhenLoaded = new PlatformUnsignedValue(address);
        public override void SetExpectedBaseAddress(ulong address) => ExpectedBaseAddress = new PlatformUnsignedValue(address);
        public override void SetTagsOffset(uint offset) => TagsOffset = offset;
        public override void SetTotalTagsSize(uint size) => TotalTagsSize = size;
        public override void SetStringIdCount(int count) => StringIdCount = count;
        public override void SetStringIdDataCount(int count) => StringIdDataCount = count;
        public override void SetStringIdIndexOffset(uint offset) => StringIdIndexOffset = offset;
        public override void SetStringIdDataOffset(uint offset) => StringIdDataOffset = offset;
        public override void SetDebugTagNameCount(int count) => DebugTagNameCount = count;
        public override void SetDebugTagNameDataOffset(uint offset) => DebugTagNameDataOffset = offset;
        public override void SetDebugTagNameDataSize(int size) => DebugTagNameDataSize = size;
        public override void SetDebugTagNameIndexOffset(uint offset) => DebugTagNameIndexOffset = offset;
        public override void SetRealtimeChecksum(uint checksum) => RealtimeChecksum = checksum;
    }
}
