using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    // ======== API 请求模型 ========
    public class DeepSeekChatRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("messages")]
        public List<ChatApiMessage> Messages { get; set; } = new();

        [JsonPropertyName("stream")]
        public bool Stream { get; set; } = true;

        // 思考模式控制 (V4 新参数)
        [JsonPropertyName("thinking")]
        public ThinkingControl? Thinking { get; set; }

        // 推理强度 (V4 新参数, 仅思考模式开启时有效)
        [JsonPropertyName("reasoning_effort")]
        public string? ReasoningEffort { get; set; }

        // ── 跨平台 reasoning 参数形态（参考 CC Switch ReasoningCapabilityConfig）──
        // Qwen/DashScope/SiliconFlow/ModelScope 的思考开关（布尔）
        [JsonPropertyName("enable_thinking")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? EnableThinking { get; set; }

        // MiniMax 的思考开关（布尔）
        [JsonPropertyName("reasoning_split")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ReasoningSplit { get; set; }

        // OpenRouter 的原生 reasoning 对象（reasoning:{effort}）
        [JsonPropertyName("reasoning")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ReasoningObject? Reasoning { get; set; }

        // 最大输出 token 数（用于校验 ping）
        [JsonPropertyName("max_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxTokens { get; set; }

        // OpenAI o-series / GPT-5+ 强制要求此字段而非 max_tokens
        [JsonPropertyName("max_completion_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxCompletionTokens { get; set; }

        // 流式 usage 声明（OpenAI 兼容端点需显式 include_usage 才返回 usage chunk）
        [JsonPropertyName("stream_options")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public StreamOptions? StreamOptions { get; set; }

        // ── 工具调用（MCP / Function Calling） ──
        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ToolDefinition>? Tools { get; set; }

        [JsonPropertyName("tool_choice")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolChoice { get; set; } // "auto" | "none" | "required" | { "type": "function", "function": { "name": "..." } }

        // 严格上游（vLLM/企业网关）拒绝无 tools 时携带此字段，仅显式设置时发送
        [JsonPropertyName("parallel_tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public bool? ParallelToolCalls { get; set; }

        /// <summary>
        /// 采样温度 (0.0 ~ 2.0)。0.0 为确定性输出，适合需要 JSON 格式的场景。
        /// 注意: 思考模式 (thinking=enabled) 下 temperature 参数不生效。
        /// Plan Agent 设计阶段应设置 temperature=0 以确保 JSON 输出稳定。
        /// </summary>
        [JsonPropertyName("temperature")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Temperature { get; set; }

        /// <summary>
        /// DeepSeek 官方 Chat Completions 会话标题开关。
        /// 仅在会话第一次主对话请求中设置，响应会通过 message.title / delta.title 返回。
        /// 参考: https://api-docs.deepseek.com/zh-cn/guides/conversation_title
        /// </summary>
        [JsonPropertyName("title")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ConversationTitleOptions? Title { get; set; }
    }

    /// <summary>DeepSeek 官方会话标题生成开关。</summary>
    public class ConversationTitleOptions
    {
        [JsonPropertyName("enabled")]
        public bool Enabled { get; set; }
    }

    public class ThinkingControl
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "enabled"; // "enabled" 或 "disabled"
    }

    /// <summary>OpenRouter 原生 reasoning 对象: {"effort": "high"}。</summary>
    public class ReasoningObject
    {
        [JsonPropertyName("effort")]
        public string? Effort { get; set; }
    }

    /// <summary>流式 usage 声明: stream_options:{"include_usage":true}。</summary>
    public class StreamOptions
    {
        [JsonPropertyName("include_usage")]
        public bool IncludeUsage { get; set; }
    }

    /// <summary>
    /// 视觉模型 content 数组中的一个内容块。
    /// 只序列化 API 需要的字段，避免额外属性污染请求体。
    /// </summary>
    public class ChatContentPart
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = string.Empty;

        [JsonPropertyName("text")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; set; }

        [JsonPropertyName("image_url")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ChatImageUrl? ImageUrl { get; set; }

        [JsonPropertyName("file")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ChatFilePart? File { get; set; }
    }

    /// <summary>
    /// OpenAI 兼容的 image_url 内容。
    /// </summary>
    public class ChatImageUrl
    {
        [JsonPropertyName("url")]
        public string? Url { get; set; }

        [JsonPropertyName("detail")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Detail { get; set; }

        /// <summary>
        /// 图片的本地来源路径（仅内存，不进 API 请求体也不进持久化 JSON）。
        /// 会话落盘只保存路径，显示/发送时再按路径重新生成 <see cref="Url"/> 的 data URI。
        /// </summary>
        [JsonIgnore]
        public string? LocalPath { get; set; }
    }

    /// <summary>
    /// Files API 文件引用内容块。file_id / file_data 二选一。
    /// </summary>
    public class ChatFilePart
    {
        [JsonPropertyName("file_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FileId { get; set; }

        [JsonPropertyName("file_data")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? FileData { get; set; }

        [JsonPropertyName("filename")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Filename { get; set; }
    }

    // 对话消息（API 格式）
    public class ChatApiMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        /// <summary>
        /// 纯文本消息内容。视觉模型使用 <see cref="MultimodalContent"/> 时，
        /// 此字段仍保留文本副本，方便现有 UI / 日志代码读取。
        /// </summary>
        [JsonIgnore]
        public string? Content { get; set; }

        /// <summary>
        /// 视觉模型使用的 content 块数组。非空时优先级高于 <see cref="Content"/>。
        /// </summary>
        [JsonIgnore]
        public List<ChatContentPart>? MultimodalContent { get; set; }

        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object? ContentPayload
        {
            get
            {
                if (MultimodalContent is { Count: > 0 } parts)
                    return parts;
                return Content;
            }
            set
            {
                Content = null;
                MultimodalContent = null;

                if (value is null)
                    return;

                if (value is JsonElement element)
                {
                    if (element.ValueKind == JsonValueKind.String)
                    {
                        Content = element.GetString();
                    }
                    else if (element.ValueKind == JsonValueKind.Array)
                    {
                        MultimodalContent = JsonSerializer.Deserialize<List<ChatContentPart>>(element.GetRawText());
                    }
                    else if (element.ValueKind == JsonValueKind.Object)
                    {
                        // Persisted content is normally either a string or an array of parts.
                        Content = element.ToString();
                    }
                    return;
                }

                if (value is string text)
                {
                    Content = text;
                    return;
                }

                if (value is IEnumerable<ChatContentPart> enumerableParts)
                {
                    MultimodalContent = enumerableParts.ToList();
                }
            }
        }

        [JsonPropertyName("reasoning_content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ReasoningContent { get; set; }

        // ── 工具调用（MCP / Function Calling） ──
        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ToolCall>? ToolCalls { get; set; }

        [JsonPropertyName("tool_call_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolCallId { get; set; }

        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }
    }

    // ======== 非流式响应模型 ========
    public class DeepSeekChatResponse
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("choices")]
        public List<DeepSeekChoice> Choices { get; set; } = new();

        [JsonPropertyName("usage")]
        public DeepSeekUsage? Usage { get; set; }
    }

    public class DeepSeekChoice
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("message")]
        public DeepSeekMessage? Message { get; set; }

        [JsonPropertyName("delta")]
        public DeepSeekDelta? Delta { get; set; }

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; set; }
    }

    public class DeepSeekMessage
    {
        [JsonPropertyName("role")]
        public string Role { get; set; } = string.Empty;

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        /// <summary>非流式 Chat Completions 响应中的会话标题。</summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; set; }

        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ToolCall>? ToolCalls { get; set; }
    }

    public class DeepSeekDelta
    {
        [JsonPropertyName("role")]
        public string? Role { get; set; }

        [JsonPropertyName("content")]
        public string? Content { get; set; }

        /// <summary>流式 Chat Completions 最后一个 chunk 中的会话标题。</summary>
        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("reasoning_content")]
        public string? ReasoningContent { get; set; }

        [JsonPropertyName("tool_calls")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ToolCallDelta>? ToolCalls { get; set; }
    }

    /// <summary>
    /// OpenAI 兼容的 usage 明细对象（prompt_tokens_details）。
    /// OpenAI / vLLM / SGLang / 部分中转网关把缓存命中量放在 cached_tokens，
    /// 而非 DeepSeek 原生的 prompt_cache_hit_tokens。
    /// </summary>
    public class PromptTokensDetails
    {
        /// <summary>被前缀缓存命中的 prompt token 数。</summary>
        [JsonPropertyName("cached_tokens")]
        public int CachedTokens { get; set; }
    }

    public class DeepSeekUsage
    {
        [JsonPropertyName("prompt_tokens")]
        public int PromptTokens { get; set; }

        [JsonPropertyName("completion_tokens")]
        public int CompletionTokens { get; set; }

        [JsonPropertyName("total_tokens")]
        public int TotalTokens { get; set; }

        // ── Prompt Cache 相关字段（DeepSeek Context Caching 原生命名）──
        [JsonPropertyName("prompt_cache_hit_tokens")]
        public int PromptCacheHitTokens { get; set; }

        [JsonPropertyName("prompt_cache_miss_tokens")]
        public int PromptCacheMissTokens { get; set; }

        // ── OpenAI 语义别名（cached_tokens）──
        /// <summary>
        /// OpenAI 兼容端点的 usage.prompt_tokens_details。
        /// 只发 cached_tokens、不发 prompt_cache_miss_tokens 的端点靠此归一到统一口径。
        /// </summary>
        [JsonPropertyName("prompt_tokens_details")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public PromptTokensDetails? PromptTokensDetails { get; set; }

        // ── 未识别字段兜底（容错网关闭门造车的自定义命名）──
        /// <summary>
        /// 反序列化时未被上面字段消费的其余 usage 字段。
        /// 供 <see cref="EffectiveHitTokens"/> 做宽容匹配，避免字段改名即静默丢失统计。
        /// 序列化（发往 API 的请求）不受影响，因为 usage 只出现在响应中。
        /// </summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtraFields { get; set; }

        /// <summary>
        /// 归一化后的缓存命中 token 数。
        /// 优先 DeepSeek 原生字段，其次 OpenAI 的 cached_tokens，最后宽容扫描未识别字段。
        /// </summary>
        [JsonIgnore]
        public int EffectiveHitTokens
        {
            get
            {
                if (PromptCacheHitTokens > 0) return PromptCacheHitTokens;
                if (PromptTokensDetails?.CachedTokens > 0) return PromptTokensDetails.CachedTokens;
                int? guess = TryReadIntBySuffix("hit_tokens", "cached_tokens");
                return guess ?? 0;
            }
        }

        /// <summary>
        /// 归一化后的缓存未命中 token 数。
        /// 优先 DeepSeek 原生字段；端点只报命中量时用 prompt_tokens - hit 守恒回退，
        /// 避免把未命中量当成 0 从而把命中率虚报成 100%。
        /// </summary>
        [JsonIgnore]
        public int EffectiveMissTokens
        {
            get
            {
                if (PromptCacheMissTokens > 0) return PromptCacheMissTokens;
                int? guess = TryReadIntBySuffix("miss_tokens");
                if (guess.HasValue && guess.Value > 0) return guess.Value;

                // 守恒回退：可缓存总量就是 prompt_tokens
                int hit = EffectiveHitTokens;
                if (PromptTokens > 0 && hit > 0) return Math.Max(0, PromptTokens - hit);
                return 0;
            }
        }

        /// <summary>
        /// 命中量或未命中量是否来自别名/回退推导（而非 DeepSeek 原生字段）。
        /// 供诊断日志标注数据来源，便于排查第三方端点的字段命名差异。
        /// </summary>
        [JsonIgnore]
        public bool UsesCompatCacheFields =>
            PromptCacheHitTokens <= 0 && EffectiveHitTokens > 0
            || PromptCacheMissTokens <= 0 && EffectiveMissTokens > 0;

        /// <summary>
        /// 在未识别字段中按后缀宽容匹配整数（如 foo_hit_tokens / prompt_cached_tokens）。
        /// </summary>
        private int? TryReadIntBySuffix(params string[] suffixes)
        {
            if (ExtraFields == null || ExtraFields.Count == 0) return null;

            foreach (var kv in ExtraFields)
            {
                if (string.IsNullOrEmpty(kv.Key)) continue;
                string key = kv.Key.ToLowerInvariant();
                if (!suffixes.Any(s => key.EndsWith(s, StringComparison.Ordinal))) continue;
                if (kv.Value.ValueKind == JsonValueKind.Number && kv.Value.TryGetInt32(out int n))
                    return n;
            }
            return null;
        }

        /// <summary>
        /// Cache 命中率（0.0 ~ 1.0）。
        /// 分母为可缓存总量（命中 + 未命中）；两者都取不到时返回 0。
        /// </summary>
        [JsonIgnore]
        public double CacheHitRate
        {
            get
            {
                int hit = EffectiveHitTokens;
                int total = hit + EffectiveMissTokens;
                return total > 0 ? (double)hit / total : 0;
            }
        }

        /// <summary>
        /// Cache 命中率百分比字符串，如 "98.5%"。
        /// </summary>
        [JsonIgnore]
        public string CacheHitRatePercent => $"{CacheHitRate * 100:F1}%";
    }

    // ======== 流式响应行 ========
    public class DeepSeekStreamChunk
    {
        [JsonPropertyName("choices")]
        public List<DeepSeekChoice> Choices { get; set; } = new();

        /// <summary>
        /// 流式响应的最后一个 chunk 中可能包含 usage 信息（含 cache 命中统计）。
        /// </summary>
        [JsonPropertyName("usage")]
        public DeepSeekUsage? Usage { get; set; }
    }

    // ======== FIM（Fill-In-the-Middle）补全模型 ========

    /// <summary>
    /// FIM 补全请求。使用 prefix/suffix 模式进行代码补全，
    /// 替代 chat/completions 的 AUTOCOMPLETE_HERE 标记方案。
    /// 端点: POST https://api.deepseek.com/beta/completions
    /// </summary>
    public class DeepSeekFimRequest
    {
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        /// <summary>光标前的代码（prefix）</summary>
        [JsonPropertyName("prompt")]
        public string Prompt { get; set; } = string.Empty;

        /// <summary>光标后的代码（suffix）</summary>
        [JsonPropertyName("suffix")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Suffix { get; set; }

        [JsonPropertyName("max_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxTokens { get; set; }

        [JsonPropertyName("temperature")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Temperature { get; set; }

        [JsonPropertyName("top_p")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? TopP { get; set; }

        [JsonPropertyName("stop")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string[]? Stop { get; set; }

        [JsonPropertyName("stream")]
        public bool Stream { get; set; } = false;
    }

    /// <summary>
    /// FIM 补全响应。
    /// </summary>
    public class DeepSeekFimResponse
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("object")]
        public string Object { get; set; } = "text_completion";

        [JsonPropertyName("created")]
        public long Created { get; set; }

        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        [JsonPropertyName("choices")]
        public List<DeepSeekFimChoice> Choices { get; set; } = new();

        [JsonPropertyName("usage")]
        public DeepSeekUsage? Usage { get; set; }
    }

    /// <summary>
    /// FIM 补全选择的文本。
    /// </summary>
    public class DeepSeekFimChoice
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("text")]
        public string Text { get; set; } = string.Empty;

        [JsonPropertyName("finish_reason")]
        public string? FinishReason { get; set; }
    }

    // ======== 视图模型用的 UI 消息模型（添加时间戳等） ========
    [DataContract]
    public class ChatMessage : INotifyPropertyChanged
    {
        private string _role = "user";
        private string _content = string.Empty;
        private string _timelineContent = string.Empty;
        private string _reasoningContent = string.Empty;
        private string _htmlContent = string.Empty;
        private string _htmlDataUri = string.Empty;
        private DateTime _timestamp = DateTime.Now;
        private bool _isStreaming;
        private bool _isRendered;
        private bool _isIncomplete;

        [DataMember]
        public string Role
        {
            get => _role;
            set => SetProperty(ref _role, value);
        }

        [DataMember]
        public string Content
        {
            get => _content;
            set => SetProperty(ref _content, value);
        }

        /// <summary>
        /// Agent 执行期间的时间线内容：按发生顺序保存工具调用、进度事件，以及工具调用之间的中间文本。
        /// 它与最终答复 <see cref="Content"/> 分开持久化，渲染时合并到同一个助理气泡。
        /// </summary>
        [DataMember]
        public string TimelineContent
        {
            get => _timelineContent;
            set => SetProperty(ref _timelineContent, value);
        }

        /// <summary>
        /// 本轮实际发生的工具调用次数，供过程折叠块的摘要文案展示。
        /// 由 Agent 侧按 <c>Level == "TOOL"</c> 的日志条目累加，与
        /// <see cref="TimelineContent"/> 的行数无关：时间线还包含步骤预告、
        /// 工具返回与中间文本，按行统计会把它们一起算进去。
        /// </summary>
        [DataMember]
        public int ToolCallCount { get; set; }

        /// <summary>
        /// 本轮执行耗时（秒），供过程折叠块摘要显示「已完成，用时 xx s」。
        /// <para>
        /// 由 UI 层在首帧下发时起算、收尾帧落定，随消息持久化：重启后静态重渲染
        /// 不再退化成只显示「已完成」——旧实现只在页面存活期间由 JS 计时器维护。
        /// </para>
        /// </summary>
        [DataMember]
        public int TurnDurationSeconds { get; set; }

        /// <summary>
        /// 思考模式下的推理过程内容，以单行滚动形式展示。
        /// 非思考模式下此属性为空。
        /// </summary>
        [DataMember]
        public string ReasoningContent
        {
            get => _reasoningContent;
            set => SetProperty(ref _reasoningContent, value);
        }

        /// <summary>
        /// Markdown 渲染后的 HTML 内容（带深色主题 CSS）。
        /// 由 MarkdownRenderService 在流式完成后生成。
        /// 为空时表示尚未渲染或正在流式传输中。
        /// 注意：此属性较大（~60KB），不参与持久化，由 UI 重新渲染。
        /// </summary>
        [JsonIgnore]
        public string HtmlContent
        {
            get => _htmlContent;
            set => SetProperty(ref _htmlContent, value);
        }

        /// <summary>
        /// data:text/html;base64,... 格式的 Data URI，可直接绑定到 WebView2.Source。
        /// 由 MarkdownRenderService.ConvertToDataUri() 生成。
        /// 注意：此属性较大（~60KB），不参与持久化，由 UI 重新渲染。
        /// </summary>
        [JsonIgnore]
        public string HtmlDataUri
        {
            get => _htmlDataUri;
            set => SetProperty(ref _htmlDataUri, value);
        }

        [DataMember]
        public DateTime Timestamp
        {
            get => _timestamp;
            set => SetProperty(ref _timestamp, value);
        }

        [DataMember]
        public bool IsStreaming
        {
            get => _isStreaming;
            set => SetProperty(ref _isStreaming, value);
        }

        /// <summary>
        /// 指示 Markdown 是否已完成 HTML 渲染。
        /// 用于 XAML 触发器切换 TextBox → WebView2 显示。
        /// </summary>
        [DataMember]
        public bool IsRendered
        {
            get => _isRendered;
            set => SetProperty(ref _isRendered, value);
        }

        /// <summary>
        /// 用户消息附带的文件名列表（不含路径，仅文件名）。
        /// 用于 UI 展示已上传的文件标签。
        /// 仅对 Role == "user" 的消息有意义。
        /// </summary>
        [DataMember]
        public List<string> AttachedFileNames { get; set; } = new();

        /// <summary>
        /// 用户消息附带的文件解析结果列表。
        /// 包含文件名、内容、错误信息等，用于可折叠 UI 展示。
        /// 此属性不参与 RPC 同步（较大），仅用于本地持久化。
        /// 仅对 Role == "user" 的消息有意义。
        /// </summary>
        [DataMember]
        public List<FileParseResult> AttachedFiles { get; set; } = new();

        /// <summary>
        /// 图片附件的缩略图 Data URI，用于在聊天气泡中直接显示图片预览。
        /// 与 <see cref="AttachedFileNames"/> 等旧字段分离，避免污染 OCR/文本文件上下文。
        /// </summary>
        [DataMember]
        public List<string> AttachedImageDataUris { get; set; } = new();

        /// <summary>
        /// 图片附件文件名，与 <see cref="AttachedImageDataUris"/> 一一对应。
        /// </summary>
        [DataMember]
        public List<string> AttachedImageFileNames { get; set; } = new();

        /// <summary>
        /// 图片附件在本机的完整路径，与图片预览一一对应，
        /// 供点击聊天气泡缩略图时打开原始文件。
        /// </summary>
        [DataMember]
        public List<string> AttachedImagePaths { get; set; } = new();

        /// <summary>
        /// PDF 附件在本机的完整路径，与视觉模型直传对应，
        /// 供重试/回退恢复时重新渲染 PDF 页面为图片。
        /// </summary>
        [DataMember]
        public List<string> AttachedPdfPaths { get; set; } = new();

        /// <summary>
        /// PowerPoint 附件在本机的完整路径，与视觉模型直传对应，
        /// 供重试/回退恢复时重新渲染幻灯片为图片。
        /// </summary>
        [DataMember]
        public List<string> AttachedPresentationPaths { get; set; } = new();

        // ======== 树状结构字段 ========

        /// <summary>
        /// 关联的对话树节点 ID (ConvNode.Id)。
        /// 用于从消息反向定位到树节点。
        /// </summary>
        [DataMember]
        public string NodeId { get; set; } = string.Empty;

        /// <summary>
        /// 该助手回复对应的用户轮次树节点 ID。
        /// 重试时直接使用此锚点，避免把引导消息、恢复提示等其它 user 角色误认为原始提问。
        /// 旧会话没有此字段时，可回退到对话树祖先查找。
        /// </summary>
        [DataMember]
        public string? RetryAnchorNodeId { get; set; }

        /// <summary>
        /// 该助手回复是否处于“未完成”状态：被用户停止或异常中断，尚未正常结束。
        /// 仅当本回合位于活跃路径末尾叶子（ActiveLeaf）时，针对它的重试/编辑才走
        /// 原地路径（删除/替换后重新生成，不产生分支）；正常完成后必须清除。
        /// </summary>
        [DataMember]
        public bool IsIncomplete
        {
            get => _isIncomplete;
            set => SetProperty(ref _isIncomplete, value);
        }

        /// <summary>
        /// 在兄弟节点中的显示位置（1-based）。
        /// 仅当 SiblingCount > 1 时有意义。
        /// </summary>
        [DataMember]
        public int SiblingIndex { get; set; } = 1;

        /// <summary>
        /// 兄弟节点总数。>1 时表示此处有分叉，应渲染 <> 导航按钮。
        /// </summary>
        [DataMember]
        public int SiblingCount { get; set; } = 1;

        /// <summary>
        /// 分叉原因："edit"（编辑用户消息产生）或 "retry"（重试助手回复产生）。
        /// 分支导航按钮（ 分支 X/Y ）始终渲染在用户气泡正下方。
        /// </summary>
        [DataMember]
        public string? ForkReason { get; set; }
        /// <summary>
        /// 处理此消息的 Agent 类型。
        /// 用于判断编辑/重试时是否使用分支（树状）还是原地修改：
        /// - EditAgent → 原地修改，不产生分支
        /// - 其他 Agent → 保持树状分叉
        /// </summary>
        [DataMember]
        public AgentType? AgentType { get; set; }
        /// <summary>
        /// 指示 Content 是否已经是渲染好的 HTML（而非 Markdown）。
        /// 为 true 时，AppendAssistantMessageHtml 跳过 Markdown 渲染，直接使用原始 HTML。
        /// 用于 Coding Agent 的计划/摘要等预渲染的 HTML 内容。
        /// </summary>
        [DataMember]
        public bool IsHtml { get; set; }

        /// <summary>
        /// 该消息所属的 Agent 任务轮次标识：一轮任务开始时分配，轮内所有消息共用。
        /// 供前端把同一轮的过程输出聚合为可折叠分组；Ask 模式与历史旧数据为 null。
        /// </summary>
        [DataMember]
        public string? TurnId { get; set; }

        /// <summary>
        /// 是否为「过程消息」：true 表示属于中间过程
        /// （工具调用行、每步预告文本、工具返回结果），false 表示普通回答或最终总结。
        /// Ask 模式下恒为 false，因此不会产生过程内容块。
        /// </summary>
        [DataMember]
        public bool IsProcessMessage { get; set; }

        /// <summary>
        /// Agent 任务计划的 JSON 序列化数据。
        /// 用于重启后重建任务面板，null 表示无关联计划。
        /// </summary>
        [DataMember]
        public string? PlanJson { get; set; }

        /// <summary>
        /// 本轮实际改动的文件及其增删行数（Agent 编辑或内联编辑登记）。
        /// 与 <see cref="PlanJson"/> 分开保存：任务面板被关闭会清除 PlanJson，
        /// 但对文件的改动依然存在，因此会话文件改动列表必须以本字段为准。
        /// 仅对 Role == "user" 的消息有意义（键为该轮的用户消息）。
        /// </summary>
        [DataMember]
        public List<FileChangeSummary> ChangedFiles { get; set; } = new();

        /// <summary>
        /// 缓存命中率统计卡片的 HTML（由 BuildCacheHitFooterHtml 生成）。
        /// 重启后 RebuildMessagesHtml 将其注入到消息末尾，确保缓存统计在会话恢复后仍可见。
        /// null 或空字符串表示无缓存统计（如用户消息、纯文本回复等）。
        /// </summary>
        [DataMember]
        public string? CacheFooterHtml { get; set; }

        /// <summary>
        /// Agent Handoff 的 JSON 序列化数据。
        /// 用于会话切换后重建"开始执行"按钮，null 表示无待处理 Handoff。
        /// </summary>
        [DataMember]
        public string? HandoffJson { get; set; }

        // INotifyPropertyChanged 实现
        public event PropertyChangedEventHandler? PropertyChanged;

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;
            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }
    }

    // ======== 会话模型（多轮对话支持） ========

    /// <summary>
    /// 表示一次对话会话，包含多条消息和元数据。
    /// 标题初始为空，由第一条消息自动生成。
    /// </summary>
    [DataContract]
    public class ChatSession
    {
        [DataMember]
        public string Id { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>
        /// 会话标题。初始为空字符串，表示尚未生成标题；
        /// 展示时由调用方回退为本地化的「新对话」文案，从而与语言切换解耦。
        /// <para>
        /// 历史缺陷：该属性曾初始化为**当前语言的**「新对话」文案，并被后续逻辑
        /// 拿来做「标题是否尚未生成」的判等。用户切换语言后判等必然失败，
        /// 导致首条消息后不再自动生成标题、空会话也不再被清理。
        /// 修复方式即「标题不存本地化文案」，因此不需要额外的标志位来表达「未命名」。
        /// </para>
        /// </summary>
        [DataMember]
        public string Title { get; set; } = string.Empty;

        /// <summary>标题是否尚未生成（空或仅空白）。与界面语言无关。</summary>
        [JsonIgnore]
        public bool HasEmptyTitle => string.IsNullOrWhiteSpace(Title);

        /// <summary>
        /// 标题是否由用户手动命名（issue #151）。
        /// <para>
        /// 为什么需要这个标记：旧数据迁移（把历史上写入的本地化「新对话」文案还原为空标题）
        /// 只按文本判等，若用户恰好把会话命名为「新对话」「New Conversation」，
        /// 会被误判成历史默认标题而抹掉；清空对话时的标题重置同理。
        /// 缺该字段的旧会话反序列化为 false，即「非用户命名」，迁移与自动标题行为不变。
        /// </para>
        /// </summary>
        [DataMember]
        public bool IsUserRenamed { get; set; }

        /// <summary>
        /// 会话所属分组（单选）。null 或空串表示「未分组」。
        /// <para>
        /// 刻意不设初始值：旧版 sessions.json 缺少本字段时反序列化为 null，自然落入「未分组」，
        /// 因此不需要迁移脚本或版本号升级；写入前统一经
        /// <see cref="SessionLabelRules.NormalizeGroup"/> 规范化。
        /// </para>
        /// </summary>
        [DataMember]
        public string? Group { get; set; }

        /// <summary>
        /// 会话标签（多选）。元素应已按 <see cref="SessionLabelRules.NormalizeTags"/> 规范化并去重；
        /// null 表示没有标签（旧数据兼容），读取处统一走 <see cref="SessionLabelRules.TagsOf"/> 兜底。
        /// </summary>
        [DataMember]
        public List<string>? Tags { get; set; }

        /// <summary>
        /// 会话历史的唯一持久化载体：条目、压缩摘要、游标、会话级上下文配置、树与用量汇总于一处。
        /// 保存与恢复都只经由这一个字段完成，不再需要在多个字段之间保持一致。
        /// </summary>
        [DataMember]
        public SessionHistorySnapshot? History { get; set; }

        /// <summary>
        /// 已废弃：仅为读取旧会话文件保留，新代码一律使用 <see cref="History"/>。
        /// 保留该属性是为了让序列化器能反序列化历史文件，写入时不再填充。
        /// </summary>
        [DataMember]
        public List<ChatApiMessage> ApiHistory { get; set; } = new();

        /// <summary>
        /// 已废弃：压缩摘要已并入 <see cref="History"/>。
        /// </summary>
        [DataMember]
        public List<CompressedTurnSummary> CompressedSummaries { get; set; } = new();

        /// <summary>
        /// Complete telemetry aggregate across all user turns in this chat session.
        /// Null for conversations created before aggregate telemetry was introduced.
        /// </summary>
        [DataMember]
        public SessionEvaluationTelemetry? EvaluationTelemetry { get; set; }

        [DataMember]
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        /// <summary>
        /// 最后一次用户提交消息的时间；仅切换/查看会话不会刷新该时间。
        /// </summary>
        [DataMember]
        public DateTime LastActiveAt { get; set; } = DateTime.Now;

        /// <summary>
        /// 已废弃：树 JSON 已并入 <see cref="History"/>。
        /// 仅为读取旧会话文件保留；树本身仍由界面层的 ConversationTree 独立持有。
        /// </summary>
        [DataMember]
        public string? TreeDataJson { get; set; }

        /// <summary>
        /// 把旧格式（<see cref="ApiHistory"/> / <see cref="CompressedSummaries"/> / <see cref="TreeDataJson"/>）
        /// 惰性迁移为单一快照。
        /// <para>
        /// 仅在 <see cref="History"/> 为 null 且存在旧数据时执行；成功后不回写旧字段，
        /// 由用户下次保存时自然以新格式落盘。迁移是幂等的：重复调用返回同一结果。
        /// </para>
        /// <para>
        /// 轮次推导说明：旧格式未保存 TurnIndex，此处按「每遇到一条 user 消息递增」重建。
        /// 这与运行时「Handoff 提示不新开轮次」的判定存在差异，但迁移只发生一次，
        /// 且仅影响历史会话的轮次统计，不影响装配出的消息序列本身。
        /// </para>
        /// </summary>
        /// <returns>迁移后的快照；无任何旧数据时返回 null。</returns>
        internal SessionHistorySnapshot? UpgradeLegacyHistory()
        {
            if (History != null)
                return History;

            bool hasLegacyData = (ApiHistory is { Count: > 0 })
                || (CompressedSummaries is { Count: > 0 })
                || !string.IsNullOrWhiteSpace(TreeDataJson);
            if (!hasLegacyData)
                return null;

            var snapshot = new SessionHistorySnapshot
            {
                TreeDataJson = TreeDataJson,
                SchemaVersion = 1,
                LastCompressedTurnIndex = -1,
            };

            if (CompressedSummaries != null)
                snapshot.CompressedSummaries.AddRange(CompressedSummaries);

            long nextEntryId = 1;
            int turnIndex = 0;

            foreach (var message in ApiHistory ?? new List<ChatApiMessage>())
            {
                if (message == null || string.IsNullOrEmpty(message.Role))
                    continue;

                bool isSystem = string.Equals(message.Role, "system", StringComparison.Ordinal);
                bool isUser = string.Equals(message.Role, "user", StringComparison.Ordinal);

                // 步骤提示（Handoff 任务目标 / Edit 步骤）属于当前轮的执行内容，不新开轮次。
                bool isStepPrompt = isUser && IsHandoffStepPrompt(message);

                int entryTurnIndex;
                if (isSystem)
                {
                    // system 与原 RestoreFullContext 一致：作为普通条目保留且不归属任何轮次。
                    // 不能收进 FrozenSystemPrompt —— 否则会与请求侧重建的稳定前缀重复，
                    // 且像「身份边界提示」这类必须可持久化的 system 会直接从历史里消失。
                    entryTurnIndex = -1;
                }
                else if (isUser && !isStepPrompt)
                {
                    entryTurnIndex = ++turnIndex;
                }
                else
                {
                    entryTurnIndex = turnIndex;
                }

                snapshot.Entries.Add(new ContextEntryDto
                {
                    EntryId = nextEntryId++,
                    Role = message.Role,
                    Content = message.Content,
                    MultimodalContent = message.MultimodalContent,
                    ReasoningContent = message.ReasoningContent,
                    ToolCalls = message.ToolCalls,
                    HasToolCalls = message.ToolCalls is { Count: > 0 },
                    ToolCallId = message.ToolCallId,
                    Name = message.Name,
                    TurnIndex = entryTurnIndex,
                    IsVolatileSnapshot = false,
                    Replay = true,
                });
            }

            snapshot.NextEntryId = nextEntryId;
            snapshot.CurrentTurnIndex = turnIndex;
            return snapshot;
        }

        /// <summary>
        /// 判断一条 user 消息是否为「步骤提示」（Handoff 任务目标 / Edit 步骤），
        /// 这类消息归属当前轮次、不新开轮次。
        /// <para>
        /// 判定规则与原 <c>ConversationContextManager.IsRealUserTurn</c> 保持一致：
        /// 纯图片/附件轮次（文本为空但带内容块）仍算真实轮次；文本以任务目标前缀开头的才算步骤提示。
        /// </para>
        /// </summary>
        /// <param name="message">待判定的消息，不能为 null。</param>
        /// <returns>是步骤提示返回 true。</returns>
        private static bool IsHandoffStepPrompt(ChatApiMessage message)
        {
            if (message.MultimodalContent is { Count: > 0 } && string.IsNullOrWhiteSpace(message.Content))
                return false;

            string content = message.Content ?? string.Empty;
            if (string.IsNullOrWhiteSpace(content))
                return false;

            string prefix = LocalizationService.Instance["system.agent.handoffTaskGoalPrefix"];
            return !string.IsNullOrWhiteSpace(prefix)
                && content.StartsWith(prefix, StringComparison.Ordinal);
        }

        /// <summary>
        /// 获取有效的树 JSON：优先新快照，回退旧字段。
        /// 供界面层与评测导出等只读消费方统一取值，避免各自判断存储格式。
        /// </summary>
        [JsonIgnore]
        public string? EffectiveTreeDataJson => History?.TreeDataJson ?? TreeDataJson;

        /// <summary>
        /// 获取有效的 API 消息序列：优先新快照条目，回退旧字段。
        /// 只返回参与重放的条目，与上下文装配口径保持一致。
        /// </summary>
        [JsonIgnore]
        public List<ChatApiMessage> EffectiveApiHistory
        {
            get
            {
                if (History == null)
                    return ApiHistory ?? new List<ChatApiMessage>();

                var messages = new List<ChatApiMessage>(History.Entries.Count);
                for (int i = 0; i < History.Entries.Count; i++)
                {
                    var entry = History.Entries[i];
                    if (!entry.Replay)
                        continue;

                    messages.Add(entry.ToApiMessage());
                }

                return messages;
            }
        }

        /// <summary>
        /// 尚未正常收尾的 Agent 任务标记。任务开始时写入，收尾（含异常/取消）时清除。
        /// <para>
        /// 用途：VS 被强杀、窗口在任务执行中被重建、或解决方案在任务执行中被重载时，
        /// 磁盘上的会话不会再出现「界面提示任务未执行、实际后台已跑完」的静默错位——
        /// 下次加载只要看到该标记非空，就能明确告知用户「上次执行被中断」，
        /// 而不是把半截对话当成完整历史继续使用。
        /// </para>
        /// </summary>
        [DataMember]
        public SessionActiveRun? ActiveRun { get; set; }

        // ── 累计 Cache 统计（跨会话持久化，重启后恢复显示）──

        /// <summary>累计 Cache 命中 Token 数</summary>
        [DataMember]
        public long CumulativeCacheHitTokens { get; set; }

        /// <summary>累计 Cache 未命中 Token 数</summary>
        [DataMember]
        public long CumulativeCacheMissTokens { get; set; }

        /// <summary>累计 Prompt Token 数</summary>
        [DataMember]
        public long CumulativePromptTokens { get; set; }

        /// <summary>累计 Completion Token 数</summary>
        [DataMember]
        public long CumulativeCompletionTokens { get; set; }

        /// <summary>累计费用（元，国内价目）。按每次调用时点的高峰/空闲时段单价计价（所有官方模型同价）</summary>
        [DataMember]
        public double CumulativeCostYuan { get; set; }

        /// <summary>累计费用（美元，国际价目）。与人民币双轨累计，显示时按账户币种取用</summary>
        [DataMember]
        public double CumulativeCostUsd { get; set; }

        /// <summary>累计官方 Search 成功调用次数（跨会话持久化，重启后恢复显示）</summary>
        [DataMember]
        public int CumulativeOfficialSearchCount { get; set; }

        /// <summary>累计官方 Fetch 成功调用次数（跨会话持久化，重启后恢复显示）</summary>
        [DataMember]
        public int CumulativeOfficialFetchCount { get; set; }

        /// <summary>累计官方 OCR 成功识别页数（跨会话持久化，重启后恢复显示）</summary>
        [DataMember]
        public long CumulativeOfficialOcrPageCount { get; set; }
    }

    /// <summary>
    /// 会话中尚未收尾的一次 Agent 任务。
    /// </summary>
    [DataContract]
    public class SessionActiveRun
    {
        /// <summary>该轮次标识（与 <see cref="ChatMessage.TurnId"/> 对应，Ask 模式可能为空）。</summary>
        [DataMember]
        public string TurnId { get; set; } = string.Empty;

        /// <summary>执行该任务的 Agent 类型（如 Ask / Plan / Edit / Build）。</summary>
        [DataMember]
        public string AgentType { get; set; } = string.Empty;

        /// <summary>任务开始时间。</summary>
        [DataMember]
        public DateTime StartedAt { get; set; } = DateTime.Now;
    }

    /// <summary>
    /// 持久化用的会话容器，存储一个解决方案下的所有会话。
    /// </summary>
    [DataContract]
    public class SessionsContainer
    {
        [DataMember]
        public string SolutionPath { get; set; } = string.Empty;

        [DataMember]
        public DateTime LastSaved { get; set; }

        [DataMember]
        public List<ChatSession> Sessions { get; set; } = new();

        [DataMember]
        public string? ActiveSessionId { get; set; }

        /// <summary>
        /// 已被显式创建过的分组名集合（包含当前没有会话的空分组）。
        /// 供分组菜单展示与新建去重使用；旧文件缺失时为 null，读取方需自行兜底。
        /// </summary>
        [DataMember]
        public List<string>? KnownGroups { get; set; }
    }

    // ======== 文件上传模型 ========

    /// <summary>
    /// 文件解析结果。
    /// 存储上传文件的元数据和解析后的文本内容。
    /// </summary>
    [DataContract]
    public class FileParseResult
    {
        /// <summary>文件名（含扩展名）</summary>
        [DataMember]
        public string FileName { get; set; } = string.Empty;

        /// <summary>文件扩展名（含点号）</summary>
        [DataMember]
        public string FileExtension { get; set; } = string.Empty;

        /// <summary>文件完整路径，用于后续 read_file 读取和会话恢复。</summary>
        [DataMember]
        public string FilePath { get; set; } = string.Empty;

        /// <summary>解析出的文本内容</summary>
        [DataMember]
        public string? Content { get; set; }

        /// <summary>是否成功解析</summary>
        [DataMember]
        public bool Success { get; set; }

        /// <summary>解析错误信息（仅失败时）</summary>
        [DataMember]
        public string? Error { get; set; }

        /// <summary>内容是否因过长而被截断</summary>
        [DataMember]
        public bool Truncated { get; set; }

        /// <summary>截断提示信息</summary>
        [DataMember]
        public string? TruncationNote { get; set; }
    }

    // ======== 工具调用模型（MCP / Function Calling）========

    /// <summary>
    /// OpenAI 兼容的工具定义，发送给 API 的 tools 参数。
    /// </summary>
    public class ToolDefinition
    {
        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public ToolFunction Function { get; set; } = new();
    }

    /// <summary>
    /// 函数定义（工具的核心描述）
    /// </summary>
    public class ToolFunction
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        [JsonPropertyName("parameters")]
        public object Parameters { get; set; } = new { type = "object", properties = new Dictionary<string, object>() };
    }

    /// <summary>
    /// 工具 Schema 规范化器 — 确保工具定义的序列化形式稳定，保障前缀缓存命中率。
    /// 
    /// 两个核心优化：
    /// 1. 按工具名称排序：消除工具注册顺序对 API 请求前缀的影响
    /// 2. 字段过滤：仅序列化 API 实际需要的字段（type, function.name, function.description, function.parameters）
    ///    排除内部元数据字段，避免无关变化导致缓存失效
    ///    
    /// 参考：CodeWhale prefix_cache.rs:316-331 的 Schema 规范化
    /// </summary>
    public static class ToolSchemaNormalizer
    {
        /// <summary>
        /// API 相关的工具字段（用于规范 JSON 序列化）。
        /// 仅包含 DeepSeek API / OpenAI API 实际使用的字段。
        /// </summary>
        private static readonly JsonSerializerOptions CanonicalJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };

        /// <summary>
        /// 规范化工具列表：按名称排序，返回新列表（不修改原始对象）。
        /// 调用方应在发送 API 请求前使用此方法处理工具列表。
        /// </summary>
        /// <param name="tools">原始工具列表</param>
        /// <returns>按名称排序后的新列表</returns>
        public static List<ToolDefinition> NormalizeForApi(IEnumerable<ToolDefinition>? tools)
        {
            if (tools == null)
                return new List<ToolDefinition>();

            return tools
                .OrderBy(t => t.Function?.Name ?? string.Empty, StringComparer.Ordinal)
                .ToList();
        }

        /// <summary>
        /// 将工具列表序列化为规范的 JSON 字符串（用于 SHA-256 指纹计算）。
        /// 仅包含 API 相关字段：type, function.name, function.description, function.parameters。
        /// 按工具名称排序，确保序列化结果稳定。
        /// </summary>
        /// <param name="tools">原始工具列表</param>
        /// <returns>规范 JSON 字符串</returns>
        public static string SerializeForFingerprint(IEnumerable<ToolDefinition>? tools)
        {
            if (tools == null || !tools.Any())
                return "[]";

            // 按名称排序后，仅投影 API 相关字段
            var canonicalList = tools
                .OrderBy(t => t.Function?.Name ?? string.Empty, StringComparer.Ordinal)
                .Select(t => new
                {
                    type = t.Type ?? "function",
                    function = new
                    {
                        name = t.Function?.Name ?? string.Empty,
                        description = t.Function?.Description ?? string.Empty,
                        parameters = t.Function?.Parameters
                    }
                })
                .ToList();

            return JsonSerializer.Serialize(canonicalList, CanonicalJsonOptions);
        }
    }

    /// <summary>
    /// AI 返回的工具调用（非流式或完整积累后）
    /// </summary>
    public class ToolCall
    {
        [JsonPropertyName("id")]
        public string Id { get; set; } = string.Empty;

        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        [JsonPropertyName("function")]
        public ToolCallFunction Function { get; set; } = new();
    }

    /// <summary>
    /// 工具调用中的函数调用详情
    /// </summary>
    public class ToolCallFunction
    {
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        [JsonPropertyName("arguments")]
        public string Arguments { get; set; } = string.Empty;
    }

    /// <summary>
    /// 流式传输中增量返回的工具调用片段。
    /// DeepSeek 流式返回时 tool_calls 以增量方式下发：
    /// - 第一个 chunk: { "index": 0, "id": "call_xxx", "type": "function", "function": { "name": "xxx", "arguments": "" } }
    /// - 后续 chunks: { "index": 0, "function": { "arguments": "..." } }
    /// </summary>
    public class ToolCallDelta
    {
        [JsonPropertyName("index")]
        public int Index { get; set; }

        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("type")]
        public string? Type { get; set; }

        [JsonPropertyName("function")]
        public ToolCallFunctionDelta? Function { get; set; }
    }

    /// <summary>
    /// 流式工具调用中函数部分的增量
    /// </summary>
    public class ToolCallFunctionDelta
    {
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }
    }

    // ======== 断点续传模型 ========

    /// <summary>
    /// 流中断恢复状态。
    /// 当 AI 流式响应因网络瞬断中断时，保存已接收的部分内容，
    /// 在重试时将部分内容注入为对话上下文，指示 AI 从截断处继续。
    /// </summary>
    internal class StreamResumeState
    {
        /// <summary>已接收的部分正文内容</summary>
        public string PartialContent { get; set; } = string.Empty;

        /// <summary>已接收的部分思考内容（DeepSeek R1 推理）</summary>
        public string PartialReasoning { get; set; } = string.Empty;

        /// <summary>当前重试次数（0 = 首次尝试）</summary>
        public int Attempt { get; set; }

        /// <summary>是否正在恢复中</summary>
        public bool IsResuming => Attempt > 0;
    }

    // ======== 余额查询模型 ========

    /// <summary>
    /// 余额查询 API 响应。
    /// 端点: GET https://api.deepseek.com/user/balance
    /// </summary>
    public class BalanceResponse
    {
        [JsonPropertyName("is_available")]
        public bool IsAvailable { get; set; }

        [JsonPropertyName("balance_infos")]
        public List<BalanceInfo> BalanceInfos { get; set; } = new();
    }

    /// <summary>
    /// 单个币种的余额详情。
    /// </summary>
    public class BalanceInfo
    {
        [JsonPropertyName("currency")]
        public string Currency { get; set; } = string.Empty;

        [JsonPropertyName("total_balance")]
        public string TotalBalance { get; set; } = string.Empty;

        [JsonPropertyName("topped_up_balance")]
        public string ToppedUpBalance { get; set; } = string.Empty;

        [JsonPropertyName("granted_balance")]
        public string GrantedBalance { get; set; } = string.Empty;
    }

    // ======== 会话标签与分组规则（纯函数，便于单测与 UI 复用） ========

    /// <summary>
    /// 会话标签与分组的规范化、匹配与分组投影规则。
    /// <para>
    /// 全部为无副作用的纯函数：不读写持久化、不触碰 WPF 控件，
    /// 因此可以同时被 View 层与单元测试复用。
    /// </para>
    /// </summary>
    internal static class SessionLabelRules
    {
        /// <summary>单个标签/分组名的最大长度，超长截断。</summary>
        internal const int MaxLabelLength = 20;

        /// <summary>单个会话最多的标签数量，超出的标签丢弃。</summary>
        internal const int MaxTagCount = 8;

        /// <summary>
        /// 「未分组」虚拟分组在折叠状态集合里的占位键。
        /// 真实分组名经 <see cref="NormalizeLabel"/> 规范化后不会等于该键，因而不会互相干扰。
        /// </summary>
        internal const string UngroupedKey = "__ungrouped__";

        /// <summary>
        /// 规范化单个标签或分组名。
        /// </summary>
        /// <param name="raw">用户输入或历史数据中的原始文本，可为 null。</param>
        /// <returns>
        /// 规范化后的文本：去除首尾空白、控制字符转空格并折叠连续空白、截断到 <see cref="MaxLabelLength"/>；
        /// 输入为空或仅空白时返回 null（分组 null 表示未分组，标签 null 表示丢弃）。
        /// </returns>
        public static string? NormalizeLabel(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;

            // 换行/制表等控制字符在单行标签里没有意义，先统一换成空格：
            // 否则 "a\nb" 会变成一个含换行的标签，绘制到单行列表项时显示异常。
            string cleaned = new string(raw.Select(ch => char.IsControl(ch) ? ' ' : ch).ToArray());

            // 按所有空白分词后再用单空格拼接：一步完成去首尾空白与折叠内部连续空白。
            string[] parts = cleaned.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            string label = string.Join(" ", parts);
            if (label.Length == 0) return null;

            // 截断后再 TrimEnd，避免截断点正好落在空白上留下尾随空格。
            if (label.Length > MaxLabelLength)
                label = label.Substring(0, MaxLabelLength).TrimEnd();

            return label.Length == 0 ? null : label;
        }

        /// <summary>
        /// 规范化分组名。与标签共用同一规则，语义差异仅由调用方区分。
        /// </summary>
        /// <param name="raw">原始分组名。</param>
        /// <returns>规范化后的分组名；null 表示未分组。</returns>
        public static string? NormalizeGroup(string? raw) => NormalizeLabel(raw);

        /// <summary>
        /// 规范化标签集合：逐项规范化、丢弃空值、忽略大小写去重并限制数量。
        /// </summary>
        /// <param name="raw">原始标签序列，可为 null。</param>
        /// <returns>规范化后的新列表（永不为 null），保留首次出现的写法与顺序。</returns>
        public static List<string> NormalizeTags(IEnumerable<string>? raw)
        {
            var result = new List<string>();
            if (raw == null) return result;

            foreach (string item in raw)
            {
                string? label = NormalizeLabel(item);
                if (label == null) continue;

                // 忽略大小写去重，保留用户第一次输入的写法，避免同一标签出现大小写变体。
                if (result.Any(existing => string.Equals(existing, label, StringComparison.OrdinalIgnoreCase)))
                    continue;

                result.Add(label);
                if (result.Count >= MaxTagCount) break;
            }

            return result;
        }

        /// <summary>
        /// 读取会话的标签列表，统一兜底 null（旧数据没有 Tags 字段）。
        /// </summary>
        /// <param name="session">目标会话，可为 null。</param>
        /// <returns>标签只读视图；无标签时返回空数组而不是 null。</returns>
        public static IReadOnlyList<string> TagsOf(ChatSession? session)
        {
            if (session?.Tags == null || session.Tags.Count == 0)
                return Array.Empty<string>();
            return session.Tags;
        }

        /// <summary>
        /// 规范化筛选标签：空白输入视为「不筛选」。
        /// </summary>
        /// <param name="tag">界面标签 chips 传入的文本。</param>
        /// <returns>规范化后的标签；null 表示「全部」。</returns>
        public static string? NormalizeFilterTag(string? tag) => NormalizeLabel(tag);

        /// <summary>
        /// 判断会话是否命中给定标签筛选。
        /// </summary>
        /// <param name="session">待判断的会话，可为 null。</param>
        /// <param name="tag">筛选标签；空白表示「全部标签」，任何会话都命中。</param>
        /// <returns>命中返回 true。</returns>
        public static bool ContainsTag(ChatSession? session, string? tag)
        {
            string? filter = NormalizeFilterTag(tag);
            if (filter == null) return true;

            if (session?.Tags == null) return false;
            foreach (string existing in session.Tags)
            {
                if (string.Equals(existing, filter, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 把会话集合投影为历史浮层使用的扁平行列表（分组标题行 + 组内会话行）。
        /// </summary>
        /// <param name="sessions">全部会话；为 null 时返回空列表。</param>
        /// <param name="currentSessionId">当前会话 Id，用于把当前会话排在所在组首位。</param>
        /// <param name="filterTag">标签筛选；空白表示不过滤。</param>
        /// <param name="collapsedGroups">已折叠分组的键集合（未分组用 <see cref="UngroupedKey"/>）。</param>
        /// <returns>按展示顺序排列的扁平行列表；筛选后没有成员的组不会产出任何行。</returns>
        public static List<SessionLabelRow> BuildRows(
            IEnumerable<ChatSession>? sessions,
            string? currentSessionId,
            string? filterTag,
            IReadOnlyCollection<string>? collapsedGroups)
        {
            var rows = new List<SessionLabelRow>();
            if (sessions == null) return rows;

            string? filter = NormalizeFilterTag(filterTag);

            // 先过滤再分组：被筛掉的会话所在的空分组不应留下孤零零的标题行。
            var namedGroups = new Dictionary<string, List<ChatSession>>(StringComparer.OrdinalIgnoreCase);
            var ungrouped = new List<ChatSession>();

            foreach (var session in sessions)
            {
                if (session == null) continue;
                if (!ContainsTag(session, filter)) continue;

                string? group = NormalizeGroup(session.Group);
                if (group == null)
                {
                    ungrouped.Add(session);
                    continue;
                }

                if (!namedGroups.TryGetValue(group, out var members))
                {
                    members = new List<ChatSession>();
                    namedGroups[group] = members;
                }
                members.Add(session);
            }

            // 具名分组按名称升序；「未分组」固定排最后，避免用户在最上方找不到它。
            foreach (string name in namedGroups.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
                AppendGroupRows(rows, name, namedGroups[name], currentSessionId, collapsedGroups);

            if (ungrouped.Count > 0)
                AppendGroupRows(rows, null, ungrouped, currentSessionId, collapsedGroups);

            return rows;
        }

        /// <summary>
        /// 把单个分组投影为「标题行 + （未折叠时）成员行」。
        /// </summary>
        /// <param name="rows">目标行列表。</param>
        /// <param name="groupName">分组名；null 表示「未分组」虚拟分组。</param>
        /// <param name="members">该分组内的会话，至少 1 个。</param>
        /// <param name="currentSessionId">当前会话 Id，用于组内置顶。</param>
        /// <param name="collapsedGroups">已折叠分组的键集合。</param>
        private static void AppendGroupRows(
            List<SessionLabelRow> rows,
            string? groupName,
            List<ChatSession> members,
            string? currentSessionId,
            IReadOnlyCollection<string>? collapsedGroups)
        {
            rows.Add(new SessionLabelRow(true, groupName, null, members.Count));

            // 折叠时只留标题行。未分组用占位键记录，避免与真实分组名互相干扰。
            string collapseKey = groupName ?? UngroupedKey;
            if (collapsedGroups != null
                && collapsedGroups.Any(key => string.Equals(key, collapseKey, StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            // 组内：当前会话置顶，其余按最后活跃时间倒序；再以 Id 兜底，避免同一时间戳下排序抖动。
            foreach (var session in members
                .OrderByDescending(s => currentSessionId != null && string.Equals(s.Id, currentSessionId, StringComparison.Ordinal))
                .ThenByDescending(s => s.LastActiveAt)
                .ThenBy(s => s.Id, StringComparer.Ordinal))
            {
                rows.Add(new SessionLabelRow(false, groupName, session, 1));
            }
        }
    }

    /// <summary>
    /// 历史浮层列表的一行：分组标题行或组内会话行。
    /// <para>
    /// IsGroupHeader 为 true 时 Session 为 null，且 GroupName 为 null 表示「未分组」虚拟分组。
    /// </para>
    /// </summary>
    internal readonly record struct SessionLabelRow(bool IsGroupHeader, string? GroupName, ChatSession? Session, int SessionCount);
}
