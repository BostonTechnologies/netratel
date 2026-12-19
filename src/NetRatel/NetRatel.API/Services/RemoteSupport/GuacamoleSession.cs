using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using NetRatel.Shared.Contracts.RemoteSupport;

namespace NetRatel.API.Services.RemoteSupport;

// The browser may send only input events. Provider configuration and the entire
// Guacamole handshake, including Keystore material, stay on the API replica.
internal static class GuacamoleSession
{
    internal sealed class ProviderException(string code) : IOException("RDP provider refused the handshake.")
    {
        public string Code { get; } = code;
    }

    private static void CheckHandshake(string[] fields)
    {
        if (fields[0] == "error") throw new ProviderException(Failure(fields));
        if (fields[0] == "required") throw new ProviderException("authentication_failed");
    }

    internal sealed class Login
    {
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? Domain { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public bool Paste { get; set; }
        public bool Microphone { get; set; }

        public RemoteSupportV3Quality Quality { get; set; }

        internal void ApplyDisplaySettings()
        {
            if (!Enum.IsDefined(Quality)) throw new InvalidDataException("Unknown display profile.");
            if (Quality == RemoteSupportV3Quality.Automatic)
            {
                Width = Math.Clamp(Width, 800, 1920);
                Height = Math.Clamp(Height, 600, 1080);
                return;
            }

            // Explicit RDP profiles request a desktop size at connection time.
            // Capture pacing, bandwidth and JPEG settings only apply to native sharing.
            var size = RemoteSupportV3QualitySettings.For(Quality);
            (Width, Height) = (size.Width, size.Height);
        }

        internal void Validate()
        {
            if (Username is not { Length: > 0 and <= 256 } || Username.Any(char.IsControl) ||
                Password is not { Length: > 0 and <= 4096 } || Password.Contains('\0') ||
                Domain is { Length: > 255 } || Domain?.Any(char.IsControl) == true)
                throw new InvalidDataException("Invalid Windows authentication fields.");
            if (string.IsNullOrEmpty(Domain) && Username.IndexOf('\\') is > 0 and var slash)
            {
                Domain = Username[..slash];
                Username = Username[(slash + 1)..];
            }
            if (string.IsNullOrWhiteSpace(Username)) throw new InvalidDataException("Missing Windows account.");
        }
    }

