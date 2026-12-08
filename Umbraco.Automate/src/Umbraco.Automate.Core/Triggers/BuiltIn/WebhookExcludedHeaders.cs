using System.Buffers;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Umbraco.Automate.Core.Triggers.BuiltIn;

/// <summary>
/// The request headers that are left out of <see cref="WebhookTriggerOutput.Headers"/>, and the
/// helpers that remove them from already-serialized trigger data. Kept in one place so capture,
/// replay and the data migration all agree on the list.
/// </summary>
/// <remarks>
/// The JSON helpers stream the text through a reader and writer rather than building a node tree,
/// so duplicate or case-variant keys in stored data are tolerated: every matching key is removed
/// and everything else is written back as it was.
/// </remarks>
internal static class WebhookExcludedHeaders
{
    private const int MaxJsonDepth = 256;
    private const string ArraySegment = "[]";

    // Trigger data as stored on a run: { "headers": { ... } }.
    private static readonly string[][] TriggerDataPaths = [["headers"]];

    // Workflow instance data, as written by the persistence provider (Newtonsoft, PascalCase):
    // the normalized form is { "TriggerOutput": { "headers": ... } }; the legacy form wraps that in "Data".
    private static readonly string[][] WorkflowDataPaths =
    [
        ["TriggerOutput", "headers"],
        ["Data", "TriggerOutput", "headers"],
    ];

    // Keeps quotes and non-ASCII text as written, so a cleaned row differs from the original only by the removed headers.
    private static readonly JsonWriterOptions WriterOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        MaxDepth = MaxJsonDepth,
    };

    /// <summary>
    /// Credential and session headers that belong to the caller, not to the automation.
    /// </summary>
    public static readonly IReadOnlySet<string> Names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "Cookie",
        "Authorization",
        "Proxy-Authorization",
    };

    public static bool IsExcluded(string headerName) => Names.Contains(headerName);

    /// <summary>
    /// Removes the excluded headers from the top-level <c>headers</c> object of serialized trigger data.
    /// </summary>
    /// <returns>
    /// The updated JSON, or <c>null</c> when nothing needed removing (or the text is not a JSON
    /// object), so callers can skip the write.
    /// </returns>
    public static string? RemoveFromTriggerData(string? json) => Rewrite(json, TriggerDataPaths, cleanOutputData: false);

    /// <summary>
    /// Removes the excluded headers from the serialized trigger output carried inside an outbox
    /// message body (<c>outputData</c>).
    /// </summary>
    /// <returns>The updated message body, or <c>null</c> when nothing needed removing.</returns>
    public static string? RemoveFromOutboxMessageBody(string? json) => Rewrite(json, [], cleanOutputData: true);

    /// <summary>
    /// Removes the excluded headers from the trigger output held in a workflow instance's stored data.
    /// </summary>
    /// <returns>The updated JSON, or <c>null</c> when nothing needed removing.</returns>
    public static string? RemoveFromWorkflowData(string? json) => Rewrite(json, WorkflowDataPaths, cleanOutputData: false);

    private static string? Rewrite(string? json, string[][] headerPaths, bool cleanOutputData)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = MaxJsonDepth });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var buffer = new ArrayBufferWriter<byte>();
            var rewriter = new Rewriter(headerPaths, cleanOutputData);
            using (var writer = new Utf8JsonWriter(buffer, WriterOptions))
            {
                rewriter.Write(document.RootElement, writer);
            }

            return rewriter.Changed ? System.Text.Encoding.UTF8.GetString(buffer.WrittenSpan) : null;
        }
        catch (JsonException)
        {
            // Stored text that is not JSON (or is nested too deeply) has nothing this can remove.
            return null;
        }
    }

    private sealed class Rewriter
    {
        private readonly string[][] _headerPaths;
        private readonly bool _cleanOutputData;
        private readonly List<string> _path = [];

        public Rewriter(string[][] headerPaths, bool cleanOutputData)
        {
            _headerPaths = headerPaths;
            _cleanOutputData = cleanOutputData;
        }

        public bool Changed { get; private set; }

        public void Write(JsonElement element, Utf8JsonWriter writer)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    WriteObject(element, writer);
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    _path.Add(ArraySegment);
                    foreach (var item in element.EnumerateArray())
                    {
                        Write(item, writer);
                    }

                    _path.RemoveAt(_path.Count - 1);
                    writer.WriteEndArray();
                    break;
                case JsonValueKind.String when _cleanOutputData && _path is ["outputData"]:
                    var cleaned = RemoveFromTriggerData(element.GetString());
                    if (cleaned is null)
                    {
                        element.WriteTo(writer);
                    }
                    else
                    {
                        Changed = true;
                        writer.WriteStringValue(cleaned);
                    }

                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        private void WriteObject(JsonElement element, Utf8JsonWriter writer)
        {
            var isHeaders = _headerPaths.Any(p => p.Length == _path.Count
                && p.Zip(_path, (a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase)).All(x => x));

            writer.WriteStartObject();
            foreach (var property in element.EnumerateObject())
            {
                if (isHeaders && IsExcluded(property.Name))
                {
                    Changed = true;
                    continue;
                }

                writer.WritePropertyName(property.Name);
                _path.Add(property.Name);
                Write(property.Value, writer);
                _path.RemoveAt(_path.Count - 1);
            }

            writer.WriteEndObject();
        }
    }
}
