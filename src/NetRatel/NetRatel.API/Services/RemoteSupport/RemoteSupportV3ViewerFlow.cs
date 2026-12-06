using System.Buffers.Binary;
using NetRatel.AgentGateway.Contracts.V1;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

/// <summary>Shares bounded viewer demand between the socket reader and the single media writer.</summary>
internal sealed class RemoteSupportV3ViewerFlow(TimeProvider? clock = null)
{
    private const int VisibilityMessageBytes = 12;
    private const int DisplaySelectionMessageBytes = 24;
    private readonly object _gate = new();
    private long _generation;
    private TaskCompletionSource? _resume;
    private PendingRender? _pending;
    private RenderedFrame? _latest;
    private RenderedFrame? _previous;
    private long _lastRenderedSequence;
    private RemoteSupportV3Quality? _quality;
    private RemoteSupportV3DisplayTopology? _topology;
    private long _displayGeneration;
    private RemoteSupportV3DisplaySelection? _selection;
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public bool HasFreshRender
    {
        get { lock (_gate) return IsFresh(_latest); }
    }

    public long LastRenderedSequence
    {
        get { lock (_gate) return _lastRenderedSequence; }
    }

    public RemoteSupportV3Quality? Quality
    {
        get { lock (_gate) return _quality; }
    }

    public void EnableQualitySelection()
    {
        lock (_gate) _quality = RemoteSupportV3Quality.Automatic;
    }

    public RemoteSupportV3DisplaySelection TakeDisplaySelection(long generation)
    {
        lock (_gate)
        {
            if (generation != _generation || _selection is not { } selection) return new();
            _selection = null;
            return selection;
        }
    }

    public void ObserveTopology(long generation, RemoteSupportV3DisplayTopology topology)
    {
        lock (_gate)
        {
            if (generation == _displayGeneration) return;
            _displayGeneration = generation;
            _topology = topology;
            InvalidateRender();
        }
    }

    public bool AllowsInput(RemoteSupportV3Input input)
    {
        lock (_gate)
            return IsFresh(_latest) &&
                (Matches(_latest, input) || IsFresh(_previous) && Matches(_previous, input));
    }

    private bool IsFresh(RenderedFrame? frame) =>
        _resume is null && frame is not null && _clock.GetElapsedTime(frame.At) < RemoteSupportV3ControlProtocol.FreshFrame;

    private static bool Matches(RenderedFrame? frame, RemoteSupportV3Input input) =>
        frame?.Sequence == input.RenderedSequence && frame.DisplayGeneration == input.DisplayGeneration;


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

    public Task<bool>? ExpectRender(long generation, long epoch, long sequence, long challenge, long displayGeneration = 0)
    {
        lock (_gate)
        {
            if (_resume is not null || generation != _generation) return null;
            var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending = new(epoch, sequence, challenge, displayGeneration, completion);
            return completion.Task;
        }
    }

    public void Receive(ReadOnlyMemory<byte> message)
    {
        lock (_gate)
        {
            if (message.Length == 5 && message.Span[..4].SequenceEqual("NRQ3"u8))
            {
                if (_quality is null || message.Span[4] > (byte)RemoteSupportV3Quality.HighClarity)
                    throw new IOException("Invalid viewer quality selection.");
                _quality = (RemoteSupportV3Quality)message.Span[4];
                return;
            }

            if (message.Length == DisplaySelectionMessageBytes && message.Span[..4].SequenceEqual("NRL3"u8))
            {
                SelectDisplay(message.Span);
                return;
            }

            if (message.Length == VisibilityMessageBytes)
            {
                var pause = message.Span[..4].SequenceEqual("NRP3"u8);
                if (!pause && !message.Span[..4].SequenceEqual("NRV3"u8))
                    throw new IOException("Invalid viewer visibility message.");
                var generation = BinaryPrimitives.ReadInt64LittleEndian(message.Span[4..]);
                if (generation <= _generation) throw new IOException("Stale viewer visibility generation.");

                _generation = generation;
                InvalidateRender();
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
            _previous = _latest?.DisplayGeneration == pending.DisplayGeneration ? _latest : null;
            _latest = new(pending.Sequence, pending.DisplayGeneration, _clock.GetTimestamp());
            _lastRenderedSequence = pending.Sequence;
            pending.Completion.TrySetResult(true);
        }
    }

    private void SelectDisplay(ReadOnlySpan<byte> message)
    {
        var demand = BinaryPrimitives.ReadInt64LittleEndian(message[4..]);
        var displayGeneration = BinaryPrimitives.ReadInt64LittleEndian(message[12..]);
        var displayId = BinaryPrimitives.ReadUInt32LittleEndian(message[20..]);
        if (_topology is null || _resume is not null || demand <= _generation ||
            displayGeneration <= 0 || displayGeneration > _displayGeneration ||
            displayId is <= 0 or > RemoteSupportV3Protocol.MaximumDisplays)
            throw new IOException("Invalid viewer display selection.");

        _generation = demand;
        InvalidateRender();
        // Hotplug can overtake the request. Keep the current authorized display in that case.
        _selection = displayGeneration == _displayGeneration && _topology.Displays.Any(display => display.Id == displayId)
            ? new() { Generation = displayGeneration, Id = displayId } : null;
    }

    private void InvalidateRender()
    {
        _latest = null;
        _previous = null;
        _pending?.Completion.TrySetResult(false);
        _pending = null;
    }

    public static byte[] ResumeMessage(long generation)
    {
        var message = new byte[VisibilityMessageBytes];
        "NRV3"u8.CopyTo(message);
        BinaryPrimitives.WriteInt64LittleEndian(message.AsSpan(4), generation);
        return message;
    }

    private sealed record PendingRender(long Epoch, long Sequence, long Challenge, long DisplayGeneration,
        TaskCompletionSource<bool> Completion);
    private sealed record RenderedFrame(long Sequence, long DisplayGeneration, long At);
}
