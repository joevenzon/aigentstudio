using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class InstructionsTests
    {
        [Fact]
        public void WorkspaceGuidanceIsOptionalRootOnlyAndCaseInsensitive()
        {
            var directory = TestData.TempDirectory();
            try
            {
                Assert.Null(Instructions.Read(null));
                Assert.Null(Instructions.Read(directory));

                // Nested guidance does not count.
                Directory.CreateDirectory(Path.Combine(directory, "nested"));
                File.WriteAllText(Path.Combine(directory, "nested", "AGENTS.md"), "Nested rules");
                Assert.Null(Instructions.Read(directory));

                // Any casing is found; the text is kept exactly, including a byte order mark; blank files are ignored.
                foreach (var name in new[] { "agents.md", "AGENTS.md", "Agents.md" })
                {
                    var path = Path.Combine(directory, name);
                    File.WriteAllBytes(path, Encoding.UTF8.GetBytes("﻿# Project rules\n\nUse SVN.\n"));
                    var read = Instructions.Read(directory)!;
                    Assert.Equal((path, "﻿# Project rules\n\nUse SVN.\n"), (read.Path, read.Text));

                    File.WriteAllText(path, " \n\t");
                    Assert.Null(Instructions.Read(directory));
                    File.Delete(path);
                }

                // A matching directory or a missing root is reported to the caller.
                Directory.CreateDirectory(Path.Combine(directory, "agents.md"));
                Assert.ThrowsAny<Exception>(() => Instructions.Read(directory));
                Assert.ThrowsAny<Exception>(() => Instructions.Read(Path.Combine(directory, "missing")));
            }
            finally { Directory.Delete(directory, true); }
        }

        [Fact]
        public void TheInstructionSnapshotIsSentBeforeAllUserPromptsWithTheSystemPrompt()
        {
            var session = Sessions.Create();
            session.WorkspaceInstructions = new WorkspaceInstructions { Path = "/project/agents.md", Text = "Use SVN." };
            var first = Turn.Create("First prompt");
            first.Context.Add(TestData.OutputMessage("First answer"));
            session.Turns.Add(first);
            session.Turns.Add(Turn.Create("Follow-up"));

            var settings = TestData.Request();
            settings.SystemPrompt = "System rules";
            var messages = Api.ChatRequestBody(settings, Conversation.Context(session), new ToolDefinition[0])["messages"]!.AsArray().Cast<JsonObject>().ToList();
            Assert.Equal(("system", "System rules"), (Json.Str(messages[0], "role"), Json.Str(messages[0], "content")));
            Assert.Equal(5, messages.Count);
            Assert.Equal("user", Json.Str(messages[1], "role"));
            Assert.Equal("Workspace instructions (/project/agents.md):\n\nUse SVN.", messages[1]["content"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("First prompt", messages[2]["content"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("assistant", Json.Str(messages[3], "role"));
            Assert.Equal("Follow-up", messages[4]["content"]![0]!["text"]!.GetValue<string>());
        }
    }
}
