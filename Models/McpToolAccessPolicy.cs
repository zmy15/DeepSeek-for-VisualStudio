using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// Resolves per-server MCP tool access. A null agent or tool list means "allow all";
    /// an explicitly empty agent list means no agent may use the server/tool.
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
            => IsAgentAllowedForTool(config, agentName, toolName) && IsToolAllowed(config, toolName);

        public static bool IsAgentAllowedForTool(
            McpServerConfig? config,
            string agentName,
            string toolName)
        {
            IReadOnlyList<string> allowedAgents = GetAllowedAgentsForTool(config, toolName);
            return allowedAgents.Contains(agentName, StringComparer.OrdinalIgnoreCase);
        }

        public static IReadOnlyList<string> GetAllowedAgentsForTool(
            McpServerConfig? config,
            string toolName)
        {
            if (!IsToolAllowed(config, toolName))
                return Array.Empty<string>();

            IReadOnlyList<string> serverAgents = config?.AllowedAgents == null
                ? AgentNames
                : NormalizeAgentList(config.AllowedAgents);

            if (config?.ToolAgentPolicies == null ||
                !TryGetToolAgentPolicy(config.ToolAgentPolicies, toolName, out List<string> toolAgents))
            {
                return serverAgents;
            }

            var toolAgentSet = new HashSet<string>(
                NormalizeAgentList(toolAgents),
                StringComparer.OrdinalIgnoreCase);
            return serverAgents
                .Where(toolAgentSet.Contains)
                .ToList();
        }

        public static void SetToolAgentPolicy(
            McpServerConfig config,
            string toolName,
            IEnumerable<string> allowedAgents)
        {
            if (config == null || string.IsNullOrWhiteSpace(toolName))
                return;

            config.ToolAgentPolicies ??= new Dictionary<string, List<string>>(
                StringComparer.OrdinalIgnoreCase);

            var normalized = NormalizeAgentList(allowedAgents);
            if (normalized.Count == AgentNames.Count)
            {
                config.ToolAgentPolicies.Remove(toolName);
                if (config.ToolAgentPolicies.Count == 0)
                    config.ToolAgentPolicies = null;
                return;
            }

            config.ToolAgentPolicies[toolName] = normalized.ToList();
        }

        public static Dictionary<string, List<string>>? CloneToolAgentPolicies(
            Dictionary<string, List<string>>? policies)
        {
            if (policies == null)
                return null;

            var clone = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in policies)
            {
                clone[pair.Key] = new List<string>(pair.Value ?? new List<string>());
            }
            return clone;
        }

        private static bool TryGetToolAgentPolicy(
            Dictionary<string, List<string>> policies,
            string toolName,
            out List<string> allowedAgents)
        {
            if (policies.TryGetValue(toolName, out allowedAgents))
                return true;

            foreach (var pair in policies)
            {
                if (string.Equals(pair.Key, toolName, StringComparison.OrdinalIgnoreCase))
                {
                    allowedAgents = pair.Value;
                    return true;
                }
            }

            allowedAgents = null;
            return false;
        }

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
