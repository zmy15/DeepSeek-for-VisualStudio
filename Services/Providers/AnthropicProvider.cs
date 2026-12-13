using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Models.Providers;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers
{
    /// <summary>
    /// Anthropic Messages API 协议的 Provider 实现。
    /// 复用基类 <see cref="OpenAiCompatibleProvider"/> 的重试、读超时、诊断转储与统计骨架，
    /// 只覆写协议差异部分：端点路径、认证头、请求体映射与 SSE 事件解析。
    /// </summary>
    public class AnthropicProvider : OpenAiCompatibleProvider, IAnthropicProvider
    {
        /// <summary>Anthropic 要求的 API 版本头固定值。</summary>
        private const string AnthropicVersion = "2023-06-01";

        /// <summary>请求体缺省 max_tokens —— Anthropic 要求该字段必填，缺失会直接 400。</summary>
        private const int DefaultMaxTokens = 4096;

        /// <summary>Anthropic 官方默认 Base URL（已含版本段 /v1）。</summary>
        private const string DefaultBaseUrl = "https://api.anthropic.com/v1";

        /// <summary>当前 SSE 事件名（由 event: 行提供，data: 行解析时作兜底）。</summary>
        private string? _currentEventName;

        /// <summary>正在累积的 tool_use 块：内容块索引 → 累积器。</summary>
        private readonly Dictionary<int, ToolUseAccumulator> _toolBlocks = new();

        /// <summary>thinking 块索引集合，用于区分增量归属。</summary>
        private readonly HashSet<int> _thinkingBlocks = new();

        /// <summary>两段式用量累积：message_start 给输入与缓存，message_delta 给输出。</summary>
        private DeepSeekUsage? _pendingUsage;

        /// <summary>本次请求是否开启思考。thinking 与 temperature 互斥，请求体映射时需要。</summary>
        private bool _thinkingEnabled;

        /// <summary>思考强度（low / medium / high），用于换算 budget_tokens。</summary>
        private string? _reasoningEffort;

        /// <summary>
        /// 构造 Anthropic Provider。
        /// </summary>
        /// <param name="apiKey">API Key，作为 x-api-key 请求头发送。</param>
        /// <param name="model">模型标识，例如 claude-sonnet-4-5。</param>
        /// <param name="requestTimeoutSeconds">请求超时秒数，null 表示沿用基类默认值。</param>
        /// <param name="baseUrl">自定义 BaseUrl，含或不含 /v1（含 /messages）均可。</param>
        /// <param name="isVision">该模型是否具备视觉能力。</param>
        /// <param name="isCustom">是否为自定义端点，Anthropic 场景恒为 true。</param>
        public AnthropicProvider(string apiKey, string model, int? requestTimeoutSeconds = null,
            string? baseUrl = null, bool isVision = false, bool isCustom = true)
            : base(apiKey, model, requestTimeoutSeconds, EnsureVersionPath(baseUrl),
                  isVision, isCustom, DefaultBaseUrl, "Anthropic", ApiProtocol.AnthropicMessages)
        {
        }

        /// <summary>
        /// 测试与宿主用构造函数：接受外部 HttpClient（用于注入 Mock HTTP 处理程序）。
        /// </summary>
        /// <param name="httpClient">外部提供的 HttpClient。</param>
        /// <param name="model">模型标识。</param>
        /// <param name="baseUrl">自定义 BaseUrl，含或不含 /v1 均可。</param>
        /// <param name="isVision">该模型是否具备视觉能力。</param>
        /// <param name="isCustom">是否为自定义端点。</param>
        public AnthropicProvider(HttpClient httpClient, string model,
            string? baseUrl = null, bool isVision = false, bool isCustom = true)
            : base(httpClient, model, EnsureVersionPath(baseUrl), isVision, isCustom,
                  DefaultBaseUrl, "Anthropic", ApiProtocol.AnthropicMessages)
        {
        }

        /// <summary>
        /// 运行期配置思考能力。thinking 与 temperature 互斥，因此需要记录状态供请求体映射使用。
        /// </summary>
        /// <param name="enabled">是否启用扩展思考。</param>
        /// <param name="reasoningEffort">思考强度（low / medium / high），可为 null。</param>
        public override void ConfigureThinking(bool enabled, string? reasoningEffort = "high")
        {
            _thinkingEnabled = enabled;
            _reasoningEffort = reasoningEffort;
        }

        /// <summary>Anthropic 的补全端点为 messages（拼接后形如 /v1/messages）。</summary>
        protected override string ChatEndpointPath => "messages";

        /// <summary>Anthropic 不使用会话标题扩展字段。</summary>
        protected override bool SupportsConversationTitleRequest => false;

        /// <summary>Anthropic 不要求历史 assistant 消息回传 reasoning。</summary>
        protected override bool RequiresReasoningContentForAllAssistants(DeepSeekChatRequest request) => false;

        /// <summary>
        /// 输出 Anthropic 协议映射摘要：system 抽取条数、tool 结果折叠数、图片块数量与 max_tokens。
        /// 排查前缀漂移时，先确认请求体是否因协议映射发生了结构性改写。
        /// </summary>
        /// <param name="request">已填充完成的协议中立请求。</param>
        /// <returns>单行诊断摘要。</returns>
        protected override string DescribeProtocolMapping(DeepSeekChatRequest request)
        {
            int systemCount = 0;
            int toolCount = 0;
            int imageBlocks = 0;

            foreach (var message in request.Messages)
            {
                if (string.Equals(message.Role, "system", StringComparison.Ordinal))
                    systemCount++;
                else if (string.Equals(message.Role, "tool", StringComparison.Ordinal))
                    toolCount++;

                if (message.MultimodalContent is { Count: > 0 } parts)
                {
                    foreach (var part in parts)
                    {
                        if (string.Equals(part.Type, "image_url", StringComparison.Ordinal))
                            imageBlocks++;
                    }
                }
            }

            int maxTokens = request.MaxTokens is > 0 ? request.MaxTokens.Value : DefaultMaxTokens;
            return $"protocol={Protocol}, messages={request.Messages.Count}, systemHoisted={systemCount}, " +
                   $"toolResultsMerged={toolCount}, imageBlocks={imageBlocks}, maxTokens={maxTokens}";
        }

        /// <summary>
        /// Anthropic 请求体形状与 OpenAI 完全不同，基类的通用整形（清空 tool_choice 等）不适用，
        /// 因此覆写为空实现，避免误删协议字段。
        /// </summary>
        protected override void ApplyProviderEndpointShaping(DeepSeekChatRequest request, bool isStreaming)
        {
        }

        /// <summary>记录基类传入的思考开关，供请求体映射与温度处理使用。</summary>
        protected override void ApplyProviderRequestOptions(DeepSeekChatRequest request, bool? thinkingEnabled)
        {
            if (thinkingEnabled.HasValue)
                _thinkingEnabled = thinkingEnabled.Value;
        }

        /// <summary>
        /// 在请求级注入 Anthropic 认证头。
        /// 基类构造函数会把 API Key 写入 HttpClient 默认头（Bearer），Anthropic 不支持该形式，
        /// 这里在发送前清除默认头，避免同时出现两种认证方式。
        /// </summary>
        /// <param name="httpRequest">即将发送的 HTTP 请求。</param>
        /// <param name="apiKey">当前 API Key。</param>
        protected override void ApplyProtocolHeaders(HttpRequestMessage httpRequest, string apiKey)
        {
            _httpClient.DefaultRequestHeaders.Authorization = null;
            httpRequest.Headers.TryAddWithoutValidation("x-api-key", apiKey ?? string.Empty);
            httpRequest.Headers.TryAddWithoutValidation("anthropic-version", AnthropicVersion);
        }

        /// <summary>流开始前清理事件名与累积状态，避免上一轮残留污染本次解析。</summary>
        protected override void OnStreamStarting()
        {
            _currentEventName = null;
            _toolBlocks.Clear();
            _thinkingBlocks.Clear();
            _pendingUsage = null;
        }

        /// <summary>
        /// Anthropic 的 SSE 同时有 event: 与 data: 两种行。
        /// event 行只记录事件名，data 行才承载 JSON；空行与注释行直接忽略。
        /// </summary>
        /// <param name="line">原始行。</param>
        /// <param name="jsonData">data 行剥离前缀后的 JSON 载荷。</param>
        /// <returns>该行是否携带可解析载荷。</returns>
        protected override bool HandleSseLine(string line, out string? jsonData)
        {
            jsonData = null;
            if (string.IsNullOrEmpty(line))
                return false;

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                _currentEventName = line.Substring(6).Trim();
                return false;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
                return false;

            var payload = line.Substring(5).Trim();
            if (payload.Length == 0 || payload == "[DONE]")
                return false;

            jsonData = payload;
            return true;
        }

        /// <summary>
        /// 解析 Anthropic 事件并填充中立结果。
        /// 以 JSON 内的 type 字段为准，缺失时回退最近一次 event: 行的名称。
        /// </summary>
        /// <param name="jsonData">data 行的 JSON 载荷。</param>
        /// <param name="result">待填充的中立结果。</param>
        /// <returns>是否产生可产出的内容或状态。</returns>
        /// <exception cref="StreamProtocolException">收到 error 事件时抛出，携带服务端错误消息。</exception>
        protected override bool TryParseStreamLine(string jsonData, StreamParseResult result)
        {
            var evt = JsonSerializer.Deserialize<AnthropicStreamEvent>(jsonData);
            var eventType = evt?.Type ?? _currentEventName;
            if (string.IsNullOrEmpty(eventType))
                return false;

            switch (eventType)
            {
                case "message_start":
                    MergeUsage(evt?.Message?.Usage);
                    result.Usage = _pendingUsage;
                    break;

                case "content_block_start":
                    HandleContentBlockStart(evt);
                    break;

                case "content_block_delta":
                    HandleContentBlockDelta(evt, result);
                    break;

                case "content_block_stop":
                    HandleContentBlockStop(evt, result);
                    break;

                case "message_delta":
                    if (!string.IsNullOrEmpty(evt?.Delta?.StopReason))
                    {
                        result.FinishReason = MapStopReason(evt.Delta.StopReason);
                        LastFinishReason = result.FinishReason;
                    }
                    MergeUsage(evt?.Usage);
                    result.Usage = _pendingUsage;
                    break;

                case "message_stop":
                    result.IsTerminal = true;
                    result.TerminalEventName = eventType;
                    break;

                case "error":
                    // 已进入响应流后无法重试，明确抛出以便上层展示服务端错误。
                    // 用自定义异常类型：基类的解析容错 catch 不会括抳它，保证错误能向上传播。
                    throw new StreamProtocolException(
                        string.IsNullOrWhiteSpace(evt?.Error?.Message)
                            ? "Anthropic 返回错误事件（无错误消息）"
                            : evt!.Error!.Message!);

                default:
                    // ping 等无需处理的事件
                    return false;
            }

            return true;
        }

        /// <summary>
        /// 流收尾：Anthropic 的两段式用量在此时一次性记账，避免多事件重复累加。
        /// </summary>
        /// <param name="finishReason">结束原因。</param>
        /// <param name="usage">合并后的用量快照。</param>
        /// <param name="hadTerminalEvent">是否由 message_stop 结束。</param>
        protected override void OnStreamCompleted(string? finishReason, DeepSeekUsage? usage, bool hadTerminalEvent)
        {
            if (usage == null)
                return;

            LastUsage = usage;
            AccumulateStats(usage, CurrentModel);
        }

        /// <summary>
        /// 把协议中立的请求映射为 Anthropic Messages 请求体。
        /// 关键差异：system 抽取为顶层字段、max_tokens 必填、tool 消息并入 user 的
        /// tool_result 块、工具定义改 input_schema、tool_choice 为对象、thinking 需预算。
        /// </summary>
        /// <param name="request">已由基类完成消息规范化的协议中立请求。</param>
        /// <param name="isStreaming">是否为流式调用。</param>
        /// <returns>Anthropic 请求体对象。</returns>
        protected override object BuildRequestBody(DeepSeekChatRequest request, bool isStreaming)
        {
            var body = new AnthropicRequest
            {
                Model = request.Model,
                Stream = isStreaming,
                MaxTokens = request.MaxTokens is > 0 ? request.MaxTokens.Value : DefaultMaxTokens,
                // Anthropic 限制：thinking 开启时不允许指定 temperature。
                Temperature = _thinkingEnabled ? null : request.Temperature,
                Tools = MapTools(request.Tools),
                ToolChoice = MapToolChoice(request.ToolChoice)
            };

            if (_thinkingEnabled)
            {
                body.Thinking = new AnthropicThinking
                {
                    Type = "enabled",
                    BudgetTokens = MapThinkingBudget(_reasoningEffort)
                };
            }

            var systemBuilder = new StringBuilder();
            var messages = new List<AnthropicMessage>();
            var pendingToolResults = new List<AnthropicContentBlock>();

            // 连续多条 tool 结果必须合并成同一条 user 消息的多个 tool_result 块，
            // 否则 Anthropic 会因「tool_result 未与 tool_use 配对」返回 400。
            void FlushToolResults()
            {
                if (pendingToolResults.Count == 0)
                    return;

                messages.Add(new AnthropicMessage
                {
                    Role = "user",
                    Content = new List<AnthropicContentBlock>(pendingToolResults)
                });
                pendingToolResults.Clear();
            }

            foreach (var message in request.Messages)
            {
                if (string.Equals(message.Role, "system", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(message.Content))
                    {
                        if (systemBuilder.Length > 0)
                            systemBuilder.Append("\n\n");
                        systemBuilder.Append(message.Content);
                    }
                    continue;
                }

                if (string.Equals(message.Role, "tool", StringComparison.Ordinal))
                {
                    pendingToolResults.Add(new AnthropicContentBlock
                    {
                        Type = "tool_result",
                        ToolUseId = message.ToolCallId,
                        Content = message.Content ?? string.Empty
                    });
                    continue;
                }

                FlushToolResults();
                messages.Add(MapMessage(message));
            }

            FlushToolResults();

            body.System = systemBuilder.Length > 0 ? systemBuilder.ToString() : null;
            body.Messages = messages;
            return body;
        }

        /// <summary>
        /// 非流式调用：Anthropic 的响应体结构与 OpenAI 不同，直接聚合自身流式输出即可，
        /// 既避免再实现一套非流式解析，也与流式路径共享同一份协议映射。
        /// </summary>
        /// <param name="messages">消息列表。</param>
        /// <param name="cancellationToken">取消令牌。</param>
        /// <returns>完整正文文本（不含思考与工具调用元数据）。</returns>
        public override async Task<string> CompleteAsync(
            IEnumerable<ChatApiMessage> messages,
            CancellationToken cancellationToken = default)
        {
            var content = new StringBuilder();
            await foreach (var chunk in ChatStreamAsync(messages, cancellationToken: cancellationToken))
            {
                // 元数据前缀不进入正文结果
                if (chunk.StartsWith("[THINKING]", StringComparison.Ordinal)
                    || chunk.StartsWith("[TOOL_CALL]", StringComparison.Ordinal)
                    || chunk.StartsWith("[TITLE]", StringComparison.Ordinal))
                {
                    continue;
                }

                content.Append(chunk);
            }

            return content.ToString();
        }

        /// <summary>
        /// 验证 API Key：发送一条最小消息，依据是否抛出认证异常判定。
        /// </summary>
        /// <returns>null 表示有效，否则返回错误描述。</returns>
        public override async Task<string?> ValidateApiKeyAsync()
        {
            try
            {
                var probe = new List<ChatApiMessage>
                {
                    new ChatApiMessage { Role = "user", Content = "hi" }
                };

                await foreach (var _ in ChatStreamAsync(probe, maxTokens: 16))
                {
                    // 只需要确认能建立流，无需消费内容
                }

                return null;
            }
            catch (ApiKeyInvalidException ex)
            {
                return ex.Message;
            }
            catch (Exception ex)
            {
                return $"API 连接失败: {ex.Message}";
            }
        }

        /// <summary>处理 content_block_start：登记 tool_use 与 thinking 块。</summary>
        private void HandleContentBlockStart(AnthropicStreamEvent? evt)
        {
            var index = evt?.Index ?? 0;
            var blockType = evt?.ContentBlock?.Type;

            if (string.Equals(blockType, "tool_use", StringComparison.Ordinal))
            {
                _toolBlocks[index] = new ToolUseAccumulator
                {
                    Id = evt?.ContentBlock?.Id ?? string.Empty,
                    Name = evt?.ContentBlock?.Name ?? string.Empty
                };
            }
            else if (string.Equals(blockType, "thinking", StringComparison.Ordinal))
            {
                _thinkingBlocks.Add(index);
            }
        }

        /// <summary>处理 content_block_delta：按增量类型分派到正文、思考或工具入参缓冲。</summary>
        private void HandleContentBlockDelta(AnthropicStreamEvent? evt, StreamParseResult result)
        {
            var delta = evt?.Delta;
            if (delta == null)
                return;

            if (string.Equals(delta.Type, "thinking_delta", StringComparison.Ordinal))
            {
                result.ReasoningDelta = delta.Thinking;
            }
            else if (string.Equals(delta.Type, "text_delta", StringComparison.Ordinal))
            {
                result.ContentDelta = delta.Text;
            }
            else if (string.Equals(delta.Type, "input_json_delta", StringComparison.Ordinal))
            {
                if (delta.PartialJson != null &&
                    _toolBlocks.TryGetValue(evt?.Index ?? 0, out var accumulator))
                {
                    accumulator.Arguments.Append(delta.PartialJson);
                }
            }
        }

        /// <summary>处理 content_block_stop：工具块闭合时产出 OpenAI 兼容形状的 tool_calls JSON。</summary>
        private void HandleContentBlockStop(AnthropicStreamEvent? evt, StreamParseResult result)
        {
            var index = evt?.Index ?? 0;

            if (_toolBlocks.TryGetValue(index, out var accumulator))
            {
                _toolBlocks.Remove(index);
                result.ToolCallJson = BuildToolCallsJson(
                    accumulator.Id, accumulator.Name, accumulator.Arguments.ToString());
            }

            _thinkingBlocks.Remove(index);
        }

        /// <summary>
        /// 把单个 tool_use 累积结果转换为 OpenAI 兼容的 tool_calls 数组 JSON，
        /// 因为 BaseAgent 的工具调用累积逻辑按该形状解析。
        /// </summary>
        private static string BuildToolCallsJson(string id, string name, string arguments)
        {
            var payload = new List<Dictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["id"] = id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = name,
                        // arguments 必须是 JSON 字符串；空入参用 {} 兜底
                        ["arguments"] = string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments
                    }
                }
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>把协议中立消息映射为 Anthropic 消息，含多模态与 tool_use 块。</summary>
        private static AnthropicMessage MapMessage(ChatApiMessage message)
        {
            var blocks = new List<AnthropicContentBlock>();

            if (message.MultimodalContent is { Count: > 0 } parts)
            {
                foreach (var part in parts)
                {
                    var block = MapContentPart(part);
                    if (block != null)
                        blocks.Add(block);
                }
            }
            else if (!string.IsNullOrEmpty(message.Content))
            {
                blocks.Add(new AnthropicContentBlock { Type = "text", Text = message.Content });
            }

            if (message.ToolCalls is { Count: > 0 } toolCalls)
            {
                foreach (var toolCall in toolCalls)
                {
                    blocks.Add(new AnthropicContentBlock
                    {
                        Type = "tool_use",
                        Id = toolCall.Id,
                        Name = toolCall.Function?.Name,
                        Input = ParseArguments(toolCall.Function?.Arguments)
                    });
                }
            }

            // Anthropic 不接受空 content 数组，用空文本块占位兜底
            if (blocks.Count == 0)
                blocks.Add(new AnthropicContentBlock { Type = "text", Text = string.Empty });

            return new AnthropicMessage
            {
                Role = string.Equals(message.Role, "assistant", StringComparison.Ordinal) ? "assistant" : "user",
                Content = blocks
            };
        }

        /// <summary>
        /// 映射单个内容块：text 直传、image_url 转为 image 块、file 块在 Anthropic 下无对应类型需丢弃。
        /// </summary>
        private static AnthropicContentBlock? MapContentPart(ChatContentPart part)
        {
            if (string.Equals(part.Type, "text", StringComparison.Ordinal))
                return new AnthropicContentBlock { Type = "text", Text = part.Text ?? string.Empty };

            if (!string.Equals(part.Type, "image_url", StringComparison.Ordinal))
                return null; // 含 file 块：Anthropic 不支持，丢弃以避免 400

            var url = part.ImageUrl?.Url;
            if (string.IsNullOrWhiteSpace(url))
                return null;

            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
            {
                int comma = url.IndexOf(',');
                if (comma < 0)
                    return null;

                // data URL 形如 data:image/png;base64,xxxx，需要拆出媒体类型与裸 base64
                var meta = url.Substring(5, comma - 5);
                var mediaType = meta.Split(';')[0];
                return new AnthropicContentBlock
                {
                    Type = "image",
                    Source = new AnthropicImageSource
                    {
                        Type = "base64",
                        MediaType = mediaType,
                        Data = url.Substring(comma + 1)
                    }
                };
            }

            return new AnthropicContentBlock
            {
                Type = "image",
                Source = new AnthropicImageSource { Type = "url", Url = url }
            };
        }

        /// <summary>
        /// 把 tool_calls 里的 JSON 字符串参数解析为对象。
        /// Anthropic 的 tool_use.input 必须是对象，解析失败时退化为空对象以免整轮失败。
        /// </summary>
        private static JsonElement? ParseArguments(string? arguments)
        {
            if (string.IsNullOrWhiteSpace(arguments))
                return null;

            try
            {
                using var document = JsonDocument.Parse(arguments);
                return document.RootElement.Clone();
            }
            catch (JsonException)
            {
                Logger.Warn($"[Anthropic] 工具入参不是合法 JSON，已退化为空对象: {arguments.Truncate(200)}");
                return null;
            }
        }

        /// <summary>映射工具定义：OpenAI 的 function.parameters 对应 Anthropic 的 input_schema。</summary>
        private static List<AnthropicTool>? MapTools(List<ToolDefinition>? tools)
        {
            if (tools == null || tools.Count == 0)
                return null;

            var mapped = new List<AnthropicTool>(tools.Count);
            foreach (var tool in tools)
            {
                mapped.Add(new AnthropicTool
                {
                    Name = tool.Function?.Name ?? string.Empty,
                    Description = tool.Function?.Description ?? string.Empty,
                    InputSchema = tool.Function?.Parameters
                        ?? new { type = "object", properties = new Dictionary<string, object>() }
                });
            }

            return mapped;
        }

        /// <summary>映射工具选择：auto→auto、required→any、none→none、其它视为指定函数名。</summary>
        private static AnthropicToolChoice? MapToolChoice(string? toolChoice)
        {
            if (string.IsNullOrWhiteSpace(toolChoice))
                return null;

            if (string.Equals(toolChoice, "auto", StringComparison.OrdinalIgnoreCase))
                return new AnthropicToolChoice { Type = "auto" };

            if (string.Equals(toolChoice, "required", StringComparison.OrdinalIgnoreCase))
                return new AnthropicToolChoice { Type = "any" };

            if (string.Equals(toolChoice, "none", StringComparison.OrdinalIgnoreCase))
                return new AnthropicToolChoice { Type = "none" };

            return new AnthropicToolChoice { Type = "tool", Name = toolChoice };
        }

        /// <summary>把思考强度换算为 budget_tokens（Anthropic 要求为数字且需小于 max_tokens）。</summary>
        private static int MapThinkingBudget(string? effort)
        {
            if (string.Equals(effort, "low", StringComparison.OrdinalIgnoreCase))
                return 1024;
            if (string.Equals(effort, "medium", StringComparison.OrdinalIgnoreCase))
                return 4096;
            return 8192;
        }

        /// <summary>把 Anthropic 的 stop_reason 映射为上游统一的结束原因。</summary>
        private static string MapStopReason(string stopReason)
        {
            switch (stopReason)
            {
                case "tool_use":
                    return "tool_calls";
                case "max_tokens":
                    return "length";
                case "end_turn":
                case "stop_sequence":
                default:
                    return "stop";
            }
        }

        /// <summary>
        /// 合并两段式用量。Anthropic 的 input_tokens 不含缓存读写量，
        /// 因此把三者相加还原为总输入量，并分别写入命中 / 未命中字段。
        /// </summary>
        private void MergeUsage(AnthropicUsage? usage)
        {
            if (usage == null)
                return;

            _pendingUsage ??= new DeepSeekUsage();

            if (usage.InputTokens > 0 || usage.CacheReadInputTokens > 0 || usage.CacheCreationInputTokens > 0)
            {
                _pendingUsage.PromptTokens =
                    usage.InputTokens + usage.CacheReadInputTokens + usage.CacheCreationInputTokens;
                _pendingUsage.PromptCacheHitTokens = usage.CacheReadInputTokens;
                _pendingUsage.PromptCacheMissTokens = usage.InputTokens + usage.CacheCreationInputTokens;
            }

            if (usage.OutputTokens > 0)
                _pendingUsage.CompletionTokens = usage.OutputTokens;

            _pendingUsage.TotalTokens = _pendingUsage.PromptTokens + _pendingUsage.CompletionTokens;
        }

        /// <summary>
        /// 规范化 Anthropic Base URL：允许用户填裸域名、带 /v1 或直接粘完整 /messages 端点，
        /// 统一保证拼接后能得到 …/v1/messages。
        /// </summary>
        /// <param name="baseUrl">用户填写的 BaseUrl，可为 null。</param>
        /// <returns>补齐版本段后的 BaseUrl；null 表示使用内置默认值。</returns>
        private static string? EnsureVersionPath(string? baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                return null;

            var trimmed = baseUrl.Trim().TrimEnd('/');

            if (trimmed.EndsWith("/messages", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/messages".Length).TrimEnd('/');

            if (trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
                return trimmed;

            return trimmed + "/v1";
        }

        /// <summary>单个 tool_use 块的流式累积器。</summary>
        private sealed class ToolUseAccumulator
        {
            /// <summary>工具调用 id。</summary>
            public string Id = string.Empty;

            /// <summary>函数名。</summary>
            public string Name = string.Empty;

            /// <summary>入参 JSON 分片缓冲。</summary>
            public StringBuilder Arguments = new();
        }
    }
}
