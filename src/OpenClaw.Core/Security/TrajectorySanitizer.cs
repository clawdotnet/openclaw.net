using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
namespace OpenClaw.Core.Security;

public static class TrajectorySanitizer
{
    private const string Mask = "\"[REDACTED]\"";

    private static readonly Regex JsonFieldRegex = new(
        @"(?<key>""(?>[^""\\]|\\u[0-9a-fA-F]{4}|\\[\s\S]){1,64}"")\s*:\s*",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // An unterminated string or scalar runs to the end of the text.
    private static readonly Regex JsonScalarRegex = new(
        @"\G(?:""(?:[^""\\]|\\[\s\S])*(?:""|\\?\z)|[^\s,}\]]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex JsonEscapeRegex = new(
        @"\\+(?:u(?<hex>[0-9a-fA-F]{4})|(?<char>[^\\]))",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string RedactPayload(string text, IRedactionPipeline pipeline)
    {
        // Truncated tool output can end inside a surrogate pair, which JsonDocument.Parse rejects with ArgumentException.
        // Encoding replaces the unpaired half with U+FFFD, so structured keys are still found and masked.
        text = Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
        try
        {
            using var json = JsonDocument.Parse(text);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream)) WriteRedactedJson(writer, json.RootElement, pipeline);
            return Encoding.UTF8.GetString(stream.ToArray());
        }
        catch (JsonException) { return Redact(MaskJsonText(text), pipeline); }
    }

    /// <summary>Masks sensitive fields in text that holds JSON, such as a truncated tool result or a file written by a tool.</summary>
    private static string MaskJsonText(string text)
    {
        text = MaskFields(text);
        if (!text.Contains('\\'))
            return text;

        // JSON inside a JSON string has escaped quotes. A JSON string cannot span lines, so check each line alone.
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
            lines[i] = MaskEncodedFields(lines[i]);
        return string.Join('\n', lines);
    }

    private static string MaskEncodedFields(string line)
    {
        // Each pass removes the escapes that the previous one exposed. Real payloads need one or two.
        var decoded = line;
        for (var pass = 0; pass < 8 && decoded.Contains('\\'); pass++)
            decoded = JsonEscapeRegex.Replace(decoded, static match => match.Groups["hex"] is { Success: true } hex
                ? ((char)int.Parse(hex.ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString()
                : match.Groups["char"].Value is "n" or "r" or "t" ? " " : match.Groups["char"].Value);
        decoded = decoded.Replace("\\", "").Replace('\n', ' ');

        for (var field = JsonFieldRegex.Match(decoded); field.Success; field = field.NextMatch())
        {
            var start = field.Index + field.Length;
            // Decoding loses the end of the value, so drop the rest of the line.
            if (IsSensitiveKey(field.Groups["key"].Value[1..^1]) && start < decoded.Length &&
                !decoded.AsSpan(start).StartsWith(Mask, StringComparison.Ordinal))
                return string.Concat(decoded.AsSpan(0, start), Mask);
        }
        return line;
    }

    private static string MaskFields(string text)
    {
        StringBuilder? masked = null;
        var copied = 0;
        for (var field = JsonFieldRegex.Match(text); field.Success;)
        {
            var start = field.Index + field.Length;
            if (start == text.Length || !IsSensitivePartialKey(field.Groups["key"].Value))
            {
                field = field.NextMatch();
                continue;
            }

            // The end of a nested value is unreliable in partial JSON, so drop everything after it.
            var end = text[start] is '{' or '[' ? text.Length : start + JsonScalarRegex.Match(text, start).Length;
            masked ??= new StringBuilder(text.Length);
            masked.Append(text, copied, start - copied).Append(Mask);
            copied = end;
            field = JsonFieldRegex.Match(text, end);
        }
        return masked is null ? text : masked.Append(text, copied, text.Length - copied).ToString();
    }

    private static bool IsSensitivePartialKey(string quotedKey)
    {
        if (!quotedKey.Contains('\\'))
            return IsSensitiveKey(quotedKey[1..^1]);

        // Use the same escape rules as full documents. Mask values whose key cannot be decoded.
        try
        {
            using var key = JsonDocument.Parse(quotedKey);
            return IsSensitiveKey(key.RootElement.GetString()!);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return true;
        }
    }

    private static bool IsSensitiveKey(string name) =>
        name.Replace("_", "").Replace("-", "").ToLowerInvariant() is "password" or "secret" or "apikey" or "token" or "accesstoken"
            or "refreshtoken" or "authorization" or "cookie" or "clientsecret" or "privatekey" or "sessiontoken" or "xapikey";

    public static string Redact(string text, IRedactionPipeline pipeline)
        => new BaselineSecretRedactor().Redact(pipeline.Redact(text));

    public static void WriteRedactedJson(Utf8JsonWriter writer, JsonElement value, IRedactionPipeline pipeline)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                var keys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in value.EnumerateObject())
                {
                    var key = Redact(property.Name, pipeline);
                    if (!keys.Add(key)) throw new InvalidDataException("Duplicate argument keys after redaction.");
                    writer.WritePropertyName(key);
                    if (IsSensitiveKey(property.Name))
                        writer.WriteStringValue("[REDACTED]");
                    else WriteRedactedJson(writer, property.Value, pipeline);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray()) WriteRedactedJson(writer, item, pipeline);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String: writer.WriteStringValue(Redact(MaskJsonText(value.GetString()!), pipeline)); break;
            default:
                var raw = value.GetRawText();
                var clean = Redact(raw, pipeline);
                if (raw == clean) value.WriteTo(writer); else writer.WriteStringValue(clean);
                break;
        }
    }
}
