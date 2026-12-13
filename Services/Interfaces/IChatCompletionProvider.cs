using DeepSeek_v4_for_VisualStudio.Models;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 对话补全 Provider 的协议无关边界。
    /// 当前由 OpenAI-compatible / DeepSeek 实现；Anthropic 与 Responses API 后续按此接口接入。
    /// </summary>
    public interface IChatCompletionProvider : IDisposable
    {
        /// <summary>Provider 标识，例如 DeepSeek 或 OpenAI-compatible。</summary>
        string ProviderId { get; }

        /// <summary>当前 Provider 使用的线上协议（OpenAI Chat / Anthropic Messages / OpenAI Responses）。</summary>
        ApiProtocol Protocol { get; }

        /// <summary>最近一次 API 调用的 Usage 信息。</summary>
        DeepSeekUsage? LastUsage { get; }

        /// <summary>最近一次 Chat 调用实际发送的消息快照。</summary>
        IReadOnlyList<ChatApiMessage>? LastSentMessages { get; }

        /// <summary>
        /// 一次请求完成（含流自然结束）后触发。
        /// UI 据此刷新上下文长度与 Token 统计，不必关心具体协议实现。
        /// </summary>
        event Action? RequestCompleted;

        /// <summary>累计 Cache 命中 token 数。</summary>
        long TotalCacheHitTokens { get; }

        /// <summary>累计 Cache 未命中 token 数。</summary>
        long TotalCacheMissTokens { get; }

        /// <summary>累计 Prompt token 数。</summary>
        long TotalPromptTokens { get; }

        /// <summary>累计 Completion token 数。</summary>
        long TotalCompletionTokens { get; }

        /// <summary>累计 Cache 命中率（0.0 ~ 1.0）。</summary>
        double TotalCacheHitRate { get; }

        /// <summary>前缀缓存稳定性管理器。</summary>
        PrefixCacheManager? PrefixCache { get; set; }

        /// <summary>当前 API Base URL。</summary>
        string BaseUrl { get; }

        /// <summary>当前模型标识。</summary>
        string CurrentModel { get; }

        /// <summary>当前端点是否具备视觉能力。</summary>
        bool CurrentIsVision { get; }

        /// <summary>当前是否为自定义端点。</summary>
        bool CurrentIsCustom { get; }

        /// <summary>重置累计统计。</summary>
        void ResetAccumulatedStats();

        /// <summary>
        /// 对当前累计值拍摄快照，供后续用 <see cref="GetCacheDelta"/> 计算单轮增量。
        /// </summary>
        void TakeCacheSnapshot();

        /// <summary>
        /// 获取自上次快照以来的 Cache / Token 增量（命中、未命中、prompt、completion）。
        /// </summary>
        (long Hit, long Miss, long Prompt, long Completion) GetCacheDelta();

        /// <summary>从持久化数据恢复累计统计。</summary>
        void RestoreAccumulatedStats(
            long hitTokens,
            long missTokens,
            long promptTokens,
            long completionTokens,
            double costYuan,
            double costUsd);

        /// <summary>运行时更新模型。</summary>
        void UpdateModel(string model);

        /// <summary>运行时更新 API Key。</summary>
        void UpdateApiKey(string apiKey);

        /// <summary>运行时更新 API Base URL。</summary>
        void UpdateBaseUrl(string? baseUrl);

        /// <summary>
        /// 运行期配置思考能力与思考强度。
        /// 各协议自行决定映射方式（DeepSeek 写 thinking 参数、Anthropic 换算 budget_tokens、
        /// Responses 写 reasoning.effort），不支持思考的协议可忽略。
        /// </summary>
        /// <param name="enabled">是否启用思考。</param>
        /// <param name="reasoningEffort">思考强度（low / medium / high），可为 null。</param>
        void ConfigureThinking(bool enabled, string? reasoningEffort = "high");

        /// <summary>运行时一次性应用端点配置。</summary>
        void UpdateEndpoint(DeepSeekEndpointConfig config);

        /// <summary>
        /// 流式聊天调用。requestConversationTitle 仅由 DeepSeek 官方端点消费，
        /// 用于在会话首条主对话请求中顺带生成 title。
        /// </summary>
        IAsyncEnumerable<string> ChatStreamAsync(
            IEnumerable<ChatApiMessage> messages,
            List<ToolDefinition>? tools = null,
            CancellationToken cancellationToken = default,
            int? maxTokens = null,
            string? toolChoice = null,
            double? temperature = null,
            string? model = null,
            bool? thinkingEnabled = null,
            bool requestConversationTitle = false);

        /// <summary>非流式完整调用。</summary>
        Task<string> CompleteAsync(
            IEnumerable<ChatApiMessage> messages,
            CancellationToken cancellationToken = default);

        /// <summary>验证 API Key 是否有效。</summary>
        Task<string?> ValidateApiKeyAsync();
    }
}
