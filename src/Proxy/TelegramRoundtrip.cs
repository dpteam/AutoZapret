using System;
using System.Buffers.Binary;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using AutoZapret.Core;

namespace AutoZapret.Proxy
{
    /// <summary>Проверка транспорта без учётной записи. Успех — ответ на наш конкретный запрос.</summary>
    internal static class TelegramRoundtrip
    {
        internal const string Answer = "resPQ#05162463";

        internal static string Temporary(int dc, string relay, bool cfProxy, string socks = null,
            CancellationToken token = default)
        {
            using var server = new TgProxyServer();
            string secret = Settings.NewSecret();
            string error = server.Start("127.0.0.1", 0, secret, relay, cfProxy, socks, warmPool: false);
            return error ?? Check(server.Port, secret, dc, token);
        }

        internal static string Check(int port, string secretHex, int dc, CancellationToken token = default,
                                     IPAddress address = null)
        {
            if (dc == 0 || Math.Abs(dc) > 5) return "Нужен номер DC от 1 до 5.";
            byte[] secret = TgProxyServer.ParseSecret(secretHex);
            if (secret == null) return "Не задан секрет локального прокси.";
            address ??= IPAddress.Loopback;
            if (address.Equals(IPAddress.Any)) address = IPAddress.Loopback;
            if (address.Equals(IPAddress.IPv6Any)) address = IPAddress.IPv6Loopback;
            using var client = new TcpClient(address.AddressFamily) { NoDelay = true };
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromSeconds(45));
            using var stop = budget.Token.Register(client.Dispose);
            try
            {
                client.ConnectAsync(address, port, budget.Token).AsTask().GetAwaiter().GetResult();
                using NetworkStream stream = client.GetStream();
                byte[] init = ProxySelfTest.BuildClientInit(secret, dc, MtProtoTag.Padded);
                byte[] request = Request(out byte[] nonce);
                byte[] key = MtProtoHandshake.DeriveKey(init.AsSpan(8, 32).ToArray(), secret);
                using (var outgoing = new AesCtr(key, init.AsSpan(40, 16).ToArray()))
                {
                    outgoing.Skip(init.Length);
                    outgoing.Transform(request, 0, request.Length);
                }
                // Клиент первым посылает заголовок и запрос. Отдельного приветствия от прокси нет.
                stream.Write(init);
                stream.Write(request);
                MtProtoHandshake.DeriveReverse(init, secret, out byte[] reverseKey, out byte[] reverseIv);
                using var incoming = new AesCtr(reverseKey, reverseIv);
                byte[] header = new byte[4];
                stream.ReadExactly(header);
                incoming.Transform(header, 0, 4);
                int size = BinaryPrimitives.ReadInt32LittleEndian(header);
                if (size < 4 || size > 65536) return "Некорректная длина ответа Telegram.";
                byte[] body = new byte[size];
                stream.ReadExactly(body);
                incoming.Transform(body, 0, size);
                return Validate(body, nonce);
            }
            catch (Exception ex) when (ex is IOException || ex is SocketException || ex is OperationCanceledException || ex is ObjectDisposedException)
            {
                if (token.IsCancellationRequested) return "Проверка отменена.";
                if (budget.IsCancellationRequested) return "За 45 секунд ответ Telegram не получен.";
                if (ex is EndOfStreamException) return "Прокси закрыл соединение до получения полного ответа Telegram.";
                return "Не удалось получить ответ через локальный прокси: " + ex.Message;
            }
        }

        internal static byte[] Request(out byte[] nonce)
        {
            nonce = RandomNumberGenerator.GetBytes(16);
            byte[] packet = new byte[44];
            BinaryPrimitives.WriteInt32LittleEndian(packet, 40);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long messageId = ((now / 1000) << 32) | (((now % 1000) << 32) / 1000 & ~3L);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(12), messageId);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(20), 20);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(24), 0xbe7e8ef1);
            nonce.CopyTo(packet, 28);
            return packet;
        }

        internal static string Validate(ReadOnlySpan<byte> body, ReadOnlySpan<byte> nonce)
        {
            if (body.Length < 68 || BinaryPrimitives.ReadInt64LittleEndian(body) != 0)
                return "Некорректный заголовок ответа MTProto.";
            int length = BinaryPrimitives.ReadInt32LittleEndian(body.Slice(16));
            if (length < 48 || length > body.Length - 20 || length % 4 != 0 || body.Length - 20 - length > 15)
                return "Некорректная длина сообщения MTProto.";
            var data = body.Slice(20, length);
            if (BinaryPrimitives.ReadUInt32LittleEndian(data) != 0x05162463) return "Получен другой тип ответа вместо resPQ.";
            if (!data.Slice(4, 16).SequenceEqual(nonce)) return "Ответ Telegram относится к другому запросу.";
            // После двух nonce следуют TL-строка pq и вектор отпечатков ключей.
            int pqSize = data[36];
            int vector = 36 + ((pqSize + 4) & ~3);
            if (pqSize == 0 || pqSize > 8 || vector > length - 16 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(vector)) != 0x1cb5c415 ||
                BinaryPrimitives.ReadInt32LittleEndian(data.Slice(vector + 4)) * 8L != length - vector - 8)
                return "Неполный ответ resPQ.";
            return null;
        }
    }
}
