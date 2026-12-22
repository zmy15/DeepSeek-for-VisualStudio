using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// 会话标签与分组规则的纯函数测试。
/// <para>
/// 覆盖三个核心行为：标签规范化（去空白、去重、截断）、分组规范化与标签匹配、
/// 以及按分组折叠与标签筛选的扁平行投影（分组顺序、当前会话置顶、折叠只留标题行）。
/// </para>
/// </summary>
public class SessionLabelRulesTests
{
    [Fact]
    public void NormalizeTags_TrimsDeduplicatesAndTruncates()
    {
        // 输入含首尾空白、大小写变体、空项、制表符与超长项：
        // 期望去空白后忽略大小写去重（保留首次写法）、空白项被丢弃、超长截断到上限。
        var tags = SessionLabelRules.NormalizeTags(new[]
        {
            "  a  ", "A", "", "   ", "b\tc", new string('x', 30),
        });

        tags.Should().HaveCount(3);
        tags[0].Should().Be("a");
        tags[1].Should().Be("b c");
        tags[2].Should().Be(new string('x', SessionLabelRules.MaxLabelLength));

        // null 输入必须返回空列表而不是 null，调用方不必再做空判断。
        SessionLabelRules.NormalizeTags(null).Should().NotBeNull().And.BeEmpty();

        // 数量上限：超过上限的标签被丢弃，避免列表项标签区无限增长。
        var many = Enumerable.Range(0, 12).Select(i => $"t{i}").ToList();
        SessionLabelRules.NormalizeTags(many).Should().HaveCount(SessionLabelRules.MaxTagCount);
    }

    [Fact]
    public void NormalizeGroup_And_ContainsTag()
    {
        // 控制字符（换行/制表）折叠为单空格；纯空白与 null 都归一为「未分组」。
        SessionLabelRules.NormalizeGroup("  a\r\nb\tc  ").Should().Be("a b c");
        SessionLabelRules.NormalizeGroup("   ").Should().BeNull();
        SessionLabelRules.NormalizeGroup(null).Should().BeNull();
        SessionLabelRules.NormalizeFilterTag("").Should().BeNull();

        var withTag = new ChatSession { Tags = new List<string> { "a" } };

        // 筛选标签为空白表示「全部」，任何会话都命中。
        SessionLabelRules.ContainsTag(withTag, null).Should().BeTrue();

        // 匹配忽略大小写并先做规范化。
        SessionLabelRules.ContainsTag(withTag, "  A ").Should().BeTrue();

        // 没有标签的会话只有「全部」能命中。
        var withoutTag = new ChatSession { Tags = null };
        SessionLabelRules.ContainsTag(withoutTag, "a").Should().BeFalse();
    }

    [Fact]
    public void BuildRows_OrdersGroupsFiltersAndCollapses()
    {
        var t0 = new DateTime(2026, 1, 1, 9, 0, 0);

        var s1 = new ChatSession { Group = "工作", LastActiveAt = t0.AddMinutes(1), Tags = new List<string> { "a" } };
        var s2 = new ChatSession { Group = "工作", LastActiveAt = t0.AddMinutes(2), Tags = new List<string>() };
        var s3 = new ChatSession { Group = null, LastActiveAt = t0.AddMinutes(3), Tags = new List<string> { "a" } };
        var s4 = new ChatSession { Group = "个人", LastActiveAt = t0.AddMinutes(4), Tags = new List<string> { "b" } };
        var sessions = new List<ChatSession> { s1, s2, s3, s4 };

        // 无筛选无折叠：具名分组按名称升序（个人 → 工作），组内当前会话 s2 置顶，
        // 「未分组」标题行固定排在最后。
        var rows = SessionLabelRules.BuildRows(sessions, s2.Id, null, null);

        rows.Select(r => r.IsGroupHeader).Should().Equal(true, false, true, false, false, true, false);
        rows[0].GroupName.Should().Be("个人");
        rows[1].Session.Should().BeSameAs(s4);
        rows[2].GroupName.Should().Be("工作");
        rows[3].Session.Should().BeSameAs(s2);
        rows[4].Session.Should().BeSameAs(s1);
        rows[5].GroupName.Should().BeNull();
        rows[6].Session.Should().BeSameAs(s3);

        // 按标签 "a" 筛选：只剩 s1、s3；「个人」组没有命中会话，不应留下空标题行。
        var filtered = SessionLabelRules.BuildRows(sessions, s2.Id, "a", null);

        filtered.Where(r => !r.IsGroupHeader)
            .Select(r => r.Session!.Id)
            .Should().Equal(s1.Id, s3.Id);
        filtered.Any(r => r.GroupName == "个人").Should().BeFalse();

        // 折叠「工作」组：该组只留标题行，不产出 s1/s2 会话行；其余组照常展开。
        var collapsed = SessionLabelRules.BuildRows(
            sessions,
            s2.Id,
            null,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "工作" });

        collapsed.Count(r => r.IsGroupHeader && r.GroupName == "工作").Should().Be(1);
        collapsed.Any(r => !r.IsGroupHeader && (r.Session!.Id == s1.Id || r.Session!.Id == s2.Id))
            .Should().BeFalse();
        collapsed.Any(r => !r.IsGroupHeader && r.Session!.Id == s4.Id).Should().BeTrue();
        collapsed.Any(r => !r.IsGroupHeader && r.Session!.Id == s3.Id).Should().BeTrue();
    }
}
