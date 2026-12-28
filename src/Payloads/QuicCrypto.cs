using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace AutoZapret.Payloads
{
    /// <summary>
    /// Настоящий QUIC v1 Initial (RFC 9000 / 9001) с TLS ClientHello внутри.
    ///
    /// Зачем: синтетический Initial из FakeGenerator (случайные байты после
    /// заголовка) снаружи неотличим от настоящего только по длине. Здесь же
    /// всё по-честному: CRYPTO-фрейм с ClientHello, ключи из DCID по
    /// HKDF-SHA256, AES-128-GCM и header protection. Такой пакет можно
    /// расшифровать обратно (TryExtractSni) — и заодно проверить, что снятый
    /// с трафика Initial действительно несёт наш SNI.
    ///
    /// Ключи: initial_salt QUIC v1 = 38762cf7f55934b34d179ae6a4c80cadccbb7f0a.
    /// </summary>
    public static class QuicCrypto
    {
        private const int MinInitialSize = 1200;
        private const int MaxInitialSize = 1350;
        private const int DcidLength = 8;
        private const int PnLength = 4;

        // 1 (первый байт) + 4 (версия) + 1 + 8 (DCID) + 1 (SCID len) + 1 (token len) + 2 (length)
        private const int HeaderWithoutPn = 18;

        private static readonly byte[] InitialSalt =
        {
            0x38, 0x76, 0x2c, 0xf7, 0xf5, 0x59, 0x34, 0xb3, 0x4d, 0x17, 0x9a, 0xe6, 0xa4, 0xc8, 0x0c, 0xad,
            0xcc, 0xbb, 0x7f, 0x0a
        };

        /// <summary>
        /// Собирает клиентский QUIC v1 Initial размером не меньше 1200 байт
        /// (size зажимается в 1200..1350) с настоящим TLS ClientHello для sni
        /// внутри CRYPTO-фрейма. Возвращает null, если домен или hello не собрались.
        /// </summary>
        public static byte[] BuildInitialWithSni(string sni, int size = 1200)
        {
            string host = FakeGenerator.NormalizeHost(sni);
            if (host.Length == 0) return null;

            GeneratedFake hello = FakeGenerator.TlsClientHello(host, FakeGenerator.DefaultTlsSize);
            if (hello == null || !hello.Valid || hello.Data == null || hello.Data.Length <= 5) return null;

            // В QUIC CRYPTO несёт handshake-сообщение БЕЗ заголовка TLS-записи:
            // 4 байта заголовка handshake (0x01 len24) + тело.
            int handshakeLength = hello.Data.Length - 5;
            byte[] handshake = new byte[handshakeLength];
            Buffer.BlockCopy(hello.Data, 5, handshake, 0, handshakeLength);

            int target = size < MinInitialSize ? MinInitialSize : Math.Min(size, MaxInitialSize);
            int plaintextLength = target - HeaderWithoutPn - PnLength - 16;

            // CRYPTO-фрейм: тип (1) + offset varint (1 для 0) + length varint + данные.
            int lengthVarintSize = handshakeLength < 64 ? 1 : (handshakeLength < 16384 ? 2 : 4);
            int frameLength = 1 + 1 + lengthVarintSize + handshakeLength;
            if (frameLength > plaintextLength) return null;

            // Остаток plaintext — PADDING-фреймы (байты 0x00).
            byte[] plaintext = new byte[plaintextLength];
            int pos = 0;
            plaintext[pos++] = 0x06;                    // CRYPTO
            WriteVarint(plaintext, ref pos, 0);         // offset
            WriteVarint(plaintext, ref pos, (ulong)handshakeLength);
            Buffer.BlockCopy(handshake, 0, plaintext, pos, handshakeLength);

            byte[] dcid = new byte[DcidLength];
            byte[] pn = new byte[PnLength];
            using (RandomNumberGenerator rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(dcid);
                rng.GetBytes(pn);
            }

            byte[] initialSecret = HKDF.Extract(HashAlgorithmName.SHA256, dcid, InitialSalt);
            byte[] clientSecret = ExpandLabel(initialSecret, "client in", 32);
            byte[] key = ExpandLabel(clientSecret, "quic key", 16);
            byte[] iv = ExpandLabel(clientSecret, "quic iv", 12);
            byte[] hp = ExpandLabel(clientSecret, "quic hp", 16);

            // ---- заголовок без защиты (AAD)
            byte[] header = new byte[HeaderWithoutPn + PnLength];
            header[0] = (byte)(0xC0 | (PnLength - 1));  // long, fixed, Initial, pnLen
            header[1] = 0x00;
            header[2] = 0x00;
            header[3] = 0x00;
            header[4] = 0x01;                            // QUIC v1
            header[5] = (byte)DcidLength;
            Buffer.BlockCopy(dcid, 0, header, 6, DcidLength);
            header[14] = 0;                              // SCID length
            header[15] = 0;                              // token length (varint 0)

            int lengthField = PnLength + plaintextLength + 16;
            int lp = 16;
            WriteVarint(header, ref lp, (ulong)lengthField);
            if (lp != HeaderWithoutPn) return null;
            Buffer.BlockCopy(pn, 0, header, lp, PnLength);

            // ---- nonce = iv XOR packet number (в последних байтах)
            byte[] nonce = new byte[12];
            Buffer.BlockCopy(iv, 0, nonce, 0, 12);
            for (int i = 0; i < PnLength; i++) nonce[12 - PnLength + i] ^= pn[i];

            // ---- AES-128-GCM
            byte[] ciphertext = new byte[plaintextLength + 16];
            using (AesGcm gcm = new AesGcm(key, 16))
            {
                gcm.Encrypt(nonce,
                    plaintext,
                    ciphertext.AsSpan(0, plaintextLength),
                    ciphertext.AsSpan(plaintextLength, 16),
                    header);
            }

            // ---- header protection
            // sample начинается через 4 байта после начала поля PN; относительно
            // ciphertext это 4 - pnLen.
            int sampleOffset = 4 - PnLength;
            byte[] sample = new byte[16];
            Buffer.BlockCopy(ciphertext, sampleOffset, sample, 0, 16);
            byte[] mask = AesEcb(hp, sample);

            header[0] ^= (byte)(mask[0] & 0x0F);
            for (int i = 0; i < PnLength; i++) header[lp + i] ^= mask[1 + i];

            byte[] packet = new byte[header.Length + ciphertext.Length];
            Buffer.BlockCopy(header, 0, packet, 0, header.Length);
            Buffer.BlockCopy(ciphertext, 0, packet, header.Length, ciphertext.Length);
            return packet;
        }

        /// <summary>
        /// Расшифровывает клиентский QUIC v1 Initial и достаёт SNI из
        /// CRYPTO-фрейма (ClientHello). На мусоре не падает — возвращает false.
        /// </summary>
        public static bool TryExtractSni(byte[] packet, out string sni)
        {
            sni = "";

            try
            {
                if (packet == null || packet.Length < 7) return false;

                // long header, тип Initial (00), версия 1
                if ((packet[0] & 0x80) == 0) return false;
                if ((packet[0] & 0x30) != 0) return false;
                if (packet[1] != 0x00 || packet[2] != 0x00 || packet[3] != 0x00 || packet[4] != 0x01) return false;

                int pos = 5;

                int dcidLen = packet[pos++];
                if (dcidLen < 8 || dcidLen > 20) return false;
                if (pos + dcidLen > packet.Length) return false;
                byte[] dcid = new byte[dcidLen];
                Buffer.BlockCopy(packet, pos, dcid, 0, dcidLen);
                pos += dcidLen;

                if (pos >= packet.Length) return false;
                int scidLen = packet[pos++];
                if (pos + scidLen > packet.Length) return false;
                pos += scidLen;

                ulong tokenLen;
                if (!ReadVarint(packet, ref pos, out tokenLen)) return false;
                if (tokenLen > (ulong)(packet.Length - pos)) return false;
                pos += (int)tokenLen;

                ulong payloadLen;
                if (!ReadVarint(packet, ref pos, out payloadLen)) return false;
                int pnOffset = pos;
                if (payloadLen > (ulong)(packet.Length - pnOffset)) return false;
                if (payloadLen < 17) return false; // PN + тег GCM

                // sample всегда с pnOffset + 4, независимо от длины PN
                if (pnOffset + 4 + 16 > packet.Length) return false;
                byte[] sample = new byte[16];
                Buffer.BlockCopy(packet, pnOffset + 4, sample, 0, 16);

                byte[] initialSecret = HKDF.Extract(HashAlgorithmName.SHA256, dcid, InitialSalt);
                byte[] clientSecret = ExpandLabel(initialSecret, "client in", 32);
                byte[] key = ExpandLabel(clientSecret, "quic key", 16);
                byte[] iv = ExpandLabel(clientSecret, "quic iv", 12);
                byte[] hp = ExpandLabel(clientSecret, "quic hp", 16);

                byte[] mask = AesEcb(hp, sample);
                byte firstByte = (byte)(packet[0] ^ (mask[0] & 0x0F));

                if ((firstByte & 0x80) == 0) return false;
                if ((firstByte & 0x30) != 0) return false;

                int pnLen = (firstByte & 0x03) + 1;
                if (pnLen > 4) return false;
                if ((ulong)pnLen + 16 > payloadLen) return false;

                byte[] aad = new byte[pnOffset + pnLen];
                Buffer.BlockCopy(packet, 0, aad, 0, aad.Length);
                aad[0] = firstByte;

                byte[] pnBytes = new byte[pnLen];
                for (int i = 0; i < pnLen; i++)
                {
                    byte b = (byte)(packet[pnOffset + i] ^ mask[1 + i]);
                    aad[pnOffset + i] = b;
                    pnBytes[i] = b;
                }

                int cipherLen = (int)payloadLen - pnLen;
                int plainLen = cipherLen - 16;
                if (plainLen <= 0) return false;

                byte[] ciphertext = new byte[cipherLen];
                Buffer.BlockCopy(packet, pnOffset + pnLen, ciphertext, 0, cipherLen);

                byte[] tag = new byte[16];
                Buffer.BlockCopy(ciphertext, plainLen, tag, 0, 16);

                byte[] nonce = new byte[12];
                Buffer.BlockCopy(iv, 0, nonce, 0, 12);
                for (int i = 0; i < pnLen; i++) nonce[12 - pnLen + i] ^= pnBytes[i];

                byte[] plaintext = new byte[plainLen];
                using (AesGcm gcm = new AesGcm(key, 16))
                {
                    gcm.Decrypt(nonce, ciphertext.AsSpan(0, plainLen), tag, plaintext, aad);
                }

                // ---- фреймы: CRYPTO (0x06) и PADDING (0x00)
                byte[] crypto = new byte[64];
                int cryptoLen = 0;
                int fp = 0;

                while (fp < plaintext.Length)
                {
                    byte frameType = plaintext[fp];
                    if (frameType == 0x00)
                    {
                        fp++;
                        continue;
                    }
                    if (frameType != 0x06) return false;

                    fp++;
                    ulong offset;
                    ulong length;
                    if (!ReadVarint(plaintext, ref fp, out offset)) return false;
                    if (!ReadVarint(plaintext, ref fp, out length)) return false;
                    if (length == 0) continue;
                    if (length > (ulong)(plaintext.Length - fp)) return false;
                    if (offset > 65536 || length > 65536 || offset + length > 65536) return false;

                    int need = (int)(offset + length);
                    if (need > crypto.Length)
                    {
                        int cap = crypto.Length;
                        while (cap < need) cap *= 2;
                        Array.Resize(ref crypto, Math.Min(cap, 65536));
                    }

                    Buffer.BlockCopy(plaintext, fp, crypto, (int)offset, (int)length);
                    if (need > cryptoLen) cryptoLen = need;
                    fp += (int)length;
                }

                if (cryptoLen < 4 || crypto[0] != 0x01) return false;

                int handshakeLength = 4 + ((crypto[1] << 16) | (crypto[2] << 8) | crypto[3]);
                if (handshakeLength <= 4 || handshakeLength > cryptoLen) return false;
                if (handshakeLength > 65535) return false;

                // оборачиваем handshake в фиктивную TLS-запись ради общего разбора SNI
                byte[] record = new byte[5 + handshakeLength];
                record[0] = 0x16;
                record[1] = 0x03;
                record[2] = 0x01;
                record[3] = (byte)(handshakeLength >> 8);
                record[4] = (byte)(handshakeLength & 0xFF);
                Buffer.BlockCopy(crypto, 0, record, 5, handshakeLength);

                string found = PayloadValidator.ExtractSni(record, PayloadKind.TlsClientHello);
                if (found.Length == 0) return false;

                sni = found;
                return true;
            }
            catch
            {
                sni = "";
                return false;
            }
        }

        // ------------------------------------------------------------- примитивы

        /// <summary>HKDF-Expand-Label из TLS 1.3 (RFC 8446, раздел 7.1).</summary>
        private static byte[] ExpandLabel(byte[] secret, string label, int length)
        {
            byte[] labelBytes = Encoding.ASCII.GetBytes("tls13 " + label);
            byte[] info = new byte[2 + 1 + labelBytes.Length + 1];
            info[0] = (byte)(length >> 8);
            info[1] = (byte)(length & 0xFF);
            info[2] = (byte)labelBytes.Length;
            Buffer.BlockCopy(labelBytes, 0, info, 3, labelBytes.Length);
            info[3 + labelBytes.Length] = 0; // пустой context
            return HKDF.Expand(HashAlgorithmName.SHA256, secret, length, info);
        }

        private static byte[] AesEcb(byte[] key, byte[] block)
        {
            using (Aes aes = Aes.Create())
            {
                aes.Mode = CipherMode.ECB;
                aes.Padding = PaddingMode.None;
                aes.Key = key;
                using (ICryptoTransform encryptor = aes.CreateEncryptor())
                {
                    return encryptor.TransformFinalBlock(block, 0, block.Length);
                }
            }
        }

        private static void WriteVarint(byte[] buffer, ref int pos, ulong value)
        {
            if (value < 64)
            {
                buffer[pos++] = (byte)value;
            }
            else if (value < 16384)
            {
                buffer[pos++] = (byte)(0x40 | (byte)(value >> 8));
                buffer[pos++] = (byte)(value & 0xFF);
            }
            else if (value < 1073741824UL)
            {
                buffer[pos++] = (byte)(0x80 | (byte)(value >> 24));
                buffer[pos++] = (byte)((value >> 16) & 0xFF);
                buffer[pos++] = (byte)((value >> 8) & 0xFF);
                buffer[pos++] = (byte)(value & 0xFF);
            }
            else
            {
                buffer[pos++] = (byte)(0xC0 | (byte)(value >> 56));
                buffer[pos++] = (byte)((value >> 48) & 0xFF);
                buffer[pos++] = (byte)((value >> 40) & 0xFF);
                buffer[pos++] = (byte)((value >> 32) & 0xFF);
                buffer[pos++] = (byte)((value >> 24) & 0xFF);
                buffer[pos++] = (byte)((value >> 16) & 0xFF);
                buffer[pos++] = (byte)((value >> 8) & 0xFF);
                buffer[pos++] = (byte)(value & 0xFF);
            }
        }

        private static bool ReadVarint(byte[] data, ref int pos, out ulong value)
        {
            value = 0;
            if (data == null || pos < 0 || pos >= data.Length) return false;

            int length;
            switch (data[pos] >> 6)
            {
                case 0: length = 1; break;
                case 1: length = 2; break;
                case 2: length = 4; break;
                default: length = 8; break;
            }

            if (pos + length > data.Length) return false;

            ulong v = (ulong)(data[pos] & 0x3F);
            for (int i = 1; i < length; i++) v = (v << 8) | data[pos + i];

            pos += length;
            value = v;
            return true;
        }
    }
}
