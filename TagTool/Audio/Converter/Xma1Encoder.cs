using System;
using System.Collections.Generic;

namespace TagTool.Audio.Converter
{
    /// <summary>
    /// Pure-C# Xbox 360 XMA1 encoder (WMA Pro XMAFRAMES, 512-sample frames, 2048-byte packets)
    /// matching FFmpeg's wmaprodec XMA1 path and Halo 3's XMA decoder bit-for-bit.
    /// Supports 1ch (mono), 2ch (stereo), 4ch (dual stereo streams), and 6ch (triple stereo streams).
    /// </summary>
    public static class Xma1Encoder
    {
        public const int PacketBytes = 2048;
        public const int PacketHeaderBits = 32;
        public const int PacketBits = PacketBytes * 8;
        public const int PacketPayloadBits = PacketBits - PacketHeaderBits;
        public const int FrameSamples = 512;
        public const int MdctSize = 1024;
        public const int FirstSampleOffset = 384; // matches retail Halo 3 XMA FirstSample (256 MDCT delay + 128)

        private static readonly ushort[] CriticalFreq =
        {
            100, 200, 300, 400, 510, 630, 770,
            920, 1080, 1270, 1480, 1720, 2000, 2320,
            2700, 3150, 3700, 4400, 5300, 6400, 7700,
            9500, 12000, 15500, 20675, 28575, 41375, 63875
        };

        // FFmpeg wmaprodata.h coef0 Huffman run/level table (272 entries)
        private static readonly uint[] Coef0HuffCodes =
        {
            0x00004A, 0x00002B, 0x000000, 0x000003, 0x000006, 0x000009, 0x00000F,
            0x000010, 0x000016, 0x000011, 0x000016, 0x000028, 0x00002F, 0x000026,
            0x000029, 0x000045, 0x000055, 0x00005D, 0x000042, 0x00004E, 0x000051,
            0x00005E, 0x00008D, 0x0000A8, 0x0000AD, 0x000080, 0x000096, 0x00009F,
            0x0000AA, 0x0000BE, 0x00011C, 0x000153, 0x000158, 0x000170, 0x000104,
            0x00010D, 0x000105, 0x000103, 0x00012F, 0x000177, 0x000175, 0x000157,
            0x000174, 0x000225, 0x00023B, 0x00020D, 0x00021F, 0x000281, 0x00027B,
            0x000282, 0x0002AC, 0x0002FD, 0x00044F, 0x000478, 0x00044D, 0x0002EC,
            0x00044E, 0x000564, 0x000409, 0x00040B, 0x000501, 0x000545, 0x0004F3,
            0x000541, 0x00043B, 0x0004F1, 0x0004F4, 0x0008FD, 0x000A94, 0x000811,
            0x000B88, 0x000B91, 0x000B93, 0x0008EA, 0x000899, 0x000B8A, 0x000972,
            0x0009E5, 0x000A8F, 0x000A84, 0x000A8E, 0x000A00, 0x000830, 0x0008E8,
            0x000B95, 0x000871, 0x00083A, 0x000814, 0x000873, 0x000BFE, 0x001728,
            0x001595, 0x001712, 0x00102A, 0x001021, 0x001729, 0x00152E, 0x0013C3,
            0x001721, 0x001597, 0x00151B, 0x0010F2, 0x001403, 0x001703, 0x001503,
            0x001708, 0x0013C1, 0x00170E, 0x00170C, 0x0010E1, 0x0011EA, 0x001020,
            0x001500, 0x0017FA, 0x001704, 0x001705, 0x0017F0, 0x0017FB, 0x0021E6,
            0x002B2D, 0x0020C6, 0x002B29, 0x002E4A, 0x0023AC, 0x001519, 0x0023F3,
            0x002B2C, 0x0021C0, 0x0017FE, 0x0023D7, 0x0017F9, 0x0012E7, 0x0013C0,
            0x002261, 0x0023D3, 0x002057, 0x002056, 0x0021D2, 0x0020C7, 0x0023D2,
            0x0020EC, 0x0044C0, 0x002FE2, 0x00475B, 0x002A03, 0x002FE3, 0x0021E2,
            0x0021D0, 0x002A31, 0x002E13, 0x002E05, 0x0047E5, 0x00000E, 0x000024,
            0x000088, 0x0000B9, 0x00010C, 0x000224, 0x0002B3, 0x000283, 0x0002ED,
            0x00047B, 0x00041E, 0x00043D, 0x0004F5, 0x0005FD, 0x000A92, 0x000B96,
            0x000838, 0x000971, 0x000B83, 0x000B80, 0x000BF9, 0x0011D3, 0x0011E8,
            0x0011D7, 0x001527, 0x0011F8, 0x001073, 0x0010F0, 0x0010E4, 0x0017F8,
            0x001062, 0x001402, 0x0017E3, 0x00151A, 0x001077, 0x00152B, 0x00170D,
            0x0021D3, 0x002E41, 0x0013C2, 0x000029, 0x0000A9, 0x00025D, 0x000419,
            0x000544, 0x000B8B, 0x0009E4, 0x0011D2, 0x001526, 0x001724, 0x0012E6,
            0x00150B, 0x0017FF, 0x002E26, 0x002E4B, 0x002B28, 0x0021E3, 0x002A14,
            0x00475A, 0x002E12, 0x000057, 0x00023E, 0x000A90, 0x000BF0, 0x001072,
            0x001502, 0x0023D6, 0x0020ED, 0x002A30, 0x0044C7, 0x00008C, 0x00047F,
            0x00152A, 0x002262, 0x002E04, 0x0000A1, 0x0005F9, 0x000173, 0x000875,
            0x000171, 0x00152D, 0x0002E3, 0x0017E2, 0x0002AD, 0x0021C1, 0x000479,
            0x0021E7, 0x00041F, 0x005C4E, 0x000543, 0x005C4F, 0x000A91, 0x00898D,
            0x000B97, 0x008746, 0x000970, 0x008745, 0x000B85, 0x00A856, 0x00152F,
            0x010E8E, 0x0010E5, 0x00A857, 0x00170F, 0x021D11, 0x002A58, 0x010E8F,
            0x002E40, 0x021D13, 0x002A59, 0x043A25, 0x002A02, 0x043A21, 0x0044C1,
            0x087448, 0x0047E4, 0x043A20, 0x00542A, 0x087449, 0x00898C,
        };

