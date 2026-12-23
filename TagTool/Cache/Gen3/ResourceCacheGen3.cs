using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using TagTool.BlamFile;
using TagTool.Cache.Resources;
using TagTool.Common;
using TagTool.Extensions;
using TagTool.Geometry;
using TagTool.IO;
using TagTool.Serialization;
using TagTool.Tags;
using TagTool.Tags.Resources;

namespace TagTool.Cache.Gen3
{
    public class ResourceCacheGen3 : ResourceCache
    {
        public bool isLoaded;
        public ResourceGestalt ResourceGestalt;
        public ResourceLayoutTable ResourceLayoutTable;
        public GameCacheGen3 Cache;
        public ResourcePageLruvCache ResourcePageCache;

        /// <summary>
        /// When true and the layout table contains a compression codec definition, newly written pages are raw-Deflate compressed.
        /// Defaults to false (uncompressed pages) for maximum Xbox 360 hardware and emulator compatibility.
        /// </summary>
        public bool CompressResources = false;

        private bool _layoutEmbeddedInGestalt;

        public ResourceCacheGen3(GameCacheGen3 cache, bool load = false)
        {
            isLoaded = false;
            Cache = cache;
            ResourcePageCache = new ResourcePageLruvCache(2L * 1024 * 1024 * 1024); // 2GB;

            if (load)
                LoadResourceCache();
        }

        public void LoadResourceCache()
        {
            var sectionTable = Cache.BaseMapFile.Header.GetSectionTable();

            // means resources but no tags, campaign.map for example. The resource section only contains pages for resources
            if (Cache.Version > CacheVersion.Halo3Beta && sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.TagSection].Size == 0)
                return;

            // If no zone global tag exists, there is no resource metadata to load
            if (!Cache.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("zone"), out var zoneTag) || zoneTag == null)
                return;

            // On older/read-only cases with zero resource section and no play/zone, bail out cleanly
            if (Cache.Version > CacheVersion.Halo3Beta &&
                sectionTable.OriginalSectionBounds[(int)CacheFileSectionType.ResourceSection].Size == 0 &&
                !Cache.IsWritable)
                return;

