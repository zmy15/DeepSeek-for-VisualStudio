using DeepSeek_v4_for_VisualStudio.Services;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 回归：`_entries` 的两条不变量。
///
/// 1. **主流程消息一条都不能缺**：Handoff 插入的 volatile 块、目标 Agent 的任务提示
///    （「[当前任务目标] 你是一个 Edit Agent…」）等只在请求副本上存在的内容，
///    必须补写进 `_entries` 并参与重放，否则从历史重建的链路会「缺了几条」。
/// 2. **一次性子任务绝不能落库**：记忆判定、总结润色等子任务的提示词与返回结果
///    不属于主流程对话；一旦落库，下一轮请求就会把「记忆管理助手」的问答当成本轮内容
///    （线上事故：681 号请求的 [11][12] 即为此类泄漏）。
/// </summary>
public class SentMessagesHistorySyncTests
{
    private static ChatApiMessage Msg(string role, string? content) => new() { Role = role, Content = content };

    private static ToolCall Call(string id, string name = "read_file")
        => new()
        {
            Id = id,
            Type = "function",
            Function = new ToolCallFunction { Name = name, Arguments = "{}" },
        };

    /// <summary>
    /// 构造一次真实形状的请求：真实的结构性前缀（稳定 system + 动态块）+ 给定正文。
    /// 必须用 manager 自己产出的前缀，否则对账的结构性跳过逻辑无法识别。
    /// </summary>
    private static List<ChatApiMessage> RequestWith(ConversationContextManager mgr, params ChatApiMessage[] body)
    {
        var list = mgr.BuildContextPrefix();
        list.AddRange(body);
        return list;
    }

    // ── 不变量 1：主流程消息不得缺失 ──

