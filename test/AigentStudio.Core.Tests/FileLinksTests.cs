using System;
using System.IO;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class FileLinksTests : IDisposable
    {
        private readonly string directory = TestData.TempDirectory();

        public void Dispose() => Directory.Delete(directory, true);

        [Fact]
        public void ReferencesParseLinesRangesColumnsAndWindowsPaths()
        {
            static (string, int?, int?, int?) Parts(string raw)
            {
                var reference = FileLinks.Parse(raw)!;
                return (reference.Path, reference.Line, reference.EndLine, reference.Column);
            }

            Assert.Equal(("src/agent.ts", 30, null, 5), Parts("src/agent.ts:30:5"));
            Assert.Equal(("src/agent.ts", 30, 40, null), Parts("src/agent.ts:30-40"));
            Assert.Equal((@"C:\work\agent.ts", 30, null, null), Parts(@"C:\work\agent.ts:30"));
            Assert.Equal(("Dockerfile", null, null, null), Parts("Dockerfile"));
            Assert.Equal(("/work/@scope/a.ts", null, null, null), Parts("/work/@scope/a.ts"));
        }

        [Fact]
        public void SchemesSharesFoldersAndBadLocationsAreNotReferences()
        {
            foreach (var raw in new[]
            {
                "https://example.com/src/a.ts:30", "mailto:a@b.ts", "command:run", "file:///private", "//server/share/a.ts", @"\\server\share\a.ts",
                "C:relative.ts", "src/a.ts:0", "src/a.ts:2:0", "src/a.ts:5-4", "src/a.ts:9007199254740992", "src/a.ts\n", "src/", "src/..", "", " a.ts",
            })
            {
                Assert.Null(FileLinks.Parse(raw));
            }
        }

        [Fact]
        public void ResolveChecksOnlyTheExactPath()
        {
            var workspace = Path.Combine(directory, "project");
            Directory.CreateDirectory(Path.Combine(workspace, "src"));
            var file = Path.Combine(workspace, "src", "a.cs");
            File.WriteAllText(file, "");

            // Relative and absolute paths to an existing file resolve.
            Assert.Equal(file, FileLinks.Resolve(workspace, "src/a.cs"));
            Assert.Equal(file, FileLinks.Resolve(null, file));

            // Missing files are not searched for; a location suffix or a relative path without a workspace is refused.
            Assert.Contains("File not found", Assert.Throws<InvalidOperationException>(() => FileLinks.Resolve(workspace, "a.cs")).Message);
            Assert.Throws<InvalidOperationException>(() => FileLinks.Resolve(workspace, "src/a.cs:3"));
            Assert.Throws<InvalidOperationException>(() => FileLinks.Resolve(workspace, "src"));
            Assert.Contains("Open a solution", Assert.Throws<InvalidOperationException>(() => FileLinks.Resolve(null, "src/a.cs")).Message);
        }

        [Fact]
        public void SelectionsFormatAsRelativeQuotedOrAbsoluteReferences()
        {
            var workspace = Path.Combine(directory, "project");
            string Format(string relative, int? start = null, int? end = null) =>
                FileLinks.Format(new EditorSelection { Path = Path.Combine(workspace, relative), StartLine = start, EndLine = end }, workspace);

            Assert.Equal("@src/a.cs", Format(@"src\a.cs"));
            Assert.Equal("@src/a.cs:7", Format(@"src\a.cs", 7, 7));
            Assert.Equal("@src/a.cs:7-9", Format(@"src\a.cs", 7, 9));
            Assert.Equal("@\"my folder/a (1).cs\":2", Format(@"my folder\a (1).cs", 2, 2));

            // Files outside the workspace keep their full path.
            var outside = Path.Combine(directory, "other.cs");
            Assert.Equal($"@{outside}", FileLinks.Format(new EditorSelection { Path = outside }, workspace));
        }
    }
}
