using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class ContextCompressorServiceTests
{
    [Fact]
    public void Constructor_WithDefaultConfig_UsesDefaultValues()
    {
        var service = new ContextCompressorService();

        service.Config.Should().NotBeNull();
        service.Config.CompressionThreshold.Should().Be(0.85);
        service.Config.PreserveRecentTurns.Should().Be(3);
        service.Config.AutoCompressEnabled.Should().BeTrue();
        // 压缩器不再持有摘要状态：无摘要时合计为 0、拼接文本为空
        ContextCompressorService.SumCompressedTokens(null).Should().Be(0);
        ContextCompressorService.BuildCompressedContextText(null).Should().BeEmpty();
    }

    [Fact]
    public void Constructor_WithCustomConfig_UsesCustomValues()
    {
        var config = new CompressionConfig
        {
            CompressionThreshold = 0.75,
            PreserveRecentTurns = 5,
            AutoCompressEnabled = false,
        };

        var service = new ContextCompressorService(config: config);

        service.Config.CompressionThreshold.Should().Be(0.75);
        service.Config.PreserveRecentTurns.Should().Be(5);
        service.Config.AutoCompressEnabled.Should().BeFalse();
    }

    [Fact]
    public void Constructor_WithSummarizer_StoresSummarizer()
    {
        ContextCompressorService.ContextSummarizer summarizer =
            (messages, ct) => Task.FromResult("summary");

        var service = new ContextCompressorService(summarizer: summarizer);

        service.Config.Should().NotBeNull();
    }

    [Fact]
    public void GetCompressedContextText_EmptySummaries_ReturnsEmptyString()
    {
        // 文本拼接已改为纯静态投inf，不依赖实例
        var text = ContextCompressorService.BuildCompressedContextText(
            Array.Empty<CompressedTurnSummary>());

        text.Should().BeEmpty();
    }

    [Fact]
    public void GetCompressedContextText_AfterCompression_WithEntries_ReturnsFormattedText()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Hello" },
        };
        var summary = service.CompressTurnsAsync(entries, fromTurn: 1, toTurn: 2).Result;

        // 摘要由调用方持有，文本拼接为纯投影
        var text = ContextCompressorService.BuildCompressedContextText(new[] { summary });

        text.Should().NotBeNullOrEmpty();
        text.Should().Contain("[对话历史摘要]");
        text.Should().Contain("第 1-2 轮摘要");
        text.Should().Contain("[/对话历史摘要]");
    }

    [Fact]
    public void CompressTurnsAsync_DoesNotRetainSummaryState()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Hello" },
        };
        var first = service.CompressTurnsAsync(entries, fromTurn: 1, toTurn: 1).Result;
        var second = service.CompressTurnsAsync(entries, fromTurn: 2, toTurn: 2).Result;

        // 压缩器无状态：每次调用只返回新摘要，由调用方负责存储与清理
        first.Should().NotBeSameAs(second);
        ContextCompressorService.SumCompressedTokens(new[] { first, second })
            .Should().Be(first.CompressedTokens + second.CompressedTokens);
    }

    [Fact]
    public void CompressTurnsAsync_EmptyEntries_ReturnsEmptyConversationSummary()
    {
        var service = new ContextCompressorService();

        var summary = service.CompressTurnsAsync(
            new List<ConversationContextManager.ContextEntry>(),
            fromTurn: 1,
            toTurn: 3).Result;

        summary.Summary.Should().Be("(空对话)");
        summary.FromTurn.Should().Be(1);
        summary.ToTurn.Should().Be(3);
    }

    [Fact]
    public void CompressTurnsAsync_NullEntries_ReturnsEmptyConversationSummary()
    {
        var service = new ContextCompressorService();

        var summary = service.CompressTurnsAsync(
            null!,
            fromTurn: 1,
            toTurn: 2).Result;

        summary.Summary.Should().Be("(空对话)");
    }

    [Fact]
    public void CompressTurnsAsync_WithUserMessages_ExtractsSummary()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "How do I implement authentication in ASP.NET?" },
            new() { Role = "assistant", Content = "You can use JWT tokens. Here's an example..." },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
        summary.Summary.Should().NotBe("(空对话)");
        summary.FromTurn.Should().Be(1);
        summary.ToTurn.Should().Be(1);
    }

    [Fact]
    public void CompressTurnsAsync_WithUserAndAssistantMessages_ExtractsBothContext()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Fix the bug in Program.cs" },
            new() { Role = "assistant", Content = "I found the issue in line 42." },
            new() { Role = "user", Content = "Also update the test" },
            new() { Role = "assistant", Content = "Done. Test updated in TestProgram.cs." },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 2).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
        summary.Summary.Should().NotBe("(空对话)");
    }

    [Fact]
    public void CompressTurnsAsync_WithErrors_ExtractsErrorInfo()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Why is the build failing?" },
            new()
            {
                Role = "assistant",
                Content = "Error: CS0246 - The type or namespace name 'Foo' could not be found.\n" +
                          "Exception: NullReferenceException at line 50."
            },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
        // 应包含错误信息
        summary.Summary.Should().ContainAny("CS0246", "NullReferenceException", "错误");
    }

    [Fact]
    public void CompressTurnsAsync_WithFileReferences_ExtractsFileNames()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new()
            {
                Role = "user",
                Content = "Please update the following files:\n" +
                          "  • src/Models/User.cs\n" +
                          "  • src/Services/AuthService.cs\n" +
                          "  • tests/UserTests.cs"
            },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
        summary.Summary.Should().ContainAny("User.cs", "AuthService.cs", "UserTests.cs");
    }

    [Fact]
    public void CompressTurnsAsync_WithReasoningContent_TruncatesCorrectly()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new()
            {
                Role = "assistant",
                Content = "Here's the answer.",
                ReasoningContent = new string('X', 600), // > 500 会被截断
            },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void CompressTurnsAsync_WithLongContent_TruncatesCorrectly()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new()
            {
                Role = "user",
                Content = new string('A', 2500), // > 2000 会被截断
            },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void CompressTurnsAsync_WithToolCallResult_IncludesToolRole()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Read file" },
            new() { Role = "tool", Content = "File content: public class Foo {}", Name = "read_file" },
        };

        var summary = service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1).Result;

        summary.Summary.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void SumCompressedTokens_AccumulatesCorrectly()
    {
        var service = new ContextCompressorService();

        var entries1 = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "First question" },
        };
        var first = service.CompressTurnsAsync(entries1, fromTurn: 1, toTurn: 1).Result;

        var firstTotal = ContextCompressorService.SumCompressedTokens(new[] { first });
        firstTotal.Should().BeGreaterThan(0);

        var entries2 = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Second question" },
        };
        var second = service.CompressTurnsAsync(entries2, fromTurn: 2, toTurn: 2).Result;

        ContextCompressorService.SumCompressedTokens(new[] { first, second })
            .Should().BeGreaterThan(firstTotal);
    }

    [Fact]
    public void CompressTurnsAsync_WithCustomSummarizer_UsesSummarizer()
    {
        bool summarizerCalled = false;
        ContextCompressorService.ContextSummarizer summarizer = (messages, ct) =>
        {
            summarizerCalled = true;
            return Task.FromResult(BuildStructuredSummary("Custom summary from LLM"));
        };

        var service = new ContextCompressorService(summarizer: summarizer);

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Hello" },
        };

        var summary = service.CompressTurnsAsync(entries, 1, 1).Result;

        summarizerCalled.Should().BeTrue();
        summary.Summary.Should().Contain("Custom summary from LLM");
    }

    [Fact]
    public void CompressTurnsAsync_WithPrefixMessages_AppendsCompressionPromptAfterUnchangedPrefix()
    {
        IReadOnlyList<ChatApiMessage>? captured = null;
        var service = new ContextCompressorService((messages, ct) =>
        {
            captured = messages;
            return Task.FromResult("summary");
        });

        var prefix = new List<ChatApiMessage>
        {
            new() { Role = "system", Content = "stable-system" },
            new() { Role = "user", Content = "original-question" },
            new() { Role = "assistant", Content = "original-answer" },
        };
        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "compress-me" },
            new() { Role = "assistant", Content = "compress-me-too" },
        };

        service.CompressTurnsAsync(entries, 1, 1, prefix).Wait();

        captured.Should().NotBeNull();
        captured.Should().HaveCount(4);
        captured![0].Content.Should().Be("stable-system");
        captured[1].Content.Should().Be("original-question");
        captured[2].Content.Should().Be("original-answer");
        captured[3].Role.Should().Be("system");
        captured[3].Content.Should().NotContain("compress-me");
        captured[3].Content.Should().Contain("请将上方");
    }

    [Fact]
    public void CompressTurnsAsync_InjectsExplicitTargetTokensIntoCompressionPrompt()
    {
        IReadOnlyList<ChatApiMessage>? captured = null;
        var service = new ContextCompressorService((messages, ct) =>
        {
            captured = messages;
            return Task.FromResult("summary");
        });
        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "compress-me" },
        };

        service.CompressTurnsAsync(
            entries,
            fromTurn: 1,
            toTurn: 1,
            targetSummaryTokens: 90_000).Wait();

        captured.Should().NotBeNull();
        captured![captured.Count - 1].Content.Should()
            .Contain("1");
        captured[captured.Count - 1].Content.Should().NotContain("90,000");
    }

    [Fact]
    public void CompressTurnsAsync_SecondCompression_AddsIncrementalInstruction()
    {
        var prompts = new List<string>();
        var service = new ContextCompressorService((messages, ct) =>
        {
            prompts.Add(messages.Last().Content!);
            return Task.FromResult("summary");
        });

        var firstEntries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "first" },
        };
        var secondEntries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "second" },
        };

        service.CompressTurnsAsync(firstEntries, 1, 1, isIncremental: false).Wait();
        service.CompressTurnsAsync(secondEntries, 2, 2, isIncremental: true).Wait();

        var incrementalPrompt = LocalizationService.Instance["system.compressionIncrementalPrompt"];
        prompts.Should().HaveCount(2);
        prompts[0].Should().NotContain(incrementalPrompt);
        prompts[1].Should().Contain(incrementalPrompt);
    }

    [Fact]
    public void GetCompressedContextText_MultipleSummaries_OrdersByFromTurn()
    {
        var service = new ContextCompressorService();

        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "Test message" },
        };

        // 先压缩较晚的轮次，再压缩较早的轮次（模拟存储中乱序到达的摘要）
        var later = service.CompressTurnsAsync(entries, fromTurn: 5, toTurn: 7).Result;
        var earlier = service.CompressTurnsAsync(entries, fromTurn: 1, toTurn: 3).Result;

        // 显式按「晚、早」顺序传入，验证拼接仍按 FromTurn 排序
        var text = ContextCompressorService.BuildCompressedContextText(new[] { later, earlier });

        text.Should().NotBeNullOrEmpty();
        var idx1 = text.IndexOf("第 1-3 轮摘要", StringComparison.Ordinal);
        var idx2 = text.IndexOf("第 5-7 轮摘要", StringComparison.Ordinal);
        idx1.Should().BeLessThan(idx2);
    }

    [Fact]
    public void NormalizeStructuredSummary_UnstructuredText_ReturnsNull()
    {
        ContextCompressorService.NormalizeStructuredSummary("A free-form summary")
            .Should().BeNull();
    }

    [Fact]
    public void NormalizeStructuredSummary_CodeFenceAndUnorderedSections_AreCanonicalized()
    {
        string[] headings = ContextCompressorService.GetSummarySectionHeadings();
        string raw = "```markdown\n"
            + headings[1] + "\nstatus\n\n"
            + headings[0] + "\ngoal\n\n"
            + string.Join("\n\n", headings.Skip(2).Select(h => h + "\n" + LocalizationService.Instance["compress.none"]))
            + "\n```";

        string? normalized = ContextCompressorService.NormalizeStructuredSummary(raw);

        normalized.Should().NotBeNull();
        normalized!.Should().StartWith(headings[0]);
        normalized.IndexOf(headings[0], StringComparison.Ordinal)
            .Should().BeLessThan(normalized.IndexOf(headings[1], StringComparison.Ordinal));
        normalized.Should().NotContain("```");
        normalized.Should().Contain("goal");
        normalized.Should().Contain("status");
    }

    [Fact]
    public void GetCompressedContextText_RepeatedCalls_ReturnFrozenText()
    {
        var service = new ContextCompressorService((messages, ct) =>
            Task.FromResult(BuildStructuredSummary("stable-summary")));
        var entries = new List<ConversationContextManager.ContextEntry>
        {
            new() { Role = "user", Content = "stable question" },
        };
        var summary = service.CompressTurnsAsync(entries, 1, 1).Result;

        // 纯投影：同一份摘要集合的两次拼接必须完全一致（不再依赖实例内文本缓存）
        string first = ContextCompressorService.BuildCompressedContextText(new[] { summary });
        string second = ContextCompressorService.BuildCompressedContextText(new[] { summary });

        first.Should().Be(second);
        first.Should().Contain("stable-summary");
    }

    [Fact]
    public void GetCompressedContextText_LegacyFreeformSummary_IsWrappedInStructuredSections()
    {
        var summaries = new[]
        {
            new CompressedTurnSummary
            {
                FromTurn = 1,
                ToTurn = 1,
                Summary = "legacy free-form summary",
                OriginalTokens = 100,
                CompressedTokens = 20,
            },
        };

        string text = ContextCompressorService.BuildCompressedContextText(summaries);

        string[] headings = ContextCompressorService.GetSummarySectionHeadings();
        foreach (string heading in headings)
            text.Should().Contain(heading);
        text.Should().Contain("legacy free-form summary");
    }

    private static string BuildStructuredSummary(string marker)
    {
        string[] headings = ContextCompressorService.GetSummarySectionHeadings();
        return string.Join(Environment.NewLine + Environment.NewLine,
            headings.Select((heading, index) =>
                heading + Environment.NewLine + (index == 2 ? marker : LocalizationService.Instance["compress.none"])));
    }
}