    [Fact]
    public void Sync_AppendsMainFlowMessagesMissingFromHistory()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        // 模拟一次 Handoff 请求：历史 + volatile 块 + 目标 Agent 任务提示 + 尾部行为指令
        var sent = RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", "[当前解决方案: F:\\CPP\\database]\n\n[Git Context]\nGit Branch: master"),
            Msg("user", "[当前任务目标] 你是一个 Edit Agent，正在执行任务：「执行代码变更」。"),
            Msg("system", "你当前处于 Edit 模式……"));

        int appended = mgr.SyncSentMessagesToHistory(sent);

        // volatile 块 + 任务提示 + 尾部行为指令 = 3 条脱节内容（都是主流程内容，一条都不能缺）
        appended.Should().Be(3);
    }

    [Fact]
    public void Sync_VolatileBlockAndTaskGoal_AreReplayed()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        mgr.SyncSentMessagesToHistory(RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", "[当前解决方案: F:\\CPP\\database]\n\n[Git Context]\nGit Branch: master"),
            Msg("user", "[当前任务目标] 你是一个 Edit Agent。")));

        var rebuilt = mgr.BuildApiMessages();

        rebuilt.Should().Contain(m => m.Content == "[当前解决方案: F:\\CPP\\database]\n\n[Git Context]\nGit Branch: master",
            "volatile 块属于主流程内容，重建时必须出现，否则历史缺消息");
        rebuilt.Should().Contain(m => m.Content == "[当前任务目标] 你是一个 Edit Agent。",
            "Handoff 任务提示属于主流程内容，重建时必须出现");
    }

    [Fact]
    public void Sync_TailSystemPrompt_IsRecordedButNotReplayed()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        mgr.SyncSentMessagesToHistory(RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", "你当前处于 Ask 模式……（尾部行为指令）")));

        // 已登记（保存不丢）
        mgr.GetDebugSummary().Should().Contain("你当前处于 Ask 模式");

        // 但不重放：尾部指令每次请求都会重新生成，重放会随请求数无限累积
        mgr.BuildApiMessages().Should().NotContain(m => m.Content == "你当前处于 Ask 模式……（尾部行为指令）");
    }

    [Fact]
    public void Sync_IsIdempotent()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        var sent = RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("user", "[当前任务目标] Edit 步骤提示"));

        // 真实用户轮次在落库时已写入「本轮用户需求」前缀，故只有任务提示属于脱节内容。
        // 任务提示与末条 user 同角色，写入侧会合并而非新增条目，因此补写数为 0——但内容不得丢失。
        mgr.SyncSentMessagesToHistory(sent).Should().Be(1,
            "当前任务目标属于轮内注入，必须与真实用户原文保持为两条独立 user");

        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => m.Role == "user" && m.Content == "[当前任务目标] Edit 步骤提示")
            .Should().Be(1, "轮内注入必须以独立消息保留");

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0, "重复对账不得重复写入");
    }

    [Fact]
    public void Sync_MissingMessageBeforeExistingTail_InsertsAtAnchorWithoutCascade()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        var round1Calls = new List<ToolCall> { Call("call_round_1") };
        mgr.AddAssistantMessage("第一轮工具调用", null, round1Calls);
        mgr.AddToolResult("call_round_1", "read_file", "r1");

        var sent = RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("user", "[当前任务目标] Edit 步骤提示"),
            new ChatApiMessage
            {
                Role = "assistant",
                Content = "第一轮工具调用",
                ToolCalls = round1Calls,
            },
            new ChatApiMessage
            {
                Role = "tool",
                ToolCallId = "call_round_1",
                Name = "read_file",
                Content = "r1",
            });

        mgr.SyncSentMessagesToHistory(sent).Should().Be(1,
            "只应补写发送列表中缺失的步骤提示，不能把后面的已落库工具链再补一份");

        var full = mgr.GetFullContext();
        full.Count(m => m.Role == "assistant" && m.Content == "第一轮工具调用")
            .Should().Be(1, "已存在且位于脱节消息之后的历史消息不得被级联复制");
        full.Count(m => m.Role == "tool" && m.ToolCallId == "call_round_1")
            .Should().Be(1, "后续工具结果不得被级联复制");

        int stepPromptIndex = full.FindIndex(m =>
            m.Role == "user" && m.Content == "[当前任务目标] Edit 步骤提示");
        int assistantIndex = full.FindIndex(m =>
            m.Role == "assistant" && m.Content == "第一轮工具调用");
        stepPromptIndex.Should().BeGreaterThanOrEqualTo(0);
        stepPromptIndex.Should().BeLessThan(assistantIndex,
            "缺失消息必须插到后续已存在消息之前，以保持发送顺序");

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0, "修复后重复对账必须保持幂等");

        var round2Calls = new List<ToolCall> { Call("call_round_2") };
        mgr.AddAssistantMessage("第二轮工具调用", null, round2Calls);
        mgr.AddToolResult("call_round_2", "read_file", "r2");
        sent.Add(new ChatApiMessage
        {
            Role = "assistant",
            Content = "第二轮工具调用",
            ToolCalls = round2Calls,
        });
        sent.Add(new ChatApiMessage
        {
            Role = "tool",
            ToolCallId = "call_round_2",
            Name = "read_file",
            Content = "r2",
        });

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0,
            "下一轮工具调用只新增 2 条已落库消息，对账不得再复制整段尾巴");
    }

    [Fact]
    public void Sync_MissingToolChainBeforeExistingTail_InsertsInOrder()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("已落库的后续回复");

        var missingCalls = new List<ToolCall> { Call("call_missing") };
        var sent = RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            new ChatApiMessage
            {
                Role = "assistant",
                Content = "缺失的 assistant 声明",
                ToolCalls = missingCalls,
            },
            new ChatApiMessage
            {
                Role = "tool",
                ToolCallId = "call_missing",
                Name = "read_file",
                Content = "missing result",
            },
            Msg("assistant", "已落库的后续回复"));

        mgr.SyncSentMessagesToHistory(sent).Should().Be(2,
            "缺失的 assistant 声明与其工具结果都应补写");

        var full = mgr.GetFullContext();
        full.FindIndex(m => m.Role == "assistant" && m.Content == "缺失的 assistant 声明")
            .Should().BeGreaterThanOrEqualTo(0);
        full.FindIndex(m => m.Role == "tool" && m.ToolCallId == "call_missing")
            .Should().Be(full.FindIndex(m => m.Role == "assistant" && m.Content == "缺失的 assistant 声明") + 1,
                "工具结果必须紧跟声明它的 assistant");
        full.FindIndex(m => m.Role == "assistant" && m.Content == "已落库的后续回复")
            .Should().BeGreaterThan(full.FindIndex(m => m.Role == "tool" && m.ToolCallId == "call_missing"));

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0);
    }

    [Fact]
    public void Sync_RepeatedSyncAcrossRequests_DoesNotDuplicateHistory()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        // 同一轮内多次请求（如 Edit 多步骤推进）反复对账，同一内容只能有一份
        var sent = RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", "[当前解决方案: F:\\CPP\\database]\n\n[Git Context]\nGit Branch: master"),
            Msg("user", "[当前任务目标] Edit 步骤提示"));

        mgr.SyncSentMessagesToHistory(sent);
        mgr.SyncSentMessagesToHistory(sent);
        mgr.SyncSentMessagesToHistory(sent);

        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => m.Content == "[当前任务目标] Edit 步骤提示").Should().Be(1);
        rebuilt.Count(m => (m.Content ?? "").StartsWith("[当前解决方案")).Should().Be(1);
    }

    /// <summary>
    /// 回归（线上 681 号请求的 [3]-[6] 与 [7]-[10] 逐字节相同）：
    /// 含工具调用链的一轮对话，反复对账后绝不能出现整轮重复。
    /// </summary>
    [Fact]
    public void Sync_ToolCallTurn_IsNotDuplicatedByRepeatedSync()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("抓取并解答这道题");

        var toolCall = new ToolCall
        {
            Id = "call_1",
            Type = "function",
            Function = new ToolCallFunction { Name = "fetch_webpage", Arguments = "{}" },
        };
        mgr.AddAssistantMessage("我先抓取题目。", null, new List<ToolCall> { toolCall });
        mgr.AddToolResult("call_1", "fetch_webpage", "=== 网页内容 ===");
        mgr.AddAssistantMessage("## 解答正文");

        var sent = mgr.BuildApiMessages();
        mgr.SyncSentMessagesToHistory(sent);
        mgr.SyncSentMessagesToHistory(sent);

        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => (m.Content ?? "") == "我先抓取题目。").Should().Be(1, "工具调用轮不得整轮重复");
        rebuilt.Count(m => m.Role == "tool").Should().Be(1);
        rebuilt.Count(m => (m.Content ?? "") == "## 解答正文").Should().Be(1);
    }

    [Fact]
    public void Sync_TextOnlyToolResult_IsUpgradedFromSentMultimodalMessage()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("抓取网页并分析图片");
        var toolCall = new ToolCall
        {
            Id = "call_image",
            Type = "function",
            Function = new ToolCallFunction { Name = "fetch_webpage", Arguments = "{}" },
        };
        mgr.AddAssistantMessage(null, null, new List<ToolCall> { toolCall });

        // 模拟旧版本/旧历史：ContextManager 只保存了文本。
        mgr.AddToolResult("call_image", "fetch_webpage", "=== 网页内容 ===");

        // 模拟实际发出的请求：同一 tool_call 带有图片块。
        var sent = mgr.BuildApiMessages();
        var sentTool = sent.Single(m => m.Role == "tool");
        sentTool.MultimodalContent = new List<ChatContentPart>
        {
            new() { Type = "text", Text = "=== 网页内容 ===" },
            new()
            {
                Type = "image_url",
                ImageUrl = new ChatImageUrl { Url = "data:image/png;base64,CCCC" },
            },
        };

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0, "同一工具调用应修复原条目，而不是追加重复消息");

        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => m.Role == "tool").Should().Be(1);
        var rebuiltTool = rebuilt.Single(m => m.Role == "tool");
        rebuiltTool.MultimodalContent.Should().NotBeNull();
        rebuiltTool.MultimodalContent.Should().HaveCount(2);
        rebuiltTool.MultimodalContent![1].ImageUrl!.Url.Should().Be("data:image/png;base64,CCCC");
    }

    /// <summary>
    /// 回归：步骤清单与当前任务目标在同一步骤首轮请求中是两条独立 user。
    /// 对账必须原样保留为两条历史条目，不能在步骤推进、从历史重建请求时合并，
    /// 否则该位置的前缀会从“步骤清单”变成“步骤清单 + 任务目标”，导致 Prefix Cache 从该处断裂。
    /// </summary>
    [Fact]
    public void Sync_InjectedUsersFollowedByToolRounds_StaySeparateAndPreservePrefix()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage(
            "移交编辑",
            null,
            new List<ToolCall> { Call("call_handoff", "request_handoff") });
        mgr.AddToolResult("call_handoff", "request_handoff", "HANDOFF_REQUESTED");

        // 模拟 Edit 首步请求：连续两条注入 user，以及每次请求都会重新生成的尾部 system。
        var sent = mgr.BuildApiMessages();
        sent.Add(Msg("user", "步骤清单 1/2"));
        sent.Add(Msg("user", "[当前任务目标] 步骤 1/2"));
        sent.Add(Msg("system", "Edit 模式尾部指令"));

        mgr.SyncSentMessagesToHistory(sent).Should().Be(3,
            "步骤清单与任务目标必须各自落库，尾部 system 只登记");

        // 第一轮工具调用：assistant 与两条 tool 结果插入尾部 system 之前。
        var round1Calls = new List<ToolCall> { Call("call_r1_a"), Call("call_r1_b") };
        mgr.AddAssistantMessage("第一轮工具调用", null, round1Calls);
        mgr.AddToolResult("call_r1_a", "read_file", "r1-a");
        mgr.AddToolResult("call_r1_b", "read_file", "r1-b");

        var round1Messages = new List<ChatApiMessage>
        {
            new() { Role = "assistant", Content = "第一轮工具调用", ToolCalls = round1Calls },
            new() { Role = "tool", ToolCallId = "call_r1_a", Name = "read_file", Content = "r1-a" },
            new() { Role = "tool", ToolCallId = "call_r1_b", Name = "read_file", Content = "r1-b" },
        };
        sent.InsertRange(sent.Count - 1, round1Messages);

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0,
            "已落库的 assistant/tool 必须继续向前匹配，不能整段重复补写");

        // 第二轮工具调用继续追加，验证游标没有因上一轮失配而永久跳到列表末尾。
        var round2Calls = new List<ToolCall> { Call("call_r2_a"), Call("call_r2_b") };
        mgr.AddAssistantMessage("第二轮工具调用", null, round2Calls);
        mgr.AddToolResult("call_r2_a", "read_file", "r2-a");
        mgr.AddToolResult("call_r2_b", "read_file", "r2-b");

        var round2Messages = new List<ChatApiMessage>
        {
            new() { Role = "assistant", Content = "第二轮工具调用", ToolCalls = round2Calls },
            new() { Role = "tool", ToolCallId = "call_r2_a", Name = "read_file", Content = "r2-a" },
            new() { Role = "tool", ToolCallId = "call_r2_b", Name = "read_file", Content = "r2-b" },
        };
        sent.InsertRange(sent.Count - 1, round2Messages);

        mgr.SyncSentMessagesToHistory(sent).Should().Be(0,
            "后续工具轮次也不得因前一次失配而重复进入历史");

        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => m.Role == "user" && m.Content == "步骤清单 1/2").Should().Be(1);
        rebuilt.Count(m => m.Role == "user" && m.Content == "[当前任务目标] 步骤 1/2").Should().Be(1);
        rebuilt.Should().NotContain(m =>
            m.Role == "user" && m.Content != null && m.Content.Contains("---"));
        rebuilt.Count(m => m.Content == "第一轮工具调用").Should().Be(1);
        rebuilt.Count(m => m.Content == "第二轮工具调用").Should().Be(1);
        rebuilt.FindAll(m => m.Role == "tool").Select(m => m.ToolCallId)
            .Should().Equal("call_handoff", "call_r1_a", "call_r1_b", "call_r2_a", "call_r2_b");
    }

    /// <summary>
    /// 历史写入侧不变量：即使对账收到一段错序 tool 结果，也不能把它补写进历史，
    /// 否则下一次从历史重建请求时会再次形成“tool 无前置 assistant(tool_calls)”的 HTTP 400。
    /// </summary>
    [Fact]
    public void Sync_DoesNotAppendToolResultAfterConversationContinues()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage(
            null,
            null,
            new List<ToolCall> { Call("call_r1", "read_file") });

        var sent = mgr.BuildApiMessages();
        sent.Add(Msg("user", "对话继续"));
        sent.Add(new ChatApiMessage
        {
            Role = "tool",
            ToolCallId = "call_r1",
            Name = "read_file",
            Content = "迟到的旧工具结果",
        });

        mgr.SyncSentMessagesToHistory(sent).Should().Be(1,
            "中间 user 可正常补写，但之后的迟到 tool 必须被拒绝");
        mgr.GetFullContext().Should().NotContain(m =>
            m.Role == "tool" && m.Content == "迟到的旧工具结果");
    }

    [Fact]
    public void Sync_StructuralPrefix_IsNotRecordedAsHistory()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        var sent = mgr.BuildApiMessages();   // 含稳定前缀与动态块的正常请求
        mgr.SyncSentMessagesToHistory(sent).Should().Be(0,
            "结构性前缀由字段重建，不应被当成脱节消息补写");

        // 用户内容仍在（带落库前缀），且未被重复登记
        var rebuilt = mgr.BuildApiMessages();
        rebuilt.Count(m => m.Role == "user").Should().Be(1);
        rebuilt.Count(m => (m.Content ?? "").Contains("原始提问")).Should().Be(1);
    }

    [Fact]
    public void Sync_DoesNotInventNewTurns()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.TurnCount.Should().Be(1);

        mgr.SyncSentMessagesToHistory(RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("user", "[当前任务目标] Edit 步骤提示")));

        mgr.TurnCount.Should().Be(1, "步骤提示属于当前轮，不得凭空新增轮次");
    }

    // ── 不变量 2：一次性子任务不得落库 ──

    [Fact]
    public void SubTaskPromptBuild_DoesNotTouchHistory()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("原始回答");

        int before = mgr.MessageCount;
        mgr.BuildApiMessagesWithSubTaskPrompt("记忆判定指令", "记忆管理助手提示");

        mgr.MessageCount.Should().Be(before, "子任务只构建请求，绝不写历史");
    }

    [Fact]
    public void SubTaskPromptTail_IsAbsentFromNextRequest()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("原始回答");

        var sent = mgr.BuildApiMessagesWithSubTaskPrompt("记忆判定指令", "记忆管理助手提示");
        // 子任务确实把两条尾提示发出去了
        sent.Should().Contain(m => m.Content == "记忆判定指令");
        sent.Should().Contain(m => m.Content == "记忆管理助手提示");

        var next = mgr.BuildApiMessages();
        next.Should().NotContain(m => m.Content == "记忆判定指令",
            "子任务提示词不得出现在下一轮主流程请求中");
        next.Should().NotContain(m => m.Content == "记忆管理助手提示");
    }

    [Fact]
    public void SubTaskAssistantResult_DoesNotLeakIntoHistory()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("原始回答");

        mgr.BuildApiMessagesWithSubTaskPrompt("记忆判定指令", "记忆管理助手提示");
        // 子任务如果不落库，其返回结果也不应出现在历史里
        var next = mgr.BuildApiMessages();

        next.Should().NotContain(m => (m.Content ?? "").StartsWith("{\"scope\""));
    }

    [Fact]
    public void GetFullContext_ExcludesNonReplayedScaffolding()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");

        mgr.SyncSentMessagesToHistory(RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", "尾部行为指令")));

        var saved = mgr.GetFullContext();
        saved.Should().NotContain(m => m.Content == "尾部行为指令",
            "只登记不重放的尾部提示不应写入会话持久化，否则重启后会被当成历史重放");
    }

    // ── 恢复语义 ──

    [Fact]
    public void RestoreFullContext_StepPrompt_DoesNotBecomeNewTurn()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.SyncSentMessagesToHistory(RequestWith(mgr, 
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("user", "[当前任务目标] Edit 步骤提示")));

        var restored = new ConversationContextManager();
        restored.RestoreFullContext(mgr.GetFullContext());

        restored.TurnCount.Should().Be(1, "步骤提示带「当前任务目标」前缀，恢复后不应算作独立轮次");
    }

    [Fact]
    public void RestoreFullContext_MultimodalOnlyUser_StillCountsAsTurn()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage(
            string.Empty,
            new List<ChatContentPart>
            {
                new()
                {
                    Type = "image_url",
                    ImageUrl = new ChatImageUrl { Url = "data:image/png;base64,AAAA" },
                },
            });

        var restored = new ConversationContextManager();
        restored.RestoreFullContext(mgr.GetFullContext());

        restored.TurnCount.Should().Be(1, "纯图片轮次仍是真实用户轮次");
    }

    // ── volatile 快照去重 ──

    [Fact]
    public void HasVolatileSnapshotInCurrentTurn_TrueAfterPersistingSnapshot()
    {
        var mgr = new ConversationContextManager();
        mgr.SetSolutionPath(@"C:\proj");
        mgr.AddUserMessage("原始提问");

        string? block = mgr.BuildVolatileContextBlock();
        block.Should().NotBeNull();

        mgr.PersistCurrentVolatileSnapshot().Should().BeTrue();
        mgr.HasVolatileSnapshotInCurrentTurn(block).Should().BeTrue();
    }

    [Fact]
    public void HasVolatileSnapshotInCurrentTurn_IsTypeBased_SameTurnOnly()
    {
        var mgr = new ConversationContextManager();
        mgr.SetSolutionPath(@"C:\proj");
        mgr.AddUserMessage("原始提问");
        mgr.PersistCurrentVolatileSnapshot();

        // 判重不再逐字比较：IDE Context 含 Active File / Cursor，每次文本都不同，
        // 同轮只要已有 volatile 快照即视为「已有」
        mgr.HasVolatileSnapshotInCurrentTurn("完全不同的内容").Should().BeTrue();
        mgr.HasVolatileSnapshotInCurrentTurn(null).Should().BeFalse();

        // 进入新一轮（先落 assistant，避免连续 user 被写时合并）后不再命中原轮次快照
        mgr.AddAssistantMessage("回答");
        mgr.AddUserMessage("下一轮提问");
        mgr.HasVolatileSnapshotInCurrentTurn("完全不同的内容").Should().BeFalse();
    }

    [Fact]
    public void Sync_RepeatedTailStepPrompt_IsNotAppendedAgain()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("第一轮回答");

        // 第一轮工具循环：请求尾部追加了步骤提示 → 首次出现，正常落库
        var sent1 = RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("assistant", "第一轮回答"),
            Msg("user", "[当前任务目标] 步骤提示"));
        mgr.SyncSentMessagesToHistory(sent1).Should().Be(1, "首次出现的步骤提示应落库");

        // 第二轮工具循环：中间多了一条 assistant，尾部再次追加同一条步骤提示
        mgr.AddAssistantMessage("中间输出");
        var sent2 = RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("assistant", "第一轮回答"),
            Msg("user", "[当前任务目标] 步骤提示"),
            Msg("assistant", "中间输出"),
            Msg("user", "[当前任务目标] 步骤提示"));
        mgr.SyncSentMessagesToHistory(sent2).Should().Be(0,
            "同内容步骤提示已在历史中，不得再补一条");

        mgr.GetFullContext().Count(m => (m.Content ?? string.Empty).Contains("步骤提示"))
            .Should().Be(1, "同一轮多次工具循环请求只能留下一条步骤提示");
    }

    [Fact]
    public void Sync_WhitespaceOnlyUserMessage_IsNotRecorded()
    {
        var mgr = new ConversationContextManager();
        mgr.AddUserMessage("原始提问");
        mgr.AddAssistantMessage("回答");

        mgr.SyncSentMessagesToHistory(RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("assistant", "回答"),
            Msg("user", "   "))).Should().Be(0, "仅含空白的占位 user 不应落库");

        mgr.GetFullContext().Should().NotContain(m => string.IsNullOrWhiteSpace(m.Content));
    }

    [Fact]
    public void Sync_SecondVolatileSnapshotInSameTurn_IsNotAppended()
    {
        var mgr = new ConversationContextManager();
        mgr.SetSolutionPath(@"C:\proj");
        mgr.AddUserMessage("原始提问");

        // 用真实 volatile 块拼装，避开本地化语言差异；文本变化模拟 Active File / Cursor 变动
        string blockA = mgr.BuildVolatileContextBlock()!;
        blockA.Should().NotBeNullOrWhiteSpace();
        string blockB = blockA + "\n\n[IDE Context]\nActive File: 变化后的文件.cs";

        mgr.SyncSentMessagesToHistory(RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", blockA),
            Msg("user", "[当前任务目标] Edit 步骤提示")));

        mgr.GetFullContext().Count(m => m.Content == blockA).Should().Be(1, "首份 volatile 块应落库并参与回放");

        // 同一轮内文本变化后的第二份 volatile 块：不应再补写
        mgr.SyncSentMessagesToHistory(RequestWith(mgr,
            Msg("user", "[本轮用户需求] 原始提问"),
            Msg("system", blockB),
            Msg("user", "[当前任务目标] Edit 步骤提示"))).Should().Be(0,
            "同轮已有 volatile 快照，不应再补写第二份");

        mgr.GetFullContext().Should().NotContain(m => m.Content == blockB,
            "第二份 volatile 块不得进入历史，避免中段堆积多份不同内容的 system 块");
    }
}
