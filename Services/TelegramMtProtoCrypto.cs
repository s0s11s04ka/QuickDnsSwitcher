using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Security.Cryptography;

namespace QuickDnsSwitcher.Services
{
    internal sealed class Aes256CtrCipher : IDisposable
    {
        private readonly Aes _aes;
        private readonly ICryptoTransform _ecb;
        private readonly byte[] _counter = new byte[16];
        private readonly byte[] _keystream = new byte[16];
        private int _ksPos = 16;

        public Aes256CtrCipher(ReadOnlySpan<byte> key, ReadOnlySpan<byte> iv)
        {
            if (key.Length != 32)
            {
                throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
            }
            if (iv.Length != 16)
            {
                throw new ArgumentException("AES-CTR IV must be 16 bytes.", nameof(iv));
            }

            _aes = Aes.Create();
            _aes.KeySize = 256;
            _aes.Mode = CipherMode.ECB;
            _aes.Padding = PaddingMode.None;
            _aes.Key = key.ToArray();
            _ecb = _aes.CreateEncryptor();
            iv.CopyTo(_counter);
        }

        public void Transform(ReadOnlySpan<byte> input, Span<byte> output)
        {
            for (int i = 0; i < input.Length; i++)
            {
                if (_ksPos >= 16)
                {
                    _ecb.TransformBlock(_counter, 0, 16, _keystream, 0);
                    IncrementCounterBigEndian();
                    _ksPos = 0;
                }

                output[i] = (byte)(input[i] ^ _keystream[_ksPos++]);
            }
        }

        public byte[] Transform(ReadOnlySpan<byte> input)
        {
            byte[] output = new byte[input.Length];
            Transform(input, output);
            return output;
        }

        public void Skip(int byteCount)
        {
            for (int i = 0; i < byteCount; i++)
            {
                if (_ksPos >= 16)
                {
                    _ecb.TransformBlock(_counter, 0, 16, _keystream, 0);
                    IncrementCounterBigEndian();
                    _ksPos = 0;
                }

                _ksPos++;
            }
        }

        private void IncrementCounterBigEndian()
        {
            for (int i = 15; i >= 0; i--)
            {
                if (++_counter[i] != 0)
                {
                    break;
                }
            }
        }

        public void Dispose()
        {
            _ecb.Dispose();
            _aes.Dispose();
        }
    }

    internal readonly record struct MtProtoHandshakeInfo(
        int Dc,
        short RawDcIdx,
        bool IsMedia,
        bool IsTestDc,
        uint ProtoTag,
        byte[] ClientDecPrekeyIv48);

    internal sealed class MtProtoCryptoContext : IDisposable
    {
        public Aes256CtrCipher ClientDec { get; }
        public Aes256CtrCipher ClientEnc { get; }
        public Aes256CtrCipher TgEnc { get; }
        public Aes256CtrCipher TgDec { get; }

        public MtProtoCryptoContext(
            Aes256CtrCipher clientDec,
            Aes256CtrCipher clientEnc,
            Aes256CtrCipher tgEnc,
            Aes256CtrCipher tgDec)
        {
            ClientDec = clientDec;
            ClientEnc = clientEnc;
            TgEnc = tgEnc;
            TgDec = tgDec;
        }

        public void Dispose()
        {
            ClientDec.Dispose();
            ClientEnc.Dispose();
            TgEnc.Dispose();
            TgDec.Dispose();
        }
    }

    internal static class MtProtoHandshake
    {
        public const int HandshakeLen = 64;
        public const int SkipLen = 8;
        public const int PrekeyLen = 32;
        public const int IvLen = 16;
        public const int ProtoTagPos = 56;
        public const int DcIdxPos = 60;

        public const uint ProtoAbridged = 0xEFEFEFEF;
        public const uint ProtoIntermediate = 0xEEEEEEEE;
        public const uint ProtoPaddedIntermediate = 0xDDDDDDDD;

