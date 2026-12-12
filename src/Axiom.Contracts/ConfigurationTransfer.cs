using System.Buffers.Binary;

namespace Axiom.Contracts;

// The user process alone opens the selected file. The privileged host receives only bounded data.
public sealed record ConfigurationTransfer(int Bytes, string? Summary = null, string? Confirmation = null)
{
    public const int MaximumBytes = 40 * 1024 * 1024;
    public static async Task WriteAsync(Stream stream, byte[] data, CancellationToken token)
    {
        if (data.Length is < 1 or > MaximumBytes) throw new InvalidDataException("备份文件大小无效。");
        var header = new byte[4];
        for (var offset = 0; offset < data.Length; offset += AutomationProtocol.MaximumFrame)
        {
            var count = Math.Min(data.Length - offset, AutomationProtocol.MaximumFrame);
            BinaryPrimitives.WriteInt32LittleEndian(header, count);
            await stream.WriteAsync(header, token);
            await stream.WriteAsync(data.AsMemory(offset, count), token);
        }
        await stream.FlushAsync(token);
    }
    public async Task<byte[]> ReadAsync(Stream stream, CancellationToken token)
    {
        if (Bytes is < 1 or > MaximumBytes) throw new InvalidDataException("备份文件大小无效。");
        var result = new byte[Bytes];
        var header = new byte[4];
        for (var offset = 0; offset < Bytes; offset += AutomationProtocol.MaximumFrame)
        {
            var count = Math.Min(Bytes - offset, AutomationProtocol.MaximumFrame);
            await stream.ReadExactlyAsync(header, token);
            if (BinaryPrimitives.ReadInt32LittleEndian(header) != count) throw new InvalidDataException("备份分帧长度无效。");
            await stream.ReadExactlyAsync(result.AsMemory(offset, count), token);
        }
        return result;
    }
}
