using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>
    /// A named model route from the user's profile catalog: endpoint, API format, model, credential reference,
    /// reasoning choices, and generation options. <see cref="Id"/> stays stable when the profile is renamed.
    /// <see cref="ReasoningEffort"/> <c>off</c> omits the effort parameter.
    /// </summary>
    public sealed class ModelProfile
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public string EndpointUrl { get; set; } = "";
        public string ApiMode { get; set; } = ApiModes.ChatCompletions;
        public string Model { get; set; } = "";
        public string CredentialId { get; set; } = "";
        public List<string> SupportedReasoningEfforts { get; set; } = new List<string>();
        public string ReasoningEffort { get; set; } = "off";

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
        public double? Temperature { get; set; }

        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.Never)]
        public long? MaxContextTokens { get; set; }

        public bool ReasoningSummary { get; set; } = true;
    }

    /// <summary>
    /// The settings one turn uses: the chat's profile and effort plus the shared request limits. It is captured
    /// when the turn is sent, so later settings edits do not change a running turn.
    /// </summary>
    public sealed class ChatRequestSettings
    {
        public ModelProfile Profile { get; set; } = new ModelProfile();
        public string ReasoningEffort { get; set; } = "off";
        public string SystemPrompt { get; set; } = "";
        public int RequestTimeoutSeconds { get; set; } = 180;
        public int MaxIterations { get; set; } = 25;
        public long MaxToolResultChars { get; set; } = ToolResults.DefaultMaxChars;
    }

    /// <summary>Validation and routing rules for model profiles.</summary>
    public static class Profiles
    {
        /// <summary>Matches provider effort names such as high or xhigh; off is reserved for omitting the parameter.</summary>
        public static readonly Regex ReasoningEffortName = new Regex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,39}$", RegexOptions.CultureInvariant);
        private static readonly Regex Identifier = new Regex("^[A-Za-z0-9][A-Za-z0-9_.-]{0,79}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Validates a raw profile catalog and returns typed copies. Throws <see cref="ConfigurationException"/>
        /// for an empty catalog, duplicate IDs, or any invalid field.
        /// </summary>
        public static List<ModelProfile> Validate(JsonNode? raw)
        {
            if (raw is not JsonArray array || array.Count == 0) throw new ConfigurationException("Configure at least one model profile.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            return array.Select(value => ValidateOne(value, ids)).ToList();
        }

        private static ModelProfile ValidateOne(JsonNode? value, HashSet<string> ids)
        {
            if (value is not JsonObject obj) throw new ConfigurationException("Invalid model profile.");

            // Identity: stable ID and the credential reference that keys the stored API key.
            string Identity(string key)
            {
                var text = Json.Str(obj, key);
                if (text == null || !Identifier.IsMatch(text)) throw new ConfigurationException($"Invalid profile {key}. Use 1–80 letters, numbers, dots, underscores, or hyphens.");
                return text;
            }

            var id = Identity("id");
            var credentialId = Identity("credentialId");
            if (!ids.Add(id)) throw new ConfigurationException($"Duplicate model profile ID: {id}.");

            // Routing.
            var name = Json.Str(obj, "name");
            if (name == null || name.Trim().Length == 0) throw new ConfigurationException("Enter a profile name.");
            var model = Json.Str(obj, "model");
            if (model == null || model.Trim().Length == 0) throw new ConfigurationException("Enter a model ID.");
            var endpoint = Json.Str(obj, "endpointUrl");
            var apiMode = Json.Str(obj, "apiMode");
            if (endpoint == null || (apiMode != ApiModes.Responses && apiMode != ApiModes.ChatCompletions)) throw new ConfigurationException("Invalid profile endpoint or API format.");
            Api.ApiUrl(endpoint, apiMode);

            // Generation options: temperature and maximum context may be null.
            double? temperature = null;
            var rawTemperature = obj["temperature"];
            if (Json.Kind(rawTemperature) != JsonValueKind.Null)
            {
                if (!Json.IsNumber(rawTemperature, out var t) || t < 0 || t > 2) throw new ConfigurationException("Temperature must be blank or between 0 and 2.");
                temperature = t;
            }

            long? maxContext = null;
            var rawContext = obj["maxContextTokens"];
            if (Json.Kind(rawContext) != JsonValueKind.Null)
            {
                if (!Json.IsSafeInteger(rawContext, out var m) || m < 1) throw new ConfigurationException("Maximum context must be blank or a positive safe integer in tokens.");
                maxContext = m;
            }

            if (!Json.IsBool(obj["reasoningSummary"])) throw new ConfigurationException("Invalid profile reasoning summary setting.");

            // An empty effort list permits only omission; "none" explicitly asks the provider not to reason.
            var efforts = new List<string>();
            if (obj["supportedReasoningEfforts"] is not JsonArray rawEfforts) throw new ConfigurationException("Invalid supported reasoning efforts.");
            foreach (var effort in rawEfforts)
            {
                if (!Json.IsString(effort, out var e) || e == "off" || !ReasoningEffortName.IsMatch(e) || efforts.Contains(e)) throw new ConfigurationException("Invalid supported reasoning efforts.");
                efforts.Add(e);
            }

            var defaultEffort = Json.Str(obj, "reasoningEffort");
            if (defaultEffort == null || (defaultEffort != "off" && !efforts.Contains(defaultEffort))) throw new ConfigurationException("Default effort must be one of the profile’s supported reasoning efforts.");

            return new ModelProfile
            {
                Id = id, Name = name, CredentialId = credentialId, EndpointUrl = endpoint, ApiMode = apiMode!, Model = model,
                Temperature = temperature, MaxContextTokens = maxContext, ReasoningSummary = obj["reasoningSummary"]!.GetValue<bool>(),
                ReasoningEffort = defaultEffort, SupportedReasoningEfforts = efforts,
            };
        }

        /// <summary>
        /// Returns the chat's saved profile, or the default profile when the chat has none or its profile was
        /// removed. Throws when the default profile ID does not exist.
        /// </summary>
        public static ModelProfile Selected(AigentSettings settings, Session? session = null)
        {
            var fallback = settings.ModelProfiles.FirstOrDefault(profile => profile.Id == settings.DefaultProfileId)
                ?? throw new ConfigurationException("Select an existing default model profile.");
            return settings.ModelProfiles.FirstOrDefault(profile => profile.Id == session?.ModelProfileId) ?? fallback;
        }

        /// <summary>
        /// Captures the settings for one turn of a chat: its profile plus its saved effort when that effort is
        /// <c>off</c> or supported by the profile, else the profile's default effort.
        /// </summary>
        public static ChatRequestSettings ForChat(AigentSettings settings, Session session)
        {
            var profile = Selected(settings, session);
            string? effort = null;
            session.ReasoningEfforts?.TryGetValue(profile.Id, out effort);
            return new ChatRequestSettings
            {
                Profile = profile,
                ReasoningEffort = effort == "off" || (effort != null && profile.SupportedReasoningEfforts.Contains(effort)) ? effort! : profile.ReasoningEffort,
                SystemPrompt = settings.SystemPrompt,
                RequestTimeoutSeconds = settings.RequestTimeoutSeconds,
                MaxIterations = settings.MaxIterations,
                MaxToolResultChars = settings.MaxToolResultChars,
            };
        }

        /// <summary>
        /// Returns the credential-store key for a profile. The key binds the credential reference to the exact
        /// normalized API base, so editing the endpoint can never forward a saved key to another server.
        /// </summary>
        public static string SecretKey(ModelProfile profile) => SecretKey("aigent.profile.", profile.CredentialId, profile.EndpointUrl);

        /// <summary>Returns a credential-store key for a prefix, credential reference, and endpoint.</summary>
        public static string SecretKey(string prefix, string credentialId, string endpointUrl)
        {
            var endpoint = Api.ApiUrl(endpointUrl, ApiModes.Responses);
            return $"{prefix}{credentialId}.{Json.Sha256Hex(endpoint)}";
        }

        /// <summary>Captures the public identity of a turn's route, used for labels and history portability.</summary>
        public static TurnModelConfig TurnConfig(ModelProfile profile, string? effort = null) => new TurnModelConfig
        {
            ProfileId = profile.Id, ProfileName = profile.Name, CredentialId = profile.CredentialId, EndpointUrl = profile.EndpointUrl,
            ApiMode = profile.ApiMode, Model = profile.Model, ReasoningEffort = effort ?? profile.ReasoningEffort,
        };

        /// <summary>
        /// Returns history items that are safe to send to the target route. Items from the same profile, credential,
        /// model, API format, and endpoint are returned unchanged. Otherwise visible messages and paired tool calls are
        /// rebuilt without opaque reasoning, provider item IDs, or provider metadata. The input is never modified.
        /// </summary>
        public static IReadOnlyList<JsonObject> PortableContext(IReadOnlyList<JsonObject> items, TurnModelConfig? source, TurnModelConfig target)
        {
            if (source != null && source.ProfileId == target.ProfileId && source.CredentialId == target.CredentialId
                && source.Model == target.Model && source.ApiMode == target.ApiMode
                && Api.ApiUrl(source.EndpointUrl, source.ApiMode) == Api.ApiUrl(target.EndpointUrl, target.ApiMode)) return items;

            var portable = new List<JsonObject>();
            foreach (var item in items)
            {
                var type = Json.Str(item, "type");
                if (type == "message") portable.Add(PortableMessage(item));
                else if (type == "function_call") portable.Add(new JsonObject { ["type"] = "function_call", ["call_id"] = Json.Clone(item["call_id"]), ["name"] = Json.Clone(item["name"]), ["arguments"] = Json.Clone(item["arguments"]) });
                else if (type == "function_call_output") portable.Add(new JsonObject { ["type"] = "function_call_output", ["call_id"] = Json.Clone(item["call_id"]), ["output"] = Json.Clone(item["output"]) });
            }

            return portable;
        }

        /// <summary>Rebuilds a message with only its role and visible text, image, or refusal content.</summary>
        private static JsonObject PortableMessage(JsonObject item)
        {
            var role = Json.Str(item, "role");
            var content = new JsonArray();
            foreach (var part in item["content"] as JsonArray ?? new JsonArray())
            {
                if (part is not JsonObject p) continue;
                if (Json.Str(p, "type") == "refusal") { content.Add(new JsonObject { ["type"] = "refusal", ["refusal"] = Json.Clone(p["refusal"]) }); continue; }

                var rebuilt = new JsonObject { ["type"] = role == "assistant" ? "output_text" : Json.Clone(p["type"]) };
                if (p.ContainsKey("text"))
                {
                    rebuilt["text"] = Json.Clone(p["text"]);
                    if (role == "assistant") rebuilt["annotations"] = new JsonArray();
                }
                else
                {
                    rebuilt["image_url"] = Json.Clone(p["image_url"]);
                    rebuilt["detail"] = Json.Clone(p["detail"]);
                }

                content.Add(rebuilt);
            }

            return new JsonObject { ["type"] = "message", ["role"] = role, ["content"] = content };
        }
    }
}
