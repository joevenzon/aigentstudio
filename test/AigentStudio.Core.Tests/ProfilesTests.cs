using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class ProfilesTests
    {
        private static ModelProfile First() { var p = TestData.Profile(); p.SupportedReasoningEfforts = new List<string> { "none", "medium", "high", "max" }; return p; }

        private static ModelProfile Second()
        {
            var p = First();
            p.Id = "second"; p.Name = "Second model"; p.CredentialId = "second"; p.EndpointUrl = "https://second.test/v1"; p.Model = "second-model"; p.ReasoningEffort = "high";
            return p;
        }

        private static AigentSettings Catalog(params ModelProfile[] profiles)
        {
            var settings = SettingsRules.Defaults();
            settings.ModelProfiles = profiles.ToList();
            settings.DefaultProfileId = "default";
            return settings;
        }

        private static JsonObject Raw(ModelProfile profile, string? patch = null)
        {
            var raw = (JsonObject)Json.ToNode(profile)!;
            if (patch != null) foreach (var pair in TestData.Obj(patch)) raw[pair.Key] = Json.Clone(pair.Value);
            return raw;
        }

        [Fact]
        public void ProfilesValidateEffortsKeepIndependentChoicesAndBindKeysToEndpoints()
        {
            // Each chat keeps a separate effort per profile; unsupported choices fall back to the default.
            var catalog = Catalog(First(), Second());
            var session = Sessions.Create();
            session.ModelProfileId = "second";
            session.ReasoningEfforts = new Dictionary<string, string> { ["default"] = "none", ["second"] = "max" };
            Assert.Equal("max", Profiles.ForChat(catalog, session).ReasoningEffort);
            session.ModelProfileId = "default";
            Assert.Equal("none", Profiles.ForChat(catalog, session).ReasoningEffort);
            session.ModelProfileId = "second";
            session.ReasoningEfforts = new Dictionary<string, string> { ["second"] = "minimal" };
            Assert.Equal("high", Profiles.ForChat(catalog, session).ReasoningEffort);
            session.ReasoningEfforts = new Dictionary<string, string> { ["second"] = "off" };
            Assert.Equal("off", Profiles.ForChat(catalog, session).ReasoningEffort);
            Assert.Equal("default", Profiles.Selected(Catalog(First()), session).Id);

            // Invalid fields are rejected.
            foreach (var invalid in new[]
            {
                """{"id":"../key"}""", """{"credentialId":""}""", """{"endpointUrl":"file:///bad"}""", """{"reasoningEffort":"minimal"}""",
                """{"supportedReasoningEfforts":["high","high"]}""", """{"supportedReasoningEfforts":["two words"]}""",
                """{"supportedReasoningEfforts":["off"]}""", """{"supportedReasoningEfforts":[""]}""", """{"temperature":"1"}""",
                """{"temperature":3}""", """{"maxContextTokens":0}""", """{"maxContextTokens":1.5}""", """{"apiMode":"other"}""",
            })
            {
                Assert.Throws<ConfigurationException>(() => Profiles.Validate(new JsonArray(Raw(First(), invalid))));
            }

            Assert.Contains("Duplicate", Assert.Throws<ConfigurationException>(() => Profiles.Validate(new JsonArray(Raw(First()), Raw(First())))).Message);
            Assert.Throws<ConfigurationException>(() => Profiles.Validate(new JsonArray()));

            // Provider-specific effort names are accepted.
            var custom = Profiles.Validate(new JsonArray(Raw(First(), """{"supportedReasoningEfforts":["xhigh","ultra-1"],"reasoningEffort":"ultra-1"}""")));
            Assert.Equal("ultra-1", custom[0].ReasoningEffort);
            var missingDefault = Catalog(First());
            missingDefault.DefaultProfileId = "missing";
            Assert.Contains("default", Assert.Throws<ConfigurationException>(() => Profiles.Selected(missingDefault)).Message);

            // Keys are shared by credential reference and endpoint, and never across endpoints.
            var routed = First();
            routed.EndpointUrl += "/chat/completions";
            Assert.Equal(Profiles.SecretKey(First()), Profiles.SecretKey(routed));
            var sameRoute = Second();
            sameRoute.EndpointUrl = First().EndpointUrl;
            sameRoute.CredentialId = First().CredentialId;
            Assert.Equal(Profiles.SecretKey(First()), Profiles.SecretKey(sameRoute));
            var otherEndpoint = First();
            otherEndpoint.EndpointUrl = Second().EndpointUrl;
            Assert.NotEqual(Profiles.SecretKey(First()), Profiles.SecretKey(otherEndpoint));
            var otherCredential = First();
            otherCredential.CredentialId = "second";
            Assert.NotEqual(Profiles.SecretKey(First()), Profiles.SecretKey(otherCredential));
        }

        [Fact]
        public void CrossModelReplayKeepsMessagesAndPairedToolsWithoutChangingSavedHistory()
        {
            var message = TestData.OutputMessage("Visible answer");
            message["_chat"] = new JsonObject { ["reasoning_details"] = new JsonArray("private-provider-format") };
            var items = new List<JsonObject>
            {
                TestData.Obj("""{"type":"reasoning","id":"reasoning-id","encrypted_content":"opaque","summary":[]}"""),
                message,
                TestData.Obj("""{"type":"function_call","id":"provider-call-id","call_id":"call-1","name":"read","arguments":"{}"}"""),
                TestData.Obj("""{"type":"function_call_output","call_id":"call-1","output":"Visible tool result"}"""),
            };
            var original = new JsonArray(items.Select(i => Json.Clone(i)).ToArray()).ToJsonString();

            // The same route keeps everything; any route change strips opaque and provider-specific data.
            Assert.Same(items, Profiles.PortableContext(items, Profiles.TurnConfig(First()), Profiles.TurnConfig(First())));
            var targets = new List<ModelProfile> { Second() };
            var model = First(); model.Model = "other"; targets.Add(model);
            var mode = First(); mode.ApiMode = ApiModes.Responses; targets.Add(mode);
            var id = First(); id.Id = "other-profile"; targets.Add(id);
            var credential = First(); credential.CredentialId = "other-credential"; targets.Add(credential);
            foreach (var target in targets)
            {
                var portable = Profiles.PortableContext(items, Profiles.TurnConfig(First()), Profiles.TurnConfig(target));
                Assert.Equal(3, portable.Count);
                Assert.Equal("Visible answer", portable[0]["content"]![0]!["text"]!.GetValue<string>());
                Assert.Equal(portable[1]["call_id"]!.ToJsonString(), portable[2]["call_id"]!.ToJsonString());
                var text = new JsonArray(portable.Select(i => Json.Clone(i)).ToArray()).ToJsonString();
                Assert.DoesNotContain("opaque", text);
                Assert.DoesNotContain("provider-", text);
                Assert.Null(portable[0]["_chat"]);
            }

            Assert.Equal(3, Profiles.PortableContext(items, null, Profiles.TurnConfig(First())).Count);
            Assert.Equal(original, new JsonArray(items.Select(i => Json.Clone(i)).ToArray()).ToJsonString());
        }

        [Fact]
        public void ForksKeepTheProfileAndIndependentEfforts()
        {
            var session = Sessions.Create();
            session.ModelProfileId = "second";
            session.ReasoningEfforts = new Dictionary<string, string> { ["second"] = "max" };
            session.Turns.Add(Turn.Create("Fork this message"));
            var fork = Sessions.Fork(session, session.Turns[0].Id).Session;
            Assert.Equal("second", fork.ModelProfileId);
            Assert.Equal("max", fork.ReasoningEfforts!["second"]);
            fork.ReasoningEfforts["second"] = "high";
            Assert.Equal("max", session.ReasoningEfforts["second"]);
        }
    }
}
