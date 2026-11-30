using System.Buffers.Binary;
using System.Text;

namespace RemoteFs.Agent;

/// <summary>
/// 备用通道的帧：4 字节大端长度 + UTF-8 JSON。同一连接串行传输请求与响应。
/// </summary>
internal static class AgentFrame
{
    /// <summary>单帧上限。工具参数里的文件内容会整段进来，留出比默认读取上限更大的余量。</summary>
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int AuthenticationMaxBytes = 16 * 1024;

    public static async Task WriteAsync(Stream stream, string json, CancellationToken cancellationToken)
    {
        var maximumByteCount = (long)json.Length * 3;
        if (json.Length == 0 || (maximumByteCount > MaxBytes && Encoding.UTF8.GetByteCount(json) > MaxBytes))
        {
            throw new InvalidOperationException($"帧长度超出 1 到 {MaxBytes} 字节");
        }
        var payload = Encoding.UTF8.GetBytes(json);

        var header = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(header, payload.Length);
        await stream.WriteAsync(header, cancellationToken);
        await stream.WriteAsync(payload, cancellationToken);
        await stream.FlushAsync(cancellationToken);
    }

    /// <summary>
    /// 读一帧。对端正常关闭且一个字节都没读到时返回 null。
    /// </summary>
    public static async Task<string?> ReadAsync(
        Stream stream, CancellationToken cancellationToken, int maximumBytes = MaxBytes)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, allowEmpty: true, cancellationToken))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length <= 0 || length > maximumBytes)
        {
            throw new InvalidOperationException($"帧长度 {length} 非法");
        }

        var payload = new byte[length];
        if (!await ReadExactAsync(stream, payload, allowEmpty: false, cancellationToken))
        {
            throw new InvalidOperationException("连接在帧中间断开");
        }

        return Encoding.UTF8.GetString(payload);
    }

    /// <summary>先校验帧头并取得预算，再分配正文；处理失败时也归还预算。</summary>
    public static async Task<AgentRequestFrame?> ReadRequestAsync(
        Stream stream, AgentFrameBudget budget, CancellationToken cancellationToken)
    {
        var header = new byte[4];
        if (!await ReadExactAsync(stream, header, allowEmpty: true, cancellationToken))
        {
            return null;
        }

        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        if (length is <= 0 or > MaxBytes)
        {
            throw new InvalidOperationException($"帧长度 {length} 非法");
        }

        var reservation = await budget.ReserveAsync(length, cancellationToken);
        try
        {
            var payload = new byte[length];
            await ReadExactAsync(stream, payload, allowEmpty: false, cancellationToken);
            return new AgentRequestFrame(Encoding.UTF8.GetString(payload), reservation);
        }
        catch
        {
            reservation.Dispose();
            throw;
        }
    }

    private static async Task<bool> ReadExactAsync(
        Stream stream, byte[] buffer, bool allowEmpty, CancellationToken cancellationToken)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0)
            {
                if (offset == 0 && allowEmpty)
                {
                    return false;
                }

                throw new InvalidOperationException("连接在帧中间断开");
            }

            offset += read;
        }

        return true;
    }
}
