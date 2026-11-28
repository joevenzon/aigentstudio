using System;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class PermissionsTests
    {
        private static Evaluation Evaluate(string policy, string args = "{}", string tool = "read") =>
            new PermissionEngine(JsonNode.Parse(policy)).Evaluate("files", tool, JsonNode.Parse(args));

        [Fact]
        public void DefaultsToAskAndSelectsTheLastWholeToolPolicyRegardlessOfSpecificity()
        {
            Assert.Equal("ask", Evaluate("{}").Action);
            Assert.Equal("allow", Evaluate("""{"files/read":"deny","*":"allow"}""").Action);
            Assert.Equal("ask", Evaluate("""{"*":"allow","files/*":{"default":"ask","rules":[]}}""").Action);

            var trace = Evaluate("""{"*":"ask","files/read":"allow"}""").Trace.Single();
            Assert.Equal(("User", "files/read", (int?)null, "allow"), (trace.Source, trace.Selector, trace.Rule, trace.Action));
        }

        [Fact]
        public void ArgumentPredicatesAreConjunctiveAndOrderedAndMissingOrMistypedValuesNeverMatch()
        {
            const string policy = """
                {"files/*":{"default":"ask","rules":[
                  {"arguments":{"/path":{"glob":"docs/*"},"/enabled":{"equals":true}},"action":"allow"},
                  {"arguments":{"/path":{"glob":"*.env*"}},"action":"deny"},
                  {"arguments":{"/path":{"glob":"*.env.example"}},"action":"allow"}]}}
                """;
            Assert.Equal("allow", Evaluate(policy, """{"path":"docs/nested/file","enabled":true}""").Action);
            foreach (var args in new[] { """{"path":"docs/a"}""", """{"path":"docs/a","enabled":"true"}""", """{"path":["docs/a"],"enabled":true}""" })
            {
                Assert.Equal("ask", Evaluate(policy, args).Action);
            }

            Assert.Equal("deny", Evaluate(policy, """{"path":"docs/.env"}""").Action);
            Assert.Equal("allow", Evaluate(policy, """{"path":"docs/.env.example"}""").Action);
            Assert.Equal(2, Evaluate(policy, """{"path":"docs/.env.example"}""").Trace[0].Rule);
        }

        [Fact]
        public void JsonPointersDecodeEscapesSupportArrayIndexesAndRejectUnsafeTraversal()
        {
            var data = JsonNode.Parse("""{"a/b":{"~key":[null,false,2]},"":"empty"}""");
            Assert.True(PermissionEngine.TryResolvePointer(data, "/a~1b/~0key/1", out var value) && value!.GetValue<bool>() == false);
            Assert.True(PermissionEngine.TryResolvePointer(data, "/a~1b/~0key/0", out value) && value == null);
            Assert.False(PermissionEngine.TryResolvePointer(data, "/a~1b/~0key/01", out _));
            Assert.False(PermissionEngine.TryResolvePointer(data, "/a~1b/~0key/length", out _));
            Assert.True(PermissionEngine.TryResolvePointer(data, "/", out value) && value!.GetValue<string>() == "empty");
            Assert.False(PermissionEngine.TryResolvePointer(new JsonObject(), "/toString", out _));
            foreach (var pointer in new[] { "path", "/bad~2escape", "/__proto__/x", "/constructor", "/prototype" })
            {
                Assert.Throws<ArgumentException>(() => PermissionEngine.TryResolvePointer(data, pointer, out _));
            }
        }

        [Fact]
        public void WildcardsAreCaseSensitiveTreatRegexCharactersLiterallyAndKeepToolNameSlashes()
        {
            Assert.True(PermissionEngine.Wildcard("docs/*", "docs/a/b"));
            Assert.False(PermissionEngine.Wildcard("a?", "a"));
            Assert.True(PermissionEngine.Wildcard("a?", "ab"));
            Assert.True(PermissionEngine.Wildcard("[a].*", "[a].xyz"));
            Assert.False(PermissionEngine.Wildcard("[a].*", "a.xyz"));
            Assert.Equal("ask", Evaluate("""{"Files/*":"allow"}""").Action);
            Assert.Equal("allow", Evaluate("""{"files/nested/*":"allow"}""", "{}", "nested/name").Action);
            Assert.True(PermissionEngine.Wildcard("**", "a/b"));

            var error = Assert.Throws<InvalidOperationException>(() => PermissionEngine.Wildcard(string.Concat(Enumerable.Repeat("*a", 256)), new string('x', 10000), new MatchBudget(10)));
            Assert.Contains("work limit", error.Message);
        }

        [Fact]
        public void StartupIsSkippedOnlyWhenThePolicyProvesAllFutureToolsDenied()
        {
            bool Denies(string policy) => new PermissionEngine(JsonNode.Parse(policy)).DeniesAllTools("files");
            Assert.True(Denies("\"deny\""));
            Assert.True(Denies("""{"files/*":"deny"}"""));
            Assert.False(Denies("""{"files/read":"deny"}"""));
            Assert.False(Denies("""{"*":"deny","files/read":"allow"}"""));
            Assert.True(Denies("""{"files/read":"allow","*":"deny"}"""));
            Assert.False(Denies("""{"files/*":{"default":"deny","rules":[{"arguments":{"/path":{"equals":"docs"}},"action":"allow"}]}}"""));
        }

        [Fact]
        public void InvalidPolicyIsRejectedWithItsSourceAndLocation()
        {
            var invalid = new[]
            {
                "null", "[]", "\"yes\"", """{"read":"allow"}""", """{"*":"ALLOW"}""", """{"*":{"rules":[]}}""",
                """{"*":{"default":"ask","rules":[],"extra":true}}""", """{"*":{"default":"ask","rules":[{"arguments":{},"action":"allow"}]}}""",
            }.Concat(new[] { """{"glob":"*","equals":"x"}""", """{"equals":{}}""", """{"glob":1}""" }.Select(predicate =>
                $$$"""{"*":{"default":"ask","rules":[{"arguments":{"/path":{{{predicate}}}},"action":"allow"}]}}"""));

            foreach (var value in invalid)
            {
                var error = Assert.Throws<ConfigurationException>(() => PermissionEngine.Validate(JsonNode.Parse(value), "Workspace"));
                Assert.Contains("Workspace", error.Message);
            }
        }

        [Fact]
        public void CanonicalHashesIgnoreObjectOrderButKeepArrayOrderAndScalarTypesAndRevisionsKeepRuleOrder()
        {
            Assert.Equal(Json.RequestHash(JsonNode.Parse("""{"b":[1,{"y":false,"x":null}],"a":"x"}""")),
                Json.RequestHash(JsonNode.Parse("""{"a":"x","b":[1,{"x":null,"y":false}]}""")));
            Assert.NotEqual(Json.RequestHash(JsonNode.Parse("[1,2]")), Json.RequestHash(JsonNode.Parse("[2,1]")));
            Assert.NotEqual(Json.RequestHash(JsonNode.Parse("""{"a":1}""")), Json.RequestHash(JsonNode.Parse("""{"a":"1"}""")));
            Assert.Equal(Json.RequestHash(JsonNode.Parse("""{"a":1}""")), Json.RequestHash(JsonNode.Parse("""{"a":1.0}""")));
            Assert.NotEqual(PermissionEngine.PolicyRevision(JsonNode.Parse("""{"*":"deny","files/*":"allow"}""")),
                PermissionEngine.PolicyRevision(JsonNode.Parse("""{"files/*":"allow","*":"deny"}""")));
            Assert.Equal("""{"__proto__":{"x":1},"a":2}""", Json.CanonicalJson(JsonNode.Parse("""{"__proto__":{"x":1},"a":2}""")));
            Assert.Throws<InvalidOperationException>(() => Json.CanonicalJson(new JsonObject { ["x"] = new string('a', 1048576) }));
        }

        [Fact]
        public void InvalidSettingsPolicyDisablesToolsWithDiagnostics()
        {
            var settings = SettingsRules.Defaults();
            settings.Permission = JsonNode.Parse("""{"*":{"rules":[]}}""");
            var (engine, error) = SettingsRules.Authorization(settings);
            Assert.Contains("User", error);
            Assert.Equal("deny", engine.Evaluate("files", "read", new JsonObject()).Action);

            settings.Permission = null;
            Assert.NotNull(SettingsRules.Authorization(settings).Error);
            settings.Permission = JsonValue.Create("allow");
            Assert.Null(SettingsRules.Authorization(settings).Error);
        }
    }
}
