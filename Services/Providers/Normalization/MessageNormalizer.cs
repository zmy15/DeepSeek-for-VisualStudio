using System;
using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization.Rules;
using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization
{
    /// <summary>
    /// 消息规范化管道。
    /// <para>
    /// 职责：把装配层产出的消息列表整理为满足 DeepSeek /chat/completions 协议要求的形态。
    /// 所有操作都在深克隆副本上进行，绝不修改调用方（ConversationContextManager）持有的实例 ——
    /// 这是前缀缓存能持续命中的前提。
    /// </para>
    /// <para>
    /// 发送前保留三条：3 补 reasoning_content → 5 剥离未配对 tool_calls → 6 移除孤立 tool。
    /// 第 3 条是「补协议必需字段」，直连 Provider 的调用方也依赖它；
    /// 第 5、6 条守护配对完整性，顺序不可变（5 剥离会新造孤儿，必须由 6 收尾）。
    /// </para>
    /// <para>
    /// 原规则 1/2/4（tool 缺 id、空 assistant、连续同角色）已上移到产出侧：
    /// 由 <c>ConversationContextManager.TryCreateEntry</c> 的写入不变量与写时合并保证不再产生，
    /// 旧持久化数据则在恢复入口 <c>Restore</c> 一次性规范化。
    /// </para>
    /// </summary>
    public sealed class MessageNormalizer
    {
        private readonly IReadOnlyList<IMessageNormalizationRule> _rules;

        /// <summary>默认管道实例（规则无状态，可安全复用）。</summary>
        public static MessageNormalizer Default { get; } = new MessageNormalizer(new IMessageNormalizationRule[]
        {
            // 规则 3（reasoning_content 补空串）保留：它是「补协议必需字段」而不是「清理违规消息」，
            // 且直连 Provider 的路径（代码补全、benchmark）不经过 ConversationContextManager，
            // 去掉后这些调用方在思考模式下会因缺字段返回 HTTP 400。
            // 规则 1/2/4（tool 缺 id、空 assistant、连续同角色）已上移到产出侧，
            // 旧持久化数据由 ConversationContextManager.Restore 一次性规范化。
            // 顺序不可变：5 剥离未配对 tool_calls 会新造孤儿，由 6 收尾。
            new ReasoningContentBackfillRule(),
            new ToolCallPairStripRule(),
            new OrphanToolRemovalRule(),
        });

        /// <summary>构造自定义管道（供单测注入规则顺序）。</summary>
        /// <param name="rules">规则列表，顺序即执行顺序，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="rules"/> 为 null。</exception>
        public MessageNormalizer(IReadOnlyList<IMessageNormalizationRule> rules)
        {
            _rules = rules ?? throw new ArgumentNullException(nameof(rules));
        }

        /// <summary>当前管道中的规则顺序（诊断与单测断言用）。</summary>
        public IReadOnlyList<IMessageNormalizationRule> Rules => _rules;

        /// <summary>
        /// 规范化消息列表。
        /// </summary>
        /// <param name="messages">原始消息列表，不会被修改。</param>
        /// <param name="mode">请求形态，决定工具相关规则是否生效。</param>
        /// <param name="context">会话级上下文（reasoning 回传要求与诊断回调）。</param>
        /// <returns>规范化后的新列表。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="messages"/> 为 null。</exception>
        public List<ChatApiMessage> Normalize(IReadOnlyList<ChatApiMessage> messages,
                                              ChatRequestMode mode,
                                              NormalizationContext? context = null)
        {
            if (messages == null)
                throw new ArgumentNullException(nameof(messages));

            // 先整体深克隆：后续所有规则的增删改都只作用在副本上
            var working = new List<ChatApiMessage>(messages.Count);
            foreach (var message in messages)
            {
                if (message == null)
                    continue;
                working.Add(ChatMessageCloner.Clone(message));
            }

            foreach (var rule in _rules)
            {
                if (!rule.AppliesTo(mode))
                    continue;

                rule.Apply(working, context ?? new NormalizationContext(false));
            }

            return working;
        }
    }
}
