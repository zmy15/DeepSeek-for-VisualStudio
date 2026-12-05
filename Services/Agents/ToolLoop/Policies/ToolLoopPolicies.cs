using System;
using System.Threading;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop.Policies
{
    /// <summary>
    /// 执行护栏：执行深度越界时立即拦截，防止递归/委派链失控。
    /// 保护来源：原 CallAiWithToolLoopAsync 的 executionGuard（执行护栏）。
    /// </summary>
    public sealed class ExecutionGuardPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "ExecutionGuard";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ExecutionGuard;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (state.MaxExecutionDepth > 0 && state.ExecutionDepth > state.MaxExecutionDepth)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ExecutionGuard,
                    $"执行深度 {state.ExecutionDepth} 超过上限 {state.MaxExecutionDepth}");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 资源预算：墙钟、累计 token、工具调用数任一超限即终止。
    /// 保护来源：原 MaxWallTimeSeconds / MaxTotalTokens / MaxToolCalls / MaxExecutionDepth 四类上限。
    /// </summary>
    public sealed class ResourceBudgetPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "ResourceBudget";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ResourceBudget;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (state.MaxWallTimeSeconds > 0 && state.ElapsedSeconds > state.MaxWallTimeSeconds)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ResourceBudget,
                    $"已运行 {state.ElapsedSeconds:F0}s，超过上限 {state.MaxWallTimeSeconds}s");
            }

            if (state.MaxTotalTokens > 0 && state.AccumulatedTokens > state.MaxTotalTokens)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ResourceBudget,
                    $"累计 token {state.AccumulatedTokens} 超过上限 {state.MaxTotalTokens}");
            }

            if (state.MaxToolCalls > 0 && state.ToolCallCount > state.MaxToolCalls)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ResourceBudget,
                    $"工具调用 {state.ToolCallCount} 次超过上限 {state.MaxToolCalls}");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 轮数上限：防止无限循环。
    /// 保护来源：原 MaxToolCallRounds（默认 200）与 ResolveEffectiveToolRoundLimit。
    /// </summary>
    public sealed class RoundLimitPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "RoundLimit";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.RoundLimit;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (state.EffectiveRoundLimit > 0 && state.Round >= state.EffectiveRoundLimit)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.RoundLimit,
                    $"已达到工具调用轮数上限 {state.EffectiveRoundLimit}");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 重试耗尽：连续错误轮达到阈值时终止，避免把失败当作成功返回。
    /// 保护来源：原 :477 / :504 的重试耗尽分支。
    /// </summary>
    public sealed class RetryExhaustedPolicy : IToolLoopTerminationPolicy
    {
        /// <summary>连续错误轮次阈值。</summary>
        private const int MaxConsecutiveFailures = 3;

        /// <inheritdoc />
        public string Name => "RetryExhausted";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.RetryExhausted;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (round == null || !round.IsErrorRound)
                return ToolLoopDecision.Continue;

            if (state.RecentErrors.Count >= MaxConsecutiveFailures)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.RetryExhausted,
                    $"连续 {state.RecentErrors.Count} 轮请求失败，已停止重试");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 流式异常：本轮既无 assistant 消息也无工具调用且被标记为错误，说明流已中断，不得继续累积脏数据。
    /// 保护来源：原 :630 的流式异常分支。
    /// </summary>
    public sealed class StreamFaultPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "StreamFault";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.StreamFault;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (round != null
                && round.IsErrorRound
                && round.AssistantMessage == null
                && round.ToolCalls.Count == 0)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.StreamFault,
                    "流式响应中断，已停止本轮执行");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 重复工具调用序列：完全相同（工具名 + 参数）的调用连续出现时终止。
    /// 保护来源：原 :1015 / :1028 的「重复调用同参」循环检测。
    /// </summary>
    public sealed class RepeatedToolCallPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "RepeatedToolCall";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.RepeatedToolCall;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            // 阈值必须与主循环既有的 maxRepeatedSameCall 对齐，
            // 否则作为兜底策略时会比原实现更早终止（改变行为）。
            int threshold = state.MaxRepeatedSameCall > 0 ? state.MaxRepeatedSameCall : 5;

            var sequence = state.ToolCallSequence;
            if (sequence.Count < threshold)
                return ToolLoopDecision.Continue;

            string last = sequence[sequence.Count - 1];
            int repeats = 0;
            for (int i = sequence.Count - 1; i >= 0 && sequence[i] == last; i--)
                repeats++;

            if (repeats < threshold)
                return ToolLoopDecision.Continue;

            // ── 同结果维度 ──
            // 原主循环的判定是「重复次数达标 **且** 每次结果相同」才算死循环；
            // 结果不同时它视为用户在修复问题，会重置计数继续执行。
            // 因此这里必须同样比对结果指纹，否则会在结果变化时提前终止（行为变更）。
            // ToolCallSequence 与 ResultDigests 均按轮内顺序扁平追加，可按下标对齐。
            var digests = state.ResultDigests;
            int end = sequence.Count;
            if (digests.Count < end)
                return ToolLoopDecision.Continue;   // 元数据不全，保守不终止

            string lastDigest = digests[end - 1];
            for (int i = end - repeats; i < end; i++)
            {
                if (!string.Equals(digests[i], lastDigest, StringComparison.Ordinal))
                    return ToolLoopDecision.Continue;   // 结果不同 → 用户在修复，继续
            }

            return ToolLoopDecision.Terminate(
                ToolLoopTerminationReason.RepeatedToolCall,
                $"检测到工具调用重复 {repeats} 次且返回相同结果（{last}），已停止");
        }
    }

    /// <summary>
    /// 无进展：连续多轮既没有产出有效工具调用也没有正文，判定为原地打转。
    /// 保护来源：原 :1042 / :1080 的无进展检测。
    /// </summary>
    public sealed class NoProgressPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "NoProgress";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.NoProgress;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (state.MaxNoProgressRounds > 0 && state.NoProgressRounds >= state.MaxNoProgressRounds)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.NoProgress,
                    $"连续 {state.NoProgressRounds} 轮没有进展，已停止");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 工具参数振荡：参数在两种取值间来回切换（读→改→读的无效循环）。
    /// 保护来源：原 :1061 的参数振荡检测。
    /// </summary>
    public sealed class ToolArgumentOscillationPolicy : IToolLoopTerminationPolicy
    {
        /// <summary>检测窗口长度（A,B,A,B 需 4 项）。</summary>
        private const int WindowSize = 4;

        /// <inheritdoc />
        public string Name => "ToolArgumentOscillation";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ToolArgumentOscillation;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            var fingerprints = state.ArgumentFingerprints;
            if (fingerprints.Count < WindowSize)
                return ToolLoopDecision.Continue;

            int n = fingerprints.Count;
            bool oscillating = fingerprints[n - 1] == fingerprints[n - 3]
                && fingerprints[n - 2] == fingerprints[n - 4]
                && fingerprints[n - 1] != fingerprints[n - 2];

            if (oscillating)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ToolArgumentOscillation,
                    "检测到工具参数在两组取值间振荡，已停止");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 工具结果重复：同一工具连续返回相同摘要，说明调用无新增信息。
    /// 保护来源：原 :1084 / :1111 / :1123 的结果重复检测。
    /// </summary>
    public sealed class ResultRepeatPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "ResultRepeat";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ResultRepeat;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            // 阈值取自状态对象，与主循环既有的 maxRepeatedSameCall 同源。
            // 用固定常量（旧值 2，即连续 3 条）会抢在白名单恢复等专用机制之前终止。
            int threshold = state.MaxResultRepeatRounds > 0 ? state.MaxResultRepeatRounds : 5;

            var digests = state.ResultDigests;
            if (digests.Count < threshold)
                return ToolLoopDecision.Continue;

            string last = digests[digests.Count - 1];
            int repeats = 0;
            for (int i = digests.Count - 1; i >= 0 && digests[i] == last; i--)
                repeats++;

            if (repeats >= threshold)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ResultRepeat,
                    $"连续 {repeats} 轮工具结果完全相同，已停止");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 连续错误轮次：连续失败达到阈值即终止，防止 400 死循环。
    /// 保护来源：原 :1151-1175 的「连续错误轮次 ≥ maxConsecutiveErrors」。
    /// </summary>
    public sealed class ConsecutiveErrorPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "ConsecutiveError";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ConsecutiveError;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            // 与主循环既有的 maxConsecutiveErrors 对齐，保证终止时机与原实现一致。
            int threshold = state.MaxConsecutiveErrors > 0 ? state.MaxConsecutiveErrors : 5;

            var flags = state.ErrorRoundFlags;
            if (flags.Count < threshold)
                return ToolLoopDecision.Continue;

            int consecutive = 0;
            for (int i = flags.Count - 1; i >= 0 && flags[i]; i--)
                consecutive++;

            if (consecutive >= threshold)
            {
                return ToolLoopDecision.Terminate(
                    ToolLoopTerminationReason.ConsecutiveError,
                    $"连续 {consecutive} 轮出错，已停止");
            }

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 自然结束：本轮无工具调用且有正文输出，说明模型已给出最终答复。
    /// 保护来源：原 :1181-1182 的「无工具调用 → 正常结束」。
    /// </summary>
    public sealed class NaturalCompletionPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "NaturalCompletion";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.NaturalCompletion;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (round == null)
                return ToolLoopDecision.Continue;

            bool hasContent = !string.IsNullOrWhiteSpace(round.AssistantMessage?.Content);
            if (!round.IsErrorRound && round.ToolCalls.Count == 0 && hasContent)
                return ToolLoopDecision.Terminate(ToolLoopTerminationReason.NaturalCompletion);

            return ToolLoopDecision.Continue;
        }
    }

    /// <summary>
    /// 推理死循环重试：本轮无工具调用且没有正文输出（思维链空转），注入重试提示后终止本轮循环。
    /// 保护来源：原 BaseAgent.cs 的 BuildReasoningLoopRetryPrompt。
    /// </summary>
    public sealed class ReasoningLoopRetryPolicy : IToolLoopTerminationPolicy
    {
        /// <inheritdoc />
        public string Name => "ReasoningLoopRetry";

        /// <inheritdoc />
        public ToolLoopTerminationReason Reason => ToolLoopTerminationReason.ReasoningLoopRetry;

        /// <inheritdoc />
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round, CancellationToken cancellationToken)
        {
            if (round == null || round.IsErrorRound || round.ToolCalls.Count > 0)
                return ToolLoopDecision.Continue;

            if (!string.IsNullOrWhiteSpace(round.AssistantMessage?.Content))
                return ToolLoopDecision.Continue;

            return ToolLoopDecision.Terminate(
                ToolLoopTerminationReason.ReasoningLoopRetry,
                "模型仅输出思维链而未给出正文，已请求重试");
        }
    }
}
