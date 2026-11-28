using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AigentStudio.Core
{
    /// <summary>
    /// Shared JSON helpers. They give every component the same serializer settings, and they provide the
    /// type checks, deep copies, and canonical hashing that the permission and replay logic depend on.
    /// </summary>
    public static class Json
    {
        /// <summary>
        /// Serializer options for chat files, settings, and UI messages: camelCase names, enum values as
        /// strings, and omitted null properties so optional fields stay absent instead of becoming null.
        /// </summary>
        public static readonly JsonSerializerOptions Options = CreateOptions(false);

        /// <summary>The same options as <see cref="Options"/>, with indentation for files that people edit.</summary>
        public static readonly JsonSerializerOptions Indented = CreateOptions(true);

        private static JsonSerializerOptions CreateOptions(bool indented)
        {
            return new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                WriteIndented = indented,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            };
        }

        /// <summary>Converts a typed value to a JSON node using <see cref="Options"/>.</summary>
        public static JsonNode? ToNode<T>(T value) => JsonSerializer.SerializeToNode(value, Options);

        /// <summary>Converts a JSON node to a typed value using <see cref="Options"/>; throws on a shape mismatch.</summary>
        public static T? FromNode<T>(JsonNode? node) => node is null ? default : node.Deserialize<T>(Options);

        /// <summary>Returns an independent copy of a node, so later edits of either copy cannot affect the other.</summary>
        public static JsonNode? Clone(JsonNode? node) => node?.DeepClone();

        /// <summary>Returns an independent copy of an object node.</summary>
        public static JsonObject CloneObject(JsonObject node) => (JsonObject)node.DeepClone();

        /// <summary>Returns the JSON kind of a node, treating a C# null as JSON null.</summary>
        public static JsonValueKind Kind(JsonNode? node) => node?.GetValueKind() ?? JsonValueKind.Null;

        /// <summary>Returns true when the node is a JSON string, and outputs that string.</summary>
        public static bool IsString(JsonNode? node, out string value)
        {
            value = "";
            if (Kind(node) != JsonValueKind.String) return false;
            value = node!.GetValue<string>();
            return true;
        }

        /// <summary>Returns a string property value, or null when the property is absent or not a string.</summary>
        public static string? Str(JsonObject? node, string key) =>
            node != null && node.TryGetPropertyValue(key, out var value) && IsString(value, out var text) ? text : null;

        /// <summary>Returns true for JSON true and false only.</summary>
        public static bool IsBool(JsonNode? node) => Kind(node) is JsonValueKind.True or JsonValueKind.False;

        /// <summary>
        /// Returns true when the node is a JSON number with an integer value inside the JavaScript safe-integer
        /// range (plus or minus 2^53 - 1), and outputs it. Fractions, strings, and booleans do not count.
        /// </summary>
        public static bool IsSafeInteger(JsonNode? node, out long value)
        {
            value = 0;
            if (Kind(node) != JsonValueKind.Number) return false;
            var number = Element(node!);

            // Integers in exponent form (such as 1e3) parse as doubles, so fall back to a whole-number check.
            if (number.TryGetInt64(out value)) return Math.Abs(value) <= 9007199254740991L;
            var real = number.GetDouble();
            if (real != Math.Floor(real) || Math.Abs(real) > 9007199254740991d) return false;
            value = (long)real;
            return true;
        }

        /// <summary>Returns true when the node is a finite JSON number, and outputs it as a double.</summary>
        public static bool IsNumber(JsonNode? node, out double value)
        {
            value = 0;
            if (Kind(node) != JsonValueKind.Number) return false;
            value = Element(node!).GetDouble();
            return !double.IsNaN(value) && !double.IsInfinity(value);
        }

        /// <summary>Parses JSON text into a node; throws <see cref="JsonException"/> for invalid text.</summary>
        public static JsonNode? Parse(string text) => JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 256 });

        /// <summary>
        /// Serializes a value with sorted object keys at every level, keeping array order and scalar types.
        /// Equal requests then produce the same text regardless of key order. Throws when the value is deeper
        /// than 64 levels, has more than 100,000 nodes, or serializes to more than 1 MiB.
        /// </summary>
        public static string CanonicalJson(JsonNode? value)
        {
            var nodes = 0;
            var builder = new StringBuilder();
            Write(value, 0);
            if (builder.Length > 1048576) throw new InvalidOperationException("JSON exceeds 1 MiB.");
            return builder.ToString();

            void Write(JsonNode? item, int depth)
            {
                if (++nodes > 100000 || depth > 64) throw new InvalidOperationException("JSON exceeds request complexity limits.");

                // Objects sort keys by UTF-16 code unit, matching the reference implementation.
                if (item is JsonObject obj)
                {
                    builder.Append('{');
                    var first = true;
                    foreach (var pair in obj.OrderBy(pair => pair.Key, StringComparer.Ordinal))
                    {
                        if (!first) builder.Append(',');
                        first = false;
                        builder.Append(JsonSerializer.Serialize(pair.Key, Options)).Append(':');
                        Write(pair.Value, depth + 1);
                    }
                    builder.Append('}');
                    return;
                }

                // Arrays keep their order.
                if (item is JsonArray array)
                {
                    builder.Append('[');
                    for (var i = 0; i < array.Count; i++)
                    {
                        if (i > 0) builder.Append(',');
                        Write(array[i], depth + 1);
                    }
                    builder.Append(']');
                    return;
                }

                // Scalars: numbers use one normalized form so 1 and 1.0 hash the same.
                switch (Kind(item))
                {
                    case JsonValueKind.Null: builder.Append("null"); break;
                    case JsonValueKind.True: builder.Append("true"); break;
                    case JsonValueKind.False: builder.Append("false"); break;
                    case JsonValueKind.String: builder.Append(JsonSerializer.Serialize(item!.GetValue<string>(), Options)); break;
                    case JsonValueKind.Number: builder.Append(NumberText(item!)); break;
                    default: throw new InvalidOperationException("Expected JSON values without undefined or nonfinite numbers.");
                }
            }
        }

        /// <summary>Returns a node as a <see cref="JsonElement"/>, whether it was parsed or built in code.</summary>
        private static JsonElement Element(JsonNode node) =>
            node is JsonValue value && value.TryGetValue<JsonElement>(out var element) ? element : JsonSerializer.SerializeToElement(node);

        /// <summary>Formats a JSON number as an integer when it is whole, else as a round-trip double.</summary>
        private static string NumberText(JsonNode node)
        {
            var element = Element(node);
            if (element.TryGetInt64(out var whole)) return whole.ToString(CultureInfo.InvariantCulture);
            var real = element.GetDouble();
            if (double.IsNaN(real) || double.IsInfinity(real)) throw new InvalidOperationException("Expected finite numbers.");
            if (real == Math.Floor(real) && Math.Abs(real) < 1e15) return ((long)real).ToString(CultureInfo.InvariantCulture);
            return real.ToString("R", CultureInfo.InvariantCulture);
        }

        /// <summary>Returns the lowercase hex SHA-256 of the canonical JSON of a value.</summary>
        public static string RequestHash(JsonNode? value) => Sha256Hex(CanonicalJson(value));

        /// <summary>Returns the lowercase hex SHA-256 digest of UTF-8 text.</summary>
        public static string Sha256Hex(string text)
        {
            using var sha = SHA256.Create();
            var digest = sha.ComputeHash(Encoding.UTF8.GetBytes(text));
            return string.Concat(digest.Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        /// <summary>Builds a JSON array of strings.</summary>
        public static JsonArray StringArray(IEnumerable<string> values) => new JsonArray(values.Select(v => (JsonNode?)JsonValue.Create(v)).ToArray());
    }
}
