using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace BenchmarkRunner
{
    internal sealed class TurnFoldTurnResult
    {
        public int PendingTurns { get; set; }
        public int FoldedTurns { get; set; }
        public int FailedTurns { get; set; }
        public List<int> FoldedTurnIndexes { get; } = new();
    }

    /// <summary>
    /// Reproduces the production end-of-turn tool-loop fold in headless mode
    /// so folded and unfolded context paths can be compared in one benchmark.
    /// </summary>
    internal sealed class TurnFoldRunner : IDisposable
    {
        private const int MaxEntryChars = 500;
        private const int MaxArgsChars = 200;

        private readonly BenchmarkObservingProvider _apiService;
        private readonly AgentFlowObserver _observer;
        private readonly AskAgent _foldAgent;

        public TurnFoldRunner(
            BenchmarkObservingProvider apiService,
            AgentFlowObserver observer,
            BuiltInToolService builtInTools,
            McpManagerService? mcpManager,
            string solutionPath)
        {
            _apiService = apiService;
            _observer = observer;
            _foldAgent = new AskAgent(apiService)
            {
                BuiltInTools = builtInTools,
                McpManager = mcpManager,
                Context = new AgentContext
                {
                    SolutionPath = solutionPath,
                    CancellationToken = CancellationToken.None,
                },
            };
        }

        public async Task<TurnFoldTurnResult> FoldPendingTurnsAsync(
            int currentTurnIndex,
            ConversationContextManager manager)
        {
            var result = new TurnFoldTurnResult();
            List<int> pendingTurns = manager.GetTurnIndexesPendingFold();
            result.PendingTurns = pendingTurns.Count;
            if (pendingTurns.Count == 0)
                return result;

            List<ChatApiMessage> sharedPrefix =
                manager.BuildSubTaskSharedPrefix();
            if (sharedPrefix.Count == 0)
                return result;

            var jobs = new List<(int TurnIndex, List<ChatApiMessage> Messages)>();
            foreach (int pendingTurn in pendingTurns)
            {
                string transcript = BuildTurnToolLoopTranscript(
                    manager,
                    pendingTurn);
                if (string.IsNullOrWhiteSpace(transcript))
                    continue;

                string foldUserPrompt =
                    AiPrompts.TurnToolLoopSummaryUserPrompt
                    + "\n\n本次只整理第 " + pendingTurn
                    + " 轮（该轮可能被用户中途引导打断过），不要整理其它轮次。\n"
                    + "该轮工具交互记录如下：\n"
                    + transcript;
                jobs.Add((
                    pendingTurn,
                    manager.BuildSubTaskMessagesFromPrefix(
                        sharedPrefix,
                        foldUserPrompt,
                        AiPrompts.TurnToolLoopSummarySystemPrompt)));
            }

            if (jobs.Count == 0)
                return result;

            _observer.BeginInternalHop(currentTurnIndex, "TurnFold");
            var stopwatch = Stopwatch.StartNew();
            PrefixCacheManager? originalPrefixCache = _apiService.PrefixCache;
            _apiService.PrefixCache = new PrefixCacheManager();
            try
            {
                foreach ((int turnIndex, List<ChatApiMessage> messages) in jobs)
                {
                    try
                    {
                        using var timeout = new CancellationTokenSource(
                            TimeSpan.FromSeconds(15));
                        string? summary = await _foldAgent
                            .CallAiWithReadOnlyToolLoopAsync(
                                messages,
                                timeout.Token,
                                temperature: 0.3,
                                persistToHistory: false)
                            .ConfigureAwait(false);
                        if (string.IsNullOrWhiteSpace(summary))
                        {
                            result.FailedTurns++;
                            continue;
                        }

                        if (manager.FoldTurnToolLoop(
                            turnIndex,
                            summary.Trim()))
                        {
                            result.FoldedTurns++;
                            result.FoldedTurnIndexes.Add(turnIndex);
                            Logger.Info(
                                $"[TurnFold] 第 {turnIndex} 轮工具循环已折叠");
                        }
                        else
                        {
                            result.FailedTurns++;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        result.FailedTurns++;
                        Logger.Warn(
                            $"[TurnFold] 第 {turnIndex} 轮总结超时，保留未折叠记录");
                    }
                    catch (Exception ex)
                    {
                        result.FailedTurns++;
                        Logger.Warn(
                            $"[TurnFold] 第 {turnIndex} 轮折叠失败，"
                            + $"保留未折叠记录: {ex.Message}");
                    }
                }
            }
            finally
            {
                _apiService.PrefixCache = originalPrefixCache;
                stopwatch.Stop();
                _observer.EndHop(
                    new AgentResult
                    {
                        Success = result.FoldedTurns > 0,
                        ErrorMessage = result.FailedTurns > 0
                            ? $"{result.FailedTurns} fold job(s) failed."
                            : null,
                    },
                    stopwatch.ElapsedMilliseconds);
            }

            return result;
        }

        private static string BuildTurnToolLoopTranscript(
            ConversationContextManager manager,
            int turnIndex)
        {
            List<ContextEntryDto> turnEntries =
                manager.ExportSnapshot().Entries
                .Where(entry =>
                    entry != null
                    && entry.TurnIndex == turnIndex
                    && entry.Replay)
                .ToList();
            if (turnEntries.Count == 0)
                return string.Empty;

            int lastAssistantPos = -1;
            for (int index = turnEntries.Count - 1; index >= 0; index--)
            {
                if (string.Equals(
                    turnEntries[index].Role,
                    "assistant",
                    StringComparison.Ordinal))
                {
                    lastAssistantPos = index;
                    break;
                }
            }

            var builder = new StringBuilder();
            for (int index = 0; index < turnEntries.Count; index++)
            {
                ContextEntryDto entry = turnEntries[index];
                if (string.Equals(
                    entry.Role,
                    "assistant",
                    StringComparison.Ordinal))
                {
                    if (entry.ToolCalls is { Count: > 0 })
                    {
                        foreach (ToolCall? call in entry.ToolCalls)
                        {
                            string toolName =
                                call?.Function?.Name ?? string.Empty;
                            string args = TruncateForTranscript(
                                call?.Function?.Arguments,
                                MaxArgsChars);
                            builder.Append("- 调用工具 ")
                                .Append(toolName)
                                .Append("；参数: ")
                                .Append(args)
                                .Append('\n');
                        }
                    }
                    if (index != lastAssistantPos
                        && !string.IsNullOrWhiteSpace(entry.Content))
                    {
                        builder.Append("- 助手输出: ")
                            .Append(TruncateForTranscript(
                                entry.Content,
                                MaxEntryChars))
                            .Append('\n');
                    }
                }
                else if (string.Equals(
                    entry.Role,
                    "tool",
                    StringComparison.Ordinal))
                {
                    string toolName = string.IsNullOrWhiteSpace(entry.Name)
                        ? "tool"
                        : entry.Name!;
                    builder.Append("- 工具结果(")
                        .Append(toolName)
                        .Append("): ")
                        .Append(TruncateForTranscript(
                            entry.Content,
                            MaxEntryChars))
                        .Append('\n');
                }
            }

            return builder.ToString().Trim();
        }

        private static string TruncateForTranscript(
            string? text,
            int maxChars)
        {
            if (string.IsNullOrWhiteSpace(text))
                return string.Empty;
            string trimmed = text!.Trim();
            return trimmed.Length <= maxChars
                ? trimmed
                : trimmed.Substring(0, maxChars) + "…";
        }

        public void Dispose()
        {
            _foldAgent.Dispose();
        }
    }
}
