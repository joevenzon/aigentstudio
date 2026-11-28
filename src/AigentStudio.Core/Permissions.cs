using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>Reports invalid user configuration. The message starts with the location of the problem.</summary>
    public sealed class ConfigurationException : Exception
    {
        public ConfigurationException(string message) : base(message) { }
    }

    /// <summary>One step of a permission decision: which policy, selector, and rule produced which action.</summary>
    public sealed class RuleTrace
    {
        public string Source { get; set; } = "";
        public string? Selector { get; set; }
        public int? Rule { get; set; }
        public string Action { get; set; } = "ask";
    }

    /// <summary>The result of a permission check: <c>allow</c>, <c>ask</c>, or <c>deny</c>, plus the trace that explains it.</summary>
    public sealed class Evaluation
    {
        public string Action { get; set; } = "ask";
        public List<RuleTrace> Trace { get; set; } = new List<RuleTrace>();
    }

    /// <summary>Mutable work counter shared by all wildcard matches of one request, to bound total matching cost.</summary>
    public sealed class MatchBudget
    {
        public long Remaining;
        public MatchBudget(long remaining) { Remaining = remaining; }
    }

    /// <summary>
    /// Evaluates the <c>permission</c> policy for tool calls. A policy is a scalar action (<c>allow</c>, <c>ask</c>,
    /// <c>deny</c>) or an ordered selector map keyed by <c>server/tool</c> wildcards (<c>@builtin/&lt;tool&gt;</c>
    /// for built-in tools). The last matching selector wins; its rules can match arguments by JSON Pointer.
    /// The policy comes only from user settings, so there is a single layer. Construction validates the policy
    /// and throws <see cref="ConfigurationException"/> when it is invalid.
    /// </summary>
    public sealed class PermissionEngine
    {
        // Bound configuration work and request work. Patterns are never regular expressions.
        private const int MaxPolicyChars = 262144;
        private const int MaxInputChars = 1048576;
        private const int MaxPatternChars = 512;
        private static readonly HashSet<string> UnsafeKeys = new HashSet<string> { "__proto__", "prototype", "constructor" };
        private static readonly Regex ArrayIndex = new Regex("^(0|[1-9][0-9]*)$", RegexOptions.CultureInvariant);

        private readonly string source;
        private readonly JsonNode policy;

        /// <summary>Validates and stores a copy of the policy. Throws <see cref="ConfigurationException"/> for JSON null.</summary>
        public PermissionEngine(JsonNode? policy, string source = "User")
        {
            this.source = source;
            this.policy = Validate(policy, source);
        }

        private static bool IsAction(JsonNode? value) =>
            Json.IsString(value, out var text) && (text == "allow" || text == "ask" || text == "deny");

        private static ConfigurationException Fail(string location, string message) => new ConfigurationException($"{location}: {message}");

        /// <summary>
        /// Splits a JSON Pointer into decoded keys. Throws when the pointer does not start with <c>/</c>, has an
        /// invalid <c>~</c> escape, or tries to traverse <c>__proto__</c>, <c>prototype</c>, or <c>constructor</c>.
        /// </summary>
        public static string[] PointerParts(string pointer)
        {
            if (!pointer.StartsWith("/", StringComparison.Ordinal) || Regex.IsMatch(pointer, "~(?![01])"))
            {
                throw new ArgumentException("Expected a JSON Pointer beginning with / and valid ~0/~1 escapes.");
            }

            var parts = pointer.Substring(1).Split('/').Select(part => part.Replace("~1", "/").Replace("~0", "~")).ToArray();
            if (parts.Any(UnsafeKeys.Contains)) throw new ArgumentException("Unsafe property traversal.");
            return parts;
        }

        /// <summary>
        /// Follows a JSON Pointer through objects and arrays. Returns false when a key is missing or an array
        /// index is not a canonical decimal number; a found JSON null is returned as true with a null value.
        /// </summary>
        public static bool TryResolvePointer(JsonNode? value, string pointer, out JsonNode? result)
        {
            result = null;
            foreach (var key in PointerParts(pointer))
            {
                if (value is JsonObject obj)
                {
                    if (!obj.TryGetPropertyValue(key, out value)) return false;
                }
                else if (value is JsonArray array)
                {
                    if (!ArrayIndex.IsMatch(key) || !int.TryParse(key, out var index) || index >= array.Count) return false;
                    value = array[index];
                }
                else return false;
            }

            result = value;
            return true;
        }

        /// <summary>
        /// Matches text against a pattern where <c>*</c> matches any run of characters (including <c>/</c>) and
        /// <c>?</c> matches one character. Matching is case-sensitive and linear in space; every step spends the
        /// shared budget, and running out throws so a hostile policy cannot stall a request.
        /// </summary>
        public static bool Wildcard(string pattern, string input, MatchBudget? budget = null)
        {
            if (pattern.Length > MaxPatternChars || input.Length > MaxInputChars) throw new InvalidOperationException("Wildcard input exceeds limits.");
            budget ??= new MatchBudget(2000000);

            // Greedy star matching with a single backtrack point avoids exponential backtracking.
            int p = 0, i = 0, star = -1, retry = 0;
            while (i < input.Length)
            {
                if (--budget.Remaining < 0) throw new InvalidOperationException("Permission matching exceeds the work limit; tool execution is disabled for this request.");
                if (p < pattern.Length && (pattern[p] == '?' || pattern[p] == input[i])) { p++; i++; }
                else if (p < pattern.Length && pattern[p] == '*') { star = p++; retry = i; }
                else if (star >= 0) { p = star + 1; i = ++retry; }
                else return false;
            }

            while (p < pattern.Length && pattern[p] == '*') p++;
            return p == pattern.Length;
        }

        /// <summary>
        /// Checks the policy shape and limits, and returns a copy. Throws <see cref="ConfigurationException"/>
        /// naming the source and the failing selector or rule.
        /// </summary>
        public static JsonNode Validate(JsonNode? raw, string source = "permission")
        {
            // Size limit, then the scalar form.
            if (Json.Kind(raw) == JsonValueKind.Null) throw Fail(source, "Expected allow, ask, deny, or an ordered selector map.");
            if (raw!.ToJsonString().Length > MaxPolicyChars) throw Fail(source, "Policy is missing or exceeds 256 KiB.");
            if (IsAction(raw)) return raw.DeepClone();
            if (raw is not JsonObject map) throw Fail(source, "Expected allow, ask, deny, or an ordered selector map.");
            if (map.Count > 256) throw Fail(source, "Use at most 256 selectors.");

            // Each selector maps to an action or to a default with argument rules.
            foreach (var entry in map)
            {
                var selector = entry.Key;
                var location = $"{source}[{JsonSerializer.Serialize(selector)}]";
                var slash = selector.IndexOf('/');
                if (selector.Length > MaxPatternChars || (selector != "*" && (slash <= 0 || slash == selector.Length - 1)))
                {
                    throw Fail(location, "Use * or server/tool selectors.");
                }

                if (IsAction(entry.Value)) continue;
                if (entry.Value is not JsonObject toolPolicy || toolPolicy.Any(pair => pair.Key != "default" && pair.Key != "rules")
                    || !IsAction(toolPolicy["default"]) || toolPolicy["rules"] is not JsonArray rules || rules.Count > 256)
                {
                    throw Fail(location, "Expected a default action and up to 256 rules, without unknown fields.");
                }

                for (var index = 0; index < rules.Count; index++) ValidateRule(rules[index], $"{location}.rules[{index}]");
            }

            return raw.DeepClone();
        }

        /// <summary>Checks one argument rule: an action plus 1–32 JSON Pointer predicates using glob or equals.</summary>
        private static void ValidateRule(JsonNode? rule, string at)
        {
            if (rule is not JsonObject obj || obj.Any(pair => pair.Key != "arguments" && pair.Key != "action")
                || !IsAction(obj["action"]) || obj["arguments"] is not JsonObject arguments || arguments.Count == 0 || arguments.Count > 32)
            {
                throw Fail(at, "Expected an action and 1–32 argument predicates.");
            }

            foreach (var pair in arguments)
            {
                try { PointerParts(pair.Key); }
                catch (ArgumentException error) { throw Fail($"{at}.arguments[{JsonSerializer.Serialize(pair.Key)}]", error.Message); }
                if (pair.Key.Length > 1024 || pair.Value is not JsonObject predicate || predicate.Count != 1) throw Fail(at, "Invalid predicate.");

                // A glob is a bounded string; equals is any JSON scalar, with finite numbers only.
                if (predicate.TryGetPropertyValue("glob", out var glob))
                {
                    if (!Json.IsString(glob, out var pattern) || pattern.Length > MaxPatternChars) throw Fail(at, "glob must be a string of at most 512 characters.");
                }
                else if (!predicate.TryGetPropertyValue("equals", out var equals)
                    || Json.Kind(equals) is JsonValueKind.Object or JsonValueKind.Array
                    || (Json.Kind(equals) == JsonValueKind.Number && !Json.IsNumber(equals, out _)))
                {
                    throw Fail(at, "equals must be a JSON scalar.");
                }
            }
        }

        /// <summary>
        /// Decides whether a call may run. Returns the action of the last matching selector (refined by the last
        /// matching argument rule), or <c>ask</c> when nothing matches. Throws when matching exceeds its work limit.
        /// </summary>
        public Evaluation Evaluate(string server, string tool, JsonNode? args)
        {
            var budget = new MatchBudget(4000000);
            var trace = EvaluatePolicy(server, tool, args, budget) ?? new RuleTrace { Source = source, Action = "ask" };
            return new Evaluation { Action = trace.Action, Trace = new List<RuleTrace> { trace } };
        }

        private RuleTrace? EvaluatePolicy(string server, string tool, JsonNode? args, MatchBudget budget)
        {
            if (Json.IsString(policy, out var scalar)) return new RuleTrace { Source = source, Action = scalar };

            // Select the last matching selector, regardless of specificity.
            JsonNode? selected = null;
            string? selector = null;
            foreach (var entry in (JsonObject)policy)
            {
                var slash = entry.Key.IndexOf('/');
                if (entry.Key == "*" || (Wildcard(entry.Key.Substring(0, slash), server, budget) && Wildcard(entry.Key.Substring(slash + 1), tool, budget)))
                {
                    selected = entry.Value;
                    selector = entry.Key;
                }
            }

            if (selected == null) return null;
            if (Json.IsString(selected, out var action)) return new RuleTrace { Source = source, Selector = selector, Action = action };

            // Apply the default, then every rule whose predicates all match; the last match wins.
            var toolPolicy = (JsonObject)selected;
            var trace = new RuleTrace { Source = source, Selector = selector, Action = toolPolicy["default"]!.GetValue<string>() };
            var rules = (JsonArray)toolPolicy["rules"]!;
            for (var index = 0; index < rules.Count; index++)
            {
                var rule = (JsonObject)rules[index]!;
                if (((JsonObject)rule["arguments"]!).All(pair => Matches(args, pair.Key, (JsonObject)pair.Value!, budget)))
                {
                    trace.Action = rule["action"]!.GetValue<string>();
                    trace.Rule = index;
                }
            }

            return trace;
        }

        /// <summary>Tests one predicate. Missing values never match, and a glob only matches strings.</summary>
        private static bool Matches(JsonNode? args, string pointer, JsonObject predicate, MatchBudget budget)
        {
            var found = TryResolvePointer(args, pointer, out var value);
            if (predicate.TryGetPropertyValue("glob", out var glob))
            {
                return found && Json.IsString(value, out var text) && Wildcard(glob!.GetValue<string>(), text, budget);
            }

            return found && ScalarEquals(value, predicate["equals"]);
        }

        /// <summary>Compares two JSON scalars with strict types, like JavaScript's <c>===</c>.</summary>
        private static bool ScalarEquals(JsonNode? a, JsonNode? b)
        {
            var kind = Json.Kind(a);
            if (kind != Json.Kind(b)) return false;
            return kind switch
            {
                JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False => true,
                JsonValueKind.String => a!.GetValue<string>() == b!.GetValue<string>(),
                JsonValueKind.Number => Json.IsNumber(a, out var x) && Json.IsNumber(b, out var y) && x == y,
                _ => false,
            };
        }

        /// <summary>
        /// Returns true only when the policy provably denies every current and future tool of a server, so
        /// starting that server can be skipped. Conditional rules that could allow a call return false.
        /// </summary>
        public bool DeniesAllTools(string server)
        {
            if (Json.IsString(policy, out var scalar)) return scalar == "deny";

            var denied = false;
            foreach (var entry in (JsonObject)policy)
            {
                var slash = entry.Key.IndexOf('/');
                if (entry.Key != "*" && !Wildcard(entry.Key.Substring(0, slash), server)) continue;

                var value = entry.Value;
                var unconditionalDeny = (Json.IsString(value, out var action) && action == "deny")
                    || (value is JsonObject toolPolicy && toolPolicy["default"]!.GetValue<string>() == "deny"
                        && ((JsonArray)toolPolicy["rules"]!).All(rule => rule!["action"]!.GetValue<string>() == "deny"));
                if (!unconditionalDeny) denied = false;
                else if (entry.Key == "*" || entry.Key.Substring(slash + 1) == "*") denied = true;
            }

            return denied;
        }

        /// <summary>
        /// Fingerprints a policy for grant invalidation. Unlike request hashes it keeps selector order, because
        /// order changes the meaning of a policy.
        /// </summary>
        public static string PolicyRevision(JsonNode? policy) => Json.Sha256Hex(policy?.ToJsonString() ?? "null");
    }
}
