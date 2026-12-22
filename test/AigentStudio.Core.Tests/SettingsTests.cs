using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class SettingsTests
    {
        private static JsonObject Valid() => SettingsRules.Defaults().ToJson();

        private static JsonObject With(string patch)
        {
            var raw = Valid();
            foreach (var pair in TestData.Obj(patch)) raw[pair.Key] = Json.Clone(pair.Value);
            return raw;
        }

        [Fact]
        public void DefaultsTargetALocalChatCompletionsServerAndRoundTrip()
        {
            var defaults = SettingsRules.Defaults();
            Assert.Equal(ApiModes.ChatCompletions, defaults.ModelProfiles.Single().ApiMode);
            Assert.Equal("ask", defaults.Permission!.GetValue<string>());
            Assert.Equal((25, 180, 20000L, true, false, false), (defaults.MaxIterations, defaults.RequestTimeoutSeconds, defaults.MaxToolResultChars,
                defaults.ShowOtherWorkspaceChats, defaults.CollapseDetailsOnComplete, defaults.ExpandDetails));

            // Missing keys take defaults, so an empty file is valid.
            var parsed = SettingsRules.Parse(new JsonObject(), true);
            Assert.Equal(defaults.ToJson().ToJsonString(), parsed.ToJson().ToJsonString());
            Assert.Equal(Valid().ToJsonString(), SettingsRules.Parse(Valid(), true).ToJson().ToJsonString());
        }

        [Theory]
        [InlineData("""{"maxIterations":0}""", "Iteration limit")]
        [InlineData("""{"maxIterations":201}""", "Iteration limit")]
        [InlineData("""{"maxIterations":1.5}""", "Iteration limit")]
        [InlineData("""{"requestTimeoutSeconds":9}""", "Timeout")]
        [InlineData("""{"requestTimeoutSeconds":"30"}""", "Timeout")]
        [InlineData("""{"maxToolResultChars":-1}""", "Tool result limit")]
        [InlineData("""{"collapseDetailsOnComplete":"true"}""", "collapseDetailsOnComplete")]
        [InlineData("""{"showOtherWorkspaceChats":1}""", "showOtherWorkspaceChats")]
        [InlineData("""{"expandDetails":null}""", "expandDetails")]
        [InlineData("""{"systemPrompt":5}""", "systemPrompt")]
        [InlineData("""{"mcpServers":[]}""", "mcpServers")]
        [InlineData("""{"permission":null}""", "permission")]
        [InlineData("""{"permission":{"*":{"rules":[]}}}""", "permission")]
        [InlineData("""{"permissionMode":"sometimes"}""", "permission mode")]
        [InlineData("""{"modelProfiles":[]}""", "at least one")]
        [InlineData("""{"modelProfiles":null}""", "at least one")]
        [InlineData("""{"defaultProfileId":"missing"}""", "default model profile")]
        [InlineData("""{"reviewerTimeoutSeconds":0}""", "Reviewer timeout")]
        [InlineData("""{"reviewerTimeoutSeconds":301}""", "Reviewer timeout")]
        [InlineData("""{"reviewerApiMode":"unknown"}""", "reviewer API mode")]
        [InlineData("""{"reviewerEndpointUrl":"file:///bad"}""", "Endpoint")]
        [InlineData("""{"reviewerModel":false}""", "reviewerModel")]
        [InlineData("""{"reviewerReasoningEffort":"two words"}""", "reasoning effort")]
        [InlineData("""{"reviewerPromptRisk":"low"}""", "prompt risk")]
        public void StrictValidationRejectsInvalidValuesAndLenientReadingFallsBack(string patch, string message)
        {
            Assert.Contains(message, Assert.Throws<ConfigurationException>(() => SettingsRules.Parse(With(patch), true)).Message);

            // Reading never fails: the bad value is reported and its default is used (the policy is kept to report it).
            var problems = new List<string>();
            var settings = SettingsRules.Parse(With(patch), false, problems);
            if (!patch.Contains("\"permission\"")) Assert.NotEmpty(problems);
            Assert.NotEmpty(settings.ModelProfiles);
        }

        [Fact]
        public void ValidSettingsSaveAndInvalidSavesLeaveTheFileUnchanged()
        {
            var directory = TestData.TempDirectory();
            try
            {
                var store = new SettingsStore(Path.Combine(directory, "nested", "settings.json"));
                Assert.Empty(store.Read().Problems);

                // A valid save writes every key; reading it back gives the same settings.
                var saved = store.Save(With("""{"maxIterations":7,"permission":{"*":"ask","@builtin/read":"allow"}}"""));
                Assert.Equal(7, store.Read().Settings.MaxIterations);
                Assert.Equal("""{"*":"ask","@builtin/read":"allow"}""", store.Read().Settings.Permission!.ToJsonString());
                Assert.Equal(saved.ToJson().ToJsonString(), store.Read().Settings.ToJson().ToJsonString());

                // An invalid save throws and keeps the previous file.
                Assert.Throws<ConfigurationException>(() => store.Save(With("""{"maxIterations":0}""")));
                Assert.Equal(7, store.Read().Settings.MaxIterations);

                // A broken file falls back to defaults with a problem instead of failing.
                File.WriteAllText(store.Path, "{ not json");
                var snapshot = store.Read();
                Assert.Single(snapshot.Problems);
                Assert.Equal(25, snapshot.Settings.MaxIterations);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void DisplayPreferencesSaveAloneAndNeverOverwriteInvalidValues()
        {
            var directory = TestData.TempDirectory();
            try
            {
                var store = new SettingsStore(Path.Combine(directory, "settings.json"));
                store.Save(With("""{"maxIterations":7}"""));
                store.SaveDisplayPreferences(TestData.Obj("""{"expandDetails":true}"""));
                Assert.Equal((true, 7), (store.Read().Settings.ExpandDetails, store.Read().Settings.MaxIterations));

                // Other keys and non-booleans are refused.
                Assert.Throws<ConfigurationException>(() => store.SaveDisplayPreferences(TestData.Obj("""{"maxIterations":true}""")));
                Assert.Throws<ConfigurationException>(() => store.SaveDisplayPreferences(TestData.Obj("""{"expandDetails":"yes"}""")));

                // An invalid value elsewhere in the file blocks the save and stays as written.
                var invalid = With("""{"maxIterations":0}""").ToJsonString();
                File.WriteAllText(store.Path, invalid);
                Assert.Throws<ConfigurationException>(() => store.SaveDisplayPreferences(TestData.Obj("""{"expandDetails":true}""")));
                Assert.Equal(invalid, File.ReadAllText(store.Path));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public async Task ExternalEditsRaiseChangedButOwnSavesDoNot()
        {
            var directory = TestData.TempDirectory();
            try
            {
                using var store = new SettingsStore(Path.Combine(directory, "settings.json"));
                var changes = 0;
                store.Changed += (_, _) => Interlocked.Increment(ref changes);
                store.Watch();

                // Own writes are recognized by content.
                store.Save(Valid());
                await Task.Delay(800);
                Assert.Equal(0, changes);

                // External writes are reported.
                File.WriteAllText(store.Path, With("""{"maxIterations":3}""").ToJsonString());
                for (var i = 0; i < 50 && changes == 0; i++) await Task.Delay(100);
                Assert.True(changes > 0);
                Assert.Equal(3, store.Read().Settings.MaxIterations);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ReviewerRouteFallsBackToTheDefaultProfile()
        {
            var settings = SettingsRules.Defaults();
            settings.ModelProfiles = new List<ModelProfile> { TestData.Profile() };
            settings.ReviewerTimeoutSeconds = 5;

            var route = SettingsRules.Reviewer(settings);
            Assert.Equal(("test-model", "https://example.test/v1", ApiModes.ChatCompletions, 5), (route.Model, route.EndpointUrl, route.ApiMode, route.TimeoutSeconds));

            settings.ReviewerModel = "   ";
            Assert.Equal("test-model", SettingsRules.Reviewer(settings).Model);
            settings.ReviewerModel = "explicit-reviewer";
            settings.ReviewerEndpointUrl = "https://independent.test/v1";
            settings.ReviewerApiMode = ApiModes.Responses;
            route = SettingsRules.Reviewer(settings);
            Assert.Equal(("explicit-reviewer", "https://independent.test/v1", ApiModes.Responses), (route.Model, route.EndpointUrl, route.ApiMode));
        }

        [Fact]
        public void CredentialsAreEncryptedOptionalAndRemovable()
        {
            var directory = TestData.TempDirectory();
            try
            {
                // A reversible fake stands in for DPAPI; the file must not contain the plaintext.
                Func<byte[], byte[]> flip = bytes => bytes.Select(b => (byte)(b ^ 0x5a)).ToArray();
                var path = Path.Combine(directory, "credentials.dat");
                var store = new CredentialStore(path, flip, flip);
                Assert.Null(store.Get("aigent.profile.default.x"));

                store.Set("aigent.profile.default.x", "  secret-key  ");
                Assert.Equal("secret-key", new CredentialStore(path, flip, flip).Get("aigent.profile.default.x"));
                Assert.DoesNotContain("secret-key", File.ReadAllText(path));

                store.Set("aigent.profile.default.x", "");
                Assert.False(new CredentialStore(path, flip, flip).Has("aigent.profile.default.x"));
            }
            finally { Directory.Delete(directory, true); }
        }
    }
}
