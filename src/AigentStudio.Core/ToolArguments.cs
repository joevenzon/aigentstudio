using System;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AigentStudio.Core
{
    /// <summary>Prepares tool-call arguments so that policy, approval, and dispatch all see identical data.</summary>
    public static class ToolArguments
    {
        /// <summary>
        /// Returns an independent canonical copy of the arguments (sorted keys, bounded size). The caller keeps
        /// using the copy, so later changes to the original cannot alter an approved call.
        /// </summary>
        public static JsonObject Snapshot(JsonObject args) => (JsonObject)Json.Parse(Json.CanonicalJson(args))!;

        /// <summary>
        /// Checks arguments against the JSON Schema subset that built-in tool definitions use: <c>type</c> (object,
        /// string, integer, boolean, array), <c>properties</c>, <c>required</c>, <c>additionalProperties: false</c>,
        /// <c>items</c>, <c>minLength</c>, <c>minItems</c>, <c>minimum</c>, and <c>maximum</c>. Throws
        /// <see cref="ArgumentException"/> naming the first invalid location.
        /// </summary>
        public static void Validate(JsonObject schema, JsonNode? value, string at = "arguments")
        {
            // Type first; the remaining keywords assume it.
            var type = Json.Str(schema, "type");
            var kind = Json.Kind(value);
            var typeMatches = type switch
            {
                "object" => value is JsonObject,
                "array" => value is JsonArray,
                "string" => kind == JsonValueKind.String,
                "boolean" => kind is JsonValueKind.True or JsonValueKind.False,
                "integer" => Json.IsSafeInteger(value, out _),
                null => true,
                _ => throw new InvalidOperationException($"Unsupported schema type: {type}"),
            };
            if (!typeMatches) throw new ArgumentException($"{at} must be {(type == "integer" ? "an" : "a")} {type}.");

            // Object members: required, known, and each valid.
            if (value is JsonObject obj)
            {
                var properties = schema["properties"] as JsonObject ?? new JsonObject();
                foreach (var name in (schema["required"] as JsonArray ?? new JsonArray()).Select(node => node!.GetValue<string>()))
                {
                    if (!obj.ContainsKey(name)) throw new ArgumentException($"{at}.{name} is required.");
                }

                foreach (var pair in obj)
                {
                    if (properties[pair.Key] is JsonObject property) Validate(property, pair.Value, $"{at}.{pair.Key}");
                    else if (Json.Kind(schema["additionalProperties"]) == JsonValueKind.False) throw new ArgumentException($"{at}.{pair.Key} is not a known parameter.");
                }
            }

            // Arrays: length and items.
            if (value is JsonArray array)
            {
                if (Json.IsSafeInteger(schema["minItems"], out var minItems) && array.Count < minItems) throw new ArgumentException($"{at} needs at least {minItems} items.");
                if (schema["items"] is JsonObject items)
                {
                    for (var index = 0; index < array.Count; index++) Validate(items, array[index], $"{at}[{index}]");
                }
            }

            // Scalar bounds.
            if (kind == JsonValueKind.String && Json.IsSafeInteger(schema["minLength"], out var minLength) && value!.GetValue<string>().Length < minLength)
            {
                throw new ArgumentException($"{at} must have at least {minLength} characters.");
            }

            if (type == "integer" && Json.IsSafeInteger(value, out var number))
            {
                if (Json.IsSafeInteger(schema["minimum"], out var minimum) && number < minimum) throw new ArgumentException($"{at} must be at least {minimum}.");
                if (Json.IsSafeInteger(schema["maximum"], out var maximum) && number > maximum) throw new ArgumentException($"{at} must be at most {maximum}.");
            }
        }
    }
}
