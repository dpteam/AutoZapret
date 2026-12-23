using System;
using System.Collections.Generic;
using System.IO;

namespace AutoZapret.Proxy
{
    /// <summary>Один пакет транспорта MTProto на одно сообщение WebSocket.</summary>
    public sealed class MtProtoSplitter
    {
        private readonly MtProtoTag _tag;
        private readonly byte[] _header = new byte[4];
        private byte[] _pending = new byte[4];
        private int _used;
        private int _expected;
        private bool _disabled;

        public MtProtoSplitter(MtProtoTag tag)
        {
            _tag = tag;
            _disabled = tag != MtProtoTag.Abridged && tag != MtProtoTag.Intermediate && tag != MtProtoTag.Padded;
        }

        /// <summary>
        /// Обе дорожки описывают одни и те же count байт. Из plain читается только
        /// заголовок; в результат и незавершённый пакет попадают байты cipher.
        /// </summary>
        public List<byte[]> Feed(byte[] plain, byte[] cipher, int count)
        {
            return Split(plain, cipher, 0, count);
        }

        /// <summary>Открытый поток, в том числе с ненулевым смещением.</summary>
        public List<byte[]> Feed(byte[] data, int offset, int count)
        {
            return Split(data, data, offset, count);
        }

        private List<byte[]> Split(byte[] plain, byte[] cipher, int pos, int count)
        {
            var packets = new List<byte[]>();
            if (plain == null || cipher == null || count <= 0) return packets;
            if (pos < 0 || pos > plain.Length - count || pos > cipher.Length - count)
                throw new ArgumentOutOfRangeException("count");

            int end = pos + count;
            while (pos < end)
            {
                if (_expected == 0 && !_disabled)
                {
                    int first = _used == 0 ? plain[pos] : _header[0];
                    int size = _tag == MtProtoTag.Abridged && (first & 127) != 127 ? 1 : 4;
                    int take = Math.Min(size - _used, end - pos);
                    Buffer.BlockCopy(plain, pos, _header, _used, take);
                    Buffer.BlockCopy(cipher, pos, _pending, _used, take);
                    pos += take;
                    _used += take;
                    if (_used < size) break;

                    int length = PayloadLength(size);
                    // Сначала проверяем длину тела: прибавление заголовка может переполнить int.
                    if (length > WsClient.MaxMessageLen - size)
                    {
                        _used = 0; // finally моста вызывает Flush даже при ошибке
                        throw new InvalidDataException("Пакет MTProto превышает лимит сообщения WebSocket");
                    }
                    if (length == 0) _disabled = true;
                    else _expected = size + length;
                }

                // Нулевая длина: отдаём заголовок и весь остаток сразу. Последующие
                // порции проходят без разбора, даже после Flush.
                int n = _disabled ? Math.Min(end - pos, WsClient.MaxMessageLen - _used)
                                  : Math.Min(end - pos, _expected - _used);
                int total = _used + n;
                if (_disabled || total == _expected)
                {
                    byte[] packet = _pending.Length == total ? _pending : new byte[total];
                    if (packet != _pending) Buffer.BlockCopy(_pending, 0, packet, 0, _used);
                    if (packet == _pending || _pending.Length > 65536) _pending = new byte[4];
                    Buffer.BlockCopy(cipher, pos, packet, _used, n);
                    packets.Add(packet);
                    _used = _expected = 0;
                }
                else
                {
                    // Растём по фактически полученным данным, не резервируем весь пакет по заголовку.
                    if (total > _pending.Length)
                        Array.Resize(ref _pending, Math.Min(_expected, Math.Max(total, _pending.Length * 2)));
                    Buffer.BlockCopy(cipher, pos, _pending, _used, n);
                    _used = total;
                }
                pos += n;
            }
            return packets;
        }

        private int PayloadLength(int size)
        {
            // Quick-ack занимает старший бит первого байта abridged или четвёртого LE.
            if (_tag == MtProtoTag.Abridged)
            {
                int words = size == 1 ? _header[0] & 127
                    : _header[1] | (_header[2] << 8) | (_header[3] << 16);
                return words * 4;
            }
            return _header[0] | (_header[1] << 8) | (_header[2] << 16) | ((_header[3] & 127) << 24);
        }

        public int Buffered { get { return _used; } }

        /// <summary>Однократно отдаёт незавершённый пакет, включая неполный заголовок.</summary>
        public byte[] Flush()
        {
            if (_used == 0) return Array.Empty<byte>();
            byte[] tail = new byte[_used];
            Buffer.BlockCopy(_pending, 0, tail, 0, _used);
            _pending = new byte[4];
            _used = _expected = 0;
            return tail;
        }
    }
}
