using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NetRatel.Infrastructure.Services;

internal static class BoundJobTaskOutput
{
    public static string? Project(string? payload, int byteLimit)
    {
        if (payload is null) return null;
        JsonObject result;
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject obj || obj.ContainsKey("outputSequence")) return null;
            result = obj;
        }
        catch (JsonException) { return null; }

        var truncated = false;
        foreach (var stream in new[] { "stdout", "stderr" })
        {
            var lines = result[stream] switch
            {
                JsonArray array => array,
                JsonValue value when value.TryGetValue<string>(out var text) => new JsonArray(JsonValue.Create(text)),
                _ => null
            };
            if (lines is null)
            {
                result.Remove(stream);
                continue;
            }
            var bounded = new JsonArray();
            foreach (var line in lines)
            {
                if (line is not JsonValue value || !value.TryGetValue<string>(out var text)) continue;
                var bytes = Encoding.UTF8.GetByteCount(line.ToJsonString()) + 1;
                if (bytes > byteLimit) { truncated = true; break; }
                bounded.Add(text);
                byteLimit -= bytes;
            }
            result[stream] = bounded;
        }
        if (truncated) result["outputTruncated"] = true;
        result["outputStreamed"] = false;
        return result.ToJsonString();
    }
}
