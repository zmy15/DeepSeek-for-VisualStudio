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
    /// 跳过稳定/动态 system 前缀，只取从本轮 user 开始的历史片段。
    /// </summary>
    private static List<ChatApiMessage> GetConversationMessages(
        ConversationContextManager manager)
    {
        var messages = manager.BuildApiMessages();
        int start = messages.FindIndex(m => m.Role == "user");
        return start >= 0
            ? messages.GetRange(start, messages.Count - start)
            : messages;
    }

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

        var history = GetConversationMessages(manager);

        history.Should().HaveCount(3);
        history[0].Role.Should().Be("user");
        history[0].Content.Should().Contain("请搜索并读取文件");
        history[1].Role.Should().Be("system");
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
        manager.BuildApiMessages().Count(m =>
            m.Role == "system"
            && m.Content != null
            && m.Content.StartsWith("[本轮工具调用总结]", StringComparison.Ordinal))
            .Should().Be(1);
    }

    /// <summary>
    /// 回归：同一轮内存在多条 user 注入（用户需求 + Handoff/步骤提示等追加 prompt）时，
    /// 折叠后注入条目一并不再回放，回放只剩「user 原文 → 总结 → 最终输出」。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_WithMultipleUserInjections_HidesInjectionsAndKeepsSummary()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("请搜索并读取文件");
        int turnIndex = manager.CurrentTurnIndex;

        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");

        // 同轮尾部 user 注入（对账补写路径的真实位置：工具循环之后、最终输出之前）
        manager.AddCustomMessage("user", "[当前任务目标] 后续注入指令", turnIndex);

        manager.AddAssistantMessage("最终输出");

        const string summary = "本轮调用 grep_search 定位到 3 处命中。";
        manager.FoldTurnToolLoop(turnIndex, summary).Should().BeTrue();

        var history = GetConversationMessages(manager);

        // 注入条目一并隐藏，回放只剩三条
        history.Should().HaveCount(3);
        history[0].Role.Should().Be("user");
        history[0].Content.Should().Contain("请搜索并读取文件");
        history[1].Role.Should().Be("system");
        history[1].Content.Should().StartWith("[本轮工具调用总结]");
        history[1].Content.Should().Contain(summary);
        history[2].Role.Should().Be("assistant");
        history[2].Content.Should().Be("最终输出");

        // 轮内注入与工具循环记录均不再回放
        history.Should().NotContain(m => m.Content != null && m.Content.Contains("后续注入指令"));
        history.Should().NotContain(m => m.Role == "tool");
        history.Should().NotContain(m => m.ToolCalls != null && m.ToolCalls.Count > 0);
    }

    /// <summary>
    /// 回归：折叠时应一并隐藏轮内注入的 user/system 提示（步骤清单、步骤提示、身份边界提示等），
    /// 但保留 volatile 快照占位（避免前缀缓存断裂）。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_HidesInjectionsButKeepsVolatileSnapshot()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("请搜索并读取文件");
        int turnIndex = manager.CurrentTurnIndex;

        const string overview = "本计划共 4 步（stepId 可用于 update_task_progress 精确定位）：\n1. a";
        const string stepPrompt = "[当前任务目标] 当前步骤 (2/4)";
        const string boundaryHint = "> 身份边界提示：UNIT_TEST_HINT_MARKER";
        const string volatileBlock = "[Git Context]\nCurrent branch: main";

        manager.AddCustomMessage("user", overview, turnIndex);
        manager.AddCustomMessage("system", boundaryHint, turnIndex);
        manager.AddCustomMessage("user", stepPrompt, turnIndex);
        manager.AddCustomMessage("system", volatileBlock, turnIndex);

        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");
        manager.AddAssistantMessage("最终输出");

        manager.FoldTurnToolLoop(turnIndex, "本轮调用 grep_search 定位到 3 处命中。").Should().BeTrue();

        var all = manager.BuildApiMessages();
        var history = GetConversationMessages(manager);

        history.Should().HaveCount(4);
        history[0].Role.Should().Be("user");
        history[0].Content.Should().Contain("请搜索并读取文件");
        history[history.Count - 1].Role.Should().Be("assistant");
        history[history.Count - 1].Content.Should().Be("最终输出");
        history.Should().ContainSingle(m =>
            m.Role == "system"
            && m.Content != null
            && m.Content.StartsWith("[本轮工具调用总结]", StringComparison.Ordinal));

        // 注入提示不再回放
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("本计划共 4 步"));
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("当前步骤 (2/4)"));
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("UNIT_TEST_HINT_MARKER"));
        history.Should().NotContain(m => m.Role == "tool");
        history.Should().NotContain(m => m.ToolCalls != null && m.ToolCalls.Count > 0);

        // volatile 快照仍保留一份占位
        all.Count(m => m.Role == "system"
            && m.Content != null && m.Content.StartsWith("[Git Context]", StringComparison.Ordinal))
            .Should().Be(1);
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
    /// 回归：折叠后由对账补写的轮内注入（步骤清单 / volatile 快照 / 步骤提示）必须插在该轮总结之前，
    /// 维持「注入 → 总结 → 最终输出」；重复对账不再追加同内容注入，volatile 每轮至多一份。
    /// </summary>
    [Fact]
    public void SyncSentMessagesToHistory_AfterFold_InsertsInjectionBeforeSummary_AndDedupes()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);
        manager.FoldTurnToolLoop(turnIndex, "本轮调用 grep_search 与 read_file。").Should().BeTrue();

        // 折叠后的发送列表：基础历史 + 轮内注入（步骤清单、volatile 快照、步骤提示）
        var sent = manager.BuildApiMessages();
        const string overview = "本计划共 4 步（stepId 可用于 update_task_progress 精确定位）：\n1. a";
        const string stepPrompt = "[当前任务目标] 当前步骤 (2/4)";
        const string volatileBlock = "[Git Context]\nCurrent branch: main";
        sent.Add(new ChatApiMessage { Role = "user", Content = overview });
        sent.Add(new ChatApiMessage { Role = "system", Content = volatileBlock });
        sent.Add(new ChatApiMessage { Role = "user", Content = stepPrompt });

        manager.SyncSentMessagesToHistory(sent).Should().BeGreaterThan(0);

        var history = manager.BuildApiMessages();
        int overviewIndex = history.FindIndex(m => m.Role == "user"
            && m.Content != null && m.Content.Contains("本计划共 4 步"));
        int stepIndex = history.FindIndex(m => m.Role == "user"
            && m.Content != null && m.Content.Contains("当前步骤 (2/4)"));
        int summaryIndex = history.FindIndex(m => m.Role == "system"
            && m.Content != null && m.Content.Contains("[本轮工具调用总结]"));
        int finalIndex = history.FindIndex(m => m.Role == "assistant" && m.Content == "最终输出");

        overviewIndex.Should().BeGreaterThanOrEqualTo(0, "步骤清单注入应进入回放");
        stepIndex.Should().BeGreaterThanOrEqualTo(0, "步骤提示注入应进入回放");
        summaryIndex.Should().BeGreaterThan(overviewIndex, "总结必须排在轮内注入之后");
        summaryIndex.Should().BeGreaterThan(stepIndex, "总结必须排在轮内注入之后");
        finalIndex.Should().BeGreaterThan(summaryIndex, "最终输出固定在总结之后");

        // volatile 每轮至多一份
        history.Count(m => m.Role == "system"
            && m.Content != null && m.Content.StartsWith("[Git Context]", StringComparison.Ordinal))
            .Should().Be(1);

        // 重复对账不得再追加任何注入
        manager.SyncSentMessagesToHistory(sent).Should().Be(0);
    }

    /// <summary>
    /// 回归：折叠后同一 TurnIndex 又追加工具循环与注入（Handoff 后续阶段，如 Edit 步骤）时，
    /// 应允许再次折叠隐藏新增条目并并入总结，回放仍只剩「user 原文 → 总结 → 最终输出」。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_AfterFold_AllowsIncrementalFoldForNewEntries()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);
        manager.FoldTurnToolLoop(turnIndex, "第一阶段总结").Should().BeTrue();

        // 折叠后已无参与回放的工具循环
        manager.TurnHasToolLoop(turnIndex).Should().BeFalse();

        // 同一轮继续追加：注入提示 + 新一轮工具循环 + 新的最终输出
        manager.AddCustomMessage("user", "本计划共 5 步（stepId 可用于 update_task_progress 精确定位）：\n1. a", turnIndex);
        manager.AddCustomMessage("system", "> 身份边界提示：INCREMENTAL_HINT", turnIndex);
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_2", "run_tests", """{"filter":"abc"}"""),
        });
        manager.AddToolResult("call_2", "run_tests", "total=4 passed=4");
        manager.AddAssistantMessage("第二阶段最终输出");

        // 新增工具循环让 TurnHasToolLoop 重新为 true，可再次折叠
        manager.TurnHasToolLoop(turnIndex).Should().BeTrue();
        manager.FoldTurnToolLoop(turnIndex, "第二阶段总结").Should().BeTrue();

        var all = manager.BuildApiMessages();
        var history = GetConversationMessages(manager);

        history.Should().HaveCount(3);
        history[0].Role.Should().Be("user");
        history[0].Content.Should().Contain("请搜索并读取文件");
        history[1].Role.Should().Be("system");
        history[1].Content.Should().StartWith("[本轮工具调用总结]");
        history[1].Content.Should().Contain("第一阶段总结");
        history[1].Content.Should().Contain("第二阶段总结");
        history[2].Role.Should().Be("assistant");
        history[2].Content.Should().Be("第二阶段最终输出");

        // 新增的工具循环与注入条目均已隐藏
        history.Should().NotContain(m => m.Role == "tool");
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("本计划共 5 步"));
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("INCREMENTAL_HINT"));

        // 无新增条目后再次折叠为 no-op
        manager.FoldTurnToolLoop(turnIndex, "第三阶段总结").Should().BeFalse();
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

    /// <summary>
    /// 回归（线上 0162）：身份边界提示归属当轮（写入侧传 CurrentTurnIndex）时，
    /// 折叠应把它当作轮内注入一并隐藏，不再随后续轮次留在历史中段。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_HidesBoundaryHintOwnedByCurrentTurn()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("请搜索并读取文件");
        int turnIndex = manager.CurrentTurnIndex;

        // 写入侧修复后的落库方式：传入当轮次而非默认 -1
        const string hint = ">  **身份边界提示**：UNIT_TEST_OWNED_HINT";
        manager.AddCustomMessage("system", hint, manager.CurrentTurnIndex);

        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");
        manager.AddAssistantMessage("最终输出");

        manager.FoldTurnToolLoop(turnIndex, "本轮调用 grep_search 定位到 3 处命中。").Should().BeTrue();

        var all = manager.BuildApiMessages();
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("UNIT_TEST_OWNED_HINT"));
    }

    /// <summary>
    /// 回归（线上 0162）：存量会话里以默认 turnIndex=-1 落库的身份边界提示不归属任何轮次，
    /// 永远进不了折叠收集范围；回放侧兜底必须跳过它，不得留在历史中段。
    /// </summary>
    [Fact]
    public void BuildApiMessages_SkipsLegacyBoundaryHint_WithNonPositiveTurnIndex()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("轮一");
        manager.AddAssistantMessage("回复一");

        // 存量数据形态：未传 turnIndex（默认 -1）
        manager.AddCustomMessage("system", ">  **身份边界提示**：UNIT_TEST_LEGACY_HINT");

        manager.AddUserMessage("轮二");
        manager.AddAssistantMessage("回复二");

        var all = manager.BuildApiMessages();
        all.Should().NotContain(m => m.Content != null && m.Content.Contains("UNIT_TEST_LEGACY_HINT"));
    }

    /// <summary>
    /// 存量兜底不得误伤 volatile 快照：TurnIndex&lt;=0 的易变块仍须在历史里占位以保护前缀缓存。
    /// </summary>
    [Fact]
    public void BuildApiMessages_KeepsLegacyVolatileSnapshot_WithNonPositiveTurnIndex()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("轮一");
        manager.AddAssistantMessage("回复一");

        // 存量数据形态：volatile 快照同样以默认 turnIndex = -1 落库
        manager.AddCustomMessage("system", "[Git Context]\nGit Branch: dev");

        manager.AddUserMessage("轮二");
        manager.AddAssistantMessage("回复二");

        var all = manager.BuildApiMessages();
        all.Count(m => m.Role == "system"
            && m.Content != null && m.Content.StartsWith("[Git Context]", StringComparison.Ordinal))
            .Should().Be(1);
    }

    /// <summary>
    /// 回归：用户中途追加引导会让 TurnIndex 递增，被打断的旧轮次工具循环仍须被识别为待折叠，
    /// 且支持逐轮折叠——每轮插入各自的总结，不串台。
    /// </summary>
    [Fact]
    public void GetTurnIndexesPendingFold_ReturnsAllToolLoopTurns_AndEachTurnFoldsSeparately()
    {
        var manager = new ConversationContextManager();

        // 第 1 轮：工具循环（随后被用户引导打断）
        manager.AddUserMessage("第一问");
        int turn1 = manager.CurrentTurnIndex;
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");
        manager.AddAssistantMessage("第一答");

        // 第 2 轮：引导开启的新轮次，同样带工具循环
        manager.AddUserMessage("第二问");
        int turn2 = manager.CurrentTurnIndex;
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_2", "read_file", """{"filePath":"a.cs"}"""),
        });
        manager.AddToolResult("call_2", "read_file", "文件内容");
        manager.AddAssistantMessage("第二答");

        // 两轮都在待折叠集合里（升序）
        manager.GetTurnIndexesPendingFold().Should().Equal(turn1, turn2);

        // 逐轮折叠：各自插入自己的总结
        manager.FoldTurnToolLoop(turn1, "第一轮总结").Should().BeTrue();
        manager.FoldTurnToolLoop(turn2, "第二轮总结").Should().BeTrue();

        var all = manager.BuildApiMessages();
        all.Should().Contain(m => m.Content != null && m.Content.Contains("第一轮总结"));
        all.Should().Contain(m => m.Content != null && m.Content.Contains("第二轮总结"));
        all.Should().NotContain(m => m.Role == "tool");
    }

    /// <summary>
    /// 已折叠轮次的工具循环退出回放，不再被识别为待折叠，避免收尾调度重复折叠。
    /// </summary>
    [Fact]
    public void GetTurnIndexesPendingFold_ExcludesTurn_AfterFold()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);

        manager.GetTurnIndexesPendingFold().Should().Equal(turnIndex);

        manager.FoldTurnToolLoop(turnIndex, "本轮总结").Should().BeTrue();

        manager.GetTurnIndexesPendingFold().Should().BeEmpty();
    }

    /// <summary>
    /// 单轮与纯文本轮：待折轮次集合与 TurnHasToolLoop 判定保持一致，纯文本轮不进入集合。
    /// </summary>
    [Fact]
    public void GetTurnIndexesPendingFold_MatchesTurnHasToolLoop_ForTextOnlyAndSingleToolLoopTurn()
    {
        var manager = new ConversationContextManager();

        manager.AddUserMessage("只需回答");
        manager.AddAssistantMessage("直接回答");
        manager.GetTurnIndexesPendingFold().Should().BeEmpty();

        manager.AddUserMessage("请搜索并读取文件");
        int toolTurn = manager.CurrentTurnIndex;
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_1", "grep_search", """{"query":"abc"}"""),
        });
        manager.AddToolResult("call_1", "grep_search", "命中 3 处");
        manager.AddAssistantMessage("最终输出");

        manager.TurnHasToolLoop(toolTurn).Should().BeTrue();
        manager.GetTurnIndexesPendingFold().Should().Equal(toolTurn);
    }

    /// <summary>
    /// Plan 调整阶段的工具过程应先折叠成摘要，同时保留 Plan 最终输出；
    /// 点击“开始执行”后 Edit 在同一轮继续追加工具记录并增量折叠时，
    /// 持久化保存的 PreserveOnFold 标记仍须保证 Plan 最终输出不被当成中间过程隐藏。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_PlanAdjustment_KeepsSummaryAndPlanFinalOutputAcrossEditFold()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("调整计划：加载哪个读哪个");
        int turnIndex = manager.CurrentTurnIndex;

        // 外层 Ask 判断计划调整时的工具过程。
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_grep", "grep_search", "{\"query\":\"LoadSessions(\"}"),
        });
        manager.AddToolResult("call_grep", "grep_search", "找到 15 处匹配");
        manager.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_handoff", "request_handoff", """{"targetAgent":"Plan"}"""),
        });
        manager.AddToolResult("call_handoff", "request_handoff", "HANDOFF_REQUESTED");

        // Plan 隔离调整完成后的最终输出：进入 Edit 后仍要作为阶段结果保留。
        const string planOutput = "## 调整后的实现计划\n1. 按需加载会话文件";
        manager.AddAssistantMessage(planOutput, reasoningContent: null, toolCalls: null, preserveOnFold: true);

        manager.FoldTurnToolLoop(turnIndex, "已确认 LoadSessions 调用范围并完成计划增量调整。").Should().BeTrue();

        var afterPlanFold = GetConversationMessages(manager);
        afterPlanFold.Should().HaveCount(3);
        afterPlanFold[0].Role.Should().Be("user");
        afterPlanFold[1].Role.Should().Be("system");
        afterPlanFold[1].Content.Should().StartWith("[本轮工具调用总结]");
        afterPlanFold[2].Role.Should().Be("assistant");
        afterPlanFold[2].Content.Should().Be(planOutput);
        afterPlanFold.Should().NotContain(m => m.Role == "tool");

        // 模拟切换会话后点击“开始执行”：标记必须随快照恢复。
        var restored = new ConversationContextManager();
        restored.Restore(manager.ExportSnapshot());

        restored.AddAssistantMessage(null, null, new List<ToolCall>
        {
            CreateToolCall("call_edit", "read_file", """{"filePath":"StoragePaths.cs"}"""),
        });
        restored.AddToolResult("call_edit", "read_file", "文件内容");
        restored.AddAssistantMessage("Edit 已按调整后的计划完成修改。");

        restored.FoldTurnToolLoop(turnIndex, "Edit 已读取实现并完成持久化调整。").Should().BeTrue();

        var finalHistory = GetConversationMessages(restored);
        finalHistory.Should().ContainSingle(m => m.Role == "assistant" && m.Content == planOutput);
        finalHistory.Should().ContainSingle(m => m.Role == "assistant" && m.Content == "Edit 已按调整后的计划完成修改。");
        finalHistory.Should().NotContain(m => m.Role == "tool");
        finalHistory.Should().NotContain(m => m.ToolCalls != null && m.ToolCalls.Count > 0);
        finalHistory[0].Role.Should().Be("user");
        finalHistory[0].Content.Should().Contain("调整计划：加载哪个读哪个");
        finalHistory[0].Content.Should().NotContain("[本轮工具调用总结]");
        finalHistory.Count(m => m.Role == "system" && m.Content != null
            && m.Content.Contains("[本轮工具调用总结]", StringComparison.Ordinal))
            .Should().Be(1);
        finalHistory.Single(m => m.Role == "system" && m.Content != null
                && m.Content.Contains("[本轮工具调用总结]", StringComparison.Ordinal))
            .Content.Should().Contain("Edit 已读取实现并完成持久化调整");
    }

    /// <summary>
    /// 回归：折叠总结必须在快照恢复后仍保持独立 system 条目，
    /// 不能因相邻 user 合并规则被永久拼进原始用户需求。
    /// </summary>
    [Fact]
    public void FoldTurnToolLoop_AfterRestore_KeepsSummarySeparateFromUserMessage()
    {
        var manager = BuildToolLoopTurn(out int turnIndex);
        manager.FoldTurnToolLoop(turnIndex, "本轮调用 grep_search 与 read_file。").Should().BeTrue();

        var restored = new ConversationContextManager();
        restored.Restore(manager.ExportSnapshot());

        var messages = restored.BuildApiMessages();
        var user = messages.Single(m => m.Role == "user");
        user.Content.Should().Contain("请搜索并读取文件");
        user.Content.Should().NotContain("[本轮工具调用总结]");

        var summary = messages.Should().ContainSingle(m =>
            m.Role == "system"
            && m.Content != null
            && m.Content.StartsWith("[本轮工具调用总结]", StringComparison.Ordinal))
            .Subject;
        summary.Content.Should().Contain("本轮调用 grep_search 与 read_file");

        messages.FindIndex(m => ReferenceEquals(m, user))
            .Should().BeLessThan(messages.FindIndex(m => ReferenceEquals(m, summary)));
        messages.FindIndex(m => ReferenceEquals(m, summary))
            .Should().BeLessThan(messages.FindIndex(m => m.Role == "assistant"));
    }
}
