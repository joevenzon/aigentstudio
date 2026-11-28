using System;
using System.Linq;
using System.Text.Json.Nodes;
using Xunit;

namespace AigentStudio.Core.Tests
{
    public class ImagesTests
    {
        private static JsonArray List(params string[] dataUrls) =>
            new JsonArray(dataUrls.Select(url => (JsonNode?)new JsonObject { ["name"] = "pixel.png", ["dataUrl"] = url }).ToArray());

        private static string Message(JsonNode? raw) => Assert.Throws<InvalidOperationException>(() => Images.Validate(raw)).Message;

        [Fact]
        public void ValidImagesKeepTheirNamesAndGetIds()
        {
            Assert.Empty(Images.Validate(null));
            var image = Images.Validate(List(TestData.Png)).Single();
            Assert.Equal(("pixel.png", TestData.Png), (image.Name, image.DataUrl));
            Assert.NotEmpty(image.Id);
        }

        [Fact]
        public void TypesSignaturesCountsAndSizesAreChecked()
        {
            var pixel = TestData.Png.Split(',')[1];
            Assert.Contains("PNG, JPEG", Message(List("data:image/svg+xml;base64," + pixel)));
            Assert.Contains("PNG, JPEG", Message(List("https://example.test/a.png")));
            Assert.Contains("does not match", Message(List("data:image/gif;base64," + pixel)));
            Assert.Contains("up to 10", Message(List(Enumerable.Repeat(TestData.Png, 11).ToArray())));
            Assert.Contains("Invalid image", Message(new JsonArray(new JsonObject { ["name"] = "x" })));

            // One image over 20 MB is refused before its signature is checked.
            var large = "data:image/png;base64," + Convert.ToBase64String(new byte[Images.MaxBytes + 1]);
            Assert.Contains("20 MB", Message(List(large)));
        }
    }
}
