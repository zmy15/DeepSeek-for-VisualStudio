using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using FluentAssertions;
using Xunit;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services
{
    /// <summary>
    /// 上下文装配的等价性回归测试。
    /// <para>
    /// 目的：把「六层装配顺序 + reasoning_content 逐条原样回放 + Replay=false 跳过」
    /// 固化为逐字节金样本，使后续「单一存储 + 纯投影」改造不可能悄悄改变线上请求。
    /// </para>
    /// <para>
    /// 本测试不触达网络与磁盘业务逻辑：上下文管理器为纯内存实例，序列化为本地手写稳定文本，
    /// 不依赖 System.Text.Json，避免字段顺序与序列化选项带来的额外不确定性。
    /// </para>
    /// </summary>
    public class ContextProjectionEquivalenceTests
    {
        /// <summary>场景中使用固定系统提示词，保证 messages[0] 在不同机器上逐字节一致。</summary>
        private const string StableSystemPrompt = "GOLDEN-SYSTEM-PROMPT";

        /// <summary>场景中使用固定记忆上下文，保证动态前缀稳定。</summary>
        private const string MemoryContext = "GOLDEN-MEMORY-CONTEXT";

        /// <summary>场景中使用的压缩摘要文本。</summary>
        private const string CompressedSummaryText = "GOLDEN-COMPRESSED-SUMMARY";

        /// <summary>场景 B 中用于校验「尾部 system 不参与重放」的标记文本。</summary>
        private const string TailInstructionText = "TAIL-BEHAVIOR-INSTRUCTION";

        /// <summary>场景清单，与金样本文件名一一对应。</summary>
        public static IEnumerable<object[]> Scenarios => new[]
        {
            new object[] { "scenario-a" },
            new object[] { "scenario-b" },
            new object[] { "scenario-c" },
            new object[] { "scenario-d" },
            new object[] { "scenario-e" },
        };

        /// <summary>
        /// 构造被测的上下文管理器：固定系统提示词并冻结、固定记忆上下文、给足 token 预算，
        /// 以排除压缩与自动裁剪对装配结果的干扰。
        /// </summary>
        /// <returns>已完成基础配置的上下文管理器实例。</returns>
        private static ConversationContextManager CreateManager()
        {
            var manager = new ConversationContextManager();
            manager.TokenBudget = 1_000_000;
            manager.SetSystemPrompt(StableSystemPrompt);
            manager.FreezeSystemPrompt();
            manager.SetMemoryContext(MemoryContext);
            return manager;
        }

        /// <summary>
        /// 按场景名驱动装配，返回 <c>BuildApiMessages()</c> 的完整输出。
        /// </summary>
        /// <param name="scenarioName">场景名，取值见 <see cref="Scenarios"/>。</param>
        /// <returns>装配后的消息序列。</returns>
        /// <exception cref="ArgumentOutOfRangeException">场景名未知。</exception>
        private static List<ChatApiMessage> Project(string scenarioName)
        {
            var manager = CreateManager();

            switch (scenarioName)
            {
                case "scenario-a":
                    // 场景 A：三轮对话 + 一轮工具调用；assistant 均带思维链。
                    manager.AddUserMessage("first question");
                    manager.AddAssistantMessage("first answer", "first reasoning");
                    manager.AddUserMessage("second question");
                    manager.AddAssistantMessage("second answer", "second reasoning");
                    manager.AddUserMessage("third question");
                    manager.AddAssistantMessage(null, "tool-call reasoning", new List<ToolCall>
                    {
                        new()
                        {
                            Id = "call_1",
                            Type = "function",
                            Function = new ToolCallFunction { Name = "read_file", Arguments = "{\"path\":\"a.cs\"}" },
                        },
                    });
                    manager.AddToolResult("call_1", "read_file", "file-content");
                    return manager.BuildApiMessages();

                case "scenario-b":
                    // 场景 B：对账补写的尾部 system 必须标记 Replay=false，不得出现在装配结果中。
                    manager.AddUserMessage("message requiring reconciliation");
                    var existing = manager.GetFullContext();
                    var sent = new List<ChatApiMessage>(existing)
                    {
                        new() { Role = "system", Content = TailInstructionText },
                    };
                    manager.SyncSentMessagesToHistory(sent);
                    return manager.BuildApiMessages();

                case "scenario-c":
                    // 场景 C：动态块非空（压缩摘要）+ 记忆上下文 + 历史。
                    // 注意：BuildDynamicContextBlock 仅在设置 compressor 后才会产出压缩摘要，
                    // 因此这里必须注入一个不依赖 LLM 的压缩器实例（summarizer 为 null）。
                    manager.SetCompressor(new ContextCompressorService());
                    manager.AddUserMessage("question before compression");
                    manager.AddAssistantMessage("answer before compression", "reasoning before compression");
                    manager.RestoreCompressedSummaries(new[]
                    {
                        new CompressedTurnSummary
                        {
                            Summary = CompressedSummaryText,
                            FromTurn = 1,
                            ToTurn = 1,
                            OriginalTokens = 120,
                            CompressedTokens = 18,
                        },
                    });
                    return manager.BuildApiMessages();

                case "scenario-d":
                    // 场景 D：缓存边界快照生效后，两次装配结果必须完全一致。
                    manager.AddUserMessage("cache question");
                    manager.AddAssistantMessage("cache answer", "cache reasoning");
                    manager.SnapshotForCache();
                    var first = manager.BuildApiMessages();
                    var second = manager.BuildApiMessages();
                    Serialize(first).Should().Be(
                        Serialize(second),
                        "缓存边界快照生效后，连续两次装配必须逐字节一致");
                    manager.ClearCacheSnapshot();
                    return first;

                case "scenario-e":
                    // 场景 E：工具调用链顺序 —— assistant(tool_calls) 之后必须紧跟对应 tool 结果。
                    manager.AddUserMessage("tool ordering question");
                    manager.AddAssistantMessage(null, "ordering reasoning", new List<ToolCall>
                    {
                        new()
                        {
                            Id = "call_order_1",
                            Type = "function",
                            Function = new ToolCallFunction { Name = "grep_search", Arguments = "{}" },
                        },
                    });
                    manager.AddToolResult("call_order_1", "grep_search", "grep-result");
                    manager.AddUserMessage("follow-up question");
                    return manager.BuildApiMessages();

                default:
                    throw new ArgumentOutOfRangeException(nameof(scenarioName), scenarioName, "未知的上下文装配场景");
            }
        }

        /// <summary>
        /// 把消息序列化为键序固定的稳定文本，用于逐字节比对。
        /// 不使用 JSON 序列化器，避免库版本或选项差异引入噪声。
        /// </summary>
        /// <param name="messages">待序列化的消息集合，不能为 null。</param>
        /// <returns>多行文本，每行形如 <c>键=值</c>，消息之间以 <c>---</c> 分隔。</returns>
        private static string Serialize(IReadOnlyList<ChatApiMessage> messages)
        {
            var builder = new StringBuilder();
            for (int i = 0; i < messages.Count; i++)
            {
                var message = messages[i];
                builder.Append("#").Append(i).Append('\n');
                builder.Append("role=").Append(message.Role ?? "<null>").Append('\n');
                builder.Append("content=").Append(message.Content ?? "<null>").Append('\n');
                builder.Append("reasoning=").Append(message.ReasoningContent ?? "<null>").Append('\n');
                builder.Append("tool_call_id=").Append(message.ToolCallId ?? "<null>").Append('\n');
                builder.Append("name=").Append(message.Name ?? "<null>").Append('\n');
                builder.Append("multimodal=").Append(message.MultimodalContent?.Count ?? 0).Append('\n');
                builder.Append("tool_calls=");
                if (message.ToolCalls is { Count: > 0 })
                {
                    builder.Append(string.Join(
                        "|",
                        message.ToolCalls.Select(call =>
                            $"{call.Id}:{call.Function?.Name}:{call.Function?.Arguments}")));
                }
                else
                {
                    builder.Append("<none>");
                }

                builder.Append("\n---\n");
            }

            return builder.ToString();
        }

        /// <summary>
        /// 定位金样本目录：优先源码树中的 <c>TestData\ContextProjection</c>，
        /// 找不到解决方案根目录时退回测试输出目录，保证在只读部署环境也能运行。
        /// </summary>
        /// <returns>金样本目录的绝对路径（可能尚不存在）。</returns>
        private static string ResolveGoldenDirectory()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "DeepSeek_v4_for_VisualStudio.slnx")))
                {
                    return Path.Combine(
                        directory.FullName,
                        "DeepSeek_v4_for_VisualStudio.Tests",
                        "TestData",
                        "ContextProjection");
                }

                directory = directory.Parent;
            }

            return Path.Combine(AppContext.BaseDirectory, "TestData", "ContextProjection");
        }

        /// <summary>
        /// 校验装配输出与金样本一致。金样本不存在时先写盘（首次生成模式），
        /// 之后每次运行都比对，任何漂移立即失败。
        /// <para>
        /// 比对前把两侧的换行都归一为 LF。两侧都可能带 CRLF：
        /// ① 金样本在 git 中按 LF 存储（<c>.gitattributes</c> 首行 <c>* text=auto</c>），
        /// 但 <c>core.autocrlf=true</c> 的检出（如 CI 的 Windows runner）会得到 CRLF；
        /// ② actual 中的压缩摘要块由 <c>ContextCompressorService.BuildCompressedContextText</c>
        /// 使用 <see cref="StringBuilder.AppendLine"/> 生成，在 Windows 上是 CRLF。
        /// 而 <see cref="Serialize"/> 自身硬编码 LF，两侧不归一就会因纯环境差异误报。
        /// </para>
        /// </summary>
        /// <param name="scenarioName">场景名。</param>
        /// <param name="messages">实际装配结果。</param>
        private static void VerifyGoldenSample(string scenarioName, IReadOnlyList<ChatApiMessage> messages)
        {
            messages.Should().NotBeEmpty("装配结果不应为空");

            string directory = ResolveGoldenDirectory();
            string filePath = Path.Combine(directory, scenarioName + ".txt");
            // 归一化换行：两侧都可能含 CRLF——
            // ① 金样本因检出配置（CI 的 core.autocrlf=true）为 CRLF；
            // ② actual 中的压缩摘要块由 ContextCompressorService.BuildCompressedContextText
            //    使用 StringBuilder.AppendLine 生成，在 Windows 上是 CRLF。
            // Serialize 自身硬编码 LF。两侧必须归一到同一基准，否则纯环境差异会误报。
            string actual = Serialize(messages).Replace("\r\n", "\n");

            if (!File.Exists(filePath))
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(filePath, actual, new UTF8Encoding(false));
                File.Exists(filePath).Should().BeTrue(
                    $"金样本首次生成时应成功写入 {filePath}；若目录不可写，请手动提交该文件");
                return;
            }

            string expected = File.ReadAllText(filePath, Encoding.UTF8).Replace("\r\n", "\n");
            actual.Should().Be(
                expected,
                $"场景 {scenarioName} 的装配输出必须与金样本逐字节一致；" +
                "若这是刻意的行为变更，请说明理由后再更新金样本");
        }

        /// <summary>
        /// 各场景的装配输出必须与金样本逐字节一致。
        /// </summary>
        /// <param name="scenarioName">场景名。</param>
        [Theory]
        [MemberData(nameof(Scenarios))]
        public void BuildApiMessages_MatchesGoldenSample(string scenarioName)
        {
            var messages = Project(scenarioName);

            VerifyGoldenSample(scenarioName, messages);
        }

        /// <summary>
        /// 同一实例连续两次装配必须完全一致，用于暴露非确定性（时间戳、随机序）。
        /// </summary>
        [Fact]
        public void BuildApiMessages_IsDeterministicWithinSameInstance()
        {
            var manager = CreateManager();
            manager.AddUserMessage("determinism question");
            manager.AddAssistantMessage("determinism answer", "determinism reasoning");

            var first = Serialize(manager.BuildApiMessages());
            var second = Serialize(manager.BuildApiMessages());

            second.Should().Be(first);
        }

        /// <summary>
        /// assistant 的思维链必须逐条原样回放：截断、聚合或按轮丢弃都会导致思考模式请求失败。
        /// </summary>
        [Fact]
        public void BuildApiMessages_ReplaysReasoningContentVerbatim()
        {
            var manager = CreateManager();
            manager.AddUserMessage("reasoning question");
            manager.AddAssistantMessage("reasoning answer", "chain-of-thought-verbatim");
            manager.AddUserMessage("second reasoning question");
            manager.AddAssistantMessage("second reasoning answer", "chain-of-thought-second");

            var messages = manager.BuildApiMessages();

            messages.Where(m => m.Role == "assistant")
                .Select(m => m.ReasoningContent)
                .Should().Equal("chain-of-thought-verbatim", "chain-of-thought-second");
        }

        /// <summary>
        /// 对账补写的尾部 system 条目（Replay=false）不得进入装配结果。
        /// </summary>
        [Fact]
        public void BuildApiMessages_SkipsNonReplayEntries()
        {
            var manager = CreateManager();
            manager.AddUserMessage("message requiring reconciliation");
            var sent = new List<ChatApiMessage>(manager.GetFullContext())
            {
                new() { Role = "system", Content = TailInstructionText },
            };
            manager.SyncSentMessagesToHistory(sent);

            var messages = manager.BuildApiMessages();

            messages.Should().NotContain(
                m => m.Role == "system" && m.Content == TailInstructionText,
                "Replay=false 的尾部 system 只登记不重放");
        }

        /// <summary>
        /// 六层装配顺序：固定前缀 → 动态块 → 历史 → 易变块 → 当前输入 → 行为指令。
        /// 本测试只断言可稳定观察到的前两层与历史层的相对位置。
        /// </summary>
        [Fact]
        public void BuildApiMessages_PreservesStablePrefixBeforeHistory()
        {
            var manager = CreateManager();
            manager.AddUserMessage("layer question");
            manager.AddAssistantMessage("layer answer", "layer reasoning");

            var messages = manager.BuildApiMessages();

            messages.Should().NotBeEmpty();
            messages[0].Role.Should().Be("system", "第一层是固定前缀");
            messages[0].Content.Should().Contain(StableSystemPrompt);

            int firstUserIndex = messages.FindIndex(m => m.Role == "user");
            firstUserIndex.Should().BeGreaterThan(0, "历史层必须排在固定前缀之后");
        }
    }
}
