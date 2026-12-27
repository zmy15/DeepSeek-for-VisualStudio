using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// 会话历史的完整快照，是持久化与恢复的唯一载体。
    /// <para>
    /// 合并了原本分散在 <see cref="ChatSession"/> 上的 ApiHistory / CompressedSummaries / TreeDataJson
    /// 三个字段，以及会话级上下文配置与用量累计，使保存与恢复都只经由一个对象完成。
    /// </para>
    /// </summary>
    [DataContract]
    public sealed class SessionHistorySnapshot
    {
        /// <summary>对话条目（含 tool / system / reasoning_content），按时间顺序排列。</summary>
        [DataMember]
        public List<ContextEntryDto> Entries { get; set; } = new();

        /// <summary>已生成的上下文压缩摘要，按压缩先后排列。</summary>
        [DataMember]
        public List<CompressedTurnSummary> CompressedSummaries { get; set; } = new();

        /// <summary>下一个待分配的条目 ID。</summary>
        [DataMember]
        public long NextEntryId { get; set; }

        /// <summary>已压缩过的最大条目 ID。</summary>
        [DataMember]
        public long LastCompressedEntryId { get; set; }

        /// <summary>当前真实用户轮次序号。</summary>
        [DataMember]
        public int CurrentTurnIndex { get; set; }

        /// <summary>最近一次执行压缩的轮次；-1 表示从未压缩。</summary>
        [DataMember]
        public int LastCompressedTurnIndex { get; set; } = -1;

        /// <summary>字符级 token 估算值（未校准）。</summary>
        [DataMember]
        public int EstimatedTokens { get; set; }

        /// <summary>token 估算校准系数（1.0 表示无校准）。</summary>
        [DataMember]
        public double CalibrationFactor { get; set; } = 1.0;

        /// <summary>上一次参与校准的 API prompt_tokens，用于同一份 usage 去重。</summary>
        [DataMember]
        public long LastCalibratedPromptTokens { get; set; }

        /// <summary>冻结后的系统提示词；恢复后必须与原会话逐字节一致，否则前缀缓存失效。</summary>
        [DataMember]
        public string? FixedSystemPrompt { get; set; }

        /// <summary>记忆上下文（会话级固定前缀）。</summary>
        [DataMember]
        public string? MemoryContext { get; set; }

        /// <summary>技能发现上下文。</summary>
        [DataMember]
        public string? SkillContext { get; set; }

        /// <summary>始终注入的技能上下文。</summary>
        [DataMember]
        public string? AlwaysInjectSkillsContext { get; set; }

        /// <summary>IDE 实时态上下文。</summary>
        [DataMember]
        public string? IdeContext { get; set; }

        /// <summary>解决方案上下文。</summary>
        [DataMember]
        public string? SolutionContext { get; set; }

        /// <summary>工作区根目录，用于易变块中的相对路径生成。</summary>
        [DataMember]
        public string? WorkspaceRoot { get; set; }

        /// <summary>
        /// 对话分支树的序列化 JSON（版本 2）。
        /// 树本身仍由界面层独立持有，此处只承载已序列化结果，
        /// 目的是让「树 + 历史 + 摘要」来自同一次导出，消除半写窗口。
        /// </summary>
        [DataMember]
        public string? TreeDataJson { get; set; }

        /// <summary>会话级用量累计计数器。</summary>
        [DataMember]
        public SessionUsageCounters Usage { get; set; } = new();

        /// <summary>快照结构版本；1 表示首次引入的版本。</summary>
        [DataMember]
        public int SchemaVersion { get; set; } = 1;
    }

    /// <summary>
    /// 会话级用量累计计数器，对应原 <see cref="ChatSession"/> 上的累计统计字段。
    /// </summary>
    [DataContract]
    public sealed class SessionUsageCounters
    {
        /// <summary>前缀缓存命中的 token 数。</summary>
        [DataMember]
        public long CacheHitTokens { get; set; }

        /// <summary>前缀缓存未命中的 token 数。</summary>
        [DataMember]
        public long CacheMissTokens { get; set; }

        /// <summary>累计输入 token 数。</summary>
        [DataMember]
        public long PromptTokens { get; set; }

        /// <summary>累计输出 token 数。</summary>
        [DataMember]
        public long CompletionTokens { get; set; }

        /// <summary>累计费用（人民币）。</summary>
        [DataMember]
        public decimal CostYuan { get; set; }

        /// <summary>累计费用（美元）。</summary>
        [DataMember]
        public decimal CostUsd { get; set; }

        /// <summary>官方联网搜索成功调用次数。</summary>
        [DataMember]
        public int OfficialSearchCount { get; set; }

        /// <summary>官方网页抓取成功调用次数。</summary>
        [DataMember]
        public int OfficialFetchCount { get; set; }

        /// <summary>官方 OCR 成功识别的页数。</summary>
        [DataMember]
        public int OfficialOcrPageCount { get; set; }

        /// <summary>
        /// 创建一份独立副本，避免快照与存储共享同一个实例。
        /// </summary>
        /// <returns>字段值完全相同的新实例。</returns>
        public SessionUsageCounters Clone()
        {
            return new SessionUsageCounters
            {
                CacheHitTokens = CacheHitTokens,
                CacheMissTokens = CacheMissTokens,
                PromptTokens = PromptTokens,
                CompletionTokens = CompletionTokens,
                CostYuan = CostYuan,
                CostUsd = CostUsd,
                OfficialSearchCount = OfficialSearchCount,
                OfficialFetchCount = OfficialFetchCount,
                OfficialOcrPageCount = OfficialOcrPageCount,
            };
        }
    }

    /// <summary>
    /// 对话条目的可序列化等价物。
    /// <para>
    /// 运行时类型 <c>ConversationContextManager.ContextEntry</c> 保持 internal，
    /// 而本 DTO 为 public —— 因为它是 <see cref="ChatSession"/> 公开属性
    /// <c>History</c> 的元素类型，可访问性必须不低于属性本身。
    /// </para>
    /// </summary>
    [DataContract]
    public sealed class ContextEntryDto
    {
        /// <summary>条目稳定标识，会话内单调递增。</summary>
        [DataMember]
        public long EntryId { get; set; }

        /// <summary>消息角色，取值 user / assistant / tool / system。</summary>
        [DataMember]
        public string Role { get; set; } = "user";

        /// <summary>纯文本内容；多模态消息可为 null。</summary>
        [DataMember]
        public string? Content { get; set; }

        /// <summary>多模态内容分段。</summary>
        [DataMember]
        public List<ChatContentPart>? MultimodalContent { get; set; }

        /// <summary>思维链内容，恢复后必须逐条原样回放。</summary>
        [DataMember]
        public string? ReasoningContent { get; set; }

        /// <summary>assistant 发起的工具调用列表。</summary>
        [DataMember]
        public List<ToolCall>? ToolCalls { get; set; }

        /// <summary>是否为携带工具调用的 assistant 消息。</summary>
        [DataMember]
        public bool HasToolCalls { get; set; }

        /// <summary>tool 消息对应的工具调用 ID。</summary>
        [DataMember]
        public string? ToolCallId { get; set; }

        /// <summary>工具名称。</summary>
        [DataMember]
        public string? Name { get; set; }

        /// <summary>所属用户轮次序号；-1 表示不属于任何轮次。</summary>
        [DataMember]
        public int TurnIndex { get; set; } = -1;

        /// <summary>是否为固化到历史中的易变上下文快照条目。</summary>
        [DataMember]
        public bool IsVolatileSnapshot { get; set; }

        /// <summary>是否参与后续请求的历史重放；false 表示仅落盘与调试可见。</summary>
        [DataMember]
        public bool Replay { get; set; } = true;

        /// <summary>
        /// 同一用户轮次内需要跨折叠保留的阶段最终输出（例如 Plan 调整后的最终计划）。
        /// 后续 Edit 增量折叠同一轮次时，该类 assistant 输出不能被当作中间过程隐藏。
        /// </summary>
        [DataMember]
        public bool PreserveOnFold { get; set; }

        /// <summary>
        /// 由运行时条目构造 DTO。
        /// </summary>
        /// <param name="entry">运行时条目实例，不能为 null。</param>
        /// <returns>等价的 DTO 实例。</returns>
        /// <exception cref="System.ArgumentNullException"><paramref name="entry"/> 为 null。</exception>
        internal static ContextEntryDto FromEntry(ConversationContextManager.ContextEntry entry)
        {
            if (entry == null)
                throw new System.ArgumentNullException(nameof(entry));

            return new ContextEntryDto
            {
                EntryId = entry.EntryId,
                Role = entry.Role,
                Content = entry.Content,
                // 落盘只保留图片路径：data URI 换成路径标记，避免 base64 写进会话文件。
                MultimodalContent = EncodeMultimodalForPersistence(entry.MultimodalContent),
                ReasoningContent = entry.ReasoningContent,
                ToolCalls = entry.ToolCalls,
                HasToolCalls = entry.HasToolCalls,
                ToolCallId = entry.ToolCallId,
                Name = entry.Name,
                TurnIndex = entry.TurnIndex,
                IsVolatileSnapshot = entry.IsVolatileSnapshot,
                Replay = entry.Replay,
                PreserveOnFold = entry.PreserveOnFold,
            };
        }

        /// <summary>
        /// 还原为运行时条目。
        /// </summary>
        /// <returns>新的运行时条目实例，字段与本 DTO 一一对应。</returns>
        internal ConversationContextManager.ContextEntry ToEntry()
        {
            return new ConversationContextManager.ContextEntry
            {
                EntryId = EntryId,
                Role = Role,
                Content = Content,
                MultimodalContent = DecodeMultimodalFromPersistence(MultimodalContent),
                ReasoningContent = ReasoningContent,
                ToolCalls = ToolCalls,
                HasToolCalls = HasToolCalls,
                ToolCallId = ToolCallId,
                Name = Name,
                TurnIndex = TurnIndex,
                IsVolatileSnapshot = IsVolatileSnapshot,
                Replay = Replay,
                PreserveOnFold = PreserveOnFold,
            };
        }

        /// <summary>
        /// 还原为 API 消息（用于评测导出等只读消费场景）。
        /// <para>
        /// 与 <see cref="ToEntry"/> 的差别：本方法产出面向序列化与导出的扁平消息，
        /// 不携带 EntryId / TurnIndex 等仅运行时需要的元数据。
        /// </para>
        /// </summary>
        /// <returns>与当前条目等价的 API 消息实例。</returns>
        internal ChatApiMessage ToApiMessage()
        {
            return new ChatApiMessage
            {
                Role = Role,
                Content = Content,
                MultimodalContent = DecodeMultimodalFromPersistence(MultimodalContent),
                ReasoningContent = ReasoningContent,
                ToolCalls = ToolCalls,
                ToolCallId = ToolCallId,
                Name = Name,
            };
        }

        /// <summary>
        /// 把运行时条目的多模态内容转成可落盘形态：先深克隆（运行时对象还要用 data URI 发请求，
        /// 不能原地改写），再把有本地来源路径的图片 data URI 换成路径标记；
        /// 没有来源路径的（旧数据、PDF/PPT 页图等）保留原 data URI 以保证读取兼容。
        /// </summary>
        /// <param name="parts">运行时条目的多模态内容块，可为 null。</param>
        /// <returns>可落盘的多模态内容块副本；空集合归一为 null。</returns>
        private static List<ChatContentPart>? EncodeMultimodalForPersistence(List<ChatContentPart>? parts)
        {
            if (parts == null || parts.Count == 0)
                return null;

            var cloned = ChatMessageCloner.CloneContentParts(parts);
            if (cloned == null)
                return null;

            foreach (var part in cloned)
            {
                var imageUrl = part.ImageUrl;
                if (imageUrl == null)
                    continue;

                if (IsInlineImageDataUri(imageUrl.Url)
                    && !string.IsNullOrWhiteSpace(imageUrl.LocalPath))
                {
                    imageUrl.Url = LocalImageRef.EncodePathMarker(imageUrl.LocalPath!);
                }
            }

            return cloned;
        }

        /// <summary>
        /// 把落盘形态的多模态内容还原为运行时形态：路径标记的图片按本地文件重新生成 data URI；
        /// 文件已不存在（或读不出来）时降级为文本占位，避免请求里出现无效地址；
        /// 旧 data URI / http URL 原样保留，保证旧会话仍可回放。
        /// </summary>
        /// <param name="parts">落盘形态的多模态内容块，可为 null。</param>
        /// <returns>运行时形态的多模态内容块副本；空集合归一为 null。</returns>
        private static List<ChatContentPart>? DecodeMultimodalFromPersistence(List<ChatContentPart>? parts)
        {
            if (parts == null || parts.Count == 0)
                return null;

            var result = new List<ChatContentPart>(parts.Count);
            foreach (var part in parts)
            {
                if (part.ImageUrl != null
                    && LocalImageRef.TryDecodePathMarker(part.ImageUrl.Url, out string imagePath))
                {
                    string? dataUri = LocalImageRef.TryBuildDataUriFromFile(imagePath);
                    if (dataUri != null)
                    {
                        result.Add(new ChatContentPart
                        {
                            Type = part.Type,
                            Text = part.Text,
                            ImageUrl = new ChatImageUrl
                            {
                                Url = dataUri,
                                Detail = part.ImageUrl.Detail,
                                LocalPath = imagePath,
                            },
                            File = CloneFilePart(part.File),
                        });
                    }
                    else
                    {
                        // 图片文件已不存在或读不出来：降级为文本占位，不让整条上下文丢失。
                        result.Add(new ChatContentPart
                        {
                            Type = "text",
                            Text = $"[图片文件已不存在: {Path.GetFileName(imagePath)}]",
                        });
                    }
                    continue;
                }

                result.Add(new ChatContentPart
                {
                    Type = part.Type,
                    Text = part.Text,
                    ImageUrl = part.ImageUrl == null
                        ? null
                        : new ChatImageUrl
                        {
                            Url = part.ImageUrl.Url,
                            Detail = part.ImageUrl.Detail,
                            LocalPath = part.ImageUrl.LocalPath,
                        },
                    File = CloneFilePart(part.File),
                });
            }

            return result.Count > 0 ? result : null;
        }

        /// <summary>
        /// 判断 url 是否为内联图片 data URI（<c>data:image/...</c>）。
        /// </summary>
        /// <param name="url">image_url.url 的值。</param>
        /// <returns>是内联图片 data URI 返回 true。</returns>
        private static bool IsInlineImageDataUri(string? url)
            => url != null && url.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 克隆文件内容块，避免还原后的对象与落盘 DTO 共享引用。
        /// </summary>
        /// <param name="file">文件内容块，可为 null。</param>
        /// <returns>新的文件内容块副本；入参为 null 时返回 null。</returns>
        private static ChatFilePart? CloneFilePart(ChatFilePart? file)
            => file == null
                ? null
                : new ChatFilePart
                {
                    FileId = file.FileId,
                    FileData = file.FileData,
                    Filename = file.Filename,
                };
    }
}
