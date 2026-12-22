using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    /// <summary>Approval manager behavior, ported from the reference approvals tests.</summary>
    public class ApprovalsTests
    {
        /// <summary>A manager over mutable state with one MCP-style source and a read request.</summary>
        private sealed class Harness
        {
            public AuthorizationState State = new AuthorizationState();
            public readonly ApprovalManager Manager;
            public readonly ToolRequest Request;
            public readonly List<(string Chat, string Turn)> Stops = new List<(string, string)>();

            public readonly List<IReadOnlyList<string>> SavedAcceptance = new List<IReadOnlyList<string>>();

            /// <summary>Creates the harness. The request's server starts out accepted unless <paramref name="accepted"/> is false.</summary>
            public Harness(string policy = "\"ask\"", bool accepted = true)
            {
                SetPolicy(policy);
                Manager = new ApprovalManager(() => State, _ => { }, (chat, turn) => { lock (Stops) Stops.Add((chat, turn)); },
                    accepted ? new[] { "fingerprint" } : null, fingerprints => SavedAcceptance.Add(fingerprints));
                Request = new ToolRequest { ServerId = "files", ToolName = "read", ServerFingerprint = "fingerprint", SchemaFingerprint = "schema1", Arguments = TestData.Obj("{\"path\":\"docs/a\"}") };
            }

            /// <summary>Replaces the state with a new policy and the default workspace and source.</summary>
            public void SetPolicy(string json)
            {
                var policy = JsonNode.Parse(json);
                State = new AuthorizationState
                {
                    Engine = new PermissionEngine(policy), Revision = PermissionEngine.PolicyRevision(policy), Workspace = "root",
                    Sources = new Dictionary<string, string> { ["files"] = "fingerprint" },
                };
            }

            public IServerAuthorizer Turn(string id = "turn1", string chat = "chat1", ToolReviewer? reviewer = null) => Manager.ForTurn(chat, id, () => PermissionModes.Normal, reviewer);

            public ApprovalCard Card(string chat = "chat1") => Manager.Cards.First(card => card.ChatId == chat);
        }

        private static ToolRequest With(ToolRequest request, string? arguments = null, string? schema = null) => new ToolRequest
        {
            Source = request.Source, ServerId = request.ServerId, ToolName = request.ToolName, ServerFingerprint = request.ServerFingerprint,
            SchemaFingerprint = schema ?? request.SchemaFingerprint, Arguments = arguments == null ? (JsonObject)request.Arguments.DeepClone() : TestData.Obj(arguments),
        };

        private static async Task Outcome(string expected, Task task)
        {
            var error = await Assert.ThrowsAsync<PermissionException>(() => task);
            Assert.Equal(expected, error.Outcome);
        }

        /// <summary>Waits for a condition that a thread-pool continuation will make true.</summary>
        private static async Task Until(Func<bool> condition)
        {
            for (var i = 0; i < 500; i++)
            {
                if (condition()) return;
                await Task.Delay(5);
            }
            throw new TimeoutException("Approval state did not change.");
        }

        [Fact]
        public async Task ModeChangesRevocationAndClosingLeaveOtherChatsApprovalsValid()
        {
            foreach (var change in new[] { "mode", "revoke", "close" })
            {
                var h = new Harness();
                var pendingA = h.Turn("a", "chatA").AuthorizeAsync(h.Request, CancellationToken.None);
                var pendingB = h.Turn("b", "chatB").AuthorizeAsync(h.Request, CancellationToken.None);
                var cardB = h.Card("chatB");

                if (change == "mode") h.Manager.SetMode("chatA", PermissionModes.Always);
                if (change == "revoke") h.Manager.Revoke("chatA");
                if (change == "close") h.Manager.CloseChat("chatA");

                // Chat B keeps its card, and chat A cannot answer it.
                Assert.Equal(cardB.Id, h.Card("chatB").Id);
                Assert.False(h.Manager.Reply("chatA", cardB.Id, "once"));
                Assert.True(h.Manager.Reply("chatB", cardB.Id, "once"));
                var authorizationB = await pendingB;

                // Chat A was re-evaluated (mode, revoke) or cancelled (close).
                if (change == "revoke")
                {
                    await Until(() => h.Manager.Cards.Any(card => card.ChatId == "chatA"));
                    h.Manager.Reply("chatA", h.Card("chatA").Id, "once");
                }

                if (change == "close") await Outcome("permission_cancelled", pendingA);
                else (await pendingA).Check();
                h.Manager.Revoke("chatA");
                authorizationB.Check();
                h.Manager.Dispose();
            }
        }

        [Fact]
        public async Task RepeatInterventionStopsOnlyTheOriginatingChatAndTurn()
        {
            var h = new Harness("\"allow\"");
            var a = h.Manager.ForTurn("chatA", "turnA", () => PermissionModes.Normal);
            var b = h.Manager.ForTurn("chatB", "turnB", () => PermissionModes.Normal);
            for (var attempt = 0; attempt < 2; attempt++) (await a.AuthorizeAsync(h.Request, CancellationToken.None)).Check();

            var third = a.AuthorizeAsync(h.Request, CancellationToken.None);
            Assert.Equal("repeat", h.Card("chatA").Kind);
            h.Manager.Reply("chatA", h.Card("chatA").Id, "stop");
            await Outcome("permission_cancelled", third);

            Assert.Equal(new[] { ("chatA", "turnA") }, h.Stops);
            (await b.AuthorizeAsync(h.Request, CancellationToken.None)).Check();
        }

        [Fact]
        public async Task AllowOnceIsConsumedAndStaleForeignOrInvalidRepliesCannotAuthorize()
        {
            var h = new Harness();
            var host = h.Turn();
            var pending = host.AuthorizeAsync(h.Request, CancellationToken.None);
            var id = h.Card().Id;

            Assert.False(h.Manager.Reply("foreign", id, "once"));
            Assert.False(h.Manager.Reply("chat1", id, "continue"));
            Assert.True(h.Manager.Reply("chat1", id, "once"));
            Assert.False(h.Manager.Reply("chat1", id, "once"));
            (await pending).Check();

            // The next identical call asks again with a new card.
            var next = host.AuthorizeAsync(h.Request, CancellationToken.None);
            Assert.NotEqual(id, h.Card().Id);
            h.Manager.Reply("chat1", h.Card().Id, "reject");
            await Outcome("permission_rejected", next);
        }

        [Fact]
        public async Task ExactGrantsSurviveNewTurnsButNotDifferentArgumentsSchemasForksOrClose()
        {
            var h = new Harness();
            var request = With(h.Request, "{\"z\":1,\"a\":[true]}");
            var pending = h.Turn().AuthorizeAsync(request, CancellationToken.None);
            h.Manager.Reply("chat1", h.Card().Id, "chat");
            (await pending).Check();

            // Same canonical arguments in a later turn: no card.
            (await h.Turn("turn2").AuthorizeAsync(With(request, "{\"a\":[true],\"z\":1}"), CancellationToken.None)).Check();
            Assert.Empty(h.Manager.Cards);

            // Different argument types or schema: a new card.
            foreach (var other in new[] { With(request, "{\"z\":\"1\",\"a\":[true]}"), With(request, schema: "schema2") })
            {
                var asked = h.Turn("next").AuthorizeAsync(other, CancellationToken.None);
                Assert.Single(h.Manager.Cards);
                h.Manager.Reply("chat1", h.Card().Id, "reject");
                await Outcome("permission_rejected", asked);
            }

            // Another chat (a fork) has no grant, and closing a chat removes its grants.
            var fork = h.Turn("turn3", "fork").AuthorizeAsync(request, CancellationToken.None);
            Assert.Single(h.Manager.Cards);
            h.Manager.CloseChat("fork");
            await Outcome("permission_cancelled", fork);
            Assert.Single(h.Manager.ListGrants("chat1"));
            h.Manager.CloseChat("chat1");
            Assert.Empty(h.Manager.ListGrants("chat1"));
        }

        [Fact]
        public async Task PolicyChangesDuringApprovalReevaluateDeniesAndReplaceCardIds()
        {
            var h = new Harness();
            var host = h.Turn();
            var pending = host.AuthorizeAsync(h.Request, CancellationToken.None);
            var id = h.Card().Id;
            h.SetPolicy("\"deny\"");
            h.Manager.Invalidate();
            await Outcome("permission_denied", pending);
            Assert.False(h.Manager.Reply("chat1", id, "once"));

            // A new ask after a policy change gets a new card; the old ID is dead.
            h.SetPolicy("\"ask\"");
            var again = host.AuthorizeAsync(With(h.Request, "{\"path\":\"docs/b\"}"), CancellationToken.None);
            var oldId = h.Card().Id;
            h.SetPolicy("{\"*\":\"ask\"}");
            h.Manager.Invalidate();
            await Until(() => h.Manager.Cards.Count == 1 && h.Card().Id != oldId);
            Assert.False(h.Manager.Reply("chat1", oldId, "chat"));
            h.Manager.Reply("chat1", h.Card().Id, "once");
            (await again).Check();
        }

        [Fact]
        public async Task ApprovalCannotDispatchAfterLatePolicySourceWorkspaceOrCancellationChange()
        {
            foreach (var change in new[] { "policy", "source", "workspace", "cancel" })
            {
                var h = new Harness();
                using var controller = new CancellationTokenSource();
                var pending = h.Turn().AuthorizeAsync(h.Request, controller.Token);
                h.Manager.Reply("chat1", h.Card().Id, "once");
                var authorization = await pending;

                if (change == "policy") h.SetPolicy("\"deny\"");
                if (change == "source") h.State.Sources["files"] = "changed";
                if (change == "workspace") h.State.Workspace = "elsewhere";
                if (change == "cancel") controller.Cancel();
                Assert.ThrowsAny<Exception>(() => authorization.Check());
            }
        }

        [Fact]
        public async Task StopAndDisposalClearWaitingRequestsAndANewManagerHasNoGrants()
        {
            var h = new Harness();
            using var controller = new CancellationTokenSource();
            var pending = h.Turn().AuthorizeAsync(h.Request, controller.Token);
            controller.Cancel();
            await Assert.ThrowsAnyAsync<Exception>(() => pending);
            Assert.Empty(h.Manager.Cards);

            var next = h.Turn("turn2").AuthorizeAsync(h.Request, CancellationToken.None);
            h.Manager.Dispose();
            await Outcome("permission_cancelled", next);
            Assert.Empty(new Harness().Manager.ListGrants("chat1"));
        }

        [Fact]
        public async Task AlwaysSatisfiesAsksButNeverDeniesOrTheRepeatGuard()
        {
            var h = new Harness();
            var host = h.Turn();
            h.Manager.SetMode("chat1", PermissionModes.Always);
            (await host.AuthorizeAsync(h.Request, CancellationToken.None)).Check();
            (await host.AuthorizeAsync(h.Request, CancellationToken.None)).Check();

            // The third identical call meets the repeat guard; continuing then honors the new deny.
            var third = host.AuthorizeAsync(h.Request, CancellationToken.None);
            Assert.Equal("repeat", h.Card().Kind);
            h.SetPolicy("\"deny\"");
            h.Manager.Reply("chat1", h.Card().Id, "continue");
            await Outcome("permission_denied", third);
            Assert.Empty(h.Stops);
        }

        [Fact]
        public async Task DeniedAttemptsCountTowardTheRepeatGuardAndNewArgumentsOrTurnsResetIt()
        {
            var h = new Harness("\"deny\"");
            var host = h.Turn();
            await Outcome("permission_denied", host.AuthorizeAsync(h.Request, CancellationToken.None));
            await Outcome("permission_denied", host.AuthorizeAsync(h.Request, CancellationToken.None));

            var third = host.AuthorizeAsync(h.Request, CancellationToken.None);
            Assert.Equal("repeat", h.Card().Kind);
            h.Manager.Reply("chat1", h.Card().Id, "stop");
            await Outcome("permission_cancelled", third);
            Assert.Single(h.Stops);

            await Outcome("permission_denied", host.AuthorizeAsync(With(h.Request, "{\"path\":\"different\"}"), CancellationToken.None));
            await Outcome("permission_denied", h.Turn("new-turn").AuthorizeAsync(h.Request, CancellationToken.None));
            Assert.Empty(h.Manager.Cards);
        }

        [Fact]
        public async Task ModeChangesCannotBypassAPendingRepeatInterventionOrSilentlyStopTheTurn()
        {
            var h = new Harness();
            var host = h.Turn();
            h.Manager.SetMode("chat1", PermissionModes.Always);
            await host.AuthorizeAsync(h.Request, CancellationToken.None);
            await host.AuthorizeAsync(h.Request, CancellationToken.None);

            // Switching to Normal shows a fresh repeat card instead of ending the turn.
            var pending = host.AuthorizeAsync(h.Request, CancellationToken.None);
            var oldId = h.Card().Id;
            h.Manager.SetMode("chat1", PermissionModes.Normal);
            await Until(() => h.Manager.Cards.Count == 1 && h.Card().Id != oldId);
            Assert.Empty(h.Stops);
            Assert.Equal("repeat", h.Card().Kind);

            // Continuing leads to the normal tool card.
            h.Manager.Reply("chat1", h.Card().Id, "continue");
            await Until(() => h.Manager.Cards.Count == 1 && h.Card().Kind == "tool");
            h.Manager.Reply("chat1", h.Card().Id, "reject");
            await Outcome("permission_rejected", pending);
        }

        private static ToolAssessment Low() => new ToolAssessment { Risk = "low", Explanation = "This reads one requested project file." };

        private static ToolReviewer Returns(ToolAssessment assessment) => (_, _, _) => Task.FromResult(assessment);

        /// <summary>A reviewer that waits until the test finishes it, recording the token it was given.</summary>
        private sealed class HeldReviewer
        {
            public readonly TaskCompletionSource<ToolAssessment> Result = new TaskCompletionSource<ToolAssessment>(TaskCreationOptions.RunContinuationsAsynchronously);
            public CancellationToken Token;
            public int Calls;

            public ToolReviewer Reviewer => (_, token, _) => { Token = token; Calls++; return Result.Task; };
        }

        [Fact]
        public async Task AutoAuthorizesLowRiskCallsAndRecordsTheAssessmentWithoutCreatingGrants()
        {
            var h = new Harness();
            h.Manager.SetMode("chat1", PermissionModes.Auto);
            var reviews = 0;
            PartPermission? decision = null;
            var host = h.Turn(reviewer: (_, _, _) => { reviews++; return Task.FromResult(Low()); });
            var observer = new CallObserver { Decision = value => decision = value };

            (await host.AuthorizeAsync(h.Request, CancellationToken.None, observer)).Check();
            Assert.Equal("auto", decision!.Method);
            Assert.Equal("low", Json.Str(decision.Review!["assessment"] as JsonObject, "risk"));
            Assert.Empty(h.Manager.Cards);
            Assert.Empty(h.Manager.ListGrants("chat1"));

            // Each call is reviewed again.
            (await host.AuthorizeAsync(h.Request, CancellationToken.None, observer)).Check();
            Assert.Equal(2, reviews);
        }

        [Fact]
        public async Task HighPromptRiskApprovesMediumRiskButStillAsksForHighRisk()
        {
            foreach (var (risk, asks) in new[] { ("med", false), ("high", true) })
            {
                var h = new Harness();
                h.Manager.SetMode("chat1", PermissionModes.Auto);
                var host = h.Manager.ForTurn("chat1", "turn1", () => PermissionModes.Normal,
                    Returns(new ToolAssessment { Risk = risk, Explanation = "Changes a file." }), () => "high");
                var pending = host.AuthorizeAsync(h.Request, CancellationToken.None, null);

                if (asks)
                {
                    await Until(() => h.Manager.Cards.Count == 1);
                    h.Manager.Reply("chat1", h.Card().Id, "once");
                }

                (await pending).Check();
                Assert.Empty(h.Manager.Cards);
            }
        }

        [Fact]
        public async Task AutoFallsBackToTheUserForMediumHighInvalidFailedAndMissingReviewers()
        {
            var reviewers = new ToolReviewer?[]
            {
                Returns(new ToolAssessment { Risk = "med", Explanation = "Changes a file." }),
                Returns(new ToolAssessment { Risk = "high", Explanation = "Deletes files." }),
                Returns(new ToolAssessment { Risk = "invalid", Explanation = "Unknown." }),
                Returns(new ToolAssessment { Risk = "low", Explanation = " " }),
                (_, _, _) => throw new TimeoutException("Reviewer timed out"),
                null,
            };

            foreach (var reviewer in reviewers)
            {
                var h = new Harness();
                h.Manager.SetMode("chat1", PermissionModes.Auto);
                PartPermission? decision = null;
                var pending = h.Turn(reviewer: reviewer).AuthorizeAsync(h.Request, CancellationToken.None, new CallObserver { Decision = value => decision = value });

                // The manual card carries the reviewer's result or why there is none.
                await Until(() => h.Manager.Cards.Count == 1);
                var card = h.Card();
                Assert.Equal("tool", card.Kind);
                var risk = Json.Str(card.Review!["assessment"] as JsonObject, "risk");
                Assert.True(risk == "med" || risk == "high" || Json.Str(card.Review, "error") != null);
                if (reviewer == null) Assert.Contains("Configure a reviewer", Json.Str(card.Review, "error"));

                h.Manager.Reply("chat1", card.Id, "once");
                (await pending).Check();
                Assert.Equal("once", decision!.Method);
                Assert.Equal(card.Review.ToJsonString(), decision.Review!.ToJsonString());
            }
        }

        [Fact]
        public async Task AutoRespectsPolicyDecisionsExactGrantsAndTheRepeatGuard()
        {
            // Policy allow and deny decide before the reviewer.
            foreach (var policy in new[] { "\"allow\"", "\"deny\"" })
            {
                var p = new Harness(policy);
                p.Manager.SetMode("chat1", PermissionModes.Auto);
                var pending = p.Turn(reviewer: (_, _, _) => throw new InvalidOperationException("Policy decides before the reviewer.")).AuthorizeAsync(p.Request, CancellationToken.None);
                if (policy == "\"deny\"") await Outcome("permission_denied", pending);
                else (await pending).Check();
            }

            // A grant from the user's card skips the reviewer for the same call.
            var h = new Harness();
            h.Manager.SetMode("chat1", PermissionModes.Auto);
            var reviews = 0;
            var host = h.Turn(reviewer: (_, _, _) => { reviews++; return Task.FromResult(new ToolAssessment { Risk = "high", Explanation = "Risky." }); });
            var first = host.AuthorizeAsync(h.Request, CancellationToken.None);
            await Until(() => h.Manager.Cards.Count == 1);
            h.Manager.Reply("chat1", h.Card().Id, "chat");
            (await first).Check();
            (await host.AuthorizeAsync(h.Request, CancellationToken.None)).Check();
            Assert.Equal(1, reviews);

            // The third identical call meets the repeat guard before any review.
            var third = host.AuthorizeAsync(h.Request, CancellationToken.None);
            Assert.Equal("repeat", h.Card().Kind);
            Assert.Equal(1, reviews);
            h.Manager.Reply("chat1", h.Card().Id, "continue");
            (await third).Check();
        }

        [Fact]
        public async Task AnInFlightReviewCannotAuthorizeAfterPolicyModeSourceCancellationOrCloseChanges()
        {
            foreach (var change in new[] { "deny", "normal", "source", "cancel", "close", "dispose" })
            {
                var h = new Harness();
                h.Manager.SetMode("chat1", PermissionModes.Auto);
                var held = new HeldReviewer();
                using var controller = new CancellationTokenSource();
                var pending = h.Turn(reviewer: held.Reviewer).AuthorizeAsync(h.Request, controller.Token);
                await Until(() => held.Calls == 1);

                if (change == "deny") { h.SetPolicy("\"deny\""); h.Manager.Invalidate(); }
                if (change == "normal") h.Manager.SetMode("chat1", PermissionModes.Normal);
                if (change == "source") h.State.Sources["files"] = "changed";
                if (change == "cancel") controller.Cancel();
                if (change == "close") h.Manager.CloseChat("chat1");
                if (change == "dispose") h.Manager.Dispose();

                if (change == "normal")
                {
                    // A reviewer ignoring cancellation cannot delay the new manual card.
                    await Until(() => h.Manager.Cards.Count == 1);
                    Assert.Null(h.Card().Review);
                    h.Manager.Reply("chat1", h.Card().Id, "reject");
                    await Outcome("permission_rejected", pending);
                }
                else if (change == "source")
                {
                    // A source change is noticed when the review returns.
                    held.Result.SetResult(Low());
                    await Outcome("permission_cancelled", pending);
                }
                else
                {
                    await Assert.ThrowsAnyAsync<Exception>(() => pending);
                    Assert.Empty(h.Manager.Cards);
                }

                Assert.True(held.Token.IsCancellationRequested || change == "source");
                held.Result.TrySetResult(Low());
            }

            // A completed Auto approval still fails its dispatch check after a later change.
            var after = new Harness();
            after.Manager.SetMode("chat1", PermissionModes.Auto);
            var authorization = await after.Turn(reviewer: Returns(Low())).AuthorizeAsync(after.Request, CancellationToken.None);
            after.Manager.Invalidate();
            Assert.Throws<PermissionException>(() => authorization.Check());
        }

        [Fact]
        public async Task ChangesInOneChatLeaveAnotherChatsReviewRunning()
        {
            var h = new Harness();
            h.Manager.SetMode("chatB", PermissionModes.Auto);
            var held = new HeldReviewer();
            var pending = h.Turn("b", "chatB", held.Reviewer).AuthorizeAsync(h.Request, CancellationToken.None);
            await Until(() => held.Calls == 1);

            h.Manager.SetMode("chatA", PermissionModes.Always);
            h.Manager.Revoke("chatA");
            h.Manager.CloseChat("chatA");
            Assert.False(held.Token.IsCancellationRequested);

            held.Result.SetResult(Low());
            (await pending).Check();
        }

        [Fact]
        public void CardsRedactLikelySecretsForDisplayButKeepFullArguments()
        {
            var card = new ApprovalCard { Arguments = TestData.Obj("{\"path\":\"a\",\"headers\":{\"Authorization\":\"Bearer x\"},\"items\":[{\"api_key\":\"k\"}]}") };
            var json = card.ToJson();
            Assert.Equal("{\"path\":\"a\",\"headers\":{\"Authorization\":\"[redacted]\"},\"items\":[{\"api_key\":\"[redacted]\"}]}", json["redactedArguments"]!.ToJsonString());
            Assert.Contains("Bearer x", json["arguments"]!.ToJsonString());
        }

        [Fact]
        public async Task ServerStartupNeedsAcceptanceOnceAndTheAcceptanceIsSaved()
        {
            var h = new Harness(accepted: false);
            var display = TestData.Obj("{\"command\":\"server.exe\"}");

            // Calls of an unaccepted server are denied without a card.
            await Outcome("permission_denied", h.Turn().AuthorizeAsync(h.Request, CancellationToken.None));
            Assert.Throws<PermissionException>(() => h.Turn().CheckServer("files", "fingerprint"));

            // The startup card offers only Accept and Reject, and shows the server description.
            var accepting = h.Turn().AcceptServerAsync("files", "fingerprint", display, CancellationToken.None);
            var card = h.Card();
            Assert.Equal("server", card.Kind);
            Assert.Equal("server.exe", Json.Str(card.Arguments, "command"));
            Assert.False(h.Manager.Reply("chat1", card.Id, "chat"));
            Assert.True(h.Manager.Reply("chat1", card.Id, "once"));
            await accepting;
            Assert.Equal(new[] { "fingerprint" }, h.SavedAcceptance.Single());

            // Accepted configurations start without asking again and their calls are authorized normally.
            await h.Turn("turn2").AcceptServerAsync("files", "fingerprint", display, CancellationToken.None);
            Assert.Empty(h.Manager.Cards);
            h.Turn("turn2").CheckServer("files", "fingerprint");
        }

        [Fact]
        public async Task ServerStartupCanBeRejectedInvalidatedOrSkippedByPolicy()
        {
            var display = new JsonObject();

            // Reject leaves the configuration unaccepted.
            var h = new Harness(accepted: false);
            var rejected = h.Turn().AcceptServerAsync("files", "fingerprint", display, CancellationToken.None);
            h.Manager.Reply("chat1", h.Card().Id, "reject");
            await Outcome("permission_rejected", rejected);
            Assert.Empty(h.SavedAcceptance);

            // A configuration change while the card waits cancels the startup.
            var changed = h.Turn().AcceptServerAsync("files", "fingerprint", display, CancellationToken.None);
            h.Manager.Invalidate();
            await Outcome("permission_cancelled", changed);

            // A changed fingerprint is not a current source.
            await Outcome("permission_cancelled", h.Turn().AcceptServerAsync("files", "other", display, CancellationToken.None));

            // A policy that denies every tool of the server skips startup without a card.
            var denied = new Harness("{\"*\":\"ask\",\"files/*\":\"deny\"}", accepted: false);
            await Outcome("permission_denied", denied.Turn().AcceptServerAsync("files", "fingerprint", display, CancellationToken.None));
            Assert.Empty(denied.Manager.Cards);

            // Configurations entered in settings are accepted without a card.
            var settings = new Harness(accepted: false);
            settings.Manager.AcceptServers(new[] { "fingerprint" });
            await settings.Turn().AcceptServerAsync("files", "fingerprint", display, CancellationToken.None);
            Assert.Empty(settings.Manager.Cards);
        }
    }
}
