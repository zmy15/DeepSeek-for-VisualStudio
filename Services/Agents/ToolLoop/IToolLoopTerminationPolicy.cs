using System;
using System.Collections.Generic;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents.ToolLoop
{
    /// <summary>
    /// 工具循环终止策略。
    /// <para>
    /// 约束：策略必须是纯判定函数，只读 <see cref="ToolLoopState"/> 与单轮结果，
    /// 不产生副作用、不修改状态、不发起 IO。
    /// </para>
    /// <para>
    /// 评估顺序即优先级，由 <see cref="ToolLoopTerminationEvaluator"/> 的注册顺序决定，禁止重排：
    /// 任一策略命中即终止，其余策略不再评估。
    /// </para>
    /// </summary>
    public interface IToolLoopTerminationPolicy
    {
        /// <summary>策略名称，用于遥测与单测断言顺序。</summary>
        string Name { get; }

        /// <summary>本策略命中时返回的终止原因。</summary>
        ToolLoopTerminationReason Reason { get; }

        /// <summary>
        /// 评估是否需要终止。
        /// </summary>
        /// <param name="state">当前循环状态（只读）。</param>
        /// <param name="round">刚完成的一轮结果；首轮请求发出前为 null。</param>
        /// <param name="cancellationToken">取消令牌，已取消时应返回 Cancelled。</param>
        /// <returns>终止决策；不终止返回 <see cref="ToolLoopDecision.Continue"/>。</returns>
        ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round,
                                 System.Threading.CancellationToken cancellationToken);
    }

    /// <summary>
    /// 终止策略评估器：按注册顺序逐个评估，首个命中即返回。
    /// </summary>
    public sealed class ToolLoopTerminationEvaluator
    {
        private readonly IReadOnlyList<IToolLoopTerminationPolicy> _policies;

        /// <summary>默认策略集（顺序即优先级，禁止调整）。</summary>
        public static ToolLoopTerminationEvaluator Default { get; } = new ToolLoopTerminationEvaluator(
            new IToolLoopTerminationPolicy[]
            {
                new Policies.ExecutionGuardPolicy(),
                new Policies.ResourceBudgetPolicy(),
                new Policies.RoundLimitPolicy(),
                new Policies.RetryExhaustedPolicy(),
                new Policies.StreamFaultPolicy(),
                new Policies.RepeatedToolCallPolicy(),
                new Policies.NoProgressPolicy(),
                new Policies.ToolArgumentOscillationPolicy(),
                new Policies.ResultRepeatPolicy(),
                new Policies.ConsecutiveErrorPolicy(),
                new Policies.NaturalCompletionPolicy(),
                new Policies.ReasoningLoopRetryPolicy(),
            });

        /// <summary>构造评估器。</summary>
        /// <param name="policies">策略列表，顺序即优先级，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="policies"/> 为 null。</exception>
        public ToolLoopTerminationEvaluator(IReadOnlyList<IToolLoopTerminationPolicy> policies)
        {
            _policies = policies ?? throw new ArgumentNullException(nameof(policies));
        }

        /// <summary>当前策略顺序（诊断与单测断言用）。</summary>
        public IReadOnlyList<IToolLoopTerminationPolicy> Policies => _policies;

        /// <summary>
        /// 依次评估策略，返回首个终止决策。
        /// </summary>
        /// <param name="state">当前状态，不能为 null。</param>
        /// <param name="round">单轮结果，可为 null。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>终止决策；全部未命中返回 Continue。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="state"/> 为 null。</exception>
        public ToolLoopDecision Evaluate(ToolLoopState state, ToolLoopRoundResult? round,
                                        System.Threading.CancellationToken cancellationToken)
        {
            if (state == null)
                throw new ArgumentNullException(nameof(state));

            if (cancellationToken.IsCancellationRequested)
                return ToolLoopDecision.Terminate(ToolLoopTerminationReason.Cancelled);

            foreach (var policy in _policies)
            {
                var decision = policy.Evaluate(state, round, cancellationToken);
                if (decision != null && decision.ShouldTerminate)
                {
                    state.MarkTerminated(decision.Reason);
                    return decision;
                }
            }

            return ToolLoopDecision.Continue;
        }
    }
}
