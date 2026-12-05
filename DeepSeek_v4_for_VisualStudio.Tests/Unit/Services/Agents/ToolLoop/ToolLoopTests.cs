using System.Collections.Generic;
using System.Threading;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop;
using DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop.Policies;
using FluentAssertions;
using Xunit;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services.Agents.ToolLoop
{
    /// <summary>
    /// 工具循环状态与终止策略测试。
    /// 覆盖状态推进语义，以及 12 个终止策略的逐一触发条件（含「自然结束」与「推理死循环」的互斥关系）。
    /// </summary>
    public class ToolLoopTests
    {
        private static ToolLoopState NewState(
            int effectiveRoundLimit = 100,
            int maxWallTimeSeconds = 0,
            long maxTotalTokens = 0,
            int maxToolCalls = 0,
            int maxExecutionDepth = 0,
            int maxNoProgressRounds = 0,
            int executionDepth = 0,
            int maxRepeatedSameCall = 5,
            int maxConsecutiveErrors = 5,
            int maxResultRepeatRounds = 5)
            => new(effectiveRoundLimit, maxWallTimeSeconds, maxTotalTokens, maxToolCalls,
                   maxExecutionDepth, maxNoProgressRounds, executionDepth, toolInsertPosition: 3,
                   maxRepeatedSameCall: maxRepeatedSameCall, maxConsecutiveErrors: maxConsecutiveErrors,
                   maxResultRepeatRounds: maxResultRepeatRounds);

        private static PendingToolCall Call(string name, string args) => new("call_" + name, name, args);

        private static ToolLoopRoundResult Round(
            IReadOnlyList<PendingToolCall>? toolCalls = null,
            string? content = "answer",
            bool isError = false,
            IReadOnlyList<ToolExecutionSummary>? toolResults = null)
            => new(
                assistantMessage: isError ? null : new ChatApiMessage { Role = "assistant", Content = content },
                toolCalls: toolCalls,
                toolResults: toolResults,
                isErrorRound: isError,
                promptTokens: 10,
                completionTokens: 5);

        /// <summary>RecordRound 推进轮次、累计 token 与工具调用数。</summary>
        [Fact]
        public void RecordRound_AdvancesCounters()
        {
            var state = NewState();
            state.RecordRound(Round(new[] { Call("read_file", "{}") }));

            state.Round.Should().Be(1);
            state.AccumulatedTokens.Should().Be(15);
            state.ToolCallCount.Should().Be(1);
            state.ToolCallSequence.Should().HaveCount(1);
        }

        /// <summary>连续无工具调用的轮次累加无进展计数，出现工具调用后清零。</summary>
        [Fact]
        public void RecordRound_TracksNoProgress()
        {
            var state = NewState();
            state.RecordRound(Round());
            state.RecordRound(Round());
            state.NoProgressRounds.Should().Be(2);

            state.RecordRound(Round(new[] { Call("read_file", "{}") }));
            state.NoProgressRounds.Should().Be(0);
        }

        /// <summary>MarkTerminated 记录终止原因。</summary>
        [Fact]
        public void MarkTerminated_RecordsReason()
        {
            var state = NewState();
            state.MarkTerminated(ToolLoopTerminationReason.RoundLimit);

            state.LastTerminationReason.Should().Be(ToolLoopTerminationReason.RoundLimit);
        }

        /// <summary>执行护栏：执行深度越界即拦截。</summary>
        [Fact]
        public void ExecutionGuard_TriggersWhenDepthExceeded()
        {
            var state = NewState(maxExecutionDepth: 2, executionDepth: 3);
            var decision = new ExecutionGuardPolicy().Evaluate(state, null, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ExecutionGuard);
        }

        /// <summary>资源预算：工具调用数超过上限即终止。</summary>
        [Fact]
        public void ResourceBudget_TriggersWhenToolCallsExceeded()
        {
            var state = NewState(maxToolCalls: 1);
            var round = Round(new[] { Call("a", "{}"), Call("b", "{}") });
            state.RecordRound(round);

            var decision = new ResourceBudgetPolicy().Evaluate(state, round, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ResourceBudget);
        }

        /// <summary>轮数上限：达到有效轮数即终止。</summary>
        [Fact]
        public void RoundLimit_TriggersAtLimit()
        {
            var state = NewState(effectiveRoundLimit: 1);
            state.RecordRound(Round());

            var decision = new RoundLimitPolicy().Evaluate(state, null, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.RoundLimit);
        }

        /// <summary>重试耗尽：连续三轮错误后终止。</summary>
        [Fact]
        public void RetryExhausted_TriggersAfterConsecutiveErrors()
        {
            var state = NewState();
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(isError: true));

            var decision = new RetryExhaustedPolicy().Evaluate(state, Round(isError: true), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.RetryExhausted);
        }

        /// <summary>流式异常：错误轮且无 assistant 无工具调用时终止。</summary>
        [Fact]
        public void StreamFault_TriggersOnEmptyErrorRound()
        {
            var state = NewState();
            var round = Round(isError: true);

            var decision = new StreamFaultPolicy().Evaluate(state, round, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.StreamFault);
        }

        /// <summary>重复工具调用：同指纹连续达到阈值且结果相同才终止（阈值取状态上的 MaxRepeatedSameCall）。</summary>
        [Fact]
        public void RepeatedToolCall_TriggersOnSameFingerprint()
        {
            var state = NewState(maxRepeatedSameCall: 3);
            var sameResult = new[]
            {
                new ToolExecutionSummary("call_read_file", "read_file", true, false, 5, resultDigest: "10#same")
            };
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(new[] { Call("read_file", "{\"p\":1}") }, toolResults: sameResult));

            var decision = new RepeatedToolCallPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.RepeatedToolCall);
        }

        /// <summary>
        /// 重复工具调用：同指纹但结果每次不同时不终止。
        /// 这是既有主循环的语义——结果变化意味着用户在修复问题，应继续执行。
        /// </summary>
        [Fact]
        public void RepeatedToolCall_ContinuesWhenResultsDiffer()
        {
            var state = NewState(maxRepeatedSameCall: 3);
            for (int i = 0; i < 3; i++)
            {
                var changedResult = new[]
                {
                    new ToolExecutionSummary("call_read_file", "read_file", true, false, 5,
                        resultDigest: "10#result_" + i)
                };
                state.RecordRound(Round(new[] { Call("read_file", "{\"p\":1}") }, toolResults: changedResult));
            }

            var decision = new RepeatedToolCallPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeFalse();
        }

        /// <summary>
        /// 重复工具调用：缺少结果摘要元数据时不终止。
        /// 宁可漏判也不能误判——没有正文指纹就无法证明「结果相同」。
        /// </summary>
        [Fact]
        public void RepeatedToolCall_ContinuesWhenDigestsMissing()
        {
            var state = NewState(maxRepeatedSameCall: 3);
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(new[] { Call("read_file", "{\"p\":1}") }));

            var decision = new RepeatedToolCallPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeFalse();
        }

        /// <summary>无进展：连续无进展轮数达到上限即终止。</summary>
        [Fact]
        public void NoProgress_TriggersAtThreshold()
        {
            var state = NewState(maxNoProgressRounds: 2);
            state.RecordRound(Round());
            state.RecordRound(Round());

            var decision = new NoProgressPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.NoProgress);
        }

        /// <summary>参数振荡：A/B 交替出现即终止。</summary>
        [Fact]
        public void ToolArgumentOscillation_TriggersOnAlternation()
        {
            var state = NewState();
            state.RecordRound(Round(new[] { Call("read_file", "{\"p\":\"A\"}") }));
            state.RecordRound(Round(new[] { Call("read_file", "{\"p\":\"B\"}") }));
            state.RecordRound(Round(new[] { Call("read_file", "{\"p\":\"A\"}") }));
            state.RecordRound(Round(new[] { Call("read_file", "{\"p\":\"B\"}") }));

            var decision = new ToolArgumentOscillationPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ToolArgumentOscillation);
        }

        /// <summary>结果重复：连续达到 MaxResultRepeatRounds 次相同结果即终止。</summary>
        [Fact]
        public void ResultRepeat_TriggersOnIdenticalDigests()
        {
            var state = NewState(maxResultRepeatRounds: 3);
            var summary = new[] { new ToolExecutionSummary("call_1", "read_file", true, false, 5) };
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(new[] { Call("read_file", "{}") }, toolResults: summary));

            var decision = new ResultRepeatPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ResultRepeat);
        }

        /// <summary>
        /// 结果重复：阈值与 maxRepeatedSameCall 同源，不得早于既有机制触发。
        /// 固定常量（旧值 2，即连续 3 条）曾抢在白名单恢复之前终止，导致回归。
        /// </summary>
        [Fact]
        public void ResultRepeat_DoesNotTriggerBeforeAlignedThreshold()
        {
            var state = NewState(maxResultRepeatRounds: 5);
            var summary = new[] { new ToolExecutionSummary("call_1", "read_file", true, false, 5) };
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(new[] { Call("read_file", "{}") }, toolResults: summary));

            var decision = new ResultRepeatPolicy().Evaluate(state, Round(), CancellationToken.None);

            decision.ShouldTerminate.Should().BeFalse(
                "3 条重复低于对齐后的阈值 5，白名单恢复等专用机制应有机会先执行");
        }

        /// <summary>连续错误轮次：连续达到 MaxConsecutiveErrors 即终止。</summary>
        [Fact]
        public void ConsecutiveError_TriggersOnErrorFlags()
        {
            var state = NewState(maxConsecutiveErrors: 3);
            for (int i = 0; i < 3; i++)
                state.RecordRound(Round(isError: true));

            var decision = new ConsecutiveErrorPolicy().Evaluate(state, Round(isError: true), CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ConsecutiveError);
        }

        /// <summary>自然结束：无工具调用且有正文。</summary>
        [Fact]
        public void NaturalCompletion_TriggersWithContent()
        {
            var state = NewState();
            var round = Round(content: "final answer");

            var decision = new NaturalCompletionPolicy().Evaluate(state, round, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.NaturalCompletion);
        }

        /// <summary>推理死循环：无工具调用且无正文时请求重试。</summary>
        [Fact]
        public void ReasoningLoopRetry_TriggersWithoutContent()
        {
            var state = NewState();
            var round = Round(content: null);

            var decision = new ReasoningLoopRetryPolicy().Evaluate(state, round, CancellationToken.None);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.ReasoningLoopRetry);
        }

        /// <summary>自然结束与推理死循环互斥：有正文时推理策略不触发。</summary>
        [Fact]
        public void ReasoningLoopRetry_DoesNotTriggerWithContent()
        {
            var state = NewState();
            var round = Round(content: "has content");

            new ReasoningLoopRetryPolicy().Evaluate(state, round, CancellationToken.None)
                .ShouldTerminate.Should().BeFalse();
        }

        /// <summary>评估器在取消时优先返回 Cancelled。</summary>
        [Fact]
        public void Evaluator_PrefersCancellation()
        {
            var state = NewState();
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var decision = ToolLoopTerminationEvaluator.Default.Evaluate(state, null, cts.Token);

            decision.ShouldTerminate.Should().BeTrue();
            decision.Reason.Should().Be(ToolLoopTerminationReason.Cancelled);
        }

        /// <summary>默认策略集顺序固定，改动会影响优先级语义。</summary>
        [Fact]
        public void DefaultEvaluator_OrderIsFixed()
        {
            var names = new List<string>();
            foreach (var policy in ToolLoopTerminationEvaluator.Default.Policies)
                names.Add(policy.Name);

            names.Should().Equal(
                "ExecutionGuard", "ResourceBudget", "RoundLimit", "RetryExhausted", "StreamFault",
                "RepeatedToolCall", "NoProgress", "ToolArgumentOscillation", "ResultRepeat",
                "ConsecutiveError", "NaturalCompletion", "ReasoningLoopRetry");
        }
    }
}