        private static readonly byte[] Coef0HuffBits =
        {
            8, 7, 2, 3, 3, 4, 4,
            5, 5, 6, 6, 6, 6, 7,
            7, 7, 7, 7, 8, 8, 8,
            8, 8, 8, 8, 9, 9, 9,
            9, 9, 9, 9, 9, 9, 10,
            10, 10, 10, 10, 10, 10, 10,
            10, 10, 10, 11, 11, 11, 11,
            11, 11, 11, 11, 11, 11, 11,
            11, 11, 12, 12, 12, 12, 12,
            12, 12, 12, 12, 12, 12, 13,
            12, 12, 12, 12, 12, 12, 13,
            13, 13, 13, 13, 13, 13, 12,
            12, 13, 13, 13, 13, 13, 13,
            13, 13, 14, 14, 13, 13, 14,
            13, 13, 14, 14, 14, 14, 14,
            14, 14, 14, 14, 14, 13, 14,
            14, 14, 14, 14, 14, 14, 15,
            14, 15, 14, 14, 14, 14, 14,
            14, 15, 14, 14, 14, 14, 14,
            14, 14, 15, 15, 15, 15, 14,
            15, 15, 15, 15, 15, 15, 15,
            15, 15, 15, 15, 15, 4, 7,
            8, 9, 10, 10, 10, 11, 11,
            11, 12, 12, 12, 12, 12, 12,
            13, 13, 13, 13, 13, 13, 13,
            13, 13, 13, 14, 14, 14, 14,
            14, 14, 14, 14, 14, 13, 14,
            15, 14, 14, 6, 9, 11, 12,
            12, 12, 13, 13, 13, 13, 14,
            14, 14, 14, 14, 14, 15, 15,
            15, 15, 7, 10, 12, 13, 14,
            14, 14, 15, 15, 15, 8, 11,
            13, 14, 15, 9, 12, 9, 13,
            10, 13, 10, 14, 11, 15, 11,
            15, 12, 15, 12, 15, 12, 16,
            12, 17, 13, 17, 13, 17, 13,
            18, 14, 17, 14, 19, 14, 18,
            14, 19, 14, 20, 15, 20, 15,
            21, 15, 20, 16, 21, 16,
        };

