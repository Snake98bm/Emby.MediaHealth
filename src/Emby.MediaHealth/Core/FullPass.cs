using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Emby.MediaHealth.Core
{
    /// <summary>
    /// XXH64 (xxHash, 64-bit, seed 0): fast, built in so the plugin stays a single DLL. Used to notice a file whose
    /// contents changed while its size and date did not (bit rot, a bad disk or copy), on any storage.
    /// </summary>
    public sealed class XxHash64
    {
        private const ulong P1 = 11400714785074694791UL, P2 = 14029467366897019727UL, P3 = 1609587929392839161UL,
            P4 = 9650029242287828579UL, P5 = 2870177450012600261UL;

        private ulong _v1 = unchecked(P1 + P2), _v2 = P2, _v3 = 0, _v4 = unchecked(0 - P1);
        private readonly byte[] _buf = new byte[32];
        private int _bufLen;
        private ulong _total;

        private static ulong Rotl(ulong x, int r) => (x << r) | (x >> (64 - r));
        private static ulong Round(ulong acc, ulong input) => unchecked(Rotl(acc + input * P2, 31) * P1);
        private static ulong Merge(ulong acc, ulong val) => unchecked((acc ^ Round(0, val)) * P1 + P4);
        private static ulong U64(byte[] b, int i) => BitConverter.IsLittleEndian ? BitConverter.ToUInt64(b, i) : Swap(BitConverter.ToUInt64(b, i));
        private static uint U32(byte[] b, int i) => BitConverter.IsLittleEndian ? BitConverter.ToUInt32(b, i) : SwapU(BitConverter.ToUInt32(b, i));
        private static ulong Swap(ulong v) { var b = BitConverter.GetBytes(v); Array.Reverse(b); return BitConverter.ToUInt64(b, 0); }
        private static uint SwapU(uint v) { var b = BitConverter.GetBytes(v); Array.Reverse(b); return BitConverter.ToUInt32(b, 0); }

        public void Append(byte[] data, int offset, int count)
        {
            _total += (ulong)count;
            if (_bufLen + count < 32)
            {
                Buffer.BlockCopy(data, offset, _buf, _bufLen, count);
                _bufLen += count;
                return;
            }
            if (_bufLen > 0)
            {
                var fill = 32 - _bufLen;
                Buffer.BlockCopy(data, offset, _buf, _bufLen, fill);
                Stripe(_buf, 0);
                offset += fill;
                count -= fill;
                _bufLen = 0;
            }
            while (count >= 32)
            {
                Stripe(data, offset);
                offset += 32;
                count -= 32;
            }
            Buffer.BlockCopy(data, offset, _buf, 0, count);
            _bufLen = count;
        }

        private void Stripe(byte[] b, int i)
        {
            _v1 = Round(_v1, U64(b, i));
            _v2 = Round(_v2, U64(b, i + 8));
            _v3 = Round(_v3, U64(b, i + 16));
            _v4 = Round(_v4, U64(b, i + 24));
        }

        public ulong Digest()
        {
            unchecked
            {
                ulong h;
                if (_total >= 32)
                {
                    h = Rotl(_v1, 1) + Rotl(_v2, 7) + Rotl(_v3, 12) + Rotl(_v4, 18);
                    h = Merge(h, _v1); h = Merge(h, _v2); h = Merge(h, _v3); h = Merge(h, _v4);
                }
                else h = P5;
                h += _total;
                var i = 0;
                for (; i + 8 <= _bufLen; i += 8) h = Rotl(h ^ Round(0, U64(_buf, i)), 27) * P1 + P4;
                if (i + 4 <= _bufLen) { h = Rotl(h ^ (U32(_buf, i) * P1), 23) * P2 + P3; i += 4; }
                for (; i < _bufLen; i++) h = Rotl(h ^ (_buf[i] * P5), 11) * P1;
                h ^= h >> 33; h *= P2; h ^= h >> 29; h *= P3; h ^= h >> 32;
                return h;
            }
        }

        public static string Hex(ulong h) => h.ToString("x16");
    }

    /// <summary>
    /// Reads the whole file once (at the read cap): its checksum, and every block of zeros at 64 KiB grain, which is
    /// more exact than the sampled <see cref="ZeroScan"/>.
    /// </summary>
    public static class FullPass
    {
        public static (string Hash, List<(long Start, long End)> Zeros) Read(Stream s, ReadLimiter limiter, CancellationToken ct)
        {
            var hash = new XxHash64();
            var zeros = new List<(long, long)>();
            var buf = new byte[1024 * 1024];
            long pos = 0, runStart = -1;
            int n;
            while ((n = Fill(s, buf)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                hash.Append(buf, 0, n);
                for (var c = 0; c < n; c += ZeroScan.Chunk)
                {
                    var len = Math.Min(ZeroScan.Chunk, n - c);
                    var allZero = true;
                    for (var i = c; i < c + len; i++) if (buf[i] != 0) { allZero = false; break; }
                    var at = pos + c;
                    // A short last piece of the file only counts as zeros when it is a full chunk.
                    if (allZero && len == ZeroScan.Chunk) { if (runStart < 0) runStart = at; }
                    else if (runStart >= 0) { zeros.Add((runStart, at)); runStart = -1; }
                }
                pos += n;
                limiter?.Take(n, ct);
            }
            if (runStart >= 0) zeros.Add((runStart, pos));
            // Single 64 KiB zero chunks are normal padding in many files; keep runs of 1 MiB or more.
            zeros.RemoveAll(z => z.Item2 - z.Item1 < ZeroScan.MiB);
            return (XxHash64.Hex(hash.Digest()), zeros);
        }

        private static int Fill(Stream s, byte[] buf)
        {
            var total = 0;
            while (total < buf.Length)
            {
                var r = s.Read(buf, total, buf.Length - total);
                if (r == 0) break;
                total += r;
            }
            return total;
        }
    }
}
