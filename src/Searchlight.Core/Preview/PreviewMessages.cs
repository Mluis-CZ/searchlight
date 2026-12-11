using System.Text.Json;

namespace Searchlight.Core.Preview;

/// <summary>Host → viewer page: load this file.</summary>
public sealed record PreviewLoadMessage(
    string Type,
    int RequestId,
    string Kind,
    string Url,
    string Name,
    string Ext,
    long? Size,
    string Theme,
    IReadOnlyDictionary<string, string> Strings);

/// <summary>Viewer page → host: <c>loaded</c>, <c>error</c>, <c>progress</c> or <c>perf</c> (stage in Message, elapsed Ms).</summary>
public sealed record ViewerEvent(string Type, int RequestId, string? Message, int? Percent, int? Ms = null);

/// <summary>JSON contract between the preview window and the bundled viewer page (camelCase).</summary>
public static class PreviewMessages
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string KindName(PreviewKind kind) => kind.ToString().ToLowerInvariant();

    public static string ToJson(PreviewLoadMessage message) => JsonSerializer.Serialize(message, Options);

    public static ViewerEvent? Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var ev = doc.RootElement.Deserialize<ViewerEvent>(Options);
            return ev is null || string.IsNullOrEmpty(ev.Type) ? null : ev;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
