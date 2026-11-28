using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AigentStudio.Core
{
    /// <summary>Checks the images a user attaches to a message before they are saved or sent to a model.</summary>
    public static class Images
    {
        public const int MaxCount = 10;
        public const long MaxBytes = 20L * 1024 * 1024;
        public const long MaxTotalBytes = 50L * 1024 * 1024;

        private static readonly Regex DataUrl = new Regex(@"^data:(image/(?:png|jpeg|webp|gif));base64,([A-Za-z0-9+/]*={0,2})$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Converts the UI's image list (objects with <c>dataUrl</c>, and optional <c>id</c> and <c>name</c>) to
        /// attachments. Null means no images. Each image must be a base64 PNG, JPEG, WebP, or GIF data URL whose
        /// bytes match the declared format; at most 10 images, 20 MB each and 50 MB in total. Names are cut to 255
        /// characters, and a missing ID gets a new one. Throws <see cref="InvalidOperationException"/> with a message
        /// for the user when any image is invalid.
        /// </summary>
        public static List<ImageInput> Validate(JsonNode? raw)
        {
            if (raw == null) return new List<ImageInput>();
            if (raw is not JsonArray array || array.Count > MaxCount) throw new InvalidOperationException($"Attach up to {MaxCount} images per message.");

            var images = new List<ImageInput>();
            long total = 0;
            foreach (var item in array)
            {
                // Only base64 data URLs of the four supported types are accepted.
                var dataUrl = Json.Str(item as JsonObject, "dataUrl") ?? throw new InvalidOperationException("Invalid image attachment.");
                var match = DataUrl.Match(dataUrl);
                if (!match.Success || match.Groups[2].Length == 0) throw new InvalidOperationException("Images must be PNG, JPEG, WebP, or GIF data URLs.");

                // Decode to check the size limits and the file signature.
                byte[] bytes;
                try { bytes = Convert.FromBase64String(match.Groups[2].Value); }
                catch (FormatException) { throw new InvalidOperationException("Invalid image attachment."); }
                total += bytes.Length;
                if (bytes.Length > MaxBytes || total > MaxTotalBytes) throw new InvalidOperationException("Images exceed the limit (20 MB each, 50 MB total).");
                if (FileToolRegistry.ImageMime(bytes.Take(16).ToArray()) != match.Groups[1].Value) throw new InvalidOperationException("Image data does not match its declared format.");

                var name = Json.Str((JsonObject)item!, "name") ?? "Image";
                images.Add(new ImageInput
                {
                    Id = Json.Str((JsonObject)item!, "id") ?? Part.NewId(),
                    Name = name.Length > 255 ? name.Substring(0, 255) : name,
                    DataUrl = dataUrl,
                });
            }

            return images;
        }
    }
}
