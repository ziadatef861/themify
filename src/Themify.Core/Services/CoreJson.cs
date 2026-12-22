using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Json.Schema;

namespace Themify.Core.Services;

/// <summary>Serialization, atomic file writes and embedded resources shared by Core services.</summary>
internal static class CoreJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new OptionTupleConverter() },
    };

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Options), Options)!;

    /// <summary>Writes to a temp file, flushes it, then replaces the target so readers never see a partial file.</summary>
    public static void WriteAtomic(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var bytes = new UTF8Encoding(false).GetBytes(text);
            fs.Write(bytes);
            fs.Flush(true);
        }
        ReplaceWith(tmp, path);
    }

    public static void ReplaceWith(string tmp, string path)
    {
        try
        {
            if (File.Exists(path)) File.Replace(tmp, path, null, ignoreMetadataErrors: true);
            else File.Move(tmp, path);
        }
        catch (IOException)
        {
            // File.Replace is unsupported on some file systems; a same-volume move is still atomic.
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    public static string ReadResource(string logicalName)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(logicalName)
            ?? throw new InvalidOperationException("Missing embedded resource " + logicalName);
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    static readonly Lazy<JsonSchema> ThemeSchema = new(() => JsonSchema.FromText(ReadResource("schemas/theme.schema.json")));
    static readonly Lazy<JsonSchema> SettingsSchema = new(() => JsonSchema.FromText(ReadResource("schemas/settings.schema.json")));

    /// <summary>Returns schema errors for a theme.json document; empty when valid.</summary>
    public static IReadOnlyList<string> ValidateTheme(JsonNode? doc) => Validate(ThemeSchema.Value, doc);
    public static IReadOnlyList<string> ValidateSettings(JsonNode? doc) => Validate(SettingsSchema.Value, doc);

    static IReadOnlyList<string> Validate(JsonSchema schema, JsonNode? doc)
    {
        var result = schema.Evaluate(doc, new EvaluationOptions { OutputFormat = OutputFormat.List });
        if (result.IsValid) return [];
        var errors = (result.Details ?? [])
            .Where(d => d.Errors is { Count: > 0 })
            .SelectMany(d => d.Errors!.Select(e => $"{d.InstanceLocation}: {e.Value}"))
            .ToList();
        return errors.Count > 0 ? errors : ["Document does not match the schema."];
    }

    /// <summary>Serializes mod setting options as {"value","label"} instead of ValueTuple fields.</summary>
    sealed class OptionTupleConverter : JsonConverter<(string Value, string Label)>
    {
        public override (string Value, string Label) Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var o = JsonNode.Parse(ref reader)?.AsObject() ?? throw new JsonException("Expected option object");
            return ((string?)o["value"] ?? "", (string?)o["label"] ?? "");
        }

        public override void Write(Utf8JsonWriter writer, (string Value, string Label) value, JsonSerializerOptions options)
        {
            writer.WriteStartObject();
            writer.WriteString("value", value.Value);
            writer.WriteString("label", value.Label);
            writer.WriteEndObject();
        }
    }
}
