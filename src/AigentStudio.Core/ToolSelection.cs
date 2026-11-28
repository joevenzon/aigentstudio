using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AigentStudio.Core
{
    /// <summary>Checks the per-turn tool selection that the UI sends.</summary>
    public static class ToolSelection
    {
        private static readonly Regex Name = new Regex("^[A-Za-z0-9_-]{1,128}$", RegexOptions.CultureInvariant);

        /// <summary>
        /// Returns a copy of a turn's allowlist with duplicates removed, or null (all tools) when the value is absent.
        /// Throws <see cref="ArgumentException"/> unless the value is an array of at most 10,000 tool names.
        /// </summary>
        public static List<string>? Validate(JsonNode? value)
        {
            if (value == null) return null;
            if (value is not JsonArray array || array.Count > 10000) throw new ArgumentException("Tool selection must be an array of tool names.");

            var names = new List<string>();
            foreach (var item in array)
            {
                if (!Json.IsString(item, out var name) || !Name.IsMatch(name)) throw new ArgumentException("Tool selection must be an array of tool names.");
                if (!names.Contains(name)) names.Add(name);
            }

            return names;
        }
    }

    /// <summary>
    /// Restricts a turn's tools to its selection. The model is offered only the selected tools, and calls to other
    /// tools are refused before approval or execution. The selection can change while the turn runs: tools switched
    /// off are hidden from later model requests, and their pending approvals and running calls are cancelled, while
    /// other calls and the turn continue. Thread-safe.
    /// </summary>
    public sealed class SelectedToolRegistry : IToolRegistry
    {
        private readonly IToolRegistry inner;
        private readonly object gate = new object();
        private readonly Dictionary<CancellationTokenSource, string> calls = new Dictionary<CancellationTokenSource, string>();
        private HashSet<string>? enabled;

        /// <summary>Wraps <paramref name="inner"/>; a null <paramref name="selection"/> enables every tool.</summary>
        public SelectedToolRegistry(IToolRegistry inner, IEnumerable<string>? selection = null)
        {
            this.inner = inner;
            SetSelection(selection);
        }

        /// <summary>The selected tools that the inner registry offers.</summary>
        public IReadOnlyList<ToolDefinition> Definitions
        {
            get
            {
                lock (gate) return inner.Definitions.Where(tool => enabled == null || enabled.Contains(tool.Name)).ToList();
            }
        }

        /// <summary>Every available tool, selected or not, so the picker can switch tools back on.</summary>
        public IReadOnlyList<ToolOption> Catalog => inner.Catalog;

        /// <summary>Applies a new selection (null for all tools) and cancels the calls of tools it excludes.</summary>
        public void SetSelection(IEnumerable<string>? selection)
        {
            lock (gate)
            {
                enabled = selection == null ? null : new HashSet<string>(selection);
                foreach (var call in calls.Where(call => enabled != null && !enabled.Contains(call.Value)).ToList()) call.Key.Cancel();
            }
        }

        /// <summary>
        /// Runs a selected tool. Throws <see cref="PermissionException"/> with <c>permission_denied</c> for a tool that
        /// is unavailable or switched off, and with <c>permission_cancelled</c> when the tool is switched off during the call.
        /// </summary>
        public async Task<ToolResult> CallAsync(string name, JsonObject args, CancellationToken cancellation, CallObserver? observer = null)
        {
            cancellation.ThrowIfCancellationRequested();
            if (!Definitions.Any(tool => tool.Name == name)) throw new PermissionException("permission_denied", $"Tool is unavailable or switched off for this turn: {name}");

            // Track the call so switching its tool off can cancel it.
            using var switchedOff = new CancellationTokenSource();
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellation, switchedOff.Token);
            lock (gate) calls[switchedOff] = name;
            try
            {
                return await inner.CallAsync(name, args, linked.Token, observer);
            }
            catch (Exception) when (switchedOff.IsCancellationRequested && !cancellation.IsCancellationRequested)
            {
                throw new PermissionException("permission_cancelled", "Tool switched off for this turn.");
            }
            finally
            {
                lock (gate) calls.Remove(switchedOff);
            }
        }

        /// <summary>Closes the inner registry when it holds resources.</summary>
        public Task CloseAsync() => inner is CompositeToolRegistry composite ? composite.CloseAsync() : Task.CompletedTask;
    }
}
