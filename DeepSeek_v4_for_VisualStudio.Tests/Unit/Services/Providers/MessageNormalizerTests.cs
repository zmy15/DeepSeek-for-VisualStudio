using System.Collections.Generic;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization;
using FluentAssertions;
using Xunit;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services.Providers
{
    /// <summary>
    /// 消息规范化管道测试。
    /// 覆盖 6 条规则的逐条语义、规则顺序、双请求模式差异，以及「不污染调用方实例」的浅克隆不变式。
    /// </summary>
    public class MessageNormalizerTests
    {
        private static ChatApiMessage User(string content) => new() { Role = "user", Content = content };

        private static ChatApiMessage Assistant(string? content, string? reasoning = null, List<ToolCall>? toolCalls = null)
            => new() { Role = "assistant", Content = content, ReasoningContent = reasoning, ToolCalls = toolCalls };

        private static ChatApiMessage Tool(string? toolCallId, string content = "r")
            => new() { Role = "tool", ToolCallId = toolCallId, Content = content };

        private static ToolCall Call(string id, string name = "read_file")
            => new() { Id = id, Type = "function", Function = new ToolCallFunction { Name = name, Arguments = "{}" } };

        private static List<ChatApiMessage> Normalize(List<ChatApiMessage> input, ChatRequestMode mode,
                                                      bool requiresReasoningReplay = false)
            => MessageNormalizer.Default.Normalize(input, mode, new NormalizationContext(requiresReasoningReplay));

        /// <summary>规则 1：缺少 tool_call_id 的 tool 消息被移除。</summary>
        [Fact]
        public void Rule1_ToolWithoutCallId_IsRemoved()
        {
            var messages = new List<ChatApiMessage> { User("q"), Tool(null!) };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().ContainSingle();
            result[0].Role.Should().Be("user");
        }

        /// <summary>规则 2：assistant 既无 content 又无 tool_calls 时被移除。</summary>
        [Fact]
        public void Rule2_EmptyAssistant_IsRemoved()
        {
            var messages = new List<ChatApiMessage> { User("q"), Assistant(null) };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().ContainSingle();
        }

        /// <summary>规则 3：带工具调用的 assistant 缺失 reasoning_content 时补空串。</summary>
        [Fact]
        public void Rule3_AssistantWithToolCalls_GetsEmptyReasoning()
        {
            var messages = new List<ChatApiMessage>
            {
                User("q"),
                Assistant(null, toolCalls: new List<ToolCall> { Call("c1") }),
                Tool("c1"),
            };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().Contain(m => m.Role == "assistant" && m.ReasoningContent == string.Empty);
        }

        /// <summary>规则 3：要求全量回传时，普通 assistant 也补空串。</summary>
        [Fact]
        public void Rule3_RequiresReplay_FillsPlainAssistantToo()
        {
            var messages = new List<ChatApiMessage> { User("q"), Assistant("a") };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled, requiresReasoningReplay: true);

            result.Should().Contain(m => m.Role == "assistant" && m.ReasoningContent == string.Empty);
        }

        /// <summary>规则 3：既不要求回传也无工具调用时，不补字段。</summary>
        [Fact]
        public void Rule3_NoReplayNoToolCalls_LeavesReasoningNull()
        {
            var messages = new List<ChatApiMessage> { User("q"), Assistant("a") };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().Contain(m => m.Role == "assistant" && m.ReasoningContent == null);
        }

        /// <summary>规则 4：连续 user 消息按既有分隔线合并。</summary>
        [Fact]
        public void Rule4_ConsecutiveUser_MergedWithSeparator()
        {
            var messages = new List<ChatApiMessage> { User("first"), User("second") };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().ContainSingle();
            result[0].Content.Should().Be("first\n\n---\n\nsecond");
        }

        /// <summary>规则 4：连续 assistant 的工具调用按 id 合并而非覆盖。</summary>
        [Fact]
        public void Rule4_ConsecutiveAssistant_MergesToolCalls()
        {
            var messages = new List<ChatApiMessage>
            {
                User("q"),
                Assistant(null, toolCalls: new List<ToolCall> { Call("c1") }),
                Assistant(null, toolCalls: new List<ToolCall> { Call("c2") }),
                Tool("c1"),
                Tool("c2"),
            };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            var assistant = result.FindAll(m => m.Role == "assistant");
            assistant.Should().ContainSingle();
            assistant[0].ToolCalls.Should().HaveCount(2);
        }

        /// <summary>规则 5：未配对的 tool_calls 被剥离（整组孤立时清空 tool_calls 与 reasoning）。</summary>
        [Fact]
        public void Rule5_UnpairedToolCalls_AreStripped()
        {
            var messages = new List<ChatApiMessage>
            {
                User("q"),
                Assistant(null, "thinking", new List<ToolCall> { Call("c1") }),
                User("next"),
            };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            // 孤立 assistant 的 tool_calls 与 reasoning 均被清空，且因无 content 被移除
            result.Should().NotContain(m => m.Role == "assistant");
        }

        /// <summary>规则 6：找不到 assistant 声明的 tool 消息被移除。</summary>
        [Fact]
        public void Rule6_OrphanTool_IsRemoved()
        {
            var messages = new List<ChatApiMessage> { User("q"), Tool("ghost") };

            var result = Normalize(messages, ChatRequestMode.ToolEnabled);

            result.Should().NotContain(m => m.Role == "tool");
        }

        /// <summary>
        /// 无工具模式下工具清理规则依然生效：缺失 id 的 tool、孤立 tool、未配对 tool_calls
        /// 都会让上游返回 400，因此与重构前一致地无条件清理。
        /// </summary>
        [Fact]
        public void ToolDisabled_StillCleansToolMessages()
        {
            var messages = new List<ChatApiMessage> { User("q"), Tool("ghost") };

            var result = Normalize(messages, ChatRequestMode.ToolDisabled);

            result.Should().NotContain(m => m.Role == "tool");
        }

        /// <summary>浅克隆不变式：规范化不得修改调用方持有的原始消息实例。</summary>
        [Fact]
        public void Normalize_DoesNotMutateInput()
        {
            var assistant = Assistant("a");
            var input = new List<ChatApiMessage> { User("q"), assistant };

            Normalize(input, ChatRequestMode.ToolEnabled, requiresReasoningReplay: true);

            assistant.ReasoningContent.Should().BeNull("规范化必须只作用于副本");
            input.Should().HaveCount(2);
        }

        /// <summary>管道规则顺序必须固定，顺序改变会破坏前缀缓存与工具链配对语义。</summary>
        [Fact]
        public void DefaultPipeline_RuleOrderIsFixed()
        {
            var names = new List<string>();
            foreach (var rule in MessageNormalizer.Default.Rules)
                names.Add(rule.Name);

            names.Should().Equal(
                "ToolCallIdRequired",
                "EmptyAssistantRemoval",
                "ReasoningContentBackfill",
                "ConsecutiveSameRoleMerge",
                "ToolCallPairStrip",
                "OrphanToolRemoval");
        }
    }
}
