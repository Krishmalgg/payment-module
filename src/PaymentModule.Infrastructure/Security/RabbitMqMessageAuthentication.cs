using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using RabbitMQ.Client;

namespace PaymentMessaging.Security;

// Wire contract shared by the main and payment servers. Keep both copies in sync.
internal static class RabbitMqMessageAuthentication
{
    private const string SignatureHeader = "x-payment-signature";
    private const long MaxAgeSeconds = 300;

    public static byte[] ReadKey(string? configuredKey, string setting)
    {
        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            try
            {
                var key = Convert.FromBase64String(configuredKey);
                if (key.Length >= 32) return key;
            }
            catch (FormatException)
            {
                // Report the setting name without exposing the value.
            }
        }
        throw new InvalidOperationException($"Configure {setting} with a Base64-encoded key of at least 32 bytes.");
    }

    public static void Sign(byte[] key, string queue, BasicProperties properties, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        properties.Timestamp = new AmqpTimestamp(now.ToUnixTimeSeconds());
        properties.MessageId = Guid.NewGuid().ToString("N");
        properties.Headers ??= new Dictionary<string, object?>();
        properties.Headers[SignatureHeader] = Convert.ToHexString(Tag(key, queue, properties, body));
    }

    public static bool Verify(byte[] key, string queue, IReadOnlyBasicProperties properties, ReadOnlySpan<byte> body, DateTimeOffset now)
    {
        var timestamp = properties.Timestamp.UnixTime;
        var current = now.ToUnixTimeSeconds();
        if (timestamp < current - MaxAgeSeconds || timestamp > current + MaxAgeSeconds ||
            !Guid.TryParseExact(properties.MessageId, "N", out _))
            return false;

        var signature = Header(properties, SignatureHeader);
        if (signature.Length != 64) return false;
        try
        {
            return CryptographicOperations.FixedTimeEquals(
                Convert.FromHexString(signature), Tag(key, queue, properties, body));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Header(IReadOnlyBasicProperties properties, string name)
    {
        if (properties.Headers?.TryGetValue(name, out var value) != true) return string.Empty;
        return value switch
        {
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            _ => string.Empty
        };
    }

    private static byte[] Tag(byte[] key, string queue, IReadOnlyBasicProperties properties, ReadOnlySpan<byte> body)
    {
        using var input = new MemoryStream();
        using var writer = new BinaryWriter(input, Encoding.UTF8, leaveOpen: true);
        writer.Write("papermaker-rabbitmq-v1");
        writer.Write(queue);
        writer.Write(properties.Timestamp.UnixTime);
        writer.Write(properties.MessageId ?? string.Empty);
        writer.Write(properties.CorrelationId ?? string.Empty);
        writer.Write(properties.ReplyTo ?? string.Empty);
        writer.Write(Header(properties, "x-idempotency-key"));
        writer.Write(Header(properties, "Idempotency-Key"));
        writer.Write(body);
        writer.Flush();
        return HMACSHA256.HashData(key, input.GetBuffer().AsSpan(0, (int)input.Length));
    }
}