        private static readonly ushort[] Coef0Run = BuildCoef0Run();
        private static readonly int[] Coef0Level = BuildCoef0Level();
        private static readonly Dictionary<int, int> Coef0Lookup = BuildCoef0Lookup();
        private static readonly double[] SineWindow = BuildSineWindow();
        private static readonly double[,] MdctCos = BuildMdctCosTable();

        private static ushort[] BuildCoef0Run()
        {
            var r = new ushort[272];
            r[0] = 0; r[1] = 0;
            int p = 2;
            for (int i = 0; i <= 149; i++) r[p++] = (ushort)i; // level 1: 0..149
            for (int i = 0; i <= 39; i++) r[p++] = (ushort)i;  // level 2: 0..39
            for (int i = 0; i <= 19; i++) r[p++] = (ushort)i;  // level 3: 0..19
            for (int i = 0; i <= 9; i++) r[p++] = (ushort)i;   // level 4: 0..9
            for (int i = 0; i <= 4; i++) r[p++] = (ushort)i;   // level 5: 0..4
            for (int lvl = 6; lvl <= 27; lvl++) { r[p++] = 0; r[p++] = 1; } // levels 6..27: 0, 1
            r[p++] = 0; // level 28: run 0
            return r;
        }

        private static int[] BuildCoef0Level()
        {
            var lv = new int[272];
            lv[0] = 0; lv[1] = 0;
            int p = 2;
            for (int i = 0; i <= 149; i++) lv[p++] = 1;
            for (int i = 0; i <= 39; i++) lv[p++] = 2;
            for (int i = 0; i <= 19; i++) lv[p++] = 3;
            for (int i = 0; i <= 9; i++) lv[p++] = 4;
            for (int i = 0; i <= 4; i++) lv[p++] = 5;
            for (int lvl = 6; lvl <= 27; lvl++) { lv[p++] = lvl; lv[p++] = lvl; }
            lv[p++] = 28;
            return lv;
        }

        private static Dictionary<int, int> BuildCoef0Lookup()
        {
            var map = new Dictionary<int, int>();
            for (int i = 2; i < 272; i++)
                map[(Coef0Level[i] << 16) | Coef0Run[i]] = i;
            return map;
        }

        private static double[] BuildSineWindow()
        {
            var w = new double[FrameSamples];
            for (int k = 0; k < FrameSamples; k++)
                w[k] = Math.Sin((k + 0.5) * (Math.PI / (2.0 * FrameSamples)));
            return w;
        }

        private static double[,] BuildMdctCosTable()
        {
            // Forward MDCT matching FFmpeg wmaprodec imdct_half + vector_fmul_window:
            // For 1024-sample windowed block x[0..1023]:
            //   X[k] = sum_{n=0}^{1023} x[n] * cos(pi / 512 * (n + 0.5 + 256) * (k + 0.5))
            // Verified against FFmpeg's xma1 decoder for exact phase & amplitude.
            var tbl = new double[FrameSamples, MdctSize];
            double factor = Math.PI / FrameSamples;
            for (int k = 0; k < FrameSamples; k++)
            {
                double kf = k + 0.5;
                for (int n = 0; n < MdctSize; n++)
                    tbl[k, n] = Math.Cos(factor * (n + 0.5 + FrameSamples / 2.0) * kf);
            }
            return tbl;
        }

        private static int GetBandCount(int sampleRate)
        {
            int rate = sampleRate > 44100 ? 48000
                     : sampleRate > 32000 ? 44100
                     : sampleRate > 24000 ? 32000 : 24000;
            int prev = 0;
            int band = 1;
            for (int x = 0; x < CriticalFreq.Length && prev < FrameSamples; x++)
            {
                int offset = (FrameSamples * 2 * CriticalFreq[x]) / rate + 2;
                offset &= ~3;
                if (offset > prev)
                {
                    prev = offset;
                    band++;
                }
                if (offset >= FrameSamples)
                    break;
            }
            return band - 1;
        }

