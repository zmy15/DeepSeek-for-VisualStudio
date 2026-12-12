using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// Resolves per-server MCP tool access. A null agent or tool list means "allow all";
    /// an explicitly empty agent list means no agent may use the server.
    /// Blocked tool patterns always take precedence over the allow list.
    /// </summary>
    public static class McpToolAccessPolicy
    {
        public static readonly IReadOnlyList<string> AgentNames = new[]
        {
            "Ask", "Plan", "Explore", "Edit", "Build"
        };

        public static bool IsAgentAllowed(McpServerConfig? config, string agentName)
        {
            if (config?.AllowedAgents == null)
                return true;

            return config.AllowedAgents.Any(agent =>
                string.Equals(agent?.Trim(), "*", StringComparison.Ordinal) ||
                string.Equals(agent?.Trim(), agentName, StringComparison.OrdinalIgnoreCase));
        }

        public static bool IsToolAllowed(McpServerConfig? config, string toolName)
        {
            if (string.IsNullOrWhiteSpace(toolName))
                return false;

            if (config == null)
                return true;

            if (config.BlockedTools?.Any(pattern => MatchesPattern(toolName, pattern)) == true)
                return false;

            if (config.AllowedTools == null || config.AllowedTools.Count == 0)
                return true;

            return config.AllowedTools.Any(pattern => MatchesPattern(toolName, pattern));
        }

        public static bool IsAllowed(McpServerConfig? config, string agentName, string toolName)
            => IsAgentAllowed(config, agentName) && IsToolAllowed(config, toolName);

        /// <summary>
        /// Supports exact names and simple glob patterns such as <c>get_*</c> or <c>search_?</c>.
        /// Matching is case-insensitive.
        /// </summary>
        public static bool MatchesPattern(string? toolName, string? pattern)
        {
            if (string.IsNullOrWhiteSpace(toolName) || string.IsNullOrWhiteSpace(pattern))
                return false;

            string normalizedPattern = pattern.Trim();
            if (normalizedPattern == "*")
                return true;

            if (normalizedPattern.IndexOf('*') < 0 && normalizedPattern.IndexOf('?') < 0)
            {
                return string.Equals(toolName.Trim(), normalizedPattern, StringComparison.OrdinalIgnoreCase);
            }

            string regexPattern = "^" + Regex.Escape(normalizedPattern)
                .Replace("\\*", ".*")
                .Replace("\\?", ".") + "$";
            return Regex.IsMatch(
                toolName.Trim(),
                regexPattern,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }

        public static IReadOnlyList<string> ParsePatternList(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return Array.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var patterns = new List<string>();
            foreach (string part in value.Split(
                new[] { '\r', '\n', ',', ';', '，', '；' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                string pattern = part.Trim();
                if (pattern.Length > 0 && seen.Add(pattern))
                    patterns.Add(pattern);
            }

            return patterns;
        }

        public static string FormatPatternList(IEnumerable<string>? patterns)
            => patterns == null
                ? string.Empty
                : string.Join(Environment.NewLine, patterns.Where(p => !string.IsNullOrWhiteSpace(p)));

        public static IReadOnlyList<string> NormalizeAgentList(IEnumerable<string>? agents)
        {
            if (agents == null)
                return Array.Empty<string>();

            var requested = new HashSet<string>(
                agents.Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()),
                StringComparer.OrdinalIgnoreCase);
            if (requested.Contains("*"))
                return AgentNames.ToList();

            return AgentNames.Where(requested.Contains).ToList();
        }
    }
}