        public static bool TryParseClientHandshake(
            ReadOnlySpan<byte> handshake,
            ReadOnlySpan<byte> secret16,
            out MtProtoHandshakeInfo info)
        {
            info = default;
            if (handshake.Length != HandshakeLen || secret16.Length != 16)
            {
                return false;
            }

            Span<byte> keyInput = stackalloc byte[PrekeyLen + 16];
            handshake.Slice(SkipLen, PrekeyLen).CopyTo(keyInput);
            secret16.CopyTo(keyInput.Slice(PrekeyLen));

            Span<byte> decKey = stackalloc byte[32];
            SHA256.HashData(keyInput, decKey);
            ReadOnlySpan<byte> decIv = handshake.Slice(SkipLen + PrekeyLen, IvLen);

            Span<byte> decrypted = stackalloc byte[HandshakeLen];
            using (var cipher = new Aes256CtrCipher(decKey, decIv))
            {
                cipher.Transform(handshake, decrypted);
            }

            uint protoTag = BinaryPrimitives.ReadUInt32LittleEndian(decrypted.Slice(ProtoTagPos, 4));
            if (protoTag != ProtoAbridged &&
                protoTag != ProtoIntermediate &&
                protoTag != ProtoPaddedIntermediate)
            {
                return false;
            }

            short dcIdx = BinaryPrimitives.ReadInt16LittleEndian(decrypted.Slice(DcIdxPos, 2));
            if (dcIdx == 0)
            {
                return false;
            }

            int absDc = Math.Abs((int)dcIdx);
            bool isMedia = dcIdx < 0;
            bool isTestDc = absDc >= 10000;
            int dc = isTestDc ? absDc - 10000 : absDc;
            if (dc <= 0 || dc > 1000)
            {
                return false;
            }

            info = new MtProtoHandshakeInfo(
                dc,
                dcIdx,
                isMedia,
                isTestDc,
                protoTag,
                handshake.Slice(SkipLen, PrekeyLen + IvLen).ToArray());
            return true;
        }

        public static byte[] GenerateRelayInit(uint protoTag, short dcIdx)
        {
            byte[] buf = new byte[HandshakeLen];
            while (true)
            {
                RandomNumberGenerator.Fill(buf);
                if (!IsReservedStart(buf))
                {
                    break;
                }
            }

            ReadOnlySpan<byte> encKey = buf.AsSpan(SkipLen, PrekeyLen);
            ReadOnlySpan<byte> encIv = buf.AsSpan(SkipLen + PrekeyLen, IvLen);

            Span<byte> encrypted = stackalloc byte[HandshakeLen];
            using (var cipher = new Aes256CtrCipher(encKey, encIv))
            {
                cipher.Transform(buf, encrypted);
            }

            Span<byte> tailPlain = stackalloc byte[8];
            BinaryPrimitives.WriteUInt32LittleEndian(tailPlain, protoTag);
            BinaryPrimitives.WriteInt16LittleEndian(tailPlain.Slice(4, 2), dcIdx);
            RandomNumberGenerator.Fill(tailPlain.Slice(6, 2));

            for (int i = 0; i < 8; i++)
            {
                byte ks = (byte)(encrypted[ProtoTagPos + i] ^ buf[ProtoTagPos + i]);
                buf[ProtoTagPos + i] = (byte)(tailPlain[i] ^ ks);
            }

            return buf;
        }

        public static MtProtoCryptoContext BuildCryptoContext(
            ReadOnlySpan<byte> clientDecPrekeyIv48,
            ReadOnlySpan<byte> secret16,
            ReadOnlySpan<byte> relayInit64)
        {
            if (clientDecPrekeyIv48.Length != PrekeyLen + IvLen)
            {
                throw new ArgumentException("Invalid client prekey+iv length.", nameof(clientDecPrekeyIv48));
            }
            if (secret16.Length != 16)
            {
                throw new ArgumentException("Secret must be 16 bytes.", nameof(secret16));
            }
            if (relayInit64.Length != HandshakeLen)
            {
                throw new ArgumentException("Relay init must be 64 bytes.", nameof(relayInit64));
            }

            Span<byte> shaBuf = stackalloc byte[PrekeyLen + 16];
            Span<byte> cltDecKey = stackalloc byte[32];
            clientDecPrekeyIv48.Slice(0, PrekeyLen).CopyTo(shaBuf);
            secret16.CopyTo(shaBuf.Slice(PrekeyLen));
            SHA256.HashData(shaBuf, cltDecKey);
            var cltDec = new Aes256CtrCipher(cltDecKey, clientDecPrekeyIv48.Slice(PrekeyLen, IvLen));
            cltDec.Skip(HandshakeLen);

            Span<byte> revClt = stackalloc byte[PrekeyLen + IvLen];
            for (int i = 0; i < revClt.Length; i++)
            {
                revClt[i] = clientDecPrekeyIv48[revClt.Length - 1 - i];
            }
            Span<byte> cltEncKey = stackalloc byte[32];
            revClt.Slice(0, PrekeyLen).CopyTo(shaBuf);
            secret16.CopyTo(shaBuf.Slice(PrekeyLen));
            SHA256.HashData(shaBuf, cltEncKey);
            var cltEnc = new Aes256CtrCipher(cltEncKey, revClt.Slice(PrekeyLen, IvLen));

            var tgEnc = new Aes256CtrCipher(
                relayInit64.Slice(SkipLen, PrekeyLen),
                relayInit64.Slice(SkipLen + PrekeyLen, IvLen));
            tgEnc.Skip(HandshakeLen);

            Span<byte> revRelay = stackalloc byte[PrekeyLen + IvLen];
            for (int i = 0; i < revRelay.Length; i++)
            {
                revRelay[i] = relayInit64[SkipLen + revRelay.Length - 1 - i];
            }
            var tgDec = new Aes256CtrCipher(
                revRelay.Slice(0, PrekeyLen),
                revRelay.Slice(PrekeyLen, IvLen));

            return new MtProtoCryptoContext(cltDec, cltEnc, tgEnc, tgDec);
        }