    internal static async Task<Login> ReadLoginAsync(WebSocket socket, bool saved, CancellationToken ct)
    {
        var buffer = new byte[32768];
        try
        {
            var count = await ReceiveAsync(socket, buffer, ct);
            var fields = JsonSerializer.Deserialize<Login>(buffer.AsSpan(0, count)) ?? throw new InvalidDataException();
            if (saved && (fields.Username is not null || fields.Password is not null || fields.Domain is not null))
                throw new InvalidDataException("A saved account cannot be overridden.");
            return fields;
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    }

    internal static string Encode(params IEnumerable<string> values) =>
        string.Join(',', values.Select(v => FormattableString.Invariant($"{v.EnumerateRunes().Count()}.{v}"))) + ";";

    internal static async Task<(StreamReader Reader, string[] Arguments)> SelectAsync(Stream stream, CancellationToken ct)
    {
        await stream.WriteAsync("6.select,3.rdp;"u8.ToArray(), ct);
        var reader = new StreamReader(stream, new UTF8Encoding(false, true), false, 16384, true);
        var args = await InstructionAsync(reader, ct);
        CheckHandshake(args);
        if (args.Length < 3 || args[0] != "args" || !args[1].StartsWith("VERSION_", StringComparison.Ordinal) ||
            !new[] { "hostname", "port", "username", "password", "security", "cert-fingerprints" }.All(args.Contains))
            throw new InvalidDataException("Incompatible Guacamole RDP protocol.");
        return (reader, args[1..]);
    }

    internal static async Task<StreamReader> ConnectAsync(Stream stream, int port, string pin, Login login, CancellationToken ct, Action? submitting = null, WindowsDesktopStreams? extensions = null)
    {
        login.Validate();
        login.ApplyDisplaySettings();
        if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Missing RDP certificate.");
        var (reader, args) = await SelectAsync(stream, ct);
        if (extensions is not null)
        {
            extensions.Paste &= args.Contains("disable-paste") && args.Contains("disable-copy");
            extensions.Microphone &= args.Contains("enable-audio-input") && args.Contains("disable-audio");
        }
        var width = login.Width.ToString(CultureInfo.InvariantCulture);
        var height = login.Height.ToString(CultureInfo.InvariantCulture);
        string Setting(string key) => key switch
        {
            "hostname" => "127.0.0.1",
            "port" => port.ToString(CultureInfo.InvariantCulture),
            "security" => "nla",
            "ignore-cert" or "cert-tofu" or "disable-auth" => "false",
            "cert-fingerprints" => "sha256:" + pin,
            "username" => login.Username!,
            "domain" => login.Domain ?? "",
            "password" => login.Password!,
            "width" => width,
            "height" => height,
            "dpi" => "96",
            "color-depth" => login.Quality == RemoteSupportV3Quality.LowBandwidth ? "16" : "32",
            "disable-gfx" when login.Quality == RemoteSupportV3Quality.LowBandwidth => "true",
            "force-lossless" when login.Quality == RemoteSupportV3Quality.HighClarity => "true",
            "timeout" => "15",
            "enable-audio-input" => extensions?.Microphone == true ? "true" : "false",
            "disable-paste" when extensions?.Paste == true => "false",
            "disable-audio" or "disable-upload" or "disable-download" or "disable-copy" or "disable-paste" => "true",
            _ => ""
        };
        var data = Encoding.UTF8.GetBytes(Encode("size", width, height, "96") + Encode("audio") + Encode("video") +
            Encode("image", "image/png", "image/jpeg") + Encode(args.Skip(1).Select(Setting).Prepend(args[0]).Prepend("connect")));
        try
        {
            ct.ThrowIfCancellationRequested();
            submitting?.Invoke();
            await stream.WriteAsync(data, ct);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            login.Password = login.Username = login.Domain = null;
        }
        var response = await InstructionAsync(reader, ct);
        CheckHandshake(response);
        if (response[0] != "ready") throw new ProviderException("provider_failure");
        return reader;
    }

    internal static async Task<string> DisplayAsync(StreamReader reader, WebSocket socket, Func<Task> connected, CancellationToken ct, WindowsDesktopStreams extensions)
    {
        var displayed = false;
        while (true)
        {
            var fields = await InstructionAsync(reader, ct);
            if (fields[0] == "ack")
            {
                if (extensions.ProviderAck(fields) is not { } state) continue;
                await socket.SendAsync(Encoding.UTF8.GetBytes(Encode(state)), WebSocketMessageType.Text, true, ct);
                continue;
            }
            extensions.TrackDisplay(fields);
            switch (fields[0])
            {
                case "error": return Failure(fields);
                case "disconnect": return "disconnected";
                case "required": return "authentication_failed";
                case "nr-state": case "argv": case "file": case "pipe": case "clipboard": case "audio": case "video":
                    return "gateway_unavailable";
                case "img" or "png" or "jpeg" or "rect" or "copy" or "cfill" when !displayed && IsDesktopUpdate(fields):
                    await connected();
                    displayed = true;
                    extensions.Displayed();
                    break;
            }
            await socket.SendAsync(Encoding.UTF8.GetBytes(Encode(fields)), WebSocketMessageType.Text, true, ct);
        }
    }

    // A cursor image on a negative buffer may precede the actual desktop.
    // A solid desktop can be represented entirely by filled rectangles.
    internal static bool IsDesktopUpdate(string[] fields) => fields is
        ["img", _, _, "0", ..] or ["png" or "jpeg" or "cfill", _, "0", ..] or
        ["copy", _, _, _, _, _, _, "0", ..] or ["rect", "0", ..];

    // Guacamole maps several FreeRDP failures to the same status. Only
    // disambiguate known provider strings. Never forward arbitrary error text.
    internal static string Failure(string[] fields) => fields switch
    {
        ["error", "Security negotiation failed (wrong security type?)", "769"] => "nla_negotiation_failed",
        ["error", "Authentication failure (invalid credentials?)", "769"] => "invalid_credentials",
        ["error", _, "769"] => "authentication_failed",
        ["error", _, "771"] => "windows_access_denied",
        ["error", "SSL/TLS connection failed (untrusted/self-signed certificate?)", "519"] => "listener_tls_failed",
        ["error", _, "519" or "520"] => "rdp_unavailable",
        ["error", _, "521"] => "windows_session_conflict",
        ["error", _, "522"] => "windows_timeout",
        ["error", _, "523"] => "windows_disconnected",
        ["error", _, "776"] => "provider_input_timeout",
        ["error", _, "514" or "515"] => "transport_interrupted",
        _ => "provider_failure"
    };

    internal static async Task InputAsync(WebSocket socket, Stream stream, CancellationToken ct, WindowsDesktopStreams extensions)
    {
        var buffer = new byte[RemoteSupportPaste.MaximumBytes + 17];
        // guacd expects application traffic within 15 seconds. Browser timers
        // may be suspended. Keep one socket read and one provider writer, both
        // governed by browser, Client and authorization cancellation.
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        var tick = timer.WaitForNextTickAsync(ct).AsTask();
        var keepAlive = "3.nop;"u8.ToArray();
        var sent = false;
        while (!ct.IsCancellationRequested)
        {
            var receive = ReceiveInputAsync(socket, buffer, ct);
            while (await Task.WhenAny(tick, receive) == tick)
            {
                if (!await tick) return;
                if (!sent) await stream.WriteAsync(keepAlive, ct);
                sent = false;
                tick = timer.WaitForNextTickAsync(ct).AsTask();
            }
            var (length, type) = await receive;
            if (type == WebSocketMessageType.Binary)
            {
                try { await extensions.BinaryAsync(buffer.AsMemory(0, length), stream, ct); }
                finally { CryptographicOperations.ZeroMemory(buffer.AsSpan(0, length)); }
                sent = true;
                continue;
            }
            if (length > 512) throw new InvalidDataException();
            var values = JsonSerializer.Deserialize<long[]>(buffer.AsSpan(0, length));
            if (values is [6, >= 0 and <= 2, > 0 and <= int.MaxValue] && extensions.Microphone)
            {
                await extensions.MicrophoneAsync((int)values[1], (int)values[2], stream, ct);
                continue;
            }
            if (values is [5, > 0] && extensions.Paste)
            {
                await extensions.CommitAsync(values[1], stream, ct);
                continue;
            }
            if (values is [2, _, 1] or [3, _, _, > 0]) extensions.CancelInsertion();
            var opcode = values switch
            {
                [0] => "nop",
                [1, >= 0] => "sync",
                [2, > 0 and <= uint.MaxValue, 0 or 1] => "key",
                [3, >= 0 and < 1920, >= 0 and < 1080, >= 0 and <= 31] => "mouse",
                [4, >= 0 and <= int.MaxValue, 0] when extensions.DisplayAck((int)values[1]) => "ack",
                [4, >= 0 and <= int.MaxValue, 0] => null,
                _ => throw new InvalidDataException("Unsupported desktop input.")
            };
            if (opcode is null) continue;
            var instruction = opcode == "ack" ? Encode("ack", values[1].ToString(CultureInfo.InvariantCulture), "OK", "0") :
                Encode(values.Skip(1).Select(x => x.ToString(CultureInfo.InvariantCulture)).Prepend(opcode));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(instruction), ct);
            sent = true;
        }
    }

