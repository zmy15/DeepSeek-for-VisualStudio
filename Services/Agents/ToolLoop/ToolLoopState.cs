using System;
using System.Collections.Generic;
using System.Text;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop
{
    /// <summary>
    /// 工具循环终止原因。每个取值对应一个独立终止策略，便于遥测与单测断言。
    /// </summary>
    public enum ToolLoopTerminationReason
    {
        /// <summary>未终止，继续下一轮。</summary>
        None = 0,
        /// <summary>执行护栏拦截（深度/权限越界）。</summary>
        ExecutionGuard = 1,
        /// <summary>网络或限流重试耗尽。</summary>
        RetryExhausted = 2,
        /// <summary>流式异常（SSE 中断/解析失败）。</summary>
        StreamFault = 3,
        /// <summary>重复的工具调用序列。</summary>
        RepeatedToolCall = 4,
        /// <summary>连续无进展轮次超限。</summary>
        NoProgress = 5,
        /// <summary>工具参数在两值间振荡。</summary>
        ToolArgumentOscillation = 6,
        /// <summary>工具结果摘要重复。</summary>
        ResultRepeat = 7,
        /// <summary>连续错误轮次超限。</summary>
        ConsecutiveError = 8,
        /// <summary>无工具调用，自然结束。</summary>
        NaturalCompletion = 9,
        /// <summary>轮数达到上限。</summary>
        RoundLimit = 10,
        /// <summary>资源预算耗尽（墙钟 / 总 token / 工具调用数 / 执行深度）。</summary>
        ResourceBudget = 11,
        /// <summary>推理死循环，注入重试提示。</summary>
        ReasoningLoopRetry = 12,
        /// <summary>用户取消。</summary>
        Cancelled = 13
    }

    /// <summary>循环终止决策。</summary>
    public sealed class ToolLoopDecision
    {
        /// <summary>是否应终止循环。</summary>
        public bool ShouldTerminate { get; }

        /// <summary>终止原因。</summary>
        public ToolLoopTerminationReason Reason { get; }

        /// <summary>需要追加给用户的提示文案；null 表示无额外文案。</summary>
        public string? UserFacingNotice { get; }

        /// <summary>需要在下一轮前插入的消息（如推理死循环重试提示）；null 表示不插入。</summary>
        public ChatApiMessage? InjectedMessage { get; }

        private ToolLoopDecision(bool shouldTerminate, ToolLoopTerminationReason reason,
                                 string? userFacingNotice, ChatApiMessage? injectedMessage)
        {
            ShouldTerminate = shouldTerminate;
            Reason = reason;
            UserFacingNotice = userFacingNotice;
            InjectedMessage = injectedMessage;
        }

        /// <summary>继续执行下一轮。</summary>
        public static ToolLoopDecision Continue { get; } =
            new ToolLoopDecision(false, ToolLoopTerminationReason.None, null, null);

        /// <summary>构造终止决策。</summary>
        /// <param name="reason">终止原因，不能为 None。</param>
        /// <param name="userFacingNotice">给用户的提示文案，可为 null。</param>
        /// <param name="injectedMessage">需插入的消息，可为 null。</param>
        /// <returns>终止决策实例。</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="reason"/> 为 None。</exception>
        public static ToolLoopDecision Terminate(ToolLoopTerminationReason reason,
                                                string? userFacingNotice = null,
                                                ChatApiMessage? injectedMessage = null)
        {
            if (reason == ToolLoopTerminationReason.None)
                throw new ArgumentOutOfRangeException(nameof(reason), "终止原因不能为 None");

            return new ToolLoopDecision(true, reason, userFacingNotice, injectedMessage);
        }
    }

    /// <summary>待执行的工具调用（已通过白名单与去重）。</summary>
    public sealed class PendingToolCall
    {
        /// <summary>工具调用 id。</summary>
        public string Id { get; }

        /// <summary>工具名。</summary>
        public string Name { get; }

        /// <summary>参数 JSON。</summary>
        public string Arguments { get; }

        /// <summary>构造待执行调用。</summary>
        /// <param name="id">调用 id。</param>
        /// <param name="name">工具名。</param>
        /// <param name="arguments">参数 JSON。</param>
        public PendingToolCall(string id, string name, string arguments)
        {
            Id = id ?? string.Empty;
            Name = name ?? string.Empty;
            Arguments = arguments ?? string.Empty;
        }
    }

    /// <summary>单个工具的执行摘要。</summary>
    public sealed class ToolExecutionSummary
    {
        /// <summary>工具调用 id。</summary>
        public string ToolCallId { get; }

        /// <summary>工具名。</summary>
        public string ToolName { get; }

        /// <summary>是否成功（未抛异常且未被拒绝）。</summary>
        public bool Success { get; }

        /// <summary>结果是否被裁剪。</summary>
        public bool Truncated { get; }

        /// <summary>耗时毫秒。</summary>
        public long ElapsedMs { get; }

        /// <summary>
        /// 结果正文指纹（长度 + 前若干字符），用于判定「同名同参调用是否返回相同结果」。
        /// null 或空表示调用方未提供正文摘要，此时重复调用策略会保守地不终止。
        /// </summary>
        public string? ResultDigest { get; }

        /// <summary>构造执行摘要。</summary>
        /// <param name="toolCallId">调用 id。</param>
        /// <param name="toolName">工具名。</param>
        /// <param name="success">是否成功。</param>
        /// <param name="truncated">是否被裁剪。</param>
        /// <param name="elapsedMs">耗时毫秒。</param>
        /// <param name="resultDigest">结果正文指纹，可为 null。</param>
        public ToolExecutionSummary(string toolCallId, string toolName, bool success, bool truncated,
                                    long elapsedMs, string? resultDigest = null)
        {
            ToolCallId = toolCallId ?? string.Empty;
            ToolName = toolName ?? string.Empty;
            Success = success;
            Truncated = truncated;
            ElapsedMs = elapsedMs;
            ResultDigest = resultDigest;
        }
    }

    /// <summary>单轮执行结果。不含终止判定，纯事实载体。</summary>
    public sealed class ToolLoopRoundResult
    {
        /// <summary>本轮 assistant 消息（含 content / reasoning_content / tool_calls）；流式失败时为 null。</summary>
        public ChatApiMessage? AssistantMessage { get; }

        /// <summary>本轮收集到的工具调用（已去重）。</summary>
        public IReadOnlyList<PendingToolCall> ToolCalls { get; }

        /// <summary>本轮工具执行摘要。</summary>
        public IReadOnlyList<ToolExecutionSummary> ToolResults { get; }

        /// <summary>本轮是否发生错误（HTTP 失败 / 流式异常 / 工具异常）。</summary>
        public bool IsErrorRound { get; }

        /// <summary>本轮 prompt token 数。</summary>
        public int PromptTokens { get; }

        /// <summary>本轮 completion token 数。</summary>
        public int CompletionTokens { get; }

        /// <summary>构造单轮结果。</summary>
        /// <param name="assistantMessage">assistant 消息，可为 null。</param>
        /// <param name="toolCalls">工具调用集合，可为 null（视为空）。</param>
        /// <param name="toolResults">工具执行摘要，可为 null（视为空）。</param>
        /// <param name="isErrorRound">是否错误轮。</param>
        /// <param name="promptTokens">prompt token 数。</param>
        /// <param name="completionTokens">completion token 数。</param>
        public ToolLoopRoundResult(ChatApiMessage? assistantMessage,
                                   IReadOnlyList<PendingToolCall>? toolCalls,
                                   IReadOnlyList<ToolExecutionSummary>? toolResults,
                                   bool isErrorRound,
                                   int promptTokens,
                                   int completionTokens)
        {
            AssistantMessage = assistantMessage;
            ToolCalls = toolCalls ?? Array.Empty<PendingToolCall>();
            ToolResults = toolResults ?? Array.Empty<ToolExecutionSummary>();
            IsErrorRound = isErrorRound;
            PromptTokens = promptTokens;
            CompletionTokens = completionTokens;
        }
    }

    /// <summary>
    /// 工具循环的唯一可变状态。生命周期严格等于一次调用，禁止存为字段或 static。
    /// <para>
    /// 原 <c>CallAiWithToolLoopAsync</c> 内约 35 个局部变量与闭包应收敛到本类型；
    /// 迁移状态：类型已就绪，主循环接管待后续步骤完成（届时逐轮用 RecordRound 推进）。
    /// </para>
    /// </summary>
    public sealed class ToolLoopState
    {
        /// <summary>当前轮次，从 1 开始。</summary>
        public int Round { get; private set; }

        /// <summary>循环起始 UTC 时间，用于墙钟预算判定。</summary>
        public DateTime StartedAtUtc { get; }

        /// <summary>累计消耗 token（含思维链与多模态）。</summary>
        public long AccumulatedTokens { get; private set; }

        /// <summary>累计工具调用数。</summary>
        public int ToolCallCount { get; private set; }

        /// <summary>当前执行深度（runSubagent 嵌套层数）。</summary>
        public int ExecutionDepth { get; }

        /// <summary>连续无进展轮次数。</summary>
        public int NoProgressRounds { get; private set; }

        /// <summary>工具调用序列指纹历史（工具名 + 参数指纹），用于重复调用检测。</summary>
        public IList<string> ToolCallSequence { get; }

        /// <summary>工具参数指纹历史，用于振荡检测。</summary>
        public IList<string> ArgumentFingerprints { get; }

        /// <summary>工具结果摘要历史，用于结果重复检测。</summary>
        public IList<string> ResultDigests { get; }

        /// <summary>错误轮次标记序列，用于连续错误检测。</summary>
        public IList<bool> ErrorRoundFlags { get; }

        /// <summary>有效轮数上限（原 ResolveEffectiveToolRoundLimit 的计算结果）。</summary>
        public int EffectiveRoundLimit { get; }

        /// <summary>最大墙钟秒数。</summary>
        public int MaxWallTimeSeconds { get; }

        /// <summary>最大总 token。</summary>
        public long MaxTotalTokens { get; }

        /// <summary>最大工具调用数。</summary>
        public int MaxToolCalls { get; }

        /// <summary>最大执行深度。</summary>
        public int MaxExecutionDepth { get; }

        /// <summary>最大连续无进展轮数。</summary>
        public int MaxNoProgressRounds { get; }

        /// <summary>
        /// 同一工具调用（同签名）允许重复的最大次数。
        /// 与主循环既有的 maxRepeatedSameCall 对齐，确保策略作为第二道兜底时不会更早触发。
        /// </summary>
        public int MaxRepeatedSameCall { get; }

        /// <summary>
        /// 连续错误轮次上限。
        /// 与主循环既有的 maxConsecutiveErrors 对齐，保证终止时机与原实现一致。
        /// </summary>
        public int MaxConsecutiveErrors { get; }

        /// <summary>
        /// 连续相同工具结果的上限（达到即判定结果重复）。
        /// <para>
        /// 此阈值必须与主循环既有的 maxRepeatedSameCall 对齐：原逻辑要求
        /// 「重复次数达标**且**结果相同」才终止，固定常量（旧值 2）会抢在
        /// 白名单恢复等专用机制之前触发。
        /// </para>
        /// </summary>
        public int MaxResultRepeatRounds { get; }

        /// <summary>vision 批次 token 累计（多模态预算）。</summary>
        public int VisionBatchTokens { get; private set; }

        /// <summary>轮次偏移（缓存命中计算）。</summary>
        public int CacheRoundOffset { get; private set; }

        /// <summary>工具消息插入位置，对应 AgentContext.ToolHistoryInsertIndex。</summary>
        public int ToolInsertPosition { get; set; }

        /// <summary>累积正文。</summary>
        public StringBuilder Content { get; }

        /// <summary>累积思维链。禁止写入 API 历史，仅用于 AgentResult.ReasoningContent。</summary>
        public StringBuilder Reasoning { get; }

        /// <summary>
        /// 累积工具调用（按 index）。
        /// 访问性为 internal：<see cref="ToolCallAccumulator"/> 本身是 internal，
        /// public 属性会触发 CS0053 可访问性不一致。
        /// </summary>
        internal IDictionary<int, ToolCallAccumulator> ToolCallAccumulators { get; }

        /// <summary>最近错误信息。</summary>
        public IList<string> RecentErrors { get; }

        /// <summary>
        /// 被白名单拦截过的工具名（用于终止时的去重提示）。
        /// 类型为 <see cref="List{T}"/> 而非接口：调用方需要 <c>AddRange</c>。
        /// </summary>
        public List<string> RejectedToolNames { get; }

        /// <summary>是否已追加「首轮工具调用后禁止继续调用」的提醒；每轮循环内只追加一次。</summary>
        public bool NoToolsReminderAppended { get; set; }

        /// <summary>是否在「直接探索次数超阈值」时已发过一次提示，避免反复刷屏。</summary>
        public bool AskDirectExplorationNoticeSent { get; set; }

        /// <summary>上一轮验证是否留下未解决的测试失败，供下一轮分类判定使用。</summary>
        public bool HasUnresolvedTestFailure { get; set; }

        /// <summary>最近一次终止原因；None 表示仍在进行。</summary>
        public ToolLoopTerminationReason LastTerminationReason { get; private set; }

        /// <summary>构造初始状态。</summary>
        /// <param name="effectiveRoundLimit">有效轮数上限，必须大于 0。</param>
        /// <param name="maxWallTimeSeconds">最大墙钟秒数。</param>
        /// <param name="maxTotalTokens">最大总 token。</param>
        /// <param name="maxToolCalls">最大工具调用数。</param>
        /// <param name="maxExecutionDepth">最大执行深度。</param>
        /// <param name="maxNoProgressRounds">最大连续无进展轮数。</param>
        /// <param name="executionDepth">当前执行深度。</param>
        /// <param name="toolInsertPosition">工具消息插入位置。</param>
        public ToolLoopState(int effectiveRoundLimit,
                             int maxWallTimeSeconds,
                             long maxTotalTokens,
                             int maxToolCalls,
                             int maxExecutionDepth,
                             int maxNoProgressRounds,
                             int executionDepth,
                             int toolInsertPosition,
                             int maxRepeatedSameCall = 5,
                             int maxConsecutiveErrors = 5,
                             int maxResultRepeatRounds = 5)
        {
            EffectiveRoundLimit = effectiveRoundLimit;
            MaxWallTimeSeconds = maxWallTimeSeconds;
            MaxTotalTokens = maxTotalTokens;
            MaxToolCalls = maxToolCalls;
            MaxExecutionDepth = maxExecutionDepth;
            MaxNoProgressRounds = maxNoProgressRounds;
            ExecutionDepth = executionDepth;
            ToolInsertPosition = toolInsertPosition;
            MaxRepeatedSameCall = maxRepeatedSameCall > 0 ? maxRepeatedSameCall : 5;
            MaxConsecutiveErrors = maxConsecutiveErrors > 0 ? maxConsecutiveErrors : 5;
            MaxResultRepeatRounds = maxResultRepeatRounds > 0 ? maxResultRepeatRounds : 5;

            StartedAtUtc = DateTime.UtcNow;
            ToolCallSequence = new List<string>();
            ArgumentFingerprints = new List<string>();
            ResultDigests = new List<string>();
            ErrorRoundFlags = new List<bool>();
            RecentErrors = new List<string>();
            RejectedToolNames = new List<string>();
            Content = new StringBuilder();
            Reasoning = new StringBuilder();
            ToolCallAccumulators = new Dictionary<int, ToolCallAccumulator>();
        }

        /// <summary>已运行时长（秒）。</summary>
        public double ElapsedSeconds => (DateTime.UtcNow - StartedAtUtc).TotalSeconds;

        /// <summary>
        /// 记录一轮结果并推进状态。
        /// </summary>
        /// <param name="round">本轮结果，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="round"/> 为 null。</exception>
        public void RecordRound(ToolLoopRoundResult round)
        {
            if (round == null)
                throw new ArgumentNullException(nameof(round));

            Round++;
            AccumulatedTokens += round.PromptTokens + round.CompletionTokens;
            ToolCallCount += round.ToolCalls.Count;
            ErrorRoundFlags.Add(round.IsErrorRound);

            bool madeProgress = round.ToolCalls.Count > 0 && !round.IsErrorRound;
            NoProgressRounds = madeProgress ? 0 : NoProgressRounds + 1;

            // 工具调用序列与参数指纹：两者共用同一「工具名|参数」指纹，
            // 前者供重复调用检测，后者供参数振荡检测（A,B,A,B 模式）。
            foreach (var call in round.ToolCalls)
            {
                string fingerprint = call.Name + "|" + call.Arguments;
                ToolCallSequence.Add(fingerprint);
                ArgumentFingerprints.Add(fingerprint);
            }

            // 结果摘要：由「调用 id + 是否成功 + 是否被裁剪 + 正文指纹」构成。
            // 正文指纹不可省：只比元数据时，同名同参的两次调用会因 toolCallId 不同而恒判为「结果不同」，
            // 重复调用策略就永远不会触发。
            foreach (var result in round.ToolResults)
            {
                ResultDigests.Add(result.ToolCallId + "|" + result.Success + "|" + result.Truncated
                                  + "|" + (result.ResultDigest ?? string.Empty));
            }

            if (round.IsErrorRound)
                RecentErrors.Add($"round {Round} 执行失败");
        }

        /// <summary>标记终止原因。</summary>
        /// <param name="reason">终止原因。</param>
        public void MarkTerminated(ToolLoopTerminationReason reason)
        {
            LastTerminationReason = reason;
        }

        /// <summary>累加 vision 批次 token。</summary>
        /// <param name="tokens">本次 token 增量。</param>
        public void AddVisionTokens(int tokens) => VisionBatchTokens += tokens;

        /// <summary>推进缓存轮次偏移。</summary>
        /// <param name="delta">偏移增量。</param>
        public void AdvanceCacheRoundOffset(int delta) => CacheRoundOffset += delta;
    }
}
