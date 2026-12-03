using System.Buffers.Binary;

namespace NetRatel.API.Services.RemoteSupport;

/// <summary>Shares bounded viewer demand between the socket reader and the single media writer.</summary>
internal sealed class RemoteSupportV3ViewerFlow
{
    private const int VisibilityMessageBytes = 12;
    private readonly object _gate = new();
    private long _generation;
    private TaskCompletionSource? _resume;
    private PendingRender? _pending;

    public async Task<long> WaitForDemandAsync(CancellationToken ct)
    {
        while (true)
        {
            Task resumed;
            lock (_gate)
            {
                ct.ThrowIfCancellationRequested();
                if (_resume is null) return _generation;
                resumed = _resume.Task;
            }
            await resumed.WaitAsync(ct).ConfigureAwait(false);
        }
    }

    public Task<bool>? ExpectRender(long generation, long epoch, long sequence, long challenge)
    {
        lock (_gate)
        {
            if (_resume is not null || generation != _generation) return null;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = new(epoch, sequence, challenge, completion);
            return completion.Task;
        }
    }

    public void Receive(ReadOnlyMemory<byte> message)
    {
        lock (_gate)
        {
            if (message.Length == VisibilityMessageBytes)
            {
                var pause = message.Span[..4].SequenceEqual("NRP3"u8);
                if (!pause && !message.Span[..4].SequenceEqual("NRV3"u8))
                    throw new IOException("Invalid viewer visibility message.");
                var generation = BinaryPrimitives.ReadInt64LittleEndian(message.Span[4..]);
                if (generation <= _generation) throw new IOException("Stale viewer visibility generation.");

                _generation = generation;
                _pending?.Completion.TrySetResult(false);
                _pending = null;
                if (pause)
                    _resume ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
                else
                {
                    _resume?.TrySetResult();
                    _resume = null;
                }
                return;
            }

            if (_pending is not { } pending ||
                !RemoteSupportV3MediaWire.IsRenderAck(message, pending.Epoch, pending.Sequence, pending.Challenge))
                throw new IOException("The viewer did not acknowledge the current frame.");
            _pending = null;
            pending.Completion.TrySetResult(true);
        }
    }

    public static byte[] ResumeMessage(long generation)
    {
        var message = new byte[VisibilityMessageBytes];
        "NRV3"u8.CopyTo(message);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(4), generation);
        return message;
    }

    private sealed record PendingRender(long Epoch, long Sequence, long Challenge, TaskCompletionSource<bool> Completion);
}
