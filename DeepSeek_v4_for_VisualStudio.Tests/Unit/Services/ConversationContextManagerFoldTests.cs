namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 轮次工具循环折叠（跨轮折叠 API 历史）的核心不变量测试。
/// </summary>
public class ConversationContextManagerFoldTests
{
    /// <summary>构造一条带工具调用的 assistant 消息所需的工具调用描述。</summary>
    private static ToolCall CreateToolCall(string id, string name, string arguments)
        => new()
        {
            Id = id,
            Type = "function",
            Function = new ToolCallFunction { Name = name, Arguments = arguments },
        };

    /// <summary>
    /// 构造一轮完整工具循环：user → assistant(tool_calls) → tool → 中间 assistant →
    /// assistant(tool_calls) → tool → 最终 assistant。
    /// </summary>
    private static ConversationContextManager BuildToolLoopTurn(out int turnIndex)
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("请搜索并读取文件");
        turnIndex = manager.CurrentTurnIndex;

        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");
        manager.AddAssistantMessage("中间输出：继续读取");
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_2", "read_file", """{"filePath":"a.cs"}"""),
        });
        manager.AddToolResult("call_2", "read_file", "文件内容");
        manager.AddAssistantMessage("最终输出");

        return manager;
    }

    /// <summary>
    /// 折叠应把工具循环记录替换为「user 原文 → 总结 → 最终输出」，且重复折叠幂等。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_ReplacesToolChainWithSummary_AndIsIdempotent()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);
        manager.TurnHasToolLoop(turnIndex).Should().BeTrue();

        const string summary = "本轮调用 grep_search 与 read_file，定位到 3 处命中并读取 a.cs。";
        manager.FoldTurnToolLoop(turnIndex, summary).Should().BeTrue();

        var history = manager.BuildApiMessages().Where(m => m.Role != "system").ToList();

        history.Should().HaveCount(3);
        history[0].Role.Should().Be("user");
        history[0].Content.Should().Contain("请搜索并读取文件");
        history[1].Role.Should().Be("user");
        history[1].Content.Should().StartWith("[本轮工具调用总结]");
        history[1].Content.Should().Contain(summary);
        history[2].Role.Should().Be("assistant");
        history[2].Content.Should().Be("最终输出");

        // 工具循环过程（tool 角色 / tool_calls / 中间 assistant 输出）不再回放
        history.Should().NotContain(m => m.Role == "tool");
        history.Should().NotContain(m => m.ToolCalls != null && m.ToolCalls.Count > 0);
        history.Should().NotContain(m => m.Content != null && m.Content.Contains("中间输出"));

        // 幂等：再次折叠返回 false，不重复插入总结条目
        manager.FoldTurnToolLoop(turnIndex, summary).Should().BeFalse();
        manager.BuildApiMessages().Where(m => m.Role != "system").Should().HaveCount(3);
    }

    /// <summary>
    /// 折叠后把折叠前的发送列表再次对账，不应重新补写被隐藏的工具条目；
    /// 同时导出快照（落盘用）应已剔除这些隐藏条目，仅保留 user 原文 + 总结 + 最终输出。
    /// </summary>
    [Fact]
    public void SyncSentMessagesToHistory_AfterFold_DoesNotReAddHiddenToolEntries()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);

        // 折叠前实际发送的消息：含完整工具循环记录
        var sentBeforeFold = manager.BuildApiMessages();
        manager.FoldTurnToolLoop(turnIndex, "本轮总结").Should().BeTrue();

        // 折叠后内存中仍保留被隐藏的工具记录（供对账匹配），因此用 MessageCount 计数
        int messageCountAfterFold = manager.MessageCount;

        int appended = manager.SyncSentMessagesToHistory(sentBeforeFold);

        appended.Should().Be(0, "折叠保留原条目供对账匹配，不应把旧工具消息重复补写");
        manager.MessageCount.Should().Be(messageCountAfterFold);

        // 导出快照（落盘/主文件用）已过滤折叠隐藏条目
        var exported = manager.ExportSnapshot();
        exported.Entries.Should().HaveCount(3);
        exported.Entries.Should().NotContain(e => e.Role == "tool");
        exported.Entries.Should().NotContain(e => e.ToolCalls != null && e.ToolCalls.Count > 0);
        exported.Entries.Should().Contain(e => e.Content != null && e.Content.Contains("[本轮工具调用总结]"));
    }

    /// <summary>
    /// 纯文本轮（无工具调用）不应被判定为可折叠，历史保持不变。
    /// </summary>
    [Fact]
    public void TextOnlyTurn_IsNotFolded()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("只需回答");
        manager.AddAssistantMessage("直接回答");
        int turnIndex = manager.CurrentTurnIndex;

        manager.TurnHasToolLoop(turnIndex).Should().BeFalse();
        manager.FoldTurnToolLoop(turnIndex, "总结").Should().BeFalse();
        manager.IsTurnFolded(turnIndex).Should().BeFalse();
        manager.ExportSnapshot().Entries.Should().HaveCount(2);
    }
}
