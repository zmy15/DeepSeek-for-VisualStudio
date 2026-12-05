using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization
{
    /// <summary>
    /// 消息规范化的会话级上下文。承载规则需要但无法从消息列表本身推导的信息。
    /// </summary>
    public sealed class NormalizationContext
    {
        /// <summary>
        /// 是否要求所有 assistant 消息都携带 reasoning_content（严格思考模式）。
        /// 由 Provider 的 RequiresReasoningContentForAllAssistants 计算后传入，
        /// 规则内部不得再做模型/端点判断。
        /// </summary>
        public bool RequiresReasoningReplay { get; }

        /// <summary>诊断日志回调；null 表示不记录。</summary>
        public Action<string>? OnDiagnostic { get; }

        /// <summary>构造上下文。</summary>
        /// <param name="requiresReasoningReplay">是否要求全量回传 reasoning_content。</param>
        /// <param name="onDiagnostic">诊断日志回调，可为 null。</param>
        public NormalizationContext(bool requiresReasoningReplay, Action<string>? onDiagnostic = null)
        {
            RequiresReasoningReplay = requiresReasoningReplay;
            OnDiagnostic = onDiagnostic;
        }
    }

    /// <summary>
    /// 单条消息规范化规则。
    /// <para>
    /// 约束：输入列表中的元素已经是深克隆副本，规则可以就地修改；
    /// 但不得把列表元素替换成调用方持有的原始实例。
    /// </para>
    /// <para>
    /// 规则的执行顺序即语义，由 <see cref="MessageNormalizer"/> 的注册顺序决定，禁止重排。
    /// </para>
    /// </summary>
    public interface IMessageNormalizationRule
    {
        /// <summary>规则名称，用于诊断日志与单测断言顺序。</summary>
        string Name { get; }

        /// <summary>
        /// 判断本规则是否适用于指定请求形态。
        /// </summary>
        /// <param name="mode">请求形态。</param>
        /// <returns>适用返回 true。</returns>
        bool AppliesTo(ChatRequestMode mode);

        /// <summary>
        /// 在副本列表上执行规范化。
        /// </summary>
        /// <param name="messages">待处理的消息副本列表，规则可原地增删元素。</param>
        /// <param name="context">会话级上下文。</param>
        /// <returns>是否发生了修改。</returns>
        bool Apply(List<ChatApiMessage> messages, NormalizationContext context);
    }
}