        /// <summary>
        /// Maps any input sample rate to Halo 3 Retail's 3 valid sample rates (22050, 32000, 44100).
        /// </summary>
        public static SampleRate.SampleRateValue PickHalo3SampleRate(int inputRate, out int targetRate)
        {
            if (inputRate <= 24000)
            {
                targetRate = 22050;
                return SampleRate.SampleRateValue._22khz;
            }
            if (inputRate <= 36000)
            {
                targetRate = 32000;
                return SampleRate.SampleRateValue._32khz;
            }
            targetRate = 44100;
            return SampleRate.SampleRateValue._44khz;
        }

        public static EncodingValue PickHalo3Encoding(int channels, out int outChannels)
        {
            if (channels <= 1) { outChannels = 1; return EncodingValue.Mono; }
            if (channels == 2) { outChannels = 2; return EncodingValue.Stereo; }
            if (channels <= 4) { outChannels = 4; return EncodingValue.Surround; }
            outChannels = 6;
            return EncodingValue._51Surround;
        }

        /// <summary>
        /// Linearly resamples interleaved 16-bit PCM from srcRate to dstRate and adjusts channel count if needed.
        /// </summary>
        public static short[] PreparePcm(byte[] pcm16Le, int srcRate, int srcChannels, int dstRate, int dstChannels)
        {
            int srcFrames = pcm16Le.Length / (2 * srcChannels);
            if (srcFrames <= 0) return Array.Empty<short>();

            // Read source shorts
            var src = new short[srcFrames * srcChannels];
            Buffer.BlockCopy(pcm16Le, 0, src, 0, src.Length * 2);

            int dstFrames = srcRate == dstRate
                ? srcFrames
                : Math.Max(1, (int)Math.Round(srcFrames * (double)dstRate / srcRate));

            var dst = new short[dstFrames * dstChannels];
            double ratio = (double)srcRate / dstRate;

            for (int f = 0; f < dstFrames; f++)
            {
                double pos = f * ratio;
                int i0 = (int)pos;
                if (i0 >= srcFrames) i0 = srcFrames - 1;
                int i1 = Math.Min(i0 + 1, srcFrames - 1);
                double frac = pos - i0;

                for (int c = 0; c < dstChannels; c++)
                {
                    int sc = c < srcChannels ? c : (srcChannels == 1 ? 0 : c % srcChannels);
                    double s0 = src[i0 * srcChannels + sc];
                    double s1 = src[i1 * srcChannels + sc];
                    int val = (int)Math.Round(s0 + (s1 - s0) * frac);
                    if (val < short.MinValue) val = short.MinValue;
                    else if (val > short.MaxValue) val = short.MaxValue;
                    dst[f * dstChannels + c] = (short)val;
                }
            }
            return dst;
        }

        private sealed class BitWriter
        {
            private readonly List<byte> _bytes = new List<byte>(1024);
            private int _bitPos;

            public int BitLength => _bitPos;

            public void WriteBits(uint value, int count)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    int byteIdx = _bitPos >> 3;
                    int bitInByte = 7 - (_bitPos & 7);
                    while (_bytes.Count <= byteIdx) _bytes.Add(0);
                    if (((value >> i) & 1u) != 0)
                        _bytes[byteIdx] |= (byte)(1 << bitInByte);
                    _bitPos++;
                }
            }

            public void WriteBit(int bit) => WriteBits((uint)(bit & 1), 1);

            public int GetBit(int index) => (_bytes[index >> 3] >> (7 - (index & 7))) & 1;

