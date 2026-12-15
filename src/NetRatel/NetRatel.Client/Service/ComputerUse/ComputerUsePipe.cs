using System;
using System.Buffers.Binary;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NetRatel.Shared.Contracts.ComputerUse;

namespace NetRatel.Client.Service.ComputerUse;

internal static class ComputerUsePipe
{
    public static async Task WriteAsync<T>(Stream pipe, T message, int limit, CancellationToken ct)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, ComputerUseContract.JsonOptions);
        if (bytes.Length > limit) throw new IOException("Computer Use message exceeds the negotiated limit.");
        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, ct).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public static async Task<T> ReadAsync<T>(Stream pipe, int limit, CancellationToken ct)
    {
        var header = new byte[sizeof(int)];
        await pipe.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > limit) throw new IOException("Computer Use frame length is invalid.");
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(bytes, ComputerUseContract.JsonOptions) ?? throw new IOException("Missing Computer Use payload.");
    }
}
