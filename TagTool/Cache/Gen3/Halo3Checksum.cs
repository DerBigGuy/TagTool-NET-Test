using System;
using System.IO;
using System.Security.Cryptography;
using TagTool.Cache.Resources;

namespace TagTool.Cache.Gen3
{
    public static class Halo3Checksum
    {
        private static readonly uint[] CrcTable = BuildCrcTable();

        private static uint[] BuildCrcTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int j = 0; j < 8; j++)
                {
                    c = (c & 1) != 0 ? (c >> 1) ^ 0xEDB88320u : (c >> 1);
                }
                table[i] = c;
            }
            return table;
        }

        /// <summary>
        /// Computes Bungie's Halo 3 crc_checksum_buffer (IEEE 802.3 polynomial, initial 0xFFFFFFFF, no final XOR).
        /// </summary>
        public static uint ComputeCrc32(ReadOnlySpan<byte> data, uint seed = 0xFFFFFFFFu)
        {
            uint crc = seed;
            for (int i = 0; i < data.Length; i++)
            {
                crc = (crc >> 8) ^ CrcTable[(crc ^ data[i]) & 0xFF];
            }
            return crc;
        }

        /// <summary>
        /// Computes Halo 3's compute_realtime_checksum (XOR fold of all 32-bit words).
        /// </summary>
        public static uint ComputeRealtimeChecksum(Stream stream, long offset, long length)
        {
            long savedPos = stream.Position;
            try
            {
                stream.Position = offset;
                uint xor = 0;
                byte[] buffer = new byte[64 * 1024];
                long remaining = length & ~3L;
                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buffer.Length, remaining);
                    int read = stream.Read(buffer, 0, toRead);
                    if (read <= 0)
                        break;
                    int alignedRead = read & ~3;
                    for (int i = 0; i < alignedRead; i += 4)
                    {
                        uint word = ((uint)buffer[i] << 24)
                            | ((uint)buffer[i + 1] << 16)
                            | ((uint)buffer[i + 2] << 8)
                            | buffer[i + 3];
                        xor ^= word;
                    }
                    remaining -= alignedRead;
                }
                return xor;
            }
            finally
            {
                stream.Position = savedPos;
            }
        }

        /// <summary>
        /// Populates a Gen3 ResourceChecksum (CRC32 + entire/first-1KB/last-1KB SHA-1 hashes).
        /// </summary>
        public static ResourcePage.ResourceChecksum ComputeResourceChecksum(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                return new ResourcePage.ResourceChecksum
                {
                    CRC32Value = 0,
                    EntireBufferHash = new byte[20],
                    FirstChunkHash = new byte[20],
                    LastChunkHash = new byte[20]
                };
            }

            uint crc = ComputeCrc32(data);
            // TagTool treats CRC32Value == -1 as invalid/empty page sentinel.
            if (crc == 0xFFFFFFFFu)
                crc = 0;

            int chunkLen = Math.Min(data.Length, 0x400);
            byte[] entireHash = SHA1.HashData(data);
            byte[] firstHash = SHA1.HashData(data.AsSpan(0, chunkLen));
            byte[] lastHash = SHA1.HashData(data.AsSpan(data.Length - chunkLen, chunkLen));

            return new ResourcePage.ResourceChecksum
            {
                CRC32Value = (int)crc,
                EntireBufferHash = entireHash,
                FirstChunkHash = firstHash,
                LastChunkHash = lastHash
            };
        }
    }
}
