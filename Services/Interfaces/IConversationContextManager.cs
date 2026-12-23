using DeepSeek_v4_for_VisualStudio.Models;
using System.Collections.Generic;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 统一上下文管理器接口 — 负责多轮对话历史的存储、拼接与 Token 预算管理。
    /// </summary>
    public interface IConversationContextManager
    {
        // ── 属性 ──
        int TokenBudget { get; set; }
        int AutoTrimTurns { get; set; }
        int TurnCount { get; }
        int MessageCount { get; }
        int EstimatedTokens { get; }
        bool IsEmpty { get; }
        double UsageRatio { get; }
        double UsagePercent { get; }
        bool HasMemoryContext { get; }

        // ── 系统/上下文设置 ──
        void SetSystemPrompt(string? prompt);
        void SetSolutionPath(string? solutionPath);
        void SetSkillContext(string? skillContext);
        void SetMemoryContext(string? memoryContext);
        void SetActiveFileTracker(IActiveFileTracker? tracker);
        void SetWorkspaceRoot(string? workspaceRoot);

        // ── 前缀冻结（v1.1.9 前缀缓存优化）──
        /// <summary>
        /// 冻结系统提示词为不可变前缀。调用后 messages[0] 在整个会话期间保持不变。
        /// </summary>
        void FreezeSystemPrompt();

        /// <summary>
        /// 解除系统提示词的冻结状态（只置空固定前缀，不清会话历史）。
        /// 用于会话恢复后重建前缀：<see cref="Restore"/> 会带回旧的固定前缀却不会带回
        /// system prompt 原文，若不解冻，后续 <see cref="SetSystemPrompt"/> 会被冻结守卫忽略，
        /// 随后的 <see cref="FreezeSystemPrompt"/> 便用空的 system prompt 重建出残缺前缀。
        /// </summary>
        void ResetFrozenSystemPrompt();

        /// <summary>
        /// 获取已冻结的系统提示词（null = 尚未冻结）。
        /// </summary>
        string? GetFixedSystemPrompt();

        // ── 消息管理 ──
        void AddUserMessage(string content);
        void AddUserMessage(string content, List<ChatContentPart>? multimodalContent);
        void AddAssistantMessage(string? content, string? reasoningContent = null, List<ToolCall>? toolCalls = null);
        /// <summary>添加纯文本工具调用结果。</summary>
        void AddToolResult(string toolCallId, string toolName, string result);

        /// <summary>添加工具调用结果；视觉工具可同时保存文本与图片等内容块。</summary>
        void AddToolResult(string toolCallId, string toolName, string result, List<ChatContentPart>? multimodalContent);
        void AddCustomMessage(string role, string content, int turnIndex = -1);

        // ── 上下文获取 ──
        List<ChatApiMessage> BuildApiMessages();
        List<ChatApiMessage> BuildContextPrefix();
        List<ChatApiMessage> BuildApiMessagesRecentTurns(int maxTurns);
        string GetDebugSummary();

        /// <summary>
        /// 将「本次实际发出的消息列表」与内部历史对账，把主流程脱节消息补写进 <c>_entries</c>。
        /// 保证主流程发出过的内容不缺失；一次性子任务（记忆/润色等）不得调用本方法。
        /// </summary>
        /// <param name="sentMessages">实际发送给 API 的消息列表（清洗后的最终版本）。</param>
        /// <returns>补写的条目数。</returns>
        int SyncSentMessagesToHistory(IReadOnlyList<ChatApiMessage> sentMessages);

        /// <summary>
        /// 判断当前轮次是否已存在内容相同的 volatile 快照（供请求构建器去重，避免同轮重复注入）。
        /// </summary>
        bool HasVolatileSnapshotInCurrentTurn(string? volatileBlock);

        /// <summary>
        /// 构建易变上下文块（Working Set + IDE 实时态）。
        /// 这些内容在同一会话内可能每轮都变，应放在消息数组末尾以保护前缀缓存。
        /// 与 BuildDynamicContextBlock() 分离：后者包含稳定的压缩摘要与记忆，
        /// 始终占据 messages[2] 固定位置。
        /// </summary>
        string? BuildVolatileContextBlock();
        bool PersistCurrentVolatileSnapshot();

        // ── Token 估算校准 ──
        /// <summary>
        /// 使用 API 返回的实际 prompt_tokens 校准本地字符级估算。
        /// 应在每次 Chat API 调用完成后调用，以逐步修正估算偏差。
        /// </summary>
        /// <param name="actualPromptTokens">API usage 中的实际 prompt_tokens</param>
        void CalibrateFromApiUsage(long actualPromptTokens);

        // ── 快照与生命周期 ──
        /// <summary>
        /// 导出当前会话的完整快照：条目、压缩摘要、游标与会话级上下文配置。
        /// 快照是持久化与跨会话恢复的唯一载体。
        /// </summary>
        /// <param name="treeDataJson">对话分支树的序列化 JSON；由界面层传入，使树与历史来自同一次导出。</param>
        /// <returns>可持久化的快照实例。</returns>
        SessionHistorySnapshot ExportSnapshot(string? treeDataJson = null);

        /// <summary>
        /// 用快照整体恢复会话状态。
        /// 条目按原样还原，保留条目 ID、轮次号与重放标记，无需再按内容猜测轮次。
        /// </summary>
        /// <param name="snapshot">由 <see cref="ExportSnapshot"/> 或旧格式迁移产出的快照。</param>
        void Restore(SessionHistorySnapshot snapshot);

        /// <summary>一次性重置会话状态（取代逐字段手工清空，避免新增字段遗漏清理）。</summary>
        void Reset();
    }
}
