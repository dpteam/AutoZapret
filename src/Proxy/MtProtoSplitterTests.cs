using System;
using System.Collections.Generic;
using System.IO;

namespace AutoZapret.Proxy
{
    internal static class MtProtoSplitterTests
    {
        internal static void Run(Action<string, bool> check)
        {
            foreach (MtProtoTag tag in new[] { MtProtoTag.Abridged, MtProtoTag.Intermediate, MtProtoTag.Padded })
            {
                string prefix = "MTProto " + tag + ": ";
                foreach (int size in new[] { 16, 504, 508, 512, 65536 })
                {
                    byte[] first = Frame(tag, size, true);
                    byte[] next = Frame(tag, tag == MtProtoTag.Padded ? 11 : 8, false);
                    byte[] stream = Join(first, next);
                    bool ok = Fragments(tag, stream, first.Length, stream.Length);
                    for (int cut = 1; cut <= 3; cut++)
                        ok &= Fragments(tag, stream, first.Length, cut, 1, 7, 19, 301);
                    check(prefix + "quick-ack и следующий пакет, тело " + size, ok);
                }
                check(prefix + "по одному байту", Fragments(tag, Join(Frame(tag, 512, false),
                    Frame(tag, 4, true)), 516, 1));
                check(prefix + "нулевая длина после целого пакета", Zero(tag, Frame(tag, 0, true)));
                check(prefix + "неполный заголовок и тело, однократный Flush", Tail(tag));
            }
            check("MTProto: нулевая расширенная длина", Zero(MtProtoTag.Abridged, new byte[] { 255, 0, 0, 0 }));
            check("MTProto: неизвестный транспорт", FragmentsRaw());
            check("MTProto: лимит WS с заголовком", Limits());
            check("MTProto: переполнение длины", Reject(MtProtoTag.Intermediate, new byte[] { 255, 255, 255, 255 }));
        }

        private static byte[] Frame(MtProtoTag tag, int size, bool ack)
        {
            bool abr = tag == MtProtoTag.Abridged;
            int header = abr && size < 508 ? 1 : 4;
            byte[] bytes = new byte[header + size];
            if (abr)
            {
                bytes[0] = (byte)(header == 1 ? size / 4 : 127);
                if (header == 4) BitConverter.GetBytes(size / 4).AsSpan(0, 3).CopyTo(bytes.AsSpan(1));
            }
            else BitConverter.GetBytes(size).CopyTo(bytes, 0);
            if (ack) bytes[abr ? 0 : 3] |= 128;
            return bytes;
        }

        private static byte[] Join(byte[] a, byte[] b)
        {
            byte[] result = new byte[a.Length + b.Length];
            a.CopyTo(result, 0);
            b.CopyTo(result, a.Length);
            return result;
        }

        private static byte[] Pattern(int count)
        {
            byte[] bytes = new byte[count];
            for (int i = 0; i < count; i++) bytes[i] = (byte)((i + 73) % 251);
            return bytes;
        }

        private static bool Fragments(MtProtoTag tag, byte[] stream, int boundary, params int[] sizes)
        {
            var splitter = new MtProtoSplitter(tag);
            var parts = new List<byte[]>();
            byte[] output = Pattern(stream.Length);
            int pos = 0, step = 0;
            while (pos < stream.Length)
            {
                int n = Math.Min(stream.Length - pos, sizes[step++ % sizes.Length]);
                parts.AddRange(splitter.Feed(stream.AsSpan(pos, n).ToArray(), output.AsSpan(pos, n).ToArray(), n));
                pos += n;
                int ready = pos == stream.Length ? 2 : pos >= boundary ? 1 : 0;
                if (parts.Count != ready || splitter.Buffered != (ready == 2 ? 0 : ready == 1 ? pos - boundary : pos))
                    return false;
            }
            return output.AsSpan(0, boundary).SequenceEqual(parts[0]) && output.AsSpan(boundary).SequenceEqual(parts[1])
                && splitter.Flush().Length == 0;
        }

        private static bool Zero(MtProtoTag tag, byte[] zero)
        {
            var splitter = new MtProtoSplitter(tag);
            byte[] valid = Frame(tag, 4, false);
            byte[] stream = Join(valid, Join(zero, valid));
            byte[] output = Pattern(stream.Length);
            int cut = valid.Length + zero.Length - 1;
            var head = splitter.Feed(stream, output, cut);
            var tail = splitter.Feed(stream.AsSpan(cut).ToArray(), output.AsSpan(cut).ToArray(), stream.Length - cut);
            return head.Count == 1 && output.AsSpan(0, valid.Length).SequenceEqual(head[0])
                && tail.Count == 1 && output.AsSpan(valid.Length).SequenceEqual(tail[0])
                && splitter.Buffered == 0 && splitter.Flush().Length == 0
                && splitter.Feed(Join(valid, valid), 0, valid.Length * 2).Count == 1;
        }

        private static bool Tail(MtProtoTag tag)
        {
            var splitter = new MtProtoSplitter(tag);
            byte[] frame = Frame(tag, 512, false);
            byte[] output = Pattern(frame.Length);
            foreach (int n in new[] { 1, 2, 3, 4, 31, 515 })
                if (splitter.Feed(frame, output, n).Count != 0 || splitter.Feed(frame, output, 0).Count != 0
                    || splitter.Buffered != n || !output.AsSpan(0, n).SequenceEqual(splitter.Flush())
                    || splitter.Buffered != 0 || splitter.Flush().Length != 0) return false;
            var packets = splitter.Feed(Join(new byte[5], frame), 5, frame.Length);
            return packets.Count == 1 && frame.AsSpan().SequenceEqual(packets[0]);
        }

        private static bool FragmentsRaw()
        {
            var splitter = new MtProtoSplitter((MtProtoTag)99);
            byte[] data = Pattern(9);
            var packets = splitter.Feed(new byte[9], data, 9);
            return packets.Count == 1 && data.AsSpan().SequenceEqual(packets[0]) && splitter.Buffered == 0;
        }

        private static bool Limits()
        {
            int max = WsClient.MaxMessageLen - 4;
            var splitter = new MtProtoSplitter(MtProtoTag.Intermediate);
            return splitter.Feed(BitConverter.GetBytes(max), 0, 4).Count == 0 && splitter.Buffered == 4
                && Reject(MtProtoTag.Padded, BitConverter.GetBytes(max + 1))
                && Reject(MtProtoTag.Abridged, new byte[] { 127, 0, 0, 64 });
        }

        private static bool Reject(MtProtoTag tag, byte[] header)
        {
            var splitter = new MtProtoSplitter(tag);
            try
            {
                splitter.Feed(header, 0, 3);
                splitter.Feed(header, 3, 1);
                return false;
            }
            catch (InvalidDataException) { return splitter.Buffered == 0 && splitter.Flush().Length == 0; }
        }
    }
}
