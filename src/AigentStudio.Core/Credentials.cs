using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AigentStudio.Core
{
    /// <summary>
    /// Stores API keys and MCP secrets as one encrypted file of name/value pairs. The caller supplies the
    /// protect and unprotect functions (Windows DPAPI, current-user scope, in the extension). Values never leave
    /// this store except to the request that needs them. All members are thread-safe. Names follow the scheme
    /// <c>aigent.profile.&lt;credential&gt;.&lt;endpoint hash&gt;</c>, <c>aigent.reviewer.…</c>, and <c>aigent.mcp.&lt;name&gt;</c>.
    /// </summary>
    public sealed class CredentialStore
    {
        private readonly string path;
        private readonly Func<byte[], byte[]> protect;
        private readonly Func<byte[], byte[]> unprotect;
        private readonly object gate = new object();
        private Dictionary<string, string>? values;

        public CredentialStore(string path, Func<byte[], byte[]> protect, Func<byte[], byte[]> unprotect)
        {
            this.path = path;
            this.protect = protect;
            this.unprotect = unprotect;
        }

        /// <summary>Returns a stored value, or null when absent. Throws when the file exists but cannot be decrypted.</summary>
        public string? Get(string name)
        {
            lock (gate) return Load().TryGetValue(name, out var value) ? value : null;
        }

        /// <summary>Returns true when a value is stored under the name.</summary>
        public bool Has(string name) => Get(name) != null;

        /// <summary>Returns the stored names that start with <paramref name="prefix"/>, sorted. Throws like <see cref="Get"/>.</summary>
        public List<string> Names(string prefix)
        {
            lock (gate) return Load().Keys.Where(name => name.StartsWith(prefix, StringComparison.Ordinal)).OrderBy(name => name, StringComparer.Ordinal).ToList();
        }

        /// <summary>Stores a value, or removes it when <paramref name="value"/> is null or blank, then rewrites the file.</summary>
        public void Set(string name, string? value)
        {
            lock (gate)
            {
                var current = new Dictionary<string, string>(Load(), StringComparer.Ordinal);
                if (string.IsNullOrWhiteSpace(value)) current.Remove(name);
                else current[name] = value!.Trim();

                // Encrypt the whole map and replace the file in one step.
                var json = new JsonObject();
                foreach (var pair in current) json[pair.Key] = pair.Value;
                AtomicFile.WriteAllBytes(path, protect(Encoding.UTF8.GetBytes(json.ToJsonString())));
                values = current;
            }
        }

        private Dictionary<string, string> Load()
        {
            if (values != null) return values;
            if (!File.Exists(path)) return values = new Dictionary<string, string>(StringComparer.Ordinal);

            // Decrypt and parse; unexpected entries are ignored rather than trusted.
            var text = Encoding.UTF8.GetString(unprotect(File.ReadAllBytes(path)));
            var loaded = new Dictionary<string, string>(StringComparer.Ordinal);
            if (Json.Parse(text) is JsonObject obj)
            {
                foreach (var pair in obj) if (Json.IsString(pair.Value, out var value)) loaded[pair.Key] = value;
            }

            return values = loaded;
        }
    }
}