            using (var cacheStream = Cache.OpenCacheRead())
            {
                ResourceGestalt = Cache.Deserialize<ResourceGestalt>(cacheStream, zoneTag);

                if (ResourceGestalt.LayoutTable != null &&
                    ResourceGestalt.LayoutTable.Sections != null &&
                    ResourceGestalt.LayoutTable.Sections.Count > 0)
                {
                    ResourceLayoutTable = ResourceGestalt.LayoutTable;
                    _layoutEmbeddedInGestalt = true;
                }
                else if (Cache.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("play"), out var playTag) && playTag != null)
                {
                    ResourceLayoutTable = Cache.Deserialize<ResourceLayoutTable>(cacheStream, playTag);
                    _layoutEmbeddedInGestalt = false;
                }
                else
                {
                    ResourceGestalt.LayoutTable ??= new ResourceLayoutTable();
                    ResourceLayoutTable = ResourceGestalt.LayoutTable;
                    _layoutEmbeddedInGestalt = true;
                }
            }

            EnsureResourceCollectionsInitialized();
            isLoaded = true;
        }

        private void EnsureLoaded()
        {
            if (!isLoaded)
                LoadResourceCache();

            if (!isLoaded || ResourceGestalt == null || ResourceLayoutTable == null)
                throw new InvalidOperationException("Failed to load Gen3 resource gestalt (zone) and layout table (play).");
        }

        private void EnsureResourceCollectionsInitialized()
        {
            ResourceGestalt.ResourceDefinitions ??= new List<ResourceGestalt.ResourceDefinition>();
            ResourceGestalt.InteropDefinitions ??= new List<ResourceGestalt.InteropDefinition>();
            ResourceGestalt.TagResources ??= new List<ResourceData>();
            ResourceGestalt.DefinitionData ??= Array.Empty<byte>();

            ResourceLayoutTable.CodecDefinitions ??= new List<ResourceLayoutTable.ResourceCodec>();
            ResourceLayoutTable.SharedFiles ??= new List<ResourceLayoutTable.ResourceSharedFile>();
            ResourceLayoutTable.Pages ??= new List<ResourcePage>();
            ResourceLayoutTable.SubpageTables ??= new List<ResourceSubpageTable>();
            ResourceLayoutTable.Sections ??= new List<ResourceLayoutTable.ResourceSection>();
        }

        public ResourceData GetTagResourceFromReference(TagResourceReference resourceReference)
        {
            if (!isLoaded)
                LoadResourceCache();

            if (!isLoaded || ResourceGestalt == null)
                return null;

            if (resourceReference == null)
                return null;

            if (resourceReference.Gen3ResourceID == DatumHandle.None)
                return null;

            int index = resourceReference.Gen3ResourceID.Index;
            if (index < 0 || index >= ResourceGestalt.TagResources.Count)
                return null;

            return ResourceGestalt.TagResources[index];
        }

        public bool IsResourceValid(ResourceData tagResource)
        {
            if (tagResource == null || tagResource.ResourceTypeIndex == -1)
                return false;
            else
                return true;
        }

        public override BinkResource GetBinkResource(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "bink_resource")
                return null;
            return GetResourceDefinition<BinkResource>(resourceReference);
        }

        public override BitmapTextureInteropResource GetBitmapTextureInteropResource(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "bitmap_texture_interop_resource")
                return null;
            return GetResourceDefinition<BitmapTextureInteropResource>(resourceReference);
        }

        public override BitmapTextureInterleavedInteropResource GetBitmapTextureInterleavedInteropResource(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "bitmap_texture_interleaved_interop_resource")
                return null;
            return GetResourceDefinition<BitmapTextureInterleavedInteropResource>(resourceReference);
        }

        public override RenderGeometryApiResourceDefinition GetRenderGeometryApiResourceDefinition(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "render_geometry_api_resource_definition")
                return null;
            return GetResourceDefinition<RenderGeometryApiResourceDefinition>(resourceReference);
        }

        public override SoundResourceDefinition GetSoundResourceDefinition(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource))
                return null;

            Memory<byte> primaryResourceData = GetPrimaryResource(resourceReference.Gen3ResourceID);
            Memory<byte> secondaryResourceData = GetSecondaryResource(resourceReference.Gen3ResourceID);

            if (primaryResourceData.IsEmpty)
                primaryResourceData = new byte[0];

            if (secondaryResourceData.IsEmpty)
                secondaryResourceData = new byte[0];

            //
            // Reorganize primary and secondary resources into a single contiguous data[]
            //

            byte[] data = new byte[primaryResourceData.Length + secondaryResourceData.Length];

            if (data.Length == 0)
                return null;

            var primarySubPageTable = GetPrimarySubpageTable(resourceReference.Gen3ResourceID);
            var secondarySubPageTable = GetSecondarySubpageTable(resourceReference.Gen3ResourceID);

            if (primarySubPageTable == null)
                return null;

            var primaryRunningOffset = 0;
            foreach (var subPage in primarySubPageTable.Subpages)
            {
                primaryResourceData.CopyTo(primaryRunningOffset, data, subPage.Offset, subPage.Size);
                primaryRunningOffset += subPage.Size;
            }

            if (secondarySubPageTable != null && secondaryResourceData.Length > 0)
            {
                var secondaryRunningOffset = 0;
                foreach (var subPage in secondarySubPageTable.Subpages)
                {
                    secondaryResourceData.CopyTo(secondaryRunningOffset, data, subPage.Offset, subPage.Size);
                    secondaryRunningOffset += subPage.Size;
                }
            }

            // does not exist in gen3, create one.
            var resourceDef = new SoundResourceDefinition
            {
                Data = new TagData(data)
            };
            return resourceDef;
        }

        public override ModelAnimationTagResource GetModelAnimationTagResource(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "model_animation_tag_resource")
                return null;
            return GetResourceDefinition<ModelAnimationTagResource>(resourceReference);
        }

        public override StructureBspTagResources GetStructureBspTagResources(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "structure_bsp_tag_resources")
                return null;
            // extra step for bsp resources
            if (ResourceLayoutTable.Sections[tagResource.SegmentIndex].RequiredPageIndex == -1)
                return null;
            return GetResourceDefinition<StructureBspTagResources>(resourceReference);
        }

        public override StructureBspCacheFileTagResources GetStructureBspCacheFileTagResources(TagResourceReference resourceReference)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource) || GetResourceTypeName(tagResource) != "structure_bsp_cache_file_tag_resources")
                return null;
            // extra step for bsp resources
            if (ResourceLayoutTable.Sections[tagResource.SegmentIndex].RequiredPageIndex == -1)
                return null;
            return GetResourceDefinition<StructureBspCacheFileTagResources>(resourceReference);
        }

        public override Tags.Resources.Gen4.BitmapTextureInteropResource GetBitmapTextureInteropResourceGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }
        public override Tags.Resources.Gen4.ModelAnimationTagResource GetModelAnimationTagResourceGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }
        public override Tags.Resources.Gen4.CollisionModelResource GetCollisionModelResourceGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }
        public override Tags.Resources.Gen4.RenderGeometryApiResourceDefinition GetRenderGeometryApiResourceDefinitionGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }
        public override Tags.Resources.Gen4.StructureBspTagResources GetStructureBspTagResourcesGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }
        public override Tags.Resources.Gen4.StructureBspCacheFileTagResources GetStructureBspCacheFileTagResourcesGen4(TagResourceReference resourceReference)
        {
            throw new NotImplementedException();
        }

        #region Resource Creation & Replacement

        public override TagResourceReference CreateBinkResource(BinkResource binkResourceDefinition)
        {
            return CreateResourceInternal(binkResourceDefinition, "bink_resource");
        }

        public override TagResourceReference CreateRenderGeometryApiResource(RenderGeometryApiResourceDefinition renderGeometryDefinition)
        {
            return CreateResourceInternal(renderGeometryDefinition, "render_geometry_api_resource_definition");
        }

        public override TagResourceReference CreateModelAnimationGraphResource(ModelAnimationTagResource modelAnimationGraphDefinition)
        {
            return CreateResourceInternal(modelAnimationGraphDefinition, "model_animation_tag_resource");
        }

        public override TagResourceReference CreateBitmapInterleavedResource(BitmapTextureInterleavedInteropResource bitmapResourceDefinition)
        {
            return CreateResourceInternal(bitmapResourceDefinition, "bitmap_texture_interleaved_interop_resource");
        }

        public override TagResourceReference CreateStructureBspResource(StructureBspTagResources sbspResource)
        {
            return CreateResourceInternal(sbspResource, "structure_bsp_tag_resources");
        }

        public override TagResourceReference CreateStructureBspCacheFileResource(StructureBspCacheFileTagResources sbspCacheFileResource)
        {
            return CreateResourceInternal(sbspCacheFileResource, "structure_bsp_cache_file_tag_resources");
        }

        public override TagResourceReference CreateSoundResource(SoundResourceDefinition soundResourceDefinition)
        {
            return CreateResourceInternal(soundResourceDefinition, "sound_resource_definition");
        }

        public override TagResourceReference CreateBitmapResource(BitmapTextureInteropResource bitmapResourceDefinition)
        {
            return CreateResourceInternal(bitmapResourceDefinition, "bitmap_texture_interop_resource");
        }

        public override void ReplaceResource(TagResourceReference resourceReference, object resourceDefinition)
        {
            Cache.EnsureWritable();
            EnsureLoaded();

            if (resourceReference == null || resourceReference.Gen3ResourceID == DatumHandle.None)
                throw new ArgumentException("Invalid Gen3 TagResourceReference.", nameof(resourceReference));
            if (resourceDefinition == null)
                throw new ArgumentNullException(nameof(resourceDefinition));

            int resourceIndex = resourceReference.Gen3ResourceID.Index;
            if (resourceIndex < 0 || resourceIndex >= ResourceGestalt.TagResources.Count)
                throw new ArgumentOutOfRangeException(nameof(resourceReference), $"Resource index {resourceIndex} is out of range.");

            var existingResource = ResourceGestalt.TagResources[resourceIndex];

            SerializeResourceDefinition(
                resourceDefinition,
                out byte[] definitionData,
                out byte[] primaryData,
                out byte[] secondaryData,
                out CacheAddress mainStructOffset,
                out List<ResourceFixupLocation> fixups,
                out List<ResourceInteropLocation> interops);

            using var stream = Cache.OpenCacheReadWrite();

            short primaryPageIndex = WriteResourcePage(stream, primaryData);
            short secondaryPageIndex = WriteResourcePage(stream, secondaryData);
            short primarySizeIndex = AddSubpageTable(primaryData?.Length ?? 0);
            short secondarySizeIndex = AddSubpageTable(secondaryData?.Length ?? 0);

            var segment = new ResourceLayoutTable.ResourceSection
            {
                RequiredPageIndex = primaryPageIndex,
                OptionalPageIndex = secondaryPageIndex,
                RequiredSegmentOffset = primaryPageIndex != -1 ? 0 : -1,
                OptionalSegmentOffset = secondaryPageIndex != -1 ? 0 : -1,
                RequiredSizeIndex = primarySizeIndex,
                OptionalSizeIndex = secondarySizeIndex
            };
            ResourceLayoutTable.Sections.Add(segment);
            short segmentIndex = (short)(ResourceLayoutTable.Sections.Count - 1);

            AppendDefinitionData(definitionData, out int defOffset, out int defLength);

            var flags = ResourceData.ResourceDataFlags.Invalid;
            if (primaryPageIndex != -1)
                flags |= ResourceData.ResourceDataFlags.HasPageableData;
            if (secondaryPageIndex != -1)
                flags |= ResourceData.ResourceDataFlags.HasOptionalData;

            existingResource.DefinitionDataAlignmentBits = (sbyte)(defLength > 0 ? 4 : 0);
            existingResource.DefinitionDataOffset = defOffset;
            existingResource.DefinitionDataLength = defLength;
            existingResource.SecondaryFixupInformationOffset = -1;
            existingResource.Flags = flags;
            existingResource.SegmentIndex = segmentIndex;
            existingResource.DefinitionAddress = mainStructOffset;
            existingResource.FixupLocations = fixups;
            existingResource.InteropLocations = interops;

            UpdateZoneManifestsForResource(resourceIndex, primaryPageIndex != -1, secondaryPageIndex != -1);
            SaveResourceMetadata(stream, saveLayout: true, saveGestalt: true);
        }

        private TagResourceReference CreateResourceInternal(object resourceDefinition, string resourceTypeName)
        {
            Cache.EnsureWritable();
            EnsureLoaded();

            if (resourceDefinition == null)
                throw new ArgumentNullException(nameof(resourceDefinition));

            int resourceTypeIndex = GetOrAddResourceDefinitionIndex(resourceTypeName, out bool addedNewString);

            SerializeResourceDefinition(
                resourceDefinition,
                out byte[] definitionData,
                out byte[] primaryData,
                out byte[] secondaryData,
                out CacheAddress mainStructOffset,
                out List<ResourceFixupLocation> fixups,
                out List<ResourceInteropLocation> interops);

            using var stream = Cache.OpenCacheReadWrite();

            if (addedNewString)
                Cache.SaveStringSection(stream);

            short primaryPageIndex = WriteResourcePage(stream, primaryData);
            short secondaryPageIndex = WriteResourcePage(stream, secondaryData);
            short primarySizeIndex = AddSubpageTable(primaryData?.Length ?? 0);
            short secondarySizeIndex = AddSubpageTable(secondaryData?.Length ?? 0);

            var segment = new ResourceLayoutTable.ResourceSection
            {
                RequiredPageIndex = primaryPageIndex,
                OptionalPageIndex = secondaryPageIndex,
                RequiredSegmentOffset = primaryPageIndex != -1 ? 0 : -1,
                OptionalSegmentOffset = secondaryPageIndex != -1 ? 0 : -1,
                RequiredSizeIndex = primarySizeIndex,
                OptionalSizeIndex = secondarySizeIndex
            };
            ResourceLayoutTable.Sections.Add(segment);
            short segmentIndex = (short)(ResourceLayoutTable.Sections.Count - 1);

            AppendDefinitionData(definitionData, out int defOffset, out int defLength);

            int resourceIndex = ResourceGestalt.TagResources.Count;
            ushort salt = AllocateResourceSalt(resourceIndex);

            var flags = ResourceData.ResourceDataFlags.Invalid;
            if (primaryPageIndex != -1)
                flags |= ResourceData.ResourceDataFlags.HasPageableData;
            if (secondaryPageIndex != -1)
                flags |= ResourceData.ResourceDataFlags.HasOptionalData;

            var resourceData = new ResourceData
            {
                ParentTag = null,
                ResourceSalt = salt,
                ResourceTypeIndex = (sbyte)resourceTypeIndex,
                DefinitionDataAlignmentBits = (sbyte)(defLength > 0 ? 4 : 0),
                DefinitionDataOffset = defOffset,
                DefinitionDataLength = defLength,
                SecondaryFixupInformationOffset = -1,
                Flags = flags,
                SegmentIndex = segmentIndex,
                DefinitionAddress = mainStructOffset,
                FixupLocations = fixups,
                InteropLocations = interops
            };

            ResourceGestalt.TagResources.Add(resourceData);

            if (ResourceGestalt.ResourceLayouts != null && ResourceGestalt.ResourceLayouts.Count == resourceIndex)
            {
                ResourceGestalt.ResourceLayouts.Add(new ResourceGestalt.ResourceLayout
                {
                    ImmediatelyRequiredResourceSize = primaryData?.Length ?? 0,
                    OptionalResourceSize = secondaryData?.Length ?? 0,
                    PageableCompressedSize = primaryPageIndex != -1 ? (int)ResourceLayoutTable.Pages[primaryPageIndex].CompressedBlockSize : 0,
                    OptionalCompressedSize = secondaryPageIndex != -1 ? (int)ResourceLayoutTable.Pages[secondaryPageIndex].CompressedBlockSize : 0,
                    GlobalZoneAttachment = ResourceGestalt.ResourceLayout.GlobalZoneAttachmentFlags.Global
                });
            }

            UpdateZoneManifestsForResource(resourceIndex, primaryPageIndex != -1, secondaryPageIndex != -1);
            SaveResourceMetadata(stream, saveLayout: true, saveGestalt: true);

            return new TagResourceReference
            {
                Gen3ResourceID = new DatumHandle(salt, (ushort)resourceIndex),
                DefinitionAddress = 0
            };
        }

        private void SerializeResourceDefinition(
            object resourceDefinition,
            out byte[] definitionData,
            out byte[] primaryData,
            out byte[] secondaryData,
            out CacheAddress mainStructOffset,
            out List<ResourceFixupLocation> fixups,
            out List<ResourceInteropLocation> interops)
        {
            // Gen3 sound resources store raw audio bytes directly in pages with an empty control definition block
            if (resourceDefinition is SoundResourceDefinition soundDef)
            {
                definitionData = Array.Empty<byte>();
                primaryData = soundDef.Data?.Data ?? Array.Empty<byte>();
                secondaryData = Array.Empty<byte>();
                mainStructOffset = new CacheAddress(CacheAddressType.Memory, 0);
                fixups = new List<ResourceFixupLocation>();
                interops = new List<ResourceInteropLocation>();
                return;
            }

            using var definitionStream = new MemoryStream();
            using var primaryStream = new MemoryStream();
            using var secondaryStream = new MemoryStream();
            using var definitionWriter = new EndianWriter(definitionStream, Cache.Endianness);
            using var primaryWriter = new EndianWriter(primaryStream, Cache.Endianness);
            using var secondaryWriter = new EndianWriter(secondaryStream, Cache.Endianness);

            var context = new ResourceDefinitionSerializationContext(
                primaryWriter,
                secondaryWriter,
                definitionWriter,
                CacheAddressType.Definition)
            {
                InteropTypeIndexResolver = ResolveInteropTypeIndex
            };

            var serializer = new ResourceSerializer(Cache.Version, Cache.Platform, Cache.Endianness);
            serializer.Serialize(context, resourceDefinition);

            definitionData = definitionStream.ToArray();
            primaryData = primaryStream.ToArray();
            secondaryData = secondaryStream.ToArray();
            mainStructOffset = context.MainStructOffset;
            fixups = context.FixupLocations;
            interops = context.InteropLocations;
        }

        private int ResolveInteropTypeIndex(Type genericType)
        {
            if (ResourceGestalt?.InteropDefinitions != null && ResourceGestalt.InteropDefinitions.Count > 0)
            {
                for (int i = 0; i < ResourceGestalt.InteropDefinitions.Count; i++)
                {
                    string name = Cache.StringTable.GetString(ResourceGestalt.InteropDefinitions[i].Name) ?? "";
                    if (genericType == typeof(VertexBufferDefinition) && name.Contains("vertex_buffer", StringComparison.OrdinalIgnoreCase))
                        return i;
                    if (genericType == typeof(IndexBufferDefinition) && name.Contains("index_buffer", StringComparison.OrdinalIgnoreCase))
                        return i;
                    if (genericType == typeof(BitmapTextureInterleavedInteropResource.BitmapInterleavedDefinition) && name.Contains("interleaved", StringComparison.OrdinalIgnoreCase))
                        return i;
                    if (genericType == typeof(BitmapTextureInteropResource.BitmapDefinition) &&
                        name.Contains("texture", StringComparison.OrdinalIgnoreCase) &&
                        !name.Contains("interleaved", StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            if (genericType == typeof(VertexBufferDefinition))
                return 0;
            if (genericType == typeof(IndexBufferDefinition))
                return 1;
            if (genericType == typeof(BitmapTextureInteropResource.BitmapDefinition))
                return 2;
            if (genericType == typeof(BitmapTextureInterleavedInteropResource.BitmapInterleavedDefinition))
                return 3;

            throw new NotSupportedException($"Unsupported Gen3 D3D interop type: {genericType.FullName}");
        }

        private int GetOrAddResourceDefinitionIndex(string resourceTypeName, out bool addedNewString)
        {
            addedNewString = false;

            for (int i = 0; i < ResourceGestalt.ResourceDefinitions.Count; i++)
            {
                if (Cache.StringTable.GetString(ResourceGestalt.ResourceDefinitions[i].Name) == resourceTypeName)
                    return i;
            }

            var existingId = Cache.StringTable.GetStringId(resourceTypeName);
            StringId nameId;
            if (existingId != StringId.Invalid)
            {
                nameId = existingId;
            }
            else
            {
                nameId = Cache.StringTable.AddString(resourceTypeName);
                addedNewString = true;
            }

            ResourceGestalt.ResourceDefinitions.Add(new ResourceGestalt.ResourceDefinition
            {
                GUID = new byte[16],
                DefinitionFlags = 0,
                PageableAlignmentBits = 12,
                OptionalAlignmentBits = 12,
                Name = nameId
            });

            return ResourceGestalt.ResourceDefinitions.Count - 1;
        }

        private short WriteResourcePage(Stream stream, byte[] uncompressedData)
        {
            if (uncompressedData == null || uncompressedData.Length == 0)
                return -1;

            byte[] diskData = uncompressedData;
            var codec = ResourcePage.CompressionCodec.None;

            if (CompressResources && ResourceLayoutTable.CodecDefinitions.Count > 0)
            {
                using var compressedStream = new MemoryStream();
                using (var deflate = new DeflateStream(compressedStream, CompressionLevel.Optimal, leaveOpen: true))
                {
                    deflate.Write(uncompressedData, 0, uncompressedData.Length);
                }
                byte[] candidate = compressedStream.ToArray();
                if (candidate.Length < uncompressedData.Length)
                {
                    diskData = candidate;
                    codec = ResourcePage.CompressionCodec.LZ;
                }
            }

            var (blockIndex, fileOffset) = Cache.AllocateResourceSectionSpace(stream, diskData.Length, 0x1000);
            stream.Position = fileOffset;
            stream.Write(diskData, 0, diskData.Length);
            stream.Flush();

            var page = new ResourcePage
            {
                HeaderSaltAtRuntime = 0,
                XboxFlags = ResourcePage.XboxPageFlags.None,
                CodecIndex = codec,
                SharedCacheIndex = -1,
                SharedCacheLocationIndex = -1,
                BlockIndex = blockIndex,
                CompressedBlockSize = (uint)diskData.Length,
                UncompressedBlockSize = (uint)uncompressedData.Length,
                Checksum = Halo3Checksum.ComputeResourceChecksum(diskData),
                ResourceReferenceCount = 1,
                StreamingSublocationTableIndex = -1
            };

            ResourceLayoutTable.Pages.Add(page);
            short pageIndex = (short)(ResourceLayoutTable.Pages.Count - 1);
            ResourcePageCache.AddPage(pageIndex, uncompressedData);
            return pageIndex;
        }

        private short AddSubpageTable(int totalSize)
        {
            if (totalSize <= 0)
                return -1;

            var subpageTable = new ResourceSubpageTable
            {
                TotalSize = totalSize,
                Subpages = new List<ResourceSubpageTable.ResourceSubpage>
                {
                    new ResourceSubpageTable.ResourceSubpage
                    {
                        Offset = 0,
                        Size = totalSize
                    }
                }
            };

            ResourceLayoutTable.SubpageTables.Add(subpageTable);
            return (short)(ResourceLayoutTable.SubpageTables.Count - 1);
        }

        private void AppendDefinitionData(byte[] definitionData, out int offset, out int length)
        {
            if (definitionData == null || definitionData.Length == 0)
            {
                offset = 0;
                length = 0;
                return;
            }

            byte[] current = ResourceGestalt.DefinitionData ?? Array.Empty<byte>();
            int alignedStart = (current.Length + 0xF) & ~0xF;
            byte[] grown = new byte[alignedStart + definitionData.Length];
            if (current.Length > 0)
                Buffer.BlockCopy(current, 0, grown, 0, current.Length);
            Buffer.BlockCopy(definitionData, 0, grown, alignedStart, definitionData.Length);

            ResourceGestalt.DefinitionData = grown;
            offset = alignedStart;
            length = definitionData.Length;
        }

        private static ushort AllocateResourceSalt(int resourceIndex)
        {
            ushort salt = (ushort)(0x8001 + (resourceIndex & 0x7FFE));
            if (salt == 0 || salt == 0xFFFF)
                salt = 0x8001;
            return salt;
        }

        private void UpdateZoneManifestsForResource(int resourceIndex, bool hasPrimary, bool hasSecondary)
        {
            if (ResourceGestalt == null)
                return;

            static void GrowIfPresent(TagBlockBitVector vector, int bitIndex)
            {
                if (vector?.BitFields == null || vector.BitFields.Count == 0)
                    return;
                int wordIndex = bitIndex >> 5;
                while (vector.BitFields.Count <= wordIndex)
                    vector.BitFields.Add(new TagBlockBitVector.BitField());
            }

            static void SetBit(TagBlockBitVector vector, int bitIndex)
            {
                if (vector == null)
                    return;
                vector.BitFields ??= new List<TagBlockBitVector.BitField>();
                int wordIndex = bitIndex >> 5;
                while (vector.BitFields.Count <= wordIndex)
                    vector.BitFields.Add(new TagBlockBitVector.BitField());
                int mask = 1 << (bitIndex & 31);
                vector.BitFields[wordIndex].Bits |= (TagBlockBitVector.BitField.BitVector)mask;
            }

            void GrowManifestList(List<ResourceGestalt.ZoneManifest> manifests, bool activate)
            {
                if (manifests == null)
                    return;

                foreach (var manifest in manifests)
                {
                    if (manifest == null)
                        continue;

                    GrowIfPresent(manifest.RequiredResourceBits, resourceIndex);
                    GrowIfPresent(manifest.DeferredResourceBits, resourceIndex);
                    GrowIfPresent(manifest.OptionalResourceBits, resourceIndex);
                    GrowIfPresent(manifest.StreamedResourceBits, resourceIndex);

                    if (activate)
                    {
                        if (hasPrimary)
                            SetBit(manifest.RequiredResourceBits, resourceIndex);
                        if (hasSecondary)
                            SetBit(manifest.OptionalResourceBits, resourceIndex);
                    }
                }
            }

            GrowManifestList(ResourceGestalt.GlobalZoneManifests, activate: true);
            GrowManifestList(ResourceGestalt.ExpectedZoneManifests, activate: true);
            GrowManifestList(ResourceGestalt.FullyPopulatedZoneManifests, activate: true);
            GrowManifestList(ResourceGestalt.DesignerZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.HsZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.UnattachedDesignerZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.DvdForbiddenZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.DvdAlwaysStreamingZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.DefaultBspZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.StaticBspZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.DynamicBspZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.CinematicZoneManifests, activate: false);
            GrowManifestList(ResourceGestalt.ZonesOnlyZoneSetManifests, activate: false);
        }

        internal void BindResourceOwners(Stream stream, CachedTagGen3 ownerTag, List<TagResourceReference> resourceRefs)
        {
            if (!isLoaded || ResourceGestalt == null || ownerTag == null || resourceRefs == null || resourceRefs.Count == 0)
                return;

            bool modified = false;
            foreach (var resRef in resourceRefs)
            {
                if (resRef == null || resRef.Gen3ResourceID == DatumHandle.None)
                    continue;

                int idx = resRef.Gen3ResourceID.Index;
                if (idx < 0 || idx >= ResourceGestalt.TagResources.Count)
                    continue;

                var resourceData = ResourceGestalt.TagResources[idx];
                if (resourceData != null && resourceData.ParentTag == null)
                {
                    resourceData.ParentTag = ownerTag;
                    modified = true;
                }
            }

            if (!modified)
                return;

            // Mark owner tag active in GlobalZoneManifests if present
            if (ResourceGestalt.GlobalZoneManifests != null)
            {
                int ownerIdx = ownerTag.Index;
                int wordIndex = ownerIdx >> 5;
                int mask = 1 << (ownerIdx & 31);

                foreach (var manifest in ResourceGestalt.GlobalZoneManifests)
                {
                    if (manifest == null)
                        continue;

                    if (manifest.ActiveResourceOwners?.BitFields != null && manifest.ActiveResourceOwners.BitFields.Count > 0)
                    {
                        while (manifest.ActiveResourceOwners.BitFields.Count <= wordIndex)
                            manifest.ActiveResourceOwners.BitFields.Add(new TagBlockBitVector.BitField());
                        manifest.ActiveResourceOwners.BitFields[wordIndex].Bits |= (TagBlockBitVector.BitField.BitVector)mask;
                    }

                    if (manifest.TopLevelResourceOwners?.BitFields != null && manifest.TopLevelResourceOwners.BitFields.Count > 0)
                    {
                        while (manifest.TopLevelResourceOwners.BitFields.Count <= wordIndex)
                            manifest.TopLevelResourceOwners.BitFields.Add(new TagBlockBitVector.BitField());
                        manifest.TopLevelResourceOwners.BitFields[wordIndex].Bits |= (TagBlockBitVector.BitField.BitVector)mask;
                    }
                }
            }

            SaveResourceMetadata(stream, saveLayout: false, saveGestalt: true);
        }

        internal void SaveResourceMetadata(Stream stream, bool saveLayout, bool saveGestalt)
        {
            if (_layoutEmbeddedInGestalt)
            {
                ResourceGestalt.LayoutTable = ResourceLayoutTable;
                if (saveLayout || saveGestalt)
                {
                    var zoneTag = Cache.TagCacheGen3.GlobalInstances[new Tag("zone")];
                    Cache.Serialize(stream, zoneTag, ResourceGestalt);
                }
            }
            else
            {
                if (saveLayout && Cache.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("play"), out var playTag) && playTag != null)
                    Cache.Serialize(stream, playTag, ResourceLayoutTable);

                if (saveGestalt && Cache.TagCacheGen3.GlobalInstances.TryGetValue(new Tag("zone"), out var zoneTag) && zoneTag != null)
                    Cache.Serialize(stream, zoneTag, ResourceGestalt);
            }
        }

        #endregion

        private string GetResourceTypeName(ResourceData tagResource)
        {
            return Cache.StringTable.GetString(ResourceGestalt.ResourceDefinitions[tagResource.ResourceTypeIndex].Name);
        }

        private void ApplyResourceDefinitionFixups(ResourceData tagResource, byte[] resourceDefinitionData)
        {
            using (var resourceDefinitionStream = new MemoryStream(resourceDefinitionData))
            using (var fixupWriter = new EndianWriter(resourceDefinitionStream, Cache.Endianness))
            {
                for (int i = 0; i < tagResource.FixupLocations.Count; i++)
                {
                    var fixup = tagResource.FixupLocations[i];
                    fixupWriter.Seek((int)fixup.BlockOffset, SeekOrigin.Begin);
                    fixupWriter.Write(fixup.Address.Value);
                }
            }
        }

        public override object GetResourceDefinition(TagResourceReference resourceReference, Type definitionType)
        {
            var tagResource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(tagResource))
                return null;

            byte[] resourceDefinitionData = new byte[tagResource.DefinitionDataLength];
            Array.Copy(ResourceGestalt.DefinitionData, tagResource.DefinitionDataOffset, resourceDefinitionData, 0, tagResource.DefinitionDataLength);

            ApplyResourceDefinitionFixups(tagResource, resourceDefinitionData);

            Memory<byte> primaryResourceData = GetPrimaryResource(resourceReference.Gen3ResourceID);
            Memory<byte> secondaryResourceData = GetSecondaryResource(resourceReference.Gen3ResourceID);

            if (primaryResourceData.IsEmpty)
                primaryResourceData = new byte[0];

            if (secondaryResourceData.IsEmpty)
                secondaryResourceData = new byte[0];

            using (var definitionDataStream = new MemoryStream(resourceDefinitionData))
            using (var dataStream = new FixedMemoryStream(primaryResourceData))
            using (var secondaryDataStream = new FixedMemoryStream(secondaryResourceData))
            using (var definitionDataReader = new EndianReader(definitionDataStream, Cache.Endianness))
            using (var dataReader = new EndianReader(dataStream, Cache.Endianness))
            using (var secondaryDataReader = new EndianReader(secondaryDataStream, Cache.Endianness))
            {
                var context = new ResourceDefinitionSerializationContext(dataReader, secondaryDataReader, definitionDataReader, tagResource.DefinitionAddress.Type);
                var deserializer = new ResourceDeserializer(Cache.Version, Cache.Platform);
                definitionDataReader.SeekTo(tagResource.DefinitionAddress.Offset);
                return deserializer.Deserialize(context, definitionType);
            }
        }

        private Memory<byte> ReadSegmentData(ResourceData resource, int pageIndex, int offset, int sizeIndex)
        {
            var page = ResourceLayoutTable.Pages[pageIndex];
            if (page.BlockIndex == uint.MaxValue || page.CompressedBlockSize == 0)
                return Memory<byte>.Empty;

            byte[] decompressed;
            if (!ResourcePageCache.TryGetPage(pageIndex, out decompressed))
            {
                decompressed = ReadPageData(resource, page);
                ResourcePageCache.AddPage(pageIndex, decompressed);
            }

            int length;
            if (sizeIndex != -1)
                length = ResourceLayoutTable.SubpageTables[sizeIndex].TotalSize;
            else
                length = decompressed.Length - offset;

            return decompressed.AsMemory(offset, length);
        }

        private ResourceSubpageTable GetPrimarySubpageTable(DatumHandle ID)
        {
            var resource = ResourceGestalt.TagResources[ID.Index];

            if (resource.SegmentIndex == -1)
                return null;

            var segment = ResourceLayoutTable.Sections[resource.SegmentIndex];

            if (segment.RequiredSizeIndex == -1)
                return null;
            else
                return ResourceLayoutTable.SubpageTables[segment.RequiredSizeIndex];
        }

        private ResourceSubpageTable GetSecondarySubpageTable(DatumHandle ID)
        {
            var resource = ResourceGestalt.TagResources[ID.Index];

            if (resource.SegmentIndex == -1)
                return null;

            var segment = ResourceLayoutTable.Sections[resource.SegmentIndex];

            if (segment.OptionalSizeIndex == -1)
                return null;
            else
                return ResourceLayoutTable.SubpageTables[segment.OptionalSizeIndex];
        }

        private Memory<byte> GetPrimaryResource(DatumHandle ID)
        {
            var resource = ResourceGestalt.TagResources[ID.Index];

            if (resource.SegmentIndex == -1)
                return null;

            var segment = ResourceLayoutTable.Sections[resource.SegmentIndex];

            if (segment.RequiredPageIndex == -1 || segment.RequiredSegmentOffset == -1)
                return null;

            if (ResourceLayoutTable.Pages[segment.RequiredPageIndex].Checksum.CRC32Value == -1)
                return null;

            return ReadSegmentData(resource, segment.RequiredPageIndex, segment.RequiredSegmentOffset, segment.RequiredSizeIndex);
        }

        private Memory<byte> GetSecondaryResource(DatumHandle ID)
        {
            var resource = ResourceGestalt.TagResources[ID.Index];

            if (resource.SegmentIndex == -1)
                return null;

            var segment = ResourceLayoutTable.Sections[resource.SegmentIndex];

            if (segment.OptionalPageIndex == -1 || segment.OptionalSegmentOffset == -1)
                return null;

            if (ResourceLayoutTable.Pages[segment.OptionalPageIndex].Checksum.CRC32Value == -1)
                return null;

            return ReadSegmentData(resource, segment.OptionalPageIndex, segment.OptionalSegmentOffset, segment.OptionalSizeIndex);
        }

        private byte[] ReadPageData(ResourceData resource, ResourcePage page)
        {
            string cacheFilePath;

            var cache = Cache;

            if (page.SharedCacheIndex != -1)
            {
                cacheFilePath = ResourceLayoutTable.SharedFiles[page.SharedCacheIndex].MapPath;
                var pathComponent = cacheFilePath.Split('\\');
                cacheFilePath = pathComponent[pathComponent.Length - 1];
                cacheFilePath = Path.Combine(Cache.Directory.FullName, cacheFilePath);

                if (cacheFilePath != Cache.CacheFile.FullName)
                    cache = OpenSharedCacheFile(cacheFilePath);
            }

            uint blockOffset = 0;
            if (page.SharedCacheIndex < 0 || (ResourceLayoutTable.SharedFiles[page.SharedCacheIndex].GlobalSharedSegmentOffset & 1) != 0)
            {
                var sectionTable = cache.BaseMapFile.Header.GetSectionTable();
                blockOffset = sectionTable.GetOffset(CacheFileSectionType.ResourceSection, page.BlockIndex);
            }
            else
            {
                blockOffset = ResourceLayoutTable.SharedFiles[page.SharedCacheIndex].BlockOffset + page.BlockIndex;
            }

            using var cacheStream = cache.OpenCacheRead();
            var pageStream = new RangeStream(cacheStream, blockOffset, page.CompressedBlockSize);

            if (page.CodecIndex == ResourcePage.CompressionCodec.None)
            {
                byte[] compressed = new byte[page.CompressedBlockSize];
                pageStream.ReadExactly(compressed);
                return compressed;
            }
            else
            {
                var decompressed = new byte[page.UncompressedBlockSize];

                using var readerDeflate = new DeflateStream(pageStream, CompressionMode.Decompress);
                readerDeflate.ReadExactly(decompressed);
                return decompressed;
            }
        }

        private GameCacheGen3 OpenSharedCacheFile(string cacheFilePath)
        {
            lock (Cache.SharedCacheFiles)
            {
                if (!Cache.SharedCacheFiles.TryGetValue(cacheFilePath, out GameCacheGen3 cache))
                {
                    var newCacheFile = new FileInfo(cacheFilePath);
                    using var newCacheReader = new EndianReader(newCacheFile.OpenRead());
                    var newMapFile = new MapFile();
                    newMapFile.Read(newCacheReader);
                    cache = Cache.SharedCacheFiles[cacheFilePath] = new GameCacheGen3(newMapFile, newCacheFile);
                }
                return cache;
            }
        }

        public override bool IsResourceValid(TagResourceReference resourceReference)
        {
            ResourceData resource = GetTagResourceFromReference(resourceReference);
            if (!IsResourceValid(resource))
                return false;

            if (resource.SegmentIndex == -1)
                return false;

            var segment = ResourceLayoutTable.Sections[resource.SegmentIndex];

            return resource.DefinitionDataLength > 0 || segment.RequiredPageIndex != -1 || segment.OptionalPageIndex != -1;
        }
    }
}
