using System;
using System.Linq;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// Converts verbose MCP exceptions into concise, user-facing failure reasons.
    /// Full exception details remain in the caller's log.
    /// </summary>
    public static class McpConnectionFailureFormatter
    {
        private const int MaxReasonLength = 180;

        public static string Format(Exception exception, string? command)
        {
            var L = LocalizationService.Instance;
            if (exception is OperationCanceledException)
                return L["mcp.permissions.failureTimeout"];

            string firstLine = FirstMeaningfulLine(exception.Message);
            if (LooksLikeCommandNotFound(firstLine))
            {
                string commandText = string.IsNullOrWhiteSpace(command)
                    ? firstLine
                    : command.Trim();
                return string.Format(L["mcp.permissions.failureCommandNotFound"], commandText);
            }

            if (string.IsNullOrWhiteSpace(firstLine))
                return L["mcp.permissions.failureUnknown"];

            return firstLine.Length <= MaxReasonLength
                ? firstLine
                : firstLine.Substring(0, MaxReasonLength).TrimEnd() + "...";
        }

        private static bool LooksLikeCommandNotFound(string message)
        {
            return message.Contains("找不到命令", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("not found", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("no such file", StringComparison.OrdinalIgnoreCase) ||
                   message.Contains("not recognized", StringComparison.OrdinalIgnoreCase);
        }

        private static string FirstMeaningfulLine(string? message)
        {
            if (string.IsNullOrWhiteSpace(message))
                return string.Empty;

            return message
                .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0) ?? string.Empty;
        }
    }
}
