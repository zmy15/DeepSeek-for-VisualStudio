using System;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.View;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 会话重命名的回归测试（issue #151：自定义对话名称）。
/// <para>
/// 用户手动命名后，名称必须稳定保留：规范化只做必要修剪并限制长度；
/// 空白输入视为取消（不得把标题清空，否则会话退回「未命名」并被自动标题覆盖）；
/// 旧版默认标题迁移也不得抹掉用户恰好命名的默认文案。
/// </para>
/// </summary>
public class SessionRenameTests
{
    [Fact]
    public void NormalizeUserSessionTitle_TrimsQuotesAndKeepsFirstLineOnly()
    {
        // 去掉首尾空白与引号，只取第一行，并截断到上限，保证写入的标题可直接用于展示与持久化。
        DeepSeekChatControl.NormalizeUserSessionTitle("  \"重构认证模块\"  \n第二行内容")
            .Should().Be("重构认证模块");

        string overlong = new string('长', 120);
        DeepSeekChatControl.NormalizeUserSessionTitle(overlong)
            .Should().HaveLength(80, "超长名称统一截断到上限，避免污染持久化与列表显示");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeUserSessionTitle_RejectsBlankInput(string? rawTitle)
    {
        // 空白输入返回空串，调用方据此取消改名：不得把标题写成空值，
        // 否则会话退回「未命名」，下一轮会被自动标题重新覆盖。
        DeepSeekChatControl.NormalizeUserSessionTitle(rawTitle).Should().BeEmpty();
    }

    [Fact]
    public void MigrateLegacyDefaultTitles_KeepsUserRenamedDefaultText()
    {
        // 用户手动命名的会话即使恰好等于「新对话」默认文案，也不得被迁移清理；
        // 未打标记的旧数据仍按原规则还原为空标题。
        var container = new SessionsContainer
        {
            Sessions =
            {
                new ChatSession { Title = "新对话", IsUserRenamed = true },
                new ChatSession { Title = "新对话" },
            },
        };

        ChatPersistenceService.MigrateLegacyDefaultTitles(container);

        container.Sessions[0].Title.Should().Be("新对话");
        container.Sessions[1].Title.Should().BeEmpty();
    }
}
