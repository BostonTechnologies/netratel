using System.Buffers.Binary;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

// Per claimed tunnel. Output (display) IDs and input IDs are distinct namespaces.
// Only the browser-input pump writes guacd. Only the display pump sends to WSS.
internal sealed partial class WindowsDesktopStreams(TimeProvider clock, Func<CancellationToken, Task> authorize,
    Action<string> audit, Func<CancellationToken, Task>? authorizeMicrophone = null)
{
    private readonly object _gate = new();
    // Image ACKs may come back after the display reader has consumed end.
    private readonly Dictionary<int, long?> _images = [];
    private int _nextId;
    private int _lastRequest;
    private long _issued;
    private int _clipboard;
    private bool _ready;
    private bool _insert;
    private bool _displayed;
    private long? _lastPaste;
    public bool Paste { get; set; }

    internal void Displayed() { lock (_gate) _displayed = true; }

    internal void TrackDisplay(string[] fields)
    {
        if (fields is not ["img" or "end", var stream, ..] ||
            !int.TryParse(stream, NumberStyles.None, CultureInfo.InvariantCulture, out var id)) return;
        lock (_gate)
        {
            if (fields[0] == "end")
            {
                if (_images.ContainsKey(id)) _images[id] = clock.GetTimestamp();
                return;
            }
            if (_images.Count >= 1024 && !_images.ContainsKey(id))
            {
                foreach (var image in _images.Where(entry => entry.Value is not null).OrderBy(entry => entry.Value).Take(256).ToArray())
                    _images.Remove(image.Key);
                if (_images.Count >= 1024) throw new InvalidDataException();
            }
            _images[id] = null;
        }
    }

    internal bool DisplayAck(int id)
    {
        lock (_gate) return _images.TryGetValue(id, out var ended) &&
            (ended is null || clock.GetElapsedTime(ended.Value).TotalSeconds <= 3);
    }

    internal string[]? ProviderAck(string[] fields)
    {
        if (fields is not ["ack", var stream, var message, var status] ||
            !int.TryParse(stream, NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
            return null;
        lock (_gate)
        {
            if (id == _audioId) return AudioAck(message, status);
            if (id != _clipboard || _ready || message != "CLIPRDR") return null;
            var ready = status == "0" && RemoteSupportPaste.IsFresh(_issued, clock.GetUtcNow());
            _ready = ready && _insert;
            if (!_ready) _clipboard = 0;
            audit(ready ? "clipboard_advertised" : "clipboard_uncertain");
            return ["nr-state", ready ? "paste_ready" : "paste_uncertain", _lastRequest.ToString(CultureInfo.InvariantCulture)];
        }
    }

    internal async Task BinaryAsync(ReadOnlyMemory<byte> packet, Stream provider, CancellationToken ct)
    {
        if (packet.Span.StartsWith("NRM1"u8))
        {
            await FrameAsync(packet, provider, ct);
            return;
        }
        if (!Paste || packet.Length is <= 17 or > 17 + RemoteSupportPaste.MaximumBytes ||
            !packet.Span[..4].SequenceEqual("NRP1"u8) || packet.Span[16] > 1 ||
            !RemoteSupportPaste.ValidText(packet.Span[17..])) throw new InvalidDataException();
        var request = BinaryPrimitives.ReadInt32LittleEndian(packet.Span[4..]);
        var issued = BinaryPrimitives.ReadInt64LittleEndian(packet.Span[8..]);
        var now = clock.GetTimestamp();
        if (_lastPaste is { } last && clock.GetElapsedTime(last, now).TotalMilliseconds < 250)
            throw new InvalidDataException();
        _lastPaste = now;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        ct = deadline.Token;
        await authorize(ct);
        string id;
        lock (_gate)
        {
            if (!_displayed || request <= _lastRequest || !RemoteSupportPaste.IsFresh(issued, clock.GetUtcNow()) ||
                _clipboard != 0 && !_ready && RemoteSupportPaste.IsFresh(_issued, clock.GetUtcNow()) || _nextId >= 511)
                throw new InvalidDataException();
            _issued = issued;
            _insert = packet.Span[16] == 1;
            _lastRequest = request;
            _ready = false;
            _clipboard = ++_nextId;
            id = _clipboard.ToString(CultureInfo.InvariantCulture);
        }

        var text = Encoding.UTF8.GetBytes(RemoteSupportPaste.WindowsText(packet.Span[17..]));
        try
        {
            await WriteAsync(provider, GuacamoleSession.Encode("clipboard", id, "text/plain"), ct);
            for (var offset = 0; offset < text.Length; offset += 4096)
                await WriteAsync(provider, GuacamoleSession.Encode("blob", id,
                    Convert.ToBase64String(text, offset, Math.Min(4096, text.Length - offset))), ct);
            // The provider stages blobs privately. Recheck against the live grant
            // and owner before end makes the text visible to Windows.
            await authorize(ct);
            if (!RemoteSupportPaste.IsFresh(issued, clock.GetUtcNow())) throw new InvalidDataException();
            await WriteAsync(provider, GuacamoleSession.Encode("end", id), ct);
        }
        finally { CryptographicOperations.ZeroMemory(text); }
    }

    internal async Task CommitAsync(long request, Stream provider, CancellationToken ct)
    {
        await authorize(ct);
        lock (_gate)
        {
            if (!_ready || request != _lastRequest || !RemoteSupportPaste.IsFresh(_issued, clock.GetUtcNow()))
                return;
            _ready = false;
            _clipboard = 0;
        }
        await WriteAsync(provider, GuacamoleSession.Encode("key", "65507", "1") + GuacamoleSession.Encode("key", "118", "1")
            + GuacamoleSession.Encode("key", "118", "0") + GuacamoleSession.Encode("key", "65507", "0"), ct);
        audit("paste_chord_sent");
    }

    internal void CancelInsertion()
    {
        lock (_gate)
        {
            _insert = false;
            if (_ready) _clipboard = 0;
            _ready = false;
        }
    }

    private static async Task WriteAsync(Stream provider, string value, CancellationToken ct)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        try { await provider.WriteAsync(bytes, ct); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