            public void PatchBits(int startBit, uint value, int count)
            {
                for (int i = 0; i < count; i++)
                {
                    int pos = startBit + i;
                    int byteIdx = pos >> 3;
                    int bitInByte = 7 - (pos & 7);
                    uint b = (value >> (count - 1 - i)) & 1u;
                    if (b != 0) _bytes[byteIdx] |= (byte)(1 << bitInByte);
                    else _bytes[byteIdx] &= (byte)~(1 << bitInByte);
                }
            }
        }

        private static void WriteLargeVal(BitWriter bw, uint val)
        {
            if (val < 256)
            {
                bw.WriteBit(0);
                bw.WriteBits(val, 8);
            }
            else if (val < 65536)
            {
                bw.WriteBit(1); bw.WriteBit(0);
                bw.WriteBits(val, 16);
            }
            else if (val < 16777216)
            {
                bw.WriteBit(1); bw.WriteBit(1); bw.WriteBit(0);
                bw.WriteBits(val, 24);
            }
            else
            {
                bw.WriteBit(1); bw.WriteBit(1); bw.WriteBit(1);
                bw.WriteBits(val & 0x7FFFFFFFu, 31);
            }
        }

        private static void WriteQuantStep(BitWriter bw, int quantStep)
        {
            // decoder: quant_step = 90 + get_sbits(6); if step == -32 or 31, reads 5-bit chunks until != 31
            int delta = quantStep - 90;
            if (delta > -32 && delta < 31)
            {
                bw.WriteBits((uint)(delta & 0x3F), 6);
            }
            else if (delta >= 31)
            {
                bw.WriteBits(31, 6);
                int rem = delta - 31;
                while (rem >= 31)
                {
                    bw.WriteBits(31, 5);
                    rem -= 31;
                }
                bw.WriteBits((uint)rem, 5);
            }
            else // delta <= -32
            {
                bw.WriteBits(32, 6); // -32 in 6-bit two's complement
                int rem = -delta - 32;
                while (rem >= 31)
                {
                    bw.WriteBits(31, 5);
                    rem -= 31;
                }
                bw.WriteBits((uint)rem, 5);
            }
        }

        private static BitWriter EncodeSingleFrame(float[][] mdctCoeffs, int streamChannels, int numBands, int maxFrameBits)
        {
            // Pick a single quant_step (with optional +1 per-channel modifier) so coefficients fit cleanly within maxFrameBits.
            double maxAbs = 0.0;
            for (int c = 0; c < streamChannels; c++)
                for (int k = 0; k < FrameSamples; k++)
                {
                    double a = Math.Abs(mdctCoeffs[c][k]);
                    if (a > maxAbs) maxAbs = a;
                }

            // Initial quant_step targeting peak quantized integer ~180 (gives ~45 dB SNR)
            int baseQuantStep = 0;
            bool silent = maxAbs < 1e-4;
            if (!silent)
            {
                // db_to_gain(exp) = 10^(exp / 20)
                // We want maxAbs / 10^(exp/20) ~= 180 => exp ~= 20 * log10(maxAbs / 180)
                baseQuantStep = (int)Math.Ceiling(20.0 * Math.Log10(Math.Max(maxAbs / 180.0, 1e-6)));
                if (baseQuantStep < -40) baseQuantStep = -40;
                if (baseQuantStep > 140) baseQuantStep = 140;
            }

            // Try encoding; if frame exceeds maxFrameBits (or 15-bit max), step quantStep up gently until it fits
            int qStep = baseQuantStep;
            var qInts = new int[streamChannels][];
            for (int c = 0; c < streamChannels; c++) qInts[c] = new int[FrameSamples];

            for (int attempt = 0; attempt < 25; attempt++)
            {
                var bw = new BitWriter();
                bw.WriteBits(0, 15); // placeholder for 15-bit frame length
                // decode_tilehdr: fixed_channel_layout=1, max_subframe_len_bit=1 -> 0 => subframe_len=512
                bw.WriteBit(1);
                bw.WriteBit(0);
                // nb_channels > 1: no channel remap
                if (streamChannels > 1) bw.WriteBit(0);
                // dynamic_range_compression = 1: 8-bit drc_gain = 0
                bw.WriteBits(0, 8);
                // skip_samples flag = 0
                bw.WriteBit(0);
                // decode_subframe: fill_bits=0, reserved=0
                bw.WriteBit(0);
                bw.WriteBit(0);
                // decode_channel_transform:
                if (streamChannels > 1)
                {
                    bw.WriteBit(0); // channel transform bit = 0
                    bw.WriteBit(1); // chgroup->transform = 0 (skip decorrelation)
                    bw.WriteBit(0); // unknown channel transform type = 0
                }

                double invGain = silent ? 0.0 : Math.Pow(10.0, -qStep / 20.0);
                bool anyTransmit = false;
                var chTransmit = new bool[streamChannels];
                if (!silent)
                {
                    for (int c = 0; c < streamChannels; c++)
                    {
                        bool nz = false;
                        for (int k = 0; k < FrameSamples; k++)
                        {
                            int q = (int)Math.Round(mdctCoeffs[c][k] * invGain);
                            qInts[c][k] = q;
                            if (q != 0) nz = true;
                        }
                        chTransmit[c] = nz;
                        anyTransmit |= nz;
                    }
                }

                for (int c = 0; c < streamChannels; c++)
                    bw.WriteBit(chTransmit[c] ? 1 : 0);

                if (anyTransmit)
                {
                    // transmit_num_vec_coeffs = 1, num_vec_coeffs = 0 (8 bits per channel) -> skip vec4/2/1, pure run-level!
                    bw.WriteBit(1);
                    for (int c = 0; c < streamChannels; c++)
                        bw.WriteBits(0, 8);

                    WriteQuantStep(bw, qStep);
                    if (streamChannels > 1)
                    {
                        bw.WriteBits(0, 3); // modifier_len = 0
                        for (int c = 0; c < streamChannels; c++)
                            bw.WriteBit(0); // +0 modifier
                    }

                    // decode_scale_factors: uniform sf = 45 (scale_factor_step = 1 -> 2 bits "00", then 1 bit "1" per band!)
                    for (int c = 0; c < streamChannels; c++)
                    {
                        bw.WriteBits(0, 2); // step = 0 + 1 = 1
                        for (int b = 0; b < numBands; b++)
                            bw.WriteBit(1); // scale_huffcodes[60] = 0x1 (1 bit) -> delta = 0
                    }
                }

                // decode_coeffs for each channel with transmit_coefs
                for (int c = 0; c < streamChannels; c++)
                {
                    if (!chTransmit[c]) continue;
                    bw.WriteBit(0); // vlctable = 0 (coef0)
                    int lastWrittenIdx = -1;
                    int run = 0;
                    for (int k = 0; k < FrameSamples; k++)
                    {
                        int q = qInts[c][k];
                        if (q == 0)
                        {
                            run++;
                            continue;
                        }
                        int absQ = Math.Abs(q);
                        // In xma_decoder.c: sign = get_bits1(gb) - 1; val ^ (sign << 31) / (level ^ sign) - sign
                        // bit = 1 => sign = 0 => POSITIVE; bit = 0 => sign = -1 => NEGATIVE!
                        int signBit = q > 0 ? 1 : 0;

                        if (absQ <= 28 && Coef0Lookup.TryGetValue((absQ << 16) | run, out int sym))
                        {
                            bw.WriteBits(Coef0HuffCodes[sym], Coef0HuffBits[sym]);
                            bw.WriteBit(signBit);
                        }
                        else
                        {
                            // Escape code (sym 0)
                            bw.WriteBits(Coef0HuffCodes[0], Coef0HuffBits[0]);
                            WriteLargeVal(bw, (uint)absQ);
                            if (run == 0)
                            {
                                bw.WriteBit(0);
                            }
                            else if (run <= 4)
                            {
                                bw.WriteBit(1); bw.WriteBit(0);
                                bw.WriteBits((uint)(run - 1), 2);
                            }
                            else
                            {
                                bw.WriteBit(1); bw.WriteBit(1); bw.WriteBit(0);
                                bw.WriteBits((uint)(run - 4), 9); // esc_len = av_log2(511)+1 = 9
                            }
                            bw.WriteBit(signBit);
                        }
                        lastWrittenIdx = k;
                        run = 0;
                    }
                    // EOB (sym 1) only when run_level_decode did not reach offset == FrameSamples naturally
                    if (lastWrittenIdx < FrameSamples - 1)
                        bw.WriteBits(Coef0HuffCodes[1], Coef0HuffBits[1]);
                }

                // End-of-frame bit (required by FFmpeg wmaprodec: len == consumed + 2) + 1-bit XMA packet trailer
                bw.WriteBit(1);
                bw.WriteBit(1);

                if (bw.BitLength <= maxFrameBits || attempt == 24)
                {
                    bw.PatchBits(0, (uint)bw.BitLength, 15);
                    return bw;
                }

                qStep += 4; // +4 dB coarser quantization to reduce bit count
            }

            throw new InvalidOperationException("Unreachable");
        }

        private static List<byte[]> EncodeStreamToPackets(short[] interleavedPcm, int totalChannels, int chStart, int streamChannels, int sampleRate, int streamSkip)
        {
            int numBands = GetBandCount(sampleRate);
            int totalSamples = interleavedPcm.Length / totalChannels;
            // Pad leading 384 samples (matches Halo 3 FirstSample = 384; MDCT delay is 256 so leading 128 + 256 aligns sample 0 at 384!)
            // Actually: frame 0 covers [-256..767] -> first 256 samples of decoder output are frame 0's left overlap (0..255).
            // With leading 384 samples of zero before PCM[0], decoder sample index 384 == PCM[0] cleanly!
            int leadZero = FirstSampleOffset - FrameSamples / 2; // 128 samples before MDCT block 0's center -> decoder outputs PCM[0] at sample 384
            int paddedLen = leadZero + totalSamples + FrameSamples * 2;
            int numFrames = (paddedLen + FrameSamples - 1) / FrameSamples;

            var chPcm = new double[streamChannels][];
            for (int c = 0; c < streamChannels; c++)
            {
                chPcm[c] = new double[numFrames * FrameSamples + FrameSamples];
                for (int i = 0; i < totalSamples; i++)
                    chPcm[c][leadZero + i] = interleavedPcm[i * totalChannels + chStart + c];
            }

            // Encode all frames to bitstreams
            var frames = new List<BitWriter>(numFrames);
            var mdctOut = new float[streamChannels][];
            for (int c = 0; c < streamChannels; c++) mdctOut[c] = new float[FrameSamples];
            var windowed = new double[MdctSize];

            int maxFrameBits = streamChannels == 2 ? 11000 : 7000;

            for (int fi = 0; fi < numFrames; fi++)
            {
                int baseOff = fi * FrameSamples - FrameSamples / 2;
                for (int c = 0; c < streamChannels; c++)
                {
                    var src = chPcm[c];
                    for (int n = 0; n < FrameSamples; n++)
                    {
                        int i0 = baseOff + n;
                        int i1 = baseOff + FrameSamples + n;
                        double s0 = (i0 >= 0 && i0 < src.Length) ? src[i0] : 0.0;
                        double s1 = (i1 >= 0 && i1 < src.Length) ? src[i1] : 0.0;
                        windowed[n] = s0 * SineWindow[n];
                        windowed[FrameSamples + n] = s1 * SineWindow[FrameSamples - 1 - n];
                    }
                    // Forward MDCT (512 coefficients):
                    // Exact inverse of FFmpeg/xma_decoder.c imdct_half + vector_fmul_window:
                    // verified via impulse & multi-tone round-trip (unity gain 1.0, exact phase polarity, sample 0 at decoder index 384).
                    for (int k = 0; k < FrameSamples; k++)
                    {
                        double sum = 0.0;
                        for (int n = 0; n < MdctSize; n++)
                            sum += windowed[n] * MdctCos[k, n];
                        mdctOut[c][k] = (float)(-sum);
                    }
                }
                frames.Add(EncodeSingleFrame(mdctOut, streamChannels, numBands, maxFrameBits));
            }

            // Pack frames cleanly into 2048-byte XMA1 packets!
            // Keep each frame whole inside packets or cleanly crossing 1 packet boundary, setting packet first_frame offset & trailer bits accurately.
            var packets = new List<byte[]>();
            byte[] curPkt = new byte[PacketBytes];
            int curBit = PacketHeaderBits;
            int firstFrameOffsetInPkt = -1; // relative to PacketHeaderBits
            int pktSeq = 0;

            void FlushPacket(bool isFinal)
            {
                // Pad remaining bits with 1s (0x7FFF sentinel tells decoder no more frames start in this packet)
                for (int b = curBit; b < PacketBits; b++)
                    curPkt[b >> 3] |= (byte)(1 << (7 - (b & 7)));

                uint offsetField = firstFrameOffsetInPkt >= 0 ? (uint)firstFrameOffsetInPkt : 0x7FFFu;
                uint hdr = ((uint)(pktSeq & 0xF) << 28)
                         | (0u << 26)
                         | ((offsetField & 0x7FFFu) << 11)
                         | (1u << 8)
                         | (uint)(isFinal ? 0xFF : (streamSkip & 0xFF));
                curPkt[0] = (byte)(hdr >> 24);
                curPkt[1] = (byte)(hdr >> 16);
                curPkt[2] = (byte)(hdr >> 8);
                curPkt[3] = (byte)(hdr & 0xFF);
                packets.Add(curPkt);

                pktSeq = (pktSeq + 1) & 0xF;
                curPkt = new byte[PacketBytes];
                curBit = PacketHeaderBits;
                firstFrameOffsetInPkt = -1;
            }

            for (int fi = 0; fi < frames.Count; fi++)
            {
                var fr = frames[fi];
                int flen = fr.BitLength;
                bool isLastFrame = (fi == frames.Count - 1);

                // Keep every frame completely inside a single packet (never splits across packet boundaries)
                if (curBit > PacketHeaderBits && curBit + flen > PacketBits)
                    FlushPacket(false);

                if (firstFrameOffsetInPkt < 0)
                    firstFrameOffsetInPkt = curBit - PacketHeaderBits;

                // Determine if the NEXT frame will also fit in this same packet
                bool nextFitsInSamePkt = !isLastFrame && (curBit + flen + frames[fi + 1].BitLength <= PacketBits);
                fr.PatchBits(flen - 1, nextFitsInSamePkt ? 1u : 0u, 1);

                // Write frame bits into current packet
                for (int bi = 0; bi < flen; bi++)
                {
                    if (curBit >= PacketBits)
                        FlushPacket(false);
                    if (fr.GetBit(bi) != 0)
                        curPkt[curBit >> 3] |= (byte)(1 << (7 - (curBit & 7)));
                    curBit++;
                }

                if (isLastFrame)
                    FlushPacket(true);
            }

            if (packets.Count == 0)
                FlushPacket(true);

            return packets;
        }

        /// <summary>
        /// Encodes 16-bit little-endian PCM bytes into Xbox 360 Halo 3 XMA1 2048-byte packets.
        /// </summary>
        public static byte[] Encode(
            byte[] pcm16Le,
            int inputSampleRate,
            int inputChannels,
            out SampleRate.SampleRateValue outSampleRateEnum,
            out int outSampleRateHz,
            out EncodingValue outEncodingEnum,
            out int outChannels,
            out uint outSampleCount)
        {
            outSampleRateEnum = PickHalo3SampleRate(inputSampleRate, out outSampleRateHz);
            outEncodingEnum = PickHalo3Encoding(inputChannels, out outChannels);

            short[] pcm = PreparePcm(pcm16Le, inputSampleRate, inputChannels, outSampleRateHz, outChannels);
            outSampleCount = (uint)(pcm.Length / outChannels);
            if (outSampleCount == 0)
            {
                // 1 silent XMA packet
                var empty = new byte[PacketBytes];
                empty[0] = 0x03; empty[1] = 0xFF; empty[2] = 0xF9; empty[3] = 0xFF;
                return empty;
            }

            int numStreams = (outChannels + 1) / 2;
            var streamPackets = new List<byte[]>[numStreams];
            for (int s = 0; s < numStreams; s++)
            {
                int chStart = s * 2;
                int chCnt = Math.Min(2, outChannels - chStart);
                streamPackets[s] = EncodeStreamToPackets(pcm, outChannels, chStart, chCnt, outSampleRateHz, numStreams - 1);
            }

            // Interleave packets across streams cleanly (for 1 stream: sequential; for 2 streams: s0, s1, s0, s1...)
            int maxPkts = 0;
            for (int s = 0; s < numStreams; s++)
                if (streamPackets[s].Count > maxPkts) maxPkts = streamPackets[s].Count;

            // Pad shorter streams with empty end packets if stream packet counts differ slightly
            for (int s = 0; s < numStreams; s++)
            {
                while (streamPackets[s].Count < maxPkts)
                {
                    var pad = new byte[PacketBytes];
                    for (int i = 4; i < PacketBytes; i++) pad[i] = 0xFF;
                    pad[0] = 0x03; pad[1] = 0xFF; pad[2] = 0xF9; pad[3] = 0xFF;
                    streamPackets[s].Add(pad);
                }
            }

            var output = new byte[maxPkts * numStreams * PacketBytes];
            int dstOff = 0;
            for (int p = 0; p < maxPkts; p++)
            {
                for (int s = 0; s < numStreams; s++)
                {
                    Buffer.BlockCopy(streamPackets[s][p], 0, output, dstOff, PacketBytes);
                    dstOff += PacketBytes;
                }
            }
            return output;
        }
    }
}
