using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DiskAtlas.Core.AgentStorage;

internal sealed record AgentTranscript(string Text, int Messages, bool Truncated)
{
    private const int ByteLimit = 2 * 1024 * 1024;
    private const int TextLimit = 48000;
    private static readonly Regex Secret = new(
        @"(?i)\b(?:sk-[A-Za-z0-9_-]{12,}|AIza[A-Za-z0-9_-]{24,}|gh[pousr]_[a-z0-9_]{10,}|Bearer\s+[^\s,]+|(?:api[_-]?key|token|password|access[_-]?key|secret)\b[""']?\s*[:=]\s*[""']?[^""'\s,]+)",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static AgentTranscript Parse(string id, string name, Stream stream, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int expected = (int)Math.Min(stream.Length, ByteLimit);
        if (expected == 0) return new("", 0, false);
        bool truncated = stream.Length > expected;
        bool lines = name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase);
        if (!lines && truncated) return new("", 0, true);
        var bytes = new byte[expected];
        int read = 0;
        while (read < expected)
        {
            token.ThrowIfCancellationRequested();
            int chunk = stream.Read(bytes, read, Math.Min(65536, expected - read));
            if (chunk == 0) break;
            read += chunk;
        }

        var output = new StringBuilder();
        int count = 0, records = 0;
        var options = new JsonDocumentOptions { MaxDepth = 32 };
        for (int pos = bytes.AsSpan(0, read).StartsWith(Encoding.UTF8.Preamble) ? 3 : 0; pos < read;)
        {
            token.ThrowIfCancellationRequested();
            if (++records > 4096 || count >= 128 || output.Length >= TextLimit) { truncated = true; break; }
            int length = lines ? bytes.AsSpan(pos, read - pos).IndexOf((byte)'\n') : -1;
            if (length == -1 && truncated && lines) break;
            if (length == -1) length = read - pos;
            var segment = bytes.AsMemory(pos, length);
            pos += length + 1;
            if (segment.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(segment, options);
                var obj = doc.RootElement;
                if (id == "codex" && Value(obj, "type") == "response_item")
                {
                    var message = Field(obj, "payload");
                    if (Value(message, "type") == "message") Add(Value(message, "role"), Field(message, "content"));
                }
                else if (id == "claude" && Value(obj, "type") is "user" or "assistant")
                {
                    var message = Field(obj, "message");
                    if (Value(obj, "type") == Value(message, "role")) Add(Value(message, "role"), Field(message, "content"));
                }
                else if (id is "gemini" or "qwen")
                {
                    if (Field(obj, "messages") is { ValueKind: JsonValueKind.Array } messages)
                    {
                        foreach (var message in messages.EnumerateArray())
                        {
                            if (count >= 128 || output.Length >= TextLimit) { truncated = true; break; }
                            Add(Value(message, "type"), Field(message, "content"));
                        }
                    }
                    else Add(Value(obj, "type"), Field(obj, "content"));
                }
                else if (AgentInventory.IsWorkspaceEditor(id))
                {
                    var source = Field(obj, "kind") is { ValueKind: JsonValueKind.Number } kind &&
                        kind.TryGetInt32(out var k) && k == 0 ? Field(obj, "v") : obj;
                    var requests = Field(source, "requests");
                    if (requests.ValueKind != JsonValueKind.Array) continue;
                    foreach (var req in requests.EnumerateArray())
                    {
                        if (count >= 128 || output.Length >= TextLimit) { truncated = true; break; }
                        Add("user", Field(Field(req, "message"), "text"));
                        var response = Field(req, "response");
                        if (response.ValueKind != JsonValueKind.Array) continue;
                        foreach (var part in response.EnumerateArray())
                            if (Value(part, "kind") is "markdownContent" or "")
                                Add("assistant", Field(part, "value"));
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException) { }
        }
        return new(output.ToString().TrimEnd(), count, truncated);

        void Add(string role, JsonElement content)
        {
            token.ThrowIfCancellationRequested();
            if (role is not ("user" or "assistant" or "gemini")) return;
            if (content.ValueKind == JsonValueKind.String) Write(content.GetString());
            else if (content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (Value(part, "type") is "text" or "input_text" or "output_text" ||
                        (id is "gemini" or "qwen" && Value(part, "type") == "" &&
                         Field(part, "thought").ValueKind != JsonValueKind.True))
                        Write(Value(part, "text"));
                }
            }

            void Write(string? text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                if (count >= 128 || output.Length >= TextLimit) { truncated = true; return; }
                text = text.Trim();
                if (text.StartsWith("<environment_context>") || text.StartsWith("<permissions instructions>") ||
                    text.StartsWith("<INSTRUCTIONS>") || text.StartsWith("# AGENTS.md instructions") ||
                    text.Contains("-----BEGIN ", StringComparison.Ordinal)) return;
                var clean = Secret.Replace(text, L10n.T("[已遮盖]", "[redacted]")).Replace("\0", "");
                if (clean.Length > 4096) { clean = clean[..4096] + "…"; truncated = true; }
                output.AppendLine(role == "user" ? L10n.T("你", "You") : L10n.T("助手", "Assistant")).AppendLine(clean).AppendLine();
                count++;
            }
        }
    }

    private static JsonElement Field(JsonElement e, string key) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var prop) ? prop : default;

    private static string Value(JsonElement e, string key) =>
        Field(e, key) is { ValueKind: JsonValueKind.String } str ? str.GetString() ?? "" : "";
}
