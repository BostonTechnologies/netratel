using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NetRatel.API.Services.RemoteSupport;

// The browser may send only input events. Provider configuration and the entire
// Guacamole handshake, including Keystore material, stay on the API replica.
internal static class GuacamoleSession
{
    internal sealed class Login
    {
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? Domain { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }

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
            fields.Width = Math.Clamp(fields.Width, 800, 1920);
            fields.Height = Math.Clamp(fields.Height, 600, 1080);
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
        if (args.Length < 3 || args[0] != "args" || !args[1].StartsWith("VERSION_", StringComparison.Ordinal) ||
            !new[] { "hostname", "port", "username", "password", "security", "cert-fingerprints" }.All(args.Contains))
            throw new InvalidDataException("Incompatible Guacamole RDP protocol.");
        return (reader, args[1..]);
    }

    internal static async Task<StreamReader> ConnectAsync(Stream stream, int port, string pin, Login login, CancellationToken ct)
    {
        login.Validate();
        if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit)) throw new InvalidDataException("Missing RDP certificate.");
        var (reader, args) = await SelectAsync(stream, ct);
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
            "color-depth" => "24",
            "timeout" => "15",
            "disable-audio" or "disable-upload" or "disable-download" or "disable-copy" or "disable-paste" => "true",
            _ => ""
        };
        var data = Encoding.UTF8.GetBytes(Encode("size", width, height, "96") + Encode("audio") + Encode("video") +
            Encode("image", "image/png", "image/jpeg") + Encode(args.Skip(1).Select(Setting).Prepend(args[0]).Prepend("connect")));
        try { await stream.WriteAsync(data, ct); }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
            login.Password = login.Username = login.Domain = null;
        }
        if ((await InstructionAsync(reader, ct))[0] != "ready") throw new IOException("RDP provider refused the connection.");
        return reader;
    }

    internal static async Task<string> DisplayAsync(StreamReader reader, WebSocket socket, Func<Task> connected, CancellationToken ct)
    {
        var displayed = false;
        while (true)
        {
            var fields = await InstructionAsync(reader, ct);
            switch (fields[0])
            {
                case "error": return fields[^1] is "769" or "771" ? "authentication_failed" : "gateway_unavailable";
                case "disconnect": return "disconnected";
                case "required": return "authentication_failed";
                case "argv": case "file": case "pipe": case "clipboard": case "audio": case "video":
                    return "gateway_unavailable";
                case "img" or "png" or "jpeg" when !displayed:
                    await connected();
                    displayed = true;
                    break;
            }
            await socket.SendAsync(Encoding.UTF8.GetBytes(Encode(fields)), WebSocketMessageType.Text, true, ct);
        }
    }

    internal static async Task InputAsync(WebSocket socket, Stream stream, CancellationToken ct)
    {
        var buffer = new byte[512];
        while (!ct.IsCancellationRequested)
        {
            var length = await ReceiveAsync(socket, buffer, ct);
            var values = JsonSerializer.Deserialize<long[]>(buffer.AsSpan(0, length));
            var opcode = values switch
            {
                [0] => "nop",
                [1, >= 0] => "sync",
                [2, > 0 and <= uint.MaxValue, 0 or 1] => "key",
                [3, >= 0 and < 1920, >= 0 and < 1080, >= 0 and <= 31] => "mouse",
                [4, >= 0 and <= int.MaxValue, 0] => "ack",
                _ => throw new InvalidDataException("Unsupported desktop input.")
            };
            var instruction = opcode == "ack" ? Encode("ack", values[1].ToString(CultureInfo.InvariantCulture), "OK", "0") :
                Encode(values.Skip(1).Select(x => x.ToString(CultureInfo.InvariantCulture)).Prepend(opcode));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(instruction), ct);
        }
    }

    private static async Task<int> ReceiveAsync(WebSocket socket, byte[] buffer, CancellationToken ct)
    {
        var length = 0;
        while (length < buffer.Length)
        {
            var result = await socket.ReceiveAsync(buffer.AsMemory(length), ct);
            if (result.MessageType != WebSocketMessageType.Text) throw new EndOfStreamException();
            length += result.Count;
            if (result.EndOfMessage) return length;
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
