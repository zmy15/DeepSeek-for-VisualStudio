namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 单测：ConversationContextManager.BuildApiMessagesWithSubTaskPrompt ——
/// 「完整上下文快照 + 子任务尾部（[user 提示][system 指令]）」的统一组装。
/// </summary>
public class ConversationContextManagerSubTaskPromptTests
{
    [Fact]
    public void BuildApiMessagesWithSubTaskPrompt_TailIsSystem_ReplacesTailAndKeepsSignature()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("你好");
        manager.AddCustomMessage("system", "尾部 system 提示");

        var before = manager.BuildApiMessages();
        // net472 无 System.Index，不能用 ^n 索引语法，改用显式 Count 索引
        before[before.Count - 1].Role.Should().Be("system");

        var result = manager.BuildApiMessagesWithSubTaskPrompt("子任务提示", "子任务指令");

        // 原末尾 system 被替换：长度 +1，尾部两条恒为 [user][system]
        result.Should().HaveCount(before.Count + 1);
        result[result.Count - 2].Role.Should().Be("user");
        result[result.Count - 2].Content.Should().Be("子任务提示");
        result[result.Count - 1].Role.Should().Be("system");
        result[result.Count - 1].Content.Should().Be("子任务指令");

        // 被替换的原末尾 system 不再存在；其余原消息完整保留且顺序不变
        result.Should().NotContain(m => m.Content == "尾部 system 提示");
        for (int i = 0; i < before.Count - 1; i++)
        {
            result[i].Role.Should().Be(before[i].Role);
            result[i].Content.Should().Be(before[i].Content);
        }
    }

    [Fact]
    public void BuildApiMessagesWithSubTaskPrompt_TailIsNotSystem_AppendsUserAndSystem()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("你好");
        manager.AddAssistantMessage("你好，有什么可以帮助你的？");

        var before = manager.BuildApiMessages();
        before[before.Count - 1].Role.Should().Be("assistant");

        var result = manager.BuildApiMessagesWithSubTaskPrompt("子任务提示", "子任务指令");

        // 末尾非 system：追加两条，尾部签名恒为 [user][system]
        result.Should().HaveCount(before.Count + 2);
        result[result.Count - 2].Role.Should().Be("user");
        result[result.Count - 2].Content.Should().Be("子任务提示");
        result[result.Count - 1].Role.Should().Be("system");
        result[result.Count - 1].Content.Should().Be("子任务指令");

        // 原上下文所有消息完整保留且顺序不变（快照未被副作用污染）
        for (int i = 0; i < before.Count; i++)
        {
            result[i].Role.Should().Be(before[i].Role);
            result[i].Content.Should().Be(before[i].Content);
        }
    }

    [Fact]
    public void BuildSubTaskSharedPrefix_MatchesFullHistoryWithoutTail()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("你好");
        manager.AddAssistantMessage("回答");

        var full = manager.BuildApiMessages();
        var shared = manager.BuildSubTaskSharedPrefix();

        // 共享前缀即完整历史，不含任何子任务尾提示
        shared.Should().HaveCount(full.Count);
        for (int i = 0; i < full.Count; i++)
        {
            shared[i].Role.Should().Be(full[i].Role);
            shared[i].Content.Should().Be(full[i].Content);
        }
    }

    [Fact]
    public void BuildSubTaskMessagesFromPrefix_TwoSubtasksShareSamePrefixWithDifferentTails()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("你好");
        manager.AddAssistantMessage("回答");

        var shared = manager.BuildSubTaskSharedPrefix();
        var fold = manager.BuildSubTaskMessagesFromPrefix(shared, "折叠提示", "折叠指令");
        var memory = manager.BuildSubTaskMessagesFromPrefix(shared, "记忆提示", "记忆指令");

        // 并发两路共享同一前缀：前缀逐条一致，长度只多出各自的两条尾提示
        fold.Should().HaveCount(shared.Count + 2);
        memory.Should().HaveCount(shared.Count + 2);
        for (int i = 0; i < shared.Count; i++)
        {
            fold[i].Role.Should().Be(shared[i].Role);
            fold[i].Content.Should().Be(shared[i].Content);
            memory[i].Role.Should().Be(shared[i].Role);
            memory[i].Content.Should().Be(shared[i].Content);
        }

        // 尾部签名恒为 [user][system]，且两路提示各自独立
        fold[fold.Count - 2].Role.Should().Be("user");
        fold[fold.Count - 2].Content.Should().Be("折叠提示");
        fold[fold.Count - 1].Role.Should().Be("system");
        fold[fold.Count - 1].Content.Should().Be("折叠指令");

        memory[memory.Count - 2].Role.Should().Be("user");
        memory[memory.Count - 2].Content.Should().Be("记忆提示");
        memory[memory.Count - 1].Role.Should().Be("system");
        memory[memory.Count - 1].Content.Should().Be("记忆指令");
    }

    [Fact]
    public void BuildSubTaskMessagesFromPrefix_DeepCopiesPrefixSoSiblingsAreIsolated()
    {
        var manager = new ConversationContextManager();
        manager.AddUserMessage("你好");
        manager.AddAssistantMessage("回答");

        var shared = manager.BuildSubTaskSharedPrefix();
        int prefixCount = shared.Count;

        var fold = manager.BuildSubTaskMessagesFromPrefix(shared, "折叠提示", "折叠指令");
        var memory = manager.BuildSubTaskMessagesFromPrefix(shared, "记忆提示", "记忆指令");

        // 共享前缀列表本身不会被追加尾提示
        shared.Should().HaveCount(prefixCount);

        // 深拷贝：修改一方不影响共享前缀与另一路（并发互不干扰）
        fold[0].Should().NotBeSameAs(shared[0]);
        fold[0].Should().NotBeSameAs(memory[0]);

        fold[0].Content = "被改写";
        memory[0].Content.Should().NotBe("被改写");
        shared[0].Content.Should().NotBe("被改写");
    }
}
