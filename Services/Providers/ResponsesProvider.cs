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
    /// OpenAI Responses API 协议的 Provider 实现。
    /// 复用基类 <see cref="OpenAiCompatibleProvider"/> 的重试、读超时、诊断转储与统计骨架，
    /// 只覆写协议差异部分：端点路径、请求体映射与 SSE 事件解析。
    /// </summary>
    public class ResponsesProvider : OpenAiCompatibleProvider, IResponsesApiProvider
    {
        /// <summary>默认 Base URL（已含版本段 /v1）。</summary>
        private const string DefaultBaseUrl = "https://api.openai.com/v1";

        /// <summary>密钥探针请求的输出上限，取小值以降低校验成本。</summary>
        private const int ProbeMaxOutputTokens = 16;

        /// <summary>按 output_index 分桶的 function_call 累积器，支持并行多工具。</summary>
        private readonly Dictionary<int, FunctionCallAccumulator> _calls = new();

        /// <summary>item_id → output_index 反查表，用于缺少 output_index 的事件定位桶。</summary>
        private readonly Dictionary<string, int> _itemIndex = new(StringComparer.Ordinal);

        /// <summary>本次请求是否开启思考。</summary>
        private bool _thinkingEnabled;

        /// <summary>思考强度（low / medium / high）。</summary>
        private string? _reasoningEffort;

        /// <summary>
        /// 构造 Responses Provider。
        /// </summary>
        /// <param name="apiKey">API Key，作为 Bearer 发送。</param>
        /// <param name="model">模型标识。</param>
        /// <param name="requestTimeoutSeconds">请求超时秒数，null 表示沿用基类默认值。</param>
        /// <param name="baseUrl">自定义 BaseUrl，默认 https://api.openai.com/v1。</param>
        /// <param name="isVision">该模型是否具备视觉能力。</param>
        /// <param name="isCustom">是否为自定义端点，Responses 场景恒为 true。</param>
        public ResponsesProvider(string apiKey, string model, int? requestTimeoutSeconds = null,
            string? baseUrl = null, bool isVision = false, bool isCustom = true)
            : base(apiKey, model, requestTimeoutSeconds, EnsureResponsesPath(baseUrl),
                  isVision, isCustom, DefaultBaseUrl, "OpenAI-Responses", ApiProtocol.OpenAiResponses)
        {
        }

        /// <summary>
        /// 测试与宿主用构造函数：接受外部 HttpClient（用于注入 Mock HTTP 处理程序）。
        /// </summary>
        /// <param name="httpClient">外部提供的 HttpClient。</param>
        /// <param name="model">模型标识。</param>
        /// <param name="baseUrl">自定义 BaseUrl。</param>
        /// <param name="isVision">该模型是否具备视觉能力。</param>
        /// <param name="isCustom">是否为自定义端点。</param>
        public ResponsesProvider(HttpClient httpClient, string model,
            string? baseUrl = null, bool isVision = false, bool isCustom = true)
            : base(httpClient, model, EnsureResponsesPath(baseUrl), isVision, isCustom,
                  DefaultBaseUrl, "OpenAI-Responses", ApiProtocol.OpenAiResponses)
        {
        }

        /// <summary>
        /// 运行期配置思考能力。Responses 用 reasoning.effort 表达强度。
        /// </summary>
        /// <param name="enabled">是否启用思考。</param>
        /// <param name="reasoningEffort">思考强度（low / medium / high），可为 null。</param>
        public override void ConfigureThinking(bool enabled, string? reasoningEffort = "high")
        {
            _thinkingEnabled = enabled;
            _reasoningEffort = reasoningEffort;
        }

        /// <summary>Responses 的补全端点为 responses（拼接后形如 /v1/responses）。</summary>
        protected override string ChatEndpointPath => "responses";

        /// <summary>Responses 不使用会话标题扩展字段。</summary>
        protected override bool SupportsConversationTitleRequest => false;

        /// <summary>Responses 不要求历史 assistant 消息回传 reasoning。</summary>
        protected override bool RequiresReasoningContentForAllAssistants(DeepSeekChatRequest request) => false;

        /// <summary>
        /// 输出 Responses 协议映射摘要：instructions 合并条数、function_call 折叠数、
        /// tool 输出项数量与图片块数量。
        /// </summary>
        /// <param name="request">已填充完成的协议中立请求。</param>
        /// <returns>单行诊断摘要。</returns>
        protected override string DescribeProtocolMapping(DeepSeekChatRequest request)
        {
            int systemCount = 0;
            int toolOutputs = 0;
            int functionCalls = 0;
            int imageBlocks = 0;

            foreach (var message in request.Messages)
            {
                if (string.Equals(message.Role, "system", StringComparison.Ordinal))
                    systemCount++;
                else if (string.Equals(message.Role, "tool", StringComparison.Ordinal))
                    toolOutputs++;

                if (message.ToolCalls is { Count: > 0 } calls)
                    functionCalls += calls.Count;

                if (message.MultimodalContent is { Count: > 0 } parts)
                {
                    foreach (var part in parts)
                    {
                        if (string.Equals(part.Type, "image_url", StringComparison.Ordinal))
                            imageBlocks++;
                    }
                }
            }

            return $"protocol={Protocol}, messages={request.Messages.Count}, instructionsMerged={systemCount}, " +
                   $"functionCalls={functionCalls}, toolOutputs={toolOutputs}, imageBlocks={imageBlocks}, store=false";
        }

        /// <summary>
        /// Responses 请求体形状与 OpenAI Chat 不同，基类的通用整形（清空 tool_choice 等）不适用，
        /// 因此覆写为空实现，避免误删协议字段。
        /// </summary>
        protected override void ApplyProviderEndpointShaping(DeepSeekChatRequest request, bool isStreaming)
        {
        }

        /// <summary>记录基类传入的思考开关，供请求体映射使用。</summary>
        protected override void ApplyProviderRequestOptions(DeepSeekChatRequest request, bool? thinkingEnabled)
        {
            if (thinkingEnabled.HasValue)
                _thinkingEnabled = thinkingEnabled.Value;
        }

        /// <summary>流开始前清理累积状态，避免上一轮残留污染本次解析。</summary>
        protected override void OnStreamStarting()
        {
            _calls.Clear();
            _itemIndex.Clear();
        }

        /// <summary>
        /// 解析 Responses 事件并填充中立结果。分派依据是 JSON 内的 type 字段
        /// （Responses 不使用 event: 行，因此基类的默认行处理即可）。
        /// </summary>
        /// <param name="jsonData">data 行的 JSON 载荷。</param>
        /// <param name="result">待填充的中立结果。</param>
        /// <returns>是否产生可产出的内容或状态。</returns>
        /// <exception cref="StreamProtocolException">收到 failed / error 事件时抛出。</exception>
        protected override bool TryParseStreamLine(string jsonData, StreamParseResult result)
        {
            var evt = JsonSerializer.Deserialize<ResponsesStreamEvent>(jsonData);
            if (string.IsNullOrEmpty(evt?.Type))
                return false;

            switch (evt.Type)
            {
                case "response.output_text.delta":
                    result.ContentDelta = evt.Delta;
                    break;

                case "response.reasoning_summary_text.delta":
                case "response.reasoning_text.delta":
                    result.ReasoningDelta = evt.Delta;
                    break;

                case "response.output_item.added":
                    HandleItemAdded(evt);
                    break;

                case "response.function_call_arguments.delta":
                    HandleArgumentsDelta(evt);
                    break;

                case "response.output_item.done":
                    HandleItemDone(evt, result);
                    break;

                case "response.completed":
                    HandleCompleted(evt, result);
                    break;

                case "response.failed":
                case "error":
                    // 已进入响应流后无法重试，明确抛出以便上层展示服务端错误。
                    // 用自定义异常类型：基类的解析容错 catch 不会括抳它，保证错误能向上传播。
                    throw new StreamProtocolException(
                        evt.Error?.Message
                        ?? evt.Response?.Status
                        ?? "Responses 返回失败事件（无错误消息）");

                default:
                    return false;
            }

            return true;
        }

        /// <summary>流收尾：用量在 response.completed 一次性给出，此处统一记账避免重复累加。</summary>
        /// <param name="finishReason">结束原因。</param>
        /// <param name="usage">用量快照。</param>
        /// <param name="hadTerminalEvent">是否由 response.completed 结束。</param>
        protected override void OnStreamCompleted(string? finishReason, DeepSeekUsage? usage, bool hadTerminalEvent)
        {
            if (usage == null)
                return;

            LastUsage = usage;
            AccumulateStats(usage, CurrentModel);
        }

        /// <summary>
        /// 把协议中立的请求映射为 Responses 请求体。
        /// 关键差异：system 合并进 instructions、对话体走 input 数组、
        /// 工具调用是 input 中的 function_call / function_call_output 项、工具定义拍平。
        /// </summary>
        /// <param name="request">已由基类完成消息规范化的协议中立请求。</param>
        /// <param name="isStreaming">是否为流式调用。</param>
        /// <returns>Responses 请求体对象。</returns>
        protected override object BuildRequestBody(DeepSeekChatRequest request, bool isStreaming)
        {
            var body = new ResponsesRequest
            {
                Model = request.Model,
                Stream = isStreaming,
                MaxOutputTokens = request.MaxTokens is > 0 ? request.MaxTokens : null,
                Temperature = request.Temperature,
                Tools = MapTools(request.Tools),
                ToolChoice = MapToolChoice(request.ToolChoice),
                // 固定不启用服务端会话状态：本插件每轮全量重发，保存响应会让请求体随轮次
                // 收缩，破坏前缀缓存判定与 LastSentMessages 诊断口径。
                Store = false
            };

            if (_thinkingEnabled)
            {
                body.Reasoning = new ResponsesReasoning
                {
                    Effort = MapEffort(_reasoningEffort),
                    Summary = "auto"
                };
            }

            var instructionBuilder = new StringBuilder();
            var input = new List<ResponsesInputItem>();

            foreach (var message in request.Messages)
            {
                if (string.Equals(message.Role, "system", StringComparison.Ordinal))
                {
                    if (!string.IsNullOrEmpty(message.Content))
                    {
                        if (instructionBuilder.Length > 0)
                            instructionBuilder.Append("\n\n");
                        instructionBuilder.Append(message.Content);
                    }
                    continue;
                }

                if (string.Equals(message.Role, "tool", StringComparison.Ordinal))
                {
                    // 工具结果必须作为独立的 function_call_output 项，且 call_id 与调用一一对应
                    input.Add(new ResponsesInputItem
                    {
                        Type = "function_call_output",
                        CallId = message.ToolCallId,
                        Output = message.Content ?? string.Empty
                    });
                    continue;
                }

                var isAssistant = string.Equals(message.Role, "assistant", StringComparison.Ordinal);
                var contentParts = MapContentParts(message, isAssistant);
                if (contentParts.Count > 0)
                {
                    input.Add(new ResponsesInputItem
                    {
                        Role = isAssistant ? "assistant" : "user",
                        Content = contentParts
                    });
                }

                // assistant 的工具调用展开为同一层级的 function_call 项
                if (message.ToolCalls is { Count: > 0 } toolCalls)
                {
                    foreach (var toolCall in toolCalls)
                    {
                        input.Add(new ResponsesInputItem
                        {
                            Type = "function_call",
                            CallId = toolCall.Id,
                            Name = toolCall.Function?.Name,
                            Arguments = string.IsNullOrWhiteSpace(toolCall.Function?.Arguments)
                                ? "{}"
                                : toolCall.Function!.Arguments
                        });
                    }
                }
            }

            body.Instructions = instructionBuilder.Length > 0 ? instructionBuilder.ToString() : null;
            body.Input = input;
            return body;
        }

        /// <summary>
        /// 非流式调用：Responses 的响应体结构与 Chat Completions 不同，
        /// 直接聚合自身流式输出即可，与流式路径共享同一份协议映射。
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
        /// 验证 API Key：发送一条最小输入并只读取流开始，依据是否抛出认证异常判定。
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

                await foreach (var _ in ChatStreamAsync(probe, maxTokens: ProbeMaxOutputTokens))
                {
                    // 只需确认能建立流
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

        /// <summary>处理 output_item.added：登记 function_call 桶与 id 反查表。</summary>
        private void HandleItemAdded(ResponsesStreamEvent evt)
        {
            var item = evt.Item;
            if (item == null || !string.Equals(item.Type, "function_call", StringComparison.Ordinal))
                return;

            int index = evt.OutputIndex ?? 0;
            _calls[index] = new FunctionCallAccumulator
            {
                CallId = item.CallId ?? item.Id ?? string.Empty,
                Name = item.Name ?? string.Empty
            };

            if (!string.IsNullOrEmpty(item.Id))
                _itemIndex[item.Id!] = index;
        }

        /// <summary>处理 function_call_arguments.delta：按桶追加参数分片。</summary>
        private void HandleArgumentsDelta(ResponsesStreamEvent evt)
        {
            if (evt.Delta == null)
                return;

            int index = evt.OutputIndex ?? 0;

            if (!_calls.ContainsKey(index)
                && !string.IsNullOrEmpty(evt.ItemId)
                && _itemIndex.TryGetValue(evt.ItemId!, out int mapped))
            {
                index = mapped;
            }

            if (_calls.TryGetValue(index, out var accumulator))
                accumulator.Arguments.Append(evt.Delta);
        }

        /// <summary>处理 output_item.done：工具调用闭合时产出 OpenAI 兼容形状的 tool_calls JSON。</summary>
        private void HandleItemDone(ResponsesStreamEvent evt, StreamParseResult result)
        {
            var item = evt.Item;
            if (item == null || !string.Equals(item.Type, "function_call", StringComparison.Ordinal))
                return;

            int index = evt.OutputIndex ?? 0;
            string callId = item.CallId ?? item.Id ?? string.Empty;
            string name = item.Name ?? string.Empty;
            string arguments = item.Arguments ?? string.Empty;

            if (_calls.TryGetValue(index, out var accumulator))
            {
                if (string.IsNullOrEmpty(callId)) callId = accumulator.CallId;
                if (string.IsNullOrEmpty(name)) name = accumulator.Name;
                if (string.IsNullOrEmpty(arguments)) arguments = accumulator.Arguments.ToString();
                _calls.Remove(index);
            }

            result.ToolCallJson = BuildToolCallsJson(callId, name, arguments);
        }

        /// <summary>处理 response.completed：写入用量、结束原因与终止标记。</summary>
        private void HandleCompleted(ResponsesStreamEvent evt, StreamParseResult result)
        {
            var usage = evt.Response?.Usage;
            if (usage != null)
            {
                int cached = usage.InputTokensDetails?.CachedTokens ?? 0;
                var mapped = new DeepSeekUsage
                {
                    PromptTokens = usage.InputTokens,
                    CompletionTokens = usage.OutputTokens,
                    // Responses 的 input_tokens 含缓存命中量，未命中量需减去命中量
                    PromptCacheHitTokens = cached,
                    PromptCacheMissTokens = Math.Max(0, usage.InputTokens - cached)
                };
                mapped.TotalTokens = mapped.PromptTokens + mapped.CompletionTokens;
                result.Usage = mapped;
            }

            result.FinishReason = string.Equals(evt.Response?.Status, "incomplete", StringComparison.Ordinal)
                ? "length"
                : "stop";
            LastFinishReason = result.FinishReason;
            result.IsTerminal = true;
            result.TerminalEventName = evt.Type;
        }

        /// <summary>
        /// 把单个 function_call 累积结果转换为 OpenAI 兼容的 tool_calls 数组 JSON，
        /// 因为 BaseAgent 的工具调用累积逻辑按该形状解析。
        /// </summary>
        private static string BuildToolCallsJson(string callId, string name, string arguments)
        {
            var payload = new List<Dictionary<string, object?>>
            {
                new Dictionary<string, object?>
                {
                    ["id"] = callId,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object?>
                    {
                        ["name"] = name,
                        ["arguments"] = string.IsNullOrWhiteSpace(arguments) ? "{}" : arguments
                    }
                }
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>
        /// 映射单条消息的内容块：assistant 用 output_text，user 用 input_text，图片用 input_image。
        /// </summary>
        private static List<ResponsesContentPart> MapContentParts(ChatApiMessage message, bool isAssistant)
        {
            var parts = new List<ResponsesContentPart>();
            string textType = isAssistant ? "output_text" : "input_text";

            if (message.MultimodalContent is { Count: > 0 } multimodal)
            {
                foreach (var part in multimodal)
                {
                    if (string.Equals(part.Type, "text", StringComparison.Ordinal))
                    {
                        parts.Add(new ResponsesContentPart { Type = textType, Text = part.Text ?? string.Empty });
                    }
                    else if (string.Equals(part.Type, "image_url", StringComparison.Ordinal)
                        && !string.IsNullOrWhiteSpace(part.ImageUrl?.Url))
                    {
                        parts.Add(new ResponsesContentPart { Type = "input_image", ImageUrl = part.ImageUrl!.Url });
                    }
                    // file 块在 Responses 下无对应类型，直接丢弃以避免 400
                }
            }
            else if (!string.IsNullOrEmpty(message.Content))
            {
                parts.Add(new ResponsesContentPart { Type = textType, Text = message.Content });
            }

            return parts;
        }

        /// <summary>映射工具定义：把 OpenAI 的 function 包裹层拍平为 Responses 的扁平结构。</summary>
        private static List<ResponsesTool>? MapTools(List<ToolDefinition>? tools)
        {
            if (tools == null || tools.Count == 0)
                return null;

            var mapped = new List<ResponsesTool>(tools.Count);
            foreach (var tool in tools)
            {
                mapped.Add(new ResponsesTool
                {
                    Name = tool.Function?.Name ?? string.Empty,
                    Description = tool.Function?.Description ?? string.Empty,
                    Parameters = tool.Function?.Parameters
                        ?? new { type = "object", properties = new Dictionary<string, object>() },
                    Strict = false
                });
            }

            return mapped;
        }

        /// <summary>映射工具选择：auto/required/none 直接透传，其它视为指定函数名。</summary>
        private static object? MapToolChoice(string? toolChoice)
        {
            if (string.IsNullOrWhiteSpace(toolChoice))
                return null;

            if (string.Equals(toolChoice, "auto", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolChoice, "required", StringComparison.OrdinalIgnoreCase)
                || string.Equals(toolChoice, "none", StringComparison.OrdinalIgnoreCase))
            {
                return toolChoice.ToLowerInvariant();
            }

            return new { type = "function", name = toolChoice };
        }

        /// <summary>把思考强度映射为 Responses 的 effort 取值。</summary>
        private static string MapEffort(string? effort)
        {
            if (string.Equals(effort, "low", StringComparison.OrdinalIgnoreCase))
                return "low";
            if (string.Equals(effort, "medium", StringComparison.OrdinalIgnoreCase))
                return "medium";
            return "high";
        }

        /// <summary>
        /// 规范化 Base URL：允许用户直接粘贴完整的 …/responses 端点，
        /// 统一剥离后交给基类拼接，避免出现 /responses/responses。
        /// </summary>
        /// <param name="baseUrl">用户填写的 BaseUrl，可为 null。</param>
        /// <returns>剥离端点后的 BaseUrl；null 表示使用内置默认值。</returns>
        private static string? EnsureResponsesPath(string? baseUrl)
        {
            if (string.IsNullOrWhiteSpace(baseUrl))
                return null;

            var trimmed = baseUrl.Trim().TrimEnd('/');
            if (trimmed.EndsWith("/responses", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/responses".Length).TrimEnd('/');

            return trimmed;
        }

        /// <summary>单个 function_call 项的流式参数累积器。</summary>
        private sealed class FunctionCallAccumulator
        {
            /// <summary>调用 id。</summary>
            public string CallId = string.Empty;

            /// <summary>函数名。</summary>
            public string Name = string.Empty;

            /// <summary>入参 JSON 分片缓冲。</summary>
            public StringBuilder Arguments = new();
        }
    }
}
