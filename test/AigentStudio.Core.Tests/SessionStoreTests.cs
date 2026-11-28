using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class SessionStoreTests
    {
        [Fact]
        public async Task QueuedAtomicSnapshotsPersistInterruptedTurnsRecoverAndDeleteWorks()
        {
            var directory = TestData.TempDirectory();
            try
            {
                var store = new SessionStore(directory);
                var session = Sessions.Create();
                session.WorkspaceInstructions = new WorkspaceInstructions { Path = "/project/agents.md", Text = "Use SVN." };
                var turn = Turn.Create("hello", new List<ImageInput> { new ImageInput { Id = "i", Name = "pixel", DataUrl = TestData.Png } });
                turn.EnabledTools = new List<string>();
                turn.AvailableTools = new List<ToolOption> { new ToolOption { Name = "bash", Label = "bash", Group = "Built-in tools", Description = "Run Bash" } };
                turn.AssistantCreatedAt = Turn.Iso(2000);
                turn.Parts = new List<Part>
                {
                    new Part { Id = "r", Kind = "reasoning", Text = "Plan", StartedAt = 1000 },
                    new Part { Id = "t", Kind = "tool", Name = "tool", Arguments = "{}", Status = "running", StartedAt = 2000 },
                    new Part { Id = "q", Kind = "tool", Name = "later", Arguments = "{}", Status = "queued" },
                    new Part { Id = "d", Kind = "tool", Name = "finished", Arguments = "{}", Status = "done", StartedAt = 1000, EndedAt = 4000 },
                };
                session.Turns.Add(turn);
                session.UpdatedAt = Turn.Iso(7000);

                // The first save keeps its snapshot even though the title changes before it is written.
                var first = store.SaveAsync(session);
                session.Title = "Renamed";
                var second = store.SaveAsync(session);
                await Task.WhenAll(first, second);

                // A new store instance sees the latest snapshot, with the running turn recovered.
                var restored = await new SessionStore(directory).LoadAsync(session.Id);
                Assert.Equal("Use SVN.", restored.WorkspaceInstructions!.Text);
                Assert.Equal("Renamed", restored.Title);
                var t = restored.Turns[0];
                Assert.Equal("stopped", t.Status);
                Assert.Equal(TestData.Png, t.Images[0].DataUrl);
                Assert.Equal(Turn.Iso(2000), t.AssistantCreatedAt);
                Assert.Empty(t.EnabledTools!);
                Assert.Equal("bash", t.AvailableTools!.Single().Name);
                Assert.Equal(7000, t.Parts[0].EndedAt);
                Assert.Equal(("cancelled", 7000L), (t.Parts[1].Status, t.Parts[1].EndedAt!.Value));
                Assert.Equal("cancelled", t.Parts[2].Status);
                Assert.Null(t.Parts[2].StartedAt);
                Assert.Equal(4000, t.Parts[3].EndedAt);
                Assert.Equal("error", t.Parts.Last().Kind);

                // Listing, deleting, and invalid IDs.
                Assert.Single(await store.ListAsync());
                await store.DeleteAsync(session.Id);
                Assert.Empty(await store.ListAsync());
                await Assert.ThrowsAsync<ArgumentException>(() => store.LoadAsync("../../private"));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public async Task CorruptFilesStayOnDiskAndAreSkipped()
        {
            var directory = TestData.TempDirectory();
            try
            {
                var store = new SessionStore(directory);
                var id = Guid.NewGuid().ToString();
                File.WriteAllText(Path.Combine(directory, id + ".json"), "{ damaged");
                await store.SaveAsync(Sessions.Create());

                Assert.Single(await store.ListAsync());
                Assert.True(File.Exists(Path.Combine(directory, id + ".json")));
                await Assert.ThrowsAnyAsync<Exception>(() => store.LoadAsync(id));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public async Task ChatWorkspacesAreRecordedInferredKeptByForksAndListed()
        {
            var directory = TestData.TempDirectory();
            try
            {
                // Older chats fall back to their file-change folder, then their agents.md folder.
                var project = Path.Combine(directory, "project");
                Assert.Null(Sessions.Workspace(new Session()));
                Assert.Equal(project, Sessions.Workspace(new Session { WorkspaceInstructions = new WorkspaceInstructions { Path = Path.Combine(project, "AGENTS.md"), Text = "Rules" } }));
                Assert.Equal(project, Sessions.Workspace(new Session { FileChangesWorkspace = project, WorkspaceInstructions = new WorkspaceInstructions { Path = "/elsewhere/agents.md" } }));
                Assert.Equal("/recorded", Sessions.Workspace(new Session { Workspace = "/recorded", FileChangesWorkspace = project }));
                Assert.True(Sessions.SameWorkspace(project, Path.Combine(project, ".")));
                Assert.True(Sessions.SameWorkspace(project, project.ToUpperInvariant() + "\\"));
                Assert.False(Sessions.SameWorkspace(project, Path.Combine(directory, "other")));

                // Forks inherit the source folder, and summaries expose it.
                var session = Sessions.Create();
                session.WorkspaceInstructions = new WorkspaceInstructions { Path = Path.Combine(project, "agents.md"), Text = "Rules" };
                session.Turns.Add(Turn.Create("first"));
                Assert.Equal(project, Sessions.Fork(session, session.Turns[0].Id).Session.Workspace);
                var store = new SessionStore(Path.Combine(directory, "sessions"));
                await store.SaveAsync(session);
                Assert.Equal(project, (await store.ListAsync())[0].Workspace);
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void ForkExcludesTheSelectedTurnAndDescendantsAndCopiesAreIndependent()
        {
            var source = Sessions.Create();
            source.WorkspaceInstructions = new WorkspaceInstructions { Path = "/project/agents.md", Text = "Use SVN." };
            foreach (var text in new[] { "first", "second", "third" })
            {
                var turn = Turn.Create(text, new List<ImageInput> { new ImageInput { Id = "i", Name = "image", DataUrl = TestData.Png } });
                turn.Status = "complete";
                turn.Context.Add(TestData.OutputMessage($"Answer {text}"));
                source.Turns.Add(turn);
            }

            var (session, draft) = Sessions.Fork(source, source.Turns[1].Id);
            Assert.Single(session.Turns);
            Assert.Equal("second", draft.Text);
            Assert.NotEqual(source.Id, session.Id);
            Assert.Equal(3, Conversation.Context(session).Count);
            Assert.Equal(source.Turns[1].Id, session.ForkedFrom!.TurnId);
            Assert.Contains("Use SVN.", Conversation.Context(session)[0]["content"]![0]!["text"]!.GetValue<string>());

            session.WorkspaceInstructions!.Text = "Edited rules";
            session.Turns[0].Text = "edited";
            draft.Images[0].Name = "edited";
            Assert.Equal("first", source.Turns[0].Text);
            Assert.Equal("image", source.Turns[1].Images[0].Name);
            Assert.Equal("Use SVN.", source.WorkspaceInstructions.Text);
        }
    }
}