        private static bool IsReservedStart(ReadOnlySpan<byte> buf)
        {
            if (buf[0] == 0xEF)
            {
                return true;
            }

            uint first4 = BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(0, 4));
            if (first4 is 0x48454144 or 0x504F5354 or 0x47455420 or 0x4F505449 or
                0xEEEEEEEE or 0xDDDDDDDD or 0x16030102)
            {
                return true;
            }

            if (BinaryPrimitives.ReadUInt32BigEndian(buf.Slice(4, 4)) == 0)
            {
                return true;
            }

            return false;
        }
    }

    internal sealed class MtProtoMsgSplitter
    {
        private readonly uint _protoTag;
        private readonly List<byte> _cipherBuf = new List<byte>();
        private readonly List<byte> _plainBuf = new List<byte>();
        private bool _disabled;

        public MtProtoMsgSplitter(uint protoTag)
        {
            _protoTag = protoTag;
        }

        public List<byte[]> Split(ReadOnlySpan<byte> cipherChunk, ReadOnlySpan<byte> plainChunk)
        {
            var parts = new List<byte[]>();
            if (cipherChunk.Length == 0)
            {
                return parts;
            }

            if (_disabled)
            {
                parts.Add(cipherChunk.ToArray());
                return parts;
            }

            for (int i = 0; i < cipherChunk.Length; i++)
            {
                _cipherBuf.Add(cipherChunk[i]);
                _plainBuf.Add(plainChunk[i]);
            }

            int offset = 0;
            int total = _cipherBuf.Count;
            while (offset < total)
            {
                int? pktLen = NextPacketLen(offset, total - offset);
                if (!pktLen.HasValue)
                {
                    break;
                }

                if (pktLen.Value <= 0)
                {
                    byte[] rem = new byte[total - offset];
                    _cipherBuf.CopyTo(offset, rem, 0, rem.Length);
                    parts.Add(rem);
                    offset = total;
                    _disabled = true;
                    break;
                }

                byte[] slice = new byte[pktLen.Value];
                _cipherBuf.CopyTo(offset, slice, 0, pktLen.Value);
                parts.Add(slice);
                offset += pktLen.Value;
            }

            if (offset > 0)
            {
                _cipherBuf.RemoveRange(0, offset);
                _plainBuf.RemoveRange(0, offset);
            }

            return parts;
        }

        public byte[]? Flush()
        {
            if (_cipherBuf.Count == 0)
            {
                return null;
            }

            byte[] tail = _cipherBuf.ToArray();
            _cipherBuf.Clear();
            _plainBuf.Clear();
            return tail;
        }

        private int? NextPacketLen(int offset, int avail)
        {
            if (avail <= 0)
            {
                return null;
            }

            if (_protoTag == MtProtoHandshake.ProtoAbridged)
            {
                byte first = _plainBuf[offset];
                int headerLen;
                int payloadLen;
                if (first is 0x7F or 0xFF)
                {
                    if (avail < 4)
                    {
                        return null;
                    }
                    payloadLen = (_plainBuf[offset + 1] | (_plainBuf[offset + 2] << 8) | (_plainBuf[offset + 3] << 16)) * 4;
                    headerLen = 4;
                }
                else
                {
                    payloadLen = (first & 0x7F) * 4;
                    headerLen = 1;
                }

                if (payloadLen <= 0)
                {
                    return 0;
                }

                int pktLen = headerLen + payloadLen;
                return avail < pktLen ? null : pktLen;
            }

            if (_protoTag == MtProtoHandshake.ProtoIntermediate ||
                _protoTag == MtProtoHandshake.ProtoPaddedIntermediate)
            {
                if (avail < 4)
                {
                    return null;
                }

                uint raw = (uint)(_plainBuf[offset] |
                                  (_plainBuf[offset + 1] << 8) |
                                  (_plainBuf[offset + 2] << 16) |
                                  (_plainBuf[offset + 3] << 24));
                int payloadLen = (int)(raw & 0x7FFFFFFF);
                if (payloadLen <= 0 || payloadLen > 16 * 1024 * 1024)
                {
                    return 0;
                }

                int pktLen = 4 + payloadLen;
                return avail < pktLen ? null : pktLen;
            }

            return 0;
        }
    }
}
