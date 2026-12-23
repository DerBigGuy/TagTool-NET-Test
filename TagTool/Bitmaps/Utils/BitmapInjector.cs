using System;
using System.IO;
using TagTool.Bitmaps.DDS;
using TagTool.Cache;
using TagTool.Direct3D.D3D9x;
using TagTool.Tags;
using TagTool.Tags.Resources;

namespace TagTool.Bitmaps
{
    public class BitmapInjector
    {
        public static BitmapTextureInteropResource CreateBitmapResourceFromDDS(GameCache cache, DDSFile file, BitmapImageCurve curve)
        {
            BitmapTextureInteropResource result = BitmapUtils.CreateEmptyBitmapTextureInteropResource();

            if (cache is GameCacheHaloOnlineBase)
            {
                // TODO: for cubemaps, fix mipmap order to d3d9 expected order
                result.Texture.Definition.PrimaryResourceData = new TagData(file.BitmapData);
                result.Texture.Definition.Bitmap = BitmapUtils.CreateBitmapTextureInteropDefinition(file.Header, curve);
            }
            else if (cache is GameCacheGen3)
            {
                var def = BitmapUtils.CreateBitmapTextureInteropDefinition(file.Header, curve);
                return CreateXbox360BitmapResource(file.BitmapData, def, curve);
            }
            return result;
        }

        public static BitmapTextureInteropResource CreateBitmapResourceFromBaseBitmap(GameCache cache, BaseBitmap baseBitmap)
        {
            if (cache is GameCacheGen3 && cache.Platform == CachePlatform.Original)
            {
                var def = BitmapUtils.CreateBitmapTextureInteropDefinition(baseBitmap);
                return CreateXbox360BitmapResource(baseBitmap.Data, def, baseBitmap.Curve);
            }
            return BitmapUtils.CreateBitmapTextureInteropResource(baseBitmap);
        }

        private static BitmapTextureInteropResource CreateXbox360BitmapResource(byte[] ddsData, BitmapTextureInteropDefinition def, BitmapImageCurve curve)
        {
            var result = BitmapUtils.CreateEmptyBitmapTextureInteropResource();
            int xboxFormat = GetXbox360LinearD3DFormat(def.Format, curve);
            def.D3DFormat = xboxFormat;
            def.HighResInSecondaryResource = 0;

            byte[] xboxData = PackXbox360LinearTextureData(ddsData, def, xboxFormat);
            result.Texture.Definition.PrimaryResourceData = new TagData(xboxData) { AddressType = CacheAddressType.Data };
            result.Texture.Definition.SecondaryResourceData = new TagData { AddressType = CacheAddressType.SecondaryData };
            result.Texture.Definition.Bitmap = def;
            return result;
        }

        private static int GetXbox360LinearD3DFormat(BitmapFormat format, BitmapImageCurve curve)
        {
            int sign = D3D9xGPU.GPUSIGN_ALL_UNSIGNED();
            int numFmt = (int)D3D9xGPU.GPUNUMFORMAT.GPUNUMFORMAT_FRACTION;
            int d3dFormat = format switch
            {
                BitmapFormat.Dxt1 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_DXT1,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ARGB()),
                BitmapFormat.Dxt3 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_DXT2_3,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ARGB()),
                BitmapFormat.Dxt5 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_DXT4_5,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ARGB()),
                BitmapFormat.Dxn => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_DXN,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_OOGR()),
                BitmapFormat.A8R8G8B8 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_8_8_8_8,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN32,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ARGB()),
                BitmapFormat.X8R8G8B8 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_8_8_8_8,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN32,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ORGB()),
                BitmapFormat.R5G6B5 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_5_6_5,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ORGB()),
                BitmapFormat.A4R4G4B4 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_4_4_4_4,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ARGB()),
                BitmapFormat.A8 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_8,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_NONE,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_RZZZ()),
                BitmapFormat.Y8 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_8,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_NONE,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_ORRR()),
                BitmapFormat.A8Y8 => D3D9xTypes.MAKED3DFMT(
                    (int)D3D9xGPU.GPUTEXTUREFORMAT.GPUTEXTUREFORMAT_8_8,
                    (int)D3D9xGPU.GPUENDIAN.GPUENDIAN_8IN16,
                    0, sign, numFmt, D3D9xGPU.GPUSWIZZLE_GRRR()),
                _ => throw new NotSupportedException($"Unsupported Xbox 360 bitmap format: {format}")
            };

            if (curve == BitmapImageCurve.sRGB)
                d3dFormat = D3D9xTypes.MAKESRGBFMT(d3dFormat);

            return d3dFormat;
        }

        private static byte[] PackXbox360LinearTextureData(byte[] ddsData, BitmapTextureInteropDefinition def, int d3dFormat)
        {
            var gpuFormat = XboxGraphics.XGGetGpuFormat(d3dFormat);
            uint bpp = XboxGraphics.XGBitsPerPixelFromGpuFormat(gpuFormat);
            XboxGraphics.XGGetBlockDimensions(gpuFormat, out uint blockW, out uint blockH);
            uint texelPitch = (blockW * blockH * bpp) >> 3;
            uint textureType = XboxBitmapUtils.GetXboxBitmapD3DTextureType(def);
            int mipCount = Math.Max(1, (int)def.MipmapCount);
            int layerCount = def.BitmapType == BitmapType.CubeMap ? 6 : Math.Max(1, (int)def.Depth);

            using var outStream = new MemoryStream();
            int srcOffset = 0;

            for (int level = 0; level < mipCount; level++)
            {
                uint levelW = (uint)Math.Max(1, def.Width >> level);
                uint levelH = (uint)Math.Max(1, def.Height >> level);
                uint levelD = def.BitmapType == BitmapType.Texture3D ? (uint)Math.Max(1, def.Depth >> level) : 1u;

                uint srcBlocksW = (levelW + blockW - 1) / blockW;
                uint srcBlocksH = (levelH + blockH - 1) / blockH;
                uint srcRowBytes = srcBlocksW * texelPitch;

                uint alignedW = levelW;
                uint alignedH = levelH;
                uint alignedD = levelD;
                uint alignedSize = TagTool.Direct3D.D3D9x.D3D.AlignTextureDimensions(ref alignedW, ref alignedH, ref alignedD, bpp, gpuFormat, textureType, isTiled: false);
                uint dstRowBytes = (alignedW / blockW) * texelPitch;

                int slices = def.BitmapType == BitmapType.Texture3D ? (int)levelD : layerCount;
                for (int slice = 0; slice < slices; slice++)
                {
                    byte[] sliceBuf = new byte[alignedSize];
                    for (uint row = 0; row < srcBlocksH; row++)
                    {
                        int copyLen = (int)Math.Min(srcRowBytes, Math.Max(0, ddsData.Length - srcOffset));
                        if (copyLen > 0)
                            Buffer.BlockCopy(ddsData, srcOffset, sliceBuf, (int)(row * dstRowBytes), copyLen);
                        srcOffset += (int)srcRowBytes;
                    }

                    XboxGraphics.XGEndianSwapSurface(d3dFormat, sliceBuf);
                    outStream.Write(sliceBuf, 0, sliceBuf.Length);
                }
            }

            return outStream.ToArray();
        }
    }
}
