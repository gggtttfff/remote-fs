using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Renci.SshNet;

namespace AgentPerformance;

internal readonly record struct Reply(string Text, int ResponseBytes);

internal sealed class AgentClient : IDisposable
{
    private const int MaximumFrameBytes = 32 * 1024 * 1024;
    private readonly TcpClient _client = new() { NoDelay = true };

    public static async Task<AgentClient> ConnectAsync(int port, string privateKeyPath, CancellationToken cancellationToken)
    {
        var connection = new AgentClient();
        try
        {
            await connection._client.ConnectAsync("127.0.0.1", port, cancellationToken);
            await connection.WriteAsync(new { type = "hello" }, cancellationToken);
            var challenge = await connection.ReadAsync(cancellationToken);
            using var document = JsonDocument.Parse(challenge);
            if (document.RootElement.GetProperty("type").GetString() != "challenge")
            {
                throw new IOException("Agent did not return an authentication challenge");
            }

            var nonce = Convert.FromBase64String(document.RootElement.GetProperty("nonce").GetString()!);
            // 1.1 冷连接计入私钥加载与签名，热连接只认证一次
            using var privateKey = new PrivateKeyFile(privateKeyPath);
            var signature = privateKey.Key.Sign(nonce);
            await connection.WriteAsync(new
            {
                type = "authenticate",
                signature = Convert.ToBase64String(signature)
            }, cancellationToken);
            using var authentication = JsonDocument.Parse(await connection.ReadAsync(cancellationToken));
            if (!authentication.RootElement.GetProperty("ok").GetBoolean())
            {
                throw new IOException("Agent rejected the temporary benchmark key");
            }
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public async Task<Reply> CallAsync(string tool, object arguments, CancellationToken cancellationToken)
    {
        await WriteAsync(new { tool, arguments }, cancellationToken);
        var response = await ReadAsync(cancellationToken);
        using var document = JsonDocument.Parse(response);
        var text = document.RootElement.GetProperty("text").GetString() ?? string.Empty;
        if (!document.RootElement.GetProperty("ok").GetBoolean())
        {
            throw new IOException($"{tool}: {text}");
        }
        return new Reply(text, response.Length + 4);
    }

    private async Task WriteAsync(object value, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value);
        if (payload.Length is <= 0 or > MaximumFrameBytes)
        {
            throw new IOException($"Invalid outgoing frame length: {payload.Length}");
        }
        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        var stream = _client.GetStream();
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
    }

    private async Task<byte[]> ReadAsync(CancellationToken cancellationToken)
    {
        var stream = _client.GetStream();
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, cancellationToken);
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaximumFrameBytes)
        {
            throw new IOException($"Invalid incoming frame length: {length}");
        }
        var payload = new byte[length];
        await stream.ReadExactlyAsync(payload, cancellationToken);
        return payload;
    }

    public void Dispose() => _client.Dispose();
}