    private static async Task<int> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var (length, type) = await ReceiveInputAsync(socket, buffer, ct);
        return type == WebSocketMessageType.Text ? length : throw new InvalidDataException();
    }

    private static async Task<(int, WebSocketMessageType)> ReceiveInputAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        using var assembly = CancellationTokenSource.CreateLinkedTokenSource(ct);
        while (length < buffer.Length)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), assembly.Token);
            if (length == 0 && !result.EndOfMessage) assembly.CancelAfter(TimeSpan.FromSeconds(3));
            if (result.MessageType == WebSocketMessageType.Close || result.Count == 0) throw new EndOfStreamException();
            length += result.Count;
            if (result.EndOfMessage) return (length, result.MessageType);
        }
        throw new InvalidDataException("Desktop input exceeds limit.");
    }

    // Protocol lengths count Unicode scalar values. Bound both the frame and element count.
    internal static async Task<string[]> InstructionAsync(StreamReader reader, CancellationToken ct)
    {
        var fields = new List<string>();
        var next = new char[1];
        var remaining = 1024 * 1024;
        async ValueTask<char> ReadAsync()
        {
            if (await reader.ReadAsync(next, ct) == 0) throw new EndOfStreamException();
            return next[0];
        }
        while (fields.Count < 256)
        {
            var length = 0;
            var digits = 0;
            var c = await ReadAsync();
            while (char.IsAsciiDigit(c) && ++digits <= 7)
            {
                length = length * 10 + c - '0';
                c = await ReadAsync();
            }
            if (c != '.' || digits == 0 || length > remaining) throw new InvalidDataException();
            remaining -= length;
            var value = new char[length];
            if (await reader.ReadBlockAsync(value.AsMemory(), ct) != length) throw new EndOfStreamException();
            var extra = value.Count(char.IsHighSurrogate);
            if (extra == 0) fields.Add(new string(value));
            else
            {
                var text = new StringBuilder().Append(value);
                while (extra-- > 0)
                {
                    var unit = await ReadAsync();
                    if (char.IsHighSurrogate(unit)) extra++;
                    text.Append(unit);
                }
                fields.Add(text.ToString());
            }
            var end = await ReadAsync();
            if (end == ';') return fields.ToArray();
            if (end != ',') throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }
}
