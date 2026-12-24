using System.Text.Json;

namespace VoiceType.Uno.Meetings;

/// <summary>
/// The lines of the macOS helper's <c>watch</c> mode: one JSON array per change,
/// <c>[{"pid":1,"name":"us.zoom.xos","capture":true,"active":true}]</c>.
/// </summary>
public static class HelperActivity
{
    public static IReadOnlyList<AudioClient>? Parse(string line)
    {
        try
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind != JsonValueKind.Array)
                return null;
            return [.. document.RootElement.EnumerateArray().Select(e => new AudioClient(
                e.GetProperty("pid").GetInt32(), e.GetProperty("name").GetString() ?? "",
                e.GetProperty("capture").GetBoolean(), e.GetProperty("active").GetBoolean()))];
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}
