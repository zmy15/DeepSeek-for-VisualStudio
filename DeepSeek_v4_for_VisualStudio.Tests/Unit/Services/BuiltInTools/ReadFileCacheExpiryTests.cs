using System.Collections.Concurrent;
using System.Text.Json;
using DeepSeek_v4_for_VisualStudio.Services.BuiltInTools;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services.BuiltInTools;

/// <summary>
/// 文件读取缓存过期判定测试：验证「同分支按轮数过期」「跨分支直接过期」「无分支键回退纯轮数」三类语义。
/// </summary>
public class ReadFileCacheExpiryTests
{
    /// <summary>构造 read_file 工具参数（仅 filePath）。</summary>
    private static Dictionary<string, JsonElement> Args(string filePath)
    {
        var args = new Dictionary<string, JsonElement>();
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { filePath }));
        foreach (var prop in doc.RootElement.EnumerateObject())
            args[prop.Name] = prop.Value.Clone();
        return args;
    }

    /// <summary>同分支内轮数差达到阈值 → 判定过期并刷新条目轮次与分支键。</summary>
    [Fact]
    public async Task ReadFileTool_SameBranch_RoundThresholdReached_ExpiresCache()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rf_expiry_{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "alpha\nbeta");
        try
        {
            var cache = new ConcurrentDictionary<string, FileReadCacheEntry>();
            var tool = new ReadFileTool(cache) { BranchKey = "branch-1", RoundThreshold = 10, CurrentRound = 1 };

            await tool.ExecuteAsync(Args(path), null);   // 首次读取：写入条目（轮次 1、分支 branch-1）
            tool.CurrentRound = 11;                       // 同分支，轮数差 10 达到阈值

            string result = await tool.ExecuteAsync(Args(path), null);

            // 过期路径不走缓存命中（命中结果带 cached="true" 标记）
            result.Should().NotContain("cached=\"true\"");
            cache[path].LastReadRound.Should().Be(11);
            cache[path].BranchKey.Should().Be("branch-1");
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>分支切换后读取同一文件 → 即使轮次很小也直接视为过期。</summary>
    [Fact]
    public async Task ReadFileTool_BranchSwitched_ExpiresCacheImmediately()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rf_expiry_{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "alpha\nbeta");
        try
        {
            var cache = new ConcurrentDictionary<string, FileReadCacheEntry>();
            var tool = new ReadFileTool(cache) { BranchKey = "branch-1", RoundThreshold = 10, CurrentRound = 1 };

            await tool.ExecuteAsync(Args(path), null);   // 在 branch-1 写入缓存条目

            // 分支切换：轮次仍很小（1），但所属分支已变为 branch-2
            tool.BranchKey = "branch-2";

            string result = await tool.ExecuteAsync(Args(path), null);

            result.Should().NotContain("cached=\"true\"");
            cache[path].BranchKey.Should().Be("branch-2");
            cache[path].LastReadRound.Should().Be(1);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>无分支键（旧快照/未同步场景）→ 回退纯轮数判定。</summary>
    [Fact]
    public async Task ReadFileTool_NullBranchKey_FallsBackToRoundThreshold()
    {
        string path = Path.Combine(Path.GetTempPath(), $"rf_expiry_{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, "alpha\nbeta");
        try
        {
            var cache = new ConcurrentDictionary<string, FileReadCacheEntry>();
            var tool = new ReadFileTool(cache) { RoundThreshold = 10, CurrentRound = 1 };  // BranchKey 为空

            await tool.ExecuteAsync(Args(path), null);

            // 同轮次再次读取：仍在阈值内 → 命中缓存
            string hit = await tool.ExecuteAsync(Args(path), null);
            hit.Should().Contain("cached=\"true\"");

            // 轮数差达到阈值 → 过期重读
            tool.CurrentRound = 11;
            string expired = await tool.ExecuteAsync(Args(path), null);
            expired.Should().NotContain("cached=\"true\"");
            cache[path].LastReadRound.Should().Be(11);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }
}
