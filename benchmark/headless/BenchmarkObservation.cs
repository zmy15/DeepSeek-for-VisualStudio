using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace BenchmarkRunner
{
    /// <summary>
    /// Collects benchmark-only Agent flow, hop, and per-request usage details.
    /// The extension's Agent implementation stays unchanged.
    /// </summary>
    internal sealed class AgentFlowObserver
    {
        private readonly object _lock = new();
        private readonly List<AgentHopObservation> _hops = new();
        private readonly List<PausedHandoffObservation> _pausedHandoffs = new();
        private AgentHopObservation? _activeHop;

        public AgentHopObservation BeginHop(
            int turnIndex,
            AgentType agent,
            string trigger,
            AgentType? fromAgent = null,
            AgentHandoff? handoff = null)
        {
            lock (_lock)
            {
                var hop = new AgentHopObservation
                {
                    HopIndex = _hops.Count + 1,
                    TurnIndex = turnIndex,
                    Agent = agent.ToString(),
                    Trigger = trigger,
                    FromAgent = fromAgent?.ToString(),
                    IncomingHandoff = handoff == null
                        ? null
                        : HandoffObservation.From(handoff),
                    SummaryOnly = handoff?.IsSummaryOnly == true,
                    ChainBack = handoff?.IsChainBackContinuation == true,
                };
                _hops.Add(hop);
                _activeHop = hop;
                return hop;
            }
        }

        public AgentHopObservation BeginInternalHop(
            int turnIndex,
            string label)
        {
            lock (_lock)
            {
                var hop = new AgentHopObservation
                {
                    HopIndex = _hops.Count + 1,
                    TurnIndex = turnIndex,
                    Agent = label,
                    Trigger = "internal",
                    SummaryOnly = true,
                    IsInternal = true,
                };
                _hops.Add(hop);
                _activeHop = hop;
                return hop;
            }
        }

        public void EndHop(AgentResult result, long durationMs)
        {
            lock (_lock)
            {
                if (_activeHop == null)
                    return;

                _activeHop.DurationMs = Math.Max(0, durationMs);
                _activeHop.Success = result.Success;
                _activeHop.ErrorMessage = Truncate(result.ErrorMessage, 400);
                _activeHop.ContentChars = result.Content?.Length ?? 0;
                _activeHop.ChangedFiles = result.FileChanges
                    .Select(change => new ChangedFileObservation
                    {
                        FilePath = change.FilePath,
                        LinesAdded = change.LinesAdded,
                        LinesRemoved = change.LinesRemoved,
                        Description = change.BriefDescription,
                    })
                    .ToList();
                _activeHop.Plan = PlanObservation.From(result.Plan);
                _activeHop.OutgoingHandoff = result.Handoff == null
                    ? null
                    : HandoffObservation.From(result.Handoff);
                _activeHop = null;
            }
        }

        public void RecordPausedHandoff(
            int turnIndex,
            AgentType sourceAgent,
            AgentHandoff handoff)
        {
            lock (_lock)
            {
                _pausedHandoffs.Add(new PausedHandoffObservation
                {
                    TurnIndex = turnIndex,
                    SourceAgent = sourceAgent.ToString(),
                    TargetAgent = handoff.TargetAgent.ToString(),
                    Label = handoff.Label,
                    AutoSend = handoff.AutoSend,
                    ShowContinueOn = handoff.ShowContinueOn,
                    SummaryOnly = handoff.IsSummaryOnly,
                });
            }
        }

        public void RecordRequest(
            long promptTokens,
            long completionTokens,
            long cacheHitTokens,
            long cacheMissTokens,
            long durationMs,
            int messageCount,
            int requestChars,
            bool completed,
            string model)
        {
            lock (_lock)
            {
                var request = new ApiRequestObservation
                {
                    RequestIndex = _hops.Sum(hop => hop.Requests.Count) + 1,
                    HopIndex = _activeHop?.HopIndex,
                    TurnIndex = _activeHop?.TurnIndex,
                    Agent = _activeHop?.Agent,
                    Model = model,
                    PromptTokens = promptTokens,
                    CompletionTokens = completionTokens,
                    CacheHitTokens = cacheHitTokens,
                    CacheMissTokens = cacheMissTokens,
                    DurationMs = Math.Max(0, durationMs),
                    MessageCount = messageCount,
                    RequestChars = requestChars,
                    Completed = completed,
                };
                _activeHop?.Requests.Add(request);
            }
        }

        public IReadOnlyList<AgentHopObservation> GetHopsForTurn(int turnIndex)
        {
            lock (_lock)
            {
                return _hops
                    .Where(hop => hop.TurnIndex == turnIndex)
                    .ToList();
            }
        }

        public IReadOnlyList<PausedHandoffObservation> GetPausedHandoffsForTurn(
            int turnIndex)
        {
            lock (_lock)
            {
                return _pausedHandoffs
                    .Where(item => item.TurnIndex == turnIndex)
                    .ToList();
            }
        }

        public Dictionary<string, object?> BuildSessionSummary(
            int subagentCallCount,
            IReadOnlyList<Dictionary<string, object?>> verificationEffects)
        {
            lock (_lock)
            {
                List<AgentHopObservation> hops = _hops.ToList();
                List<AgentHopObservation> visibleHops = hops
                    .Where(hop => !hop.IsInternal)
                    .ToList();
                List<AgentHopObservation> canonicalHops = visibleHops
                    .Where(hop => !hop.SummaryOnly)
                    .ToList();

                return new Dictionary<string, object?>
                {
                    ["schema"] = "deepseek-vs.agent-flow-trace/1",
                    ["full_agent_path"] = visibleHops
                        .Select(hop => hop.Agent)
                        .ToArray(),
                    ["canonical_agent_path"] = canonicalHops
                        .Select(hop => hop.Agent)
                        .ToArray(),
                    ["full_edges"] = BuildEdges(visibleHops),
                    ["canonical_edges"] = BuildEdges(canonicalHops),
                    ["hop_count"] = visibleHops.Count,
                    ["api_request_count"] = hops.Sum(hop => hop.Requests.Count),
                    ["subagent_call_count"] = subagentCallCount,
                    ["paused_handoffs"] = _pausedHandoffs.ToList(),
                    ["by_agent"] = BuildAgentUsage(hops),
                    ["verification_effects"] = verificationEffects,
                    ["usage"] = SumUsage(hops.SelectMany(hop =>
                        hop.Requests.Select(request => new UsageObservation
                        {
                            PromptTokens = request.PromptTokens,
                            CompletionTokens = request.CompletionTokens,
                            CacheHitTokens = request.CacheHitTokens,
                            CacheMissTokens = request.CacheMissTokens,
                        }))),
                };
            }
        }

        public static string[] BuildEdges(IReadOnlyList<AgentHopObservation> hops)
        {
            var edges = new List<string>();
            for (int index = 1; index < hops.Count; index++)
            {
                edges.Add($"{hops[index - 1].Agent}->{hops[index].Agent}");
            }
            return edges.ToArray();
        }

        private static Dictionary<string, object?> BuildAgentUsage(
            IReadOnlyList<AgentHopObservation> hops)
        {
            var result = new Dictionary<string, object?>(
                StringComparer.OrdinalIgnoreCase);
            foreach (IGrouping<string, AgentHopObservation> group in hops
                .GroupBy(hop => hop.Agent, StringComparer.OrdinalIgnoreCase))
            {
                var usage = SumUsage(group.SelectMany(hop =>
                    hop.Requests.Select(request => new UsageObservation
                    {
                        PromptTokens = request.PromptTokens,
                        CompletionTokens = request.CompletionTokens,
                        CacheHitTokens = request.CacheHitTokens,
                        CacheMissTokens = request.CacheMissTokens,
                    })));
                usage["hop_count"] = group.Count();
                usage["duration_ms"] = group.Sum(hop => hop.DurationMs);
                result[group.Key] = usage;
            }
            return result;
        }

        public static Dictionary<string, object?> SumUsage(
            IEnumerable<UsageObservation> requests)
        {
            long prompt = 0;
            long completion = 0;
            long hit = 0;
            long miss = 0;
            foreach (UsageObservation request in requests)
            {
                prompt += request.PromptTokens;
                completion += request.CompletionTokens;
                hit += request.CacheHitTokens;
                miss += request.CacheMissTokens;
            }

            long cacheable = hit + miss;
            return new Dictionary<string, object?>
            {
                ["prompt_tokens"] = prompt,
                ["completion_tokens"] = completion,
                ["cache_hit_tokens"] = hit,
                ["cache_miss_tokens"] = miss,
                ["cache_hit_rate"] = cacheable > 0
                    ? Math.Round((double)hit / cacheable, 4)
                    : null,
            };
        }

        private static string? Truncate(string? value, int max)
        {
            if (value == null || value.Length <= max)
                return value;
            return value.Substring(0, max);
        }
    }

    internal sealed class AgentHopObservation
    {
        [JsonPropertyName("hop_index")]
        public int HopIndex { get; set; }

        [JsonPropertyName("turn_index")]
        public int TurnIndex { get; set; }

        [JsonPropertyName("agent")]
        public string Agent { get; set; } = string.Empty;

        [JsonPropertyName("trigger")]
        public string Trigger { get; set; } = string.Empty;

        [JsonPropertyName("from_agent")]
        public string? FromAgent { get; set; }

        [JsonPropertyName("summary_only")]
        public bool SummaryOnly { get; set; }

        [JsonIgnore]
        public bool IsInternal { get; set; }

        [JsonPropertyName("chain_back")]
        public bool ChainBack { get; set; }

        [JsonPropertyName("incoming_handoff")]
        public HandoffObservation? IncomingHandoff { get; set; }

        [JsonPropertyName("duration_ms")]
        public long DurationMs { get; set; }

        [JsonPropertyName("success")]
        public bool Success { get; set; }

        [JsonPropertyName("error_message")]
        public string? ErrorMessage { get; set; }

        [JsonPropertyName("content_chars")]
        public int ContentChars { get; set; }

        [JsonPropertyName("request_count")]
        public int RequestCount => Requests.Count;

        [JsonPropertyName("requests")]
        public List<ApiRequestObservation> Requests { get; } = new();

        [JsonPropertyName("usage")]
        public Dictionary<string, object?> Usage => AgentFlowObserver.SumUsage(
            Requests.Select(request => new UsageObservation
            {
                PromptTokens = request.PromptTokens,
                CompletionTokens = request.CompletionTokens,
                CacheHitTokens = request.CacheHitTokens,
                CacheMissTokens = request.CacheMissTokens,
            }));

        [JsonPropertyName("changed_files")]
        public List<ChangedFileObservation> ChangedFiles { get; set; } = new();

        [JsonPropertyName("plan")]
        public PlanObservation? Plan { get; set; }

        [JsonPropertyName("outgoing_handoff")]
        public HandoffObservation? OutgoingHandoff { get; set; }
    }

    internal sealed class ApiRequestObservation
    {
        [JsonPropertyName("request_index")]
        public int RequestIndex { get; set; }

        [JsonPropertyName("hop_index")]
        public int? HopIndex { get; set; }

        [JsonPropertyName("turn_index")]
        public int? TurnIndex { get; set; }

        [JsonPropertyName("agent")]
        public string? Agent { get; set; }

        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("prompt_tokens")]
        public long PromptTokens { get; set; }

        [JsonPropertyName("completion_tokens")]
        public long CompletionTokens { get; set; }

        [JsonPropertyName("cache_hit_tokens")]
        public long CacheHitTokens { get; set; }

        [JsonPropertyName("cache_miss_tokens")]
        public long CacheMissTokens { get; set; }

        [JsonPropertyName("cache_hit_rate")]
        public double? CacheHitRate => CacheHitTokens + CacheMissTokens > 0
            ? Math.Round(
                (double)CacheHitTokens / (CacheHitTokens + CacheMissTokens),
                4)
            : null;

        [JsonPropertyName("duration_ms")]
        public long DurationMs { get; set; }

        [JsonPropertyName("message_count")]
        public int MessageCount { get; set; }

        [JsonPropertyName("request_chars")]
        public int RequestChars { get; set; }

        [JsonPropertyName("completed")]
        public bool Completed { get; set; }
    }

    internal sealed class HandoffObservation
    {
        [JsonPropertyName("source_agent")]
        public string? SourceAgent { get; set; }

        [JsonPropertyName("target_agent")]
        public string TargetAgent { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("auto_send")]
        public bool AutoSend { get; set; }

        [JsonPropertyName("show_continue_on")]
        public bool ShowContinueOn { get; set; }

        [JsonPropertyName("summary_only")]
        public bool SummaryOnly { get; set; }

        [JsonPropertyName("chain_back")]
        public bool ChainBack { get; set; }

        [JsonPropertyName("edit_step_count")]
        public int EditStepCount { get; set; }

        public static HandoffObservation From(AgentHandoff handoff)
        {
            return new HandoffObservation
            {
                SourceAgent = handoff.SourceAgent?.ToString(),
                TargetAgent = handoff.TargetAgent.ToString(),
                Label = handoff.Label,
                AutoSend = handoff.AutoSend,
                ShowContinueOn = handoff.ShowContinueOn,
                SummaryOnly = handoff.IsSummaryOnly,
                ChainBack = handoff.ChainBack || handoff.IsChainBackContinuation,
                EditStepCount = handoff.EditSteps?.Count ?? 0,
            };
        }
    }

    internal sealed class PausedHandoffObservation
    {
        [JsonPropertyName("turn_index")]
        public int TurnIndex { get; set; }

        [JsonPropertyName("source_agent")]
        public string SourceAgent { get; set; } = string.Empty;

        [JsonPropertyName("target_agent")]
        public string TargetAgent { get; set; } = string.Empty;

        [JsonPropertyName("label")]
        public string Label { get; set; } = string.Empty;

        [JsonPropertyName("auto_send")]
        public bool AutoSend { get; set; }

        [JsonPropertyName("show_continue_on")]
        public bool ShowContinueOn { get; set; }

        [JsonPropertyName("summary_only")]
        public bool SummaryOnly { get; set; }
    }

    internal sealed class ChangedFileObservation
    {
        [JsonPropertyName("file_path")]
        public string FilePath { get; set; } = string.Empty;

        [JsonPropertyName("lines_added")]
        public int LinesAdded { get; set; }

        [JsonPropertyName("lines_removed")]
        public int LinesRemoved { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }
    }

    internal sealed class PlanObservation
    {
        [JsonPropertyName("plan_id")]
        public string? PlanId { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("source")]
        public string? Source { get; set; }

        [JsonPropertyName("step_count")]
        public int StepCount { get; set; }

        [JsonPropertyName("completed_steps")]
        public int CompletedSteps { get; set; }

        [JsonPropertyName("failed_steps")]
        public int FailedSteps { get; set; }

        [JsonPropertyName("skipped_steps")]
        public int SkippedSteps { get; set; }

        [JsonPropertyName("is_completed")]
        public bool IsCompleted { get; set; }

        [JsonPropertyName("is_cancelled")]
        public bool IsCancelled { get; set; }

        [JsonPropertyName("structure_revision")]
        public int StructureRevision { get; set; }

        [JsonPropertyName("plan_file_path")]
        public string? PlanFilePath { get; set; }

        public static PlanObservation? From(AgentTaskPlan? plan)
        {
            if (plan == null)
                return null;

            return new PlanObservation
            {
                PlanId = plan.PlanId,
                Title = plan.Title,
                Source = plan.Source.ToString(),
                StepCount = plan.Steps.Count,
                CompletedSteps = plan.Steps.Count(step =>
                    step.Status == AgentStepStatus.Completed),
                FailedSteps = plan.Steps.Count(step =>
                    step.Status == AgentStepStatus.Failed),
                SkippedSteps = plan.Steps.Count(step =>
                    step.Status == AgentStepStatus.Skipped),
                IsCompleted = plan.IsCompleted,
                IsCancelled = plan.IsCancelled,
                StructureRevision = plan.StructureRevision,
                PlanFilePath = plan.PlanFilePath,
            };
        }
    }

    internal sealed class UsageObservation
    {
        public long PromptTokens { get; set; }
        public long CompletionTokens { get; set; }
        public long CacheHitTokens { get; set; }
        public long CacheMissTokens { get; set; }
    }

    /// <summary>
    /// Serializes benchmark requests so each usage delta can be attributed to the
    /// active Agent hop without races from parallel runSubagent calls.
    /// </summary>
    internal sealed class BenchmarkObservingProvider : IChatCompletionProvider
    {
        private readonly IChatCompletionProvider _inner;
        private readonly AgentFlowObserver _observer;
        private readonly SemaphoreSlim _requestGate = new(1, 1);
        private int _observedToolCallCount;
        private int _observedSubagentCallCount;
        private bool _disposed;

        public BenchmarkObservingProvider(
            IChatCompletionProvider inner,
            AgentFlowObserver observer)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        }

        public string ProviderId => _inner.ProviderId;
        public ApiProtocol Protocol => _inner.Protocol;
        public DeepSeekUsage? LastUsage => _inner.LastUsage;
        public IReadOnlyList<ChatApiMessage>? LastSentMessages =>
            _inner.LastSentMessages;
        public long TotalCacheHitTokens => _inner.TotalCacheHitTokens;
        public long TotalCacheMissTokens => _inner.TotalCacheMissTokens;
        public long TotalPromptTokens => _inner.TotalPromptTokens;
        public long TotalCompletionTokens => _inner.TotalCompletionTokens;
        public double TotalCacheHitRate => _inner.TotalCacheHitRate;
        public string BaseUrl => _inner.BaseUrl;
        public string CurrentModel => _inner.CurrentModel;
        public bool CurrentIsVision => _inner.CurrentIsVision;
        public bool CurrentIsCustom => _inner.CurrentIsCustom;
        public int ObservedToolCallCount =>
            Volatile.Read(ref _observedToolCallCount);
        public int ObservedSubagentCallCount =>
            Volatile.Read(ref _observedSubagentCallCount);

        public PrefixCacheManager? PrefixCache
        {
            get => _inner.PrefixCache;
            set => _inner.PrefixCache = value;
        }

        public event Action? RequestCompleted
        {
            add => _inner.RequestCompleted += value;
            remove => _inner.RequestCompleted -= value;
        }

        public void ResetAccumulatedStats() => _inner.ResetAccumulatedStats();
        public void TakeCacheSnapshot() => _inner.TakeCacheSnapshot();
        public (long Hit, long Miss, long Prompt, long Completion) GetCacheDelta()
            => _inner.GetCacheDelta();

        public void RestoreAccumulatedStats(
            long hitTokens,
            long missTokens,
            long promptTokens,
            long completionTokens,
            double costYuan,
            double costUsd)
        {
            _inner.RestoreAccumulatedStats(
                hitTokens,
                missTokens,
                promptTokens,
                completionTokens,
                costYuan,
                costUsd);
        }

        public void UpdateModel(string model) => _inner.UpdateModel(model);
        public void UpdateApiKey(string apiKey) => _inner.UpdateApiKey(apiKey);
        public void UpdateBaseUrl(string? baseUrl) => _inner.UpdateBaseUrl(baseUrl);

        public void ConfigureThinking(
            bool enabled,
            string? reasoningEffort = "high")
        {
            _inner.ConfigureThinking(enabled, reasoningEffort);
        }

        public void UpdateEndpoint(DeepSeekEndpointConfig config)
            => _inner.UpdateEndpoint(config);

        public async IAsyncEnumerable<string> ChatStreamAsync(
            IEnumerable<ChatApiMessage> messages,
            List<ToolDefinition>? tools = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default,
            int? maxTokens = null,
            string? toolChoice = null,
            double? temperature = null,
            string? model = null,
            bool? thinkingEnabled = null,
            bool requestConversationTitle = false)
        {
            List<ChatApiMessage> sentMessages = messages.ToList();
            await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            long promptBefore = _inner.TotalPromptTokens;
            long completionBefore = _inner.TotalCompletionTokens;
            long hitBefore = _inner.TotalCacheHitTokens;
            long missBefore = _inner.TotalCacheMissTokens;
            var stopwatch = Stopwatch.StartNew();
            bool completed = false;
            var streamToolNames = new Dictionary<int, string>();
            try
            {
                await foreach (string chunk in _inner.ChatStreamAsync(
                    sentMessages,
                    tools,
                    cancellationToken,
                    maxTokens,
                    toolChoice,
                    temperature,
                    model,
                    thinkingEnabled,
                    requestConversationTitle).ConfigureAwait(false))
                {
                    ObserveToolCallChunk(chunk, streamToolNames);
                    yield return chunk;
                }
                completed = true;
            }
            finally
            {
                stopwatch.Stop();
                if (completed && streamToolNames.Count > 0)
                {
                    Interlocked.Add(
                        ref _observedToolCallCount,
                        streamToolNames.Count);
                    Interlocked.Add(
                        ref _observedSubagentCallCount,
                        streamToolNames.Values.Count(name =>
                            string.Equals(
                                name,
                                "runSubagent",
                                StringComparison.OrdinalIgnoreCase)));
                }
                _observer.RecordRequest(
                    Math.Max(0, _inner.TotalPromptTokens - promptBefore),
                    Math.Max(0, _inner.TotalCompletionTokens - completionBefore),
                    Math.Max(0, _inner.TotalCacheHitTokens - hitBefore),
                    Math.Max(0, _inner.TotalCacheMissTokens - missBefore),
                    stopwatch.ElapsedMilliseconds,
                    sentMessages.Count,
                    sentMessages.Sum(message =>
                        (message.Content?.Length ?? 0)
                        + (message.ReasoningContent?.Length ?? 0)),
                    completed,
                    model ?? _inner.CurrentModel);
                _requestGate.Release();
            }
        }

        private static void ObserveToolCallChunk(
            string chunk,
            Dictionary<int, string> streamToolNames)
        {
            const string prefix = "[TOOL_CALL]";
            if (string.IsNullOrEmpty(chunk)
                || !chunk.StartsWith(prefix, StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                List<ToolCallDelta>? deltas =
                    JsonSerializer.Deserialize<List<ToolCallDelta>>(
                        chunk.Substring(prefix.Length));
                if (deltas == null)
                    return;
                foreach (ToolCallDelta delta in deltas)
                {
                    string? name = delta.Function?.Name;
                    if (!string.IsNullOrWhiteSpace(name))
                        streamToolNames[delta.Index] = name!.Trim();
                }
            }
            catch (JsonException)
            {
                // Match BaseAgent's tolerant handling of partial tool-call chunks.
            }
        }

        public async Task<string> CompleteAsync(
            IEnumerable<ChatApiMessage> messages,
            CancellationToken cancellationToken = default)
        {
            List<ChatApiMessage> sentMessages = messages.ToList();
            await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            long promptBefore = _inner.TotalPromptTokens;
            long completionBefore = _inner.TotalCompletionTokens;
            long hitBefore = _inner.TotalCacheHitTokens;
            long missBefore = _inner.TotalCacheMissTokens;
            var stopwatch = Stopwatch.StartNew();
            bool completed = false;
            try
            {
                string result = await _inner.CompleteAsync(
                    sentMessages,
                    cancellationToken).ConfigureAwait(false);
                completed = true;
                return result;
            }
            finally
            {
                stopwatch.Stop();
                _observer.RecordRequest(
                    Math.Max(0, _inner.TotalPromptTokens - promptBefore),
                    Math.Max(0, _inner.TotalCompletionTokens - completionBefore),
                    Math.Max(0, _inner.TotalCacheHitTokens - hitBefore),
                    Math.Max(0, _inner.TotalCacheMissTokens - missBefore),
                    stopwatch.ElapsedMilliseconds,
                    sentMessages.Count,
                    sentMessages.Sum(message =>
                        (message.Content?.Length ?? 0)
                        + (message.ReasoningContent?.Length ?? 0)),
                    completed,
                    _inner.CurrentModel);
                _requestGate.Release();
            }
        }

        public Task<string?> ValidateApiKeyAsync()
            => _inner.ValidateApiKeyAsync();

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _requestGate.Dispose();
            _inner.Dispose();
        }
    }
}
