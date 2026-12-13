using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeek_v4_for_VisualStudio.Models.Providers
{
    /// <summary>
    /// OpenAI Responses API 的请求体。
    /// 与 Chat Completions 的关键差异：对话体走 input 数组、系统提示走 instructions、
    /// 工具调用是 input 中的 function_call / function_call_output 项、工具定义拍平无 function 包裹。
    /// </summary>
    public class ResponsesRequest
    {
        /// <summary>模型标识。</summary>
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        /// <summary>系统提示词（由 system 消息合并而来）。</summary>
        [JsonPropertyName("instructions")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Instructions { get; set; }

        /// <summary>输入项数组：消息、function_call、function_call_output 混排。</summary>
        [JsonPropertyName("input")]
        public List<ResponsesInputItem> Input { get; set; } = new();

        /// <summary>是否流式返回。</summary>
        [JsonPropertyName("stream")]
        public bool Stream { get; set; } = true;

        /// <summary>工具定义（已拍平）。</summary>
        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ResponsesTool>? Tools { get; set; }

        /// <summary>工具选择策略：字符串 auto/required/none，或 {type:"function",name} 对象。</summary>
        [JsonPropertyName("tool_choice")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object? ToolChoice { get; set; }

        /// <summary>最大输出 token 数；Responses 非必填，为空时不发送。</summary>
        [JsonPropertyName("max_output_tokens")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public int? MaxOutputTokens { get; set; }

        /// <summary>采样温度。</summary>
        [JsonPropertyName("temperature")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Temperature { get; set; }

        /// <summary>推理配置（思考强度与摘要）。</summary>
        [JsonPropertyName("reasoning")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public ResponsesReasoning? Reasoning { get; set; }

        /// <summary>
        /// 是否让服务端保存响应。固定为 false：
        /// 本插件按「每轮全量重发 messages」工作，启用服务端会话状态会让请求体随轮次收缩，
        /// 导致前缀缓存判定与诊断快照失真，故不启用。
        /// </summary>
        [JsonPropertyName("store")]
        public bool Store { get; set; }
    }

    /// <summary>
    /// Responses 输入项。type 为判别字段，其余字段按需填充，
    /// 未知字段由 ExtraFields 兜底。
    /// </summary>
    public class ResponsesInputItem
    {
        /// <summary>项类型：message / function_call / function_call_output。</summary>
        [JsonPropertyName("type")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Type { get; set; }

        /// <summary>消息角色：user / assistant。</summary>
        [JsonPropertyName("role")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Role { get; set; }

        /// <summary>消息内容块数组。</summary>
        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<ResponsesContentPart>? Content { get; set; }

        /// <summary>function_call / function_call_output 的调用 id。</summary>
        [JsonPropertyName("call_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? CallId { get; set; }

        /// <summary>function_call 的函数名。</summary>
        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        /// <summary>function_call 的入参 JSON 文本。</summary>
        [JsonPropertyName("arguments")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Arguments { get; set; }

        /// <summary>function_call_output 的结果文本。</summary>
        [JsonPropertyName("output")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Output { get; set; }

        /// <summary>协议扩展字段兜底。</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtraFields { get; set; }
    }

    /// <summary>Responses 消息内容块：文本或图片。</summary>
    public class ResponsesContentPart
    {
        /// <summary>块类型：input_text / output_text / input_image。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "input_text";

        /// <summary>文本内容。</summary>
        [JsonPropertyName("text")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; set; }

        /// <summary>图片地址（可为 https URL 或 data URL）。</summary>
        [JsonPropertyName("image_url")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ImageUrl { get; set; }
    }

    /// <summary>Responses 工具定义：已拍平，无 OpenAI 的 function 包裹层。</summary>
    public class ResponsesTool
    {
        /// <summary>固定为 function。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "function";

        /// <summary>函数名。</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>函数说明。</summary>
        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        /// <summary>入参 JSON Schema。</summary>
        [JsonPropertyName("parameters")]
        public object Parameters { get; set; } = new { type = "object", properties = new Dictionary<string, object>() };

        /// <summary>是否启用严格模式。默认关闭，避免工具 Schema 需满足全部约束。</summary>
        [JsonPropertyName("strict")]
        public bool Strict { get; set; }
    }

    /// <summary>推理配置：effort 强度与 summary 摘要输出。</summary>
    public class ResponsesReasoning
    {
        /// <summary>强度：low / medium / high。</summary>
        [JsonPropertyName("effort")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Effort { get; set; }

        /// <summary>摘要模式，取 auto 表示由服务端决定是否输出推理摘要。</summary>
        [JsonPropertyName("summary")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Summary { get; set; }
    }

    /// <summary>Responses SSE 事件。事件类型在 JSON 的 type 字段中。</summary>
    public class ResponsesStreamEvent
    {
        /// <summary>事件类型，例如 response.output_text.delta。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>文本或参数增量。</summary>
        [JsonPropertyName("delta")]
        public string? Delta { get; set; }

        /// <summary>输出项序号，用于并行工具调用分桶。</summary>
        [JsonPropertyName("output_index")]
        public int? OutputIndex { get; set; }

        /// <summary>输出项 id，用于在缺少 output_index 时反查桶。</summary>
        [JsonPropertyName("item_id")]
        public string? ItemId { get; set; }

        /// <summary>输出项详情（added / done 事件携带）。</summary>
        [JsonPropertyName("item")]
        public ResponsesOutputItem? Item { get; set; }

        /// <summary>整体响应详情（completed 事件携带）。</summary>
        [JsonPropertyName("response")]
        public ResponsesResponsePayload? Response { get; set; }

        /// <summary>错误详情。</summary>
        [JsonPropertyName("error")]
        public ResponsesError? Error { get; set; }

        /// <summary>协议扩展字段兜底。</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtraFields { get; set; }
    }

    /// <summary>输出项：消息或函数调用。</summary>
    public class ResponsesOutputItem
    {
        /// <summary>项类型：message / function_call。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>项 id。</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        /// <summary>函数调用的 call id。</summary>
        [JsonPropertyName("call_id")]
        public string? CallId { get; set; }

        /// <summary>函数名。</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }

        /// <summary>入参 JSON 文本（done 事件给出完整值）。</summary>
        [JsonPropertyName("arguments")]
        public string? Arguments { get; set; }
    }

    /// <summary>整体响应：状态与用量。</summary>
    public class ResponsesResponsePayload
    {
        /// <summary>响应 id。</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        /// <summary>状态：completed / incomplete / failed。</summary>
        [JsonPropertyName("status")]
        public string? Status { get; set; }

        /// <summary>用量。</summary>
        [JsonPropertyName("usage")]
        public ResponsesUsage? Usage { get; set; }
    }

    /// <summary>Responses 用量：输入、输出与缓存命中量。</summary>
    public class ResponsesUsage
    {
        /// <summary>输入 token 数（含缓存命中量）。</summary>
        [JsonPropertyName("input_tokens")]
        public int InputTokens { get; set; }

        /// <summary>输出 token 数。</summary>
        [JsonPropertyName("output_tokens")]
        public int OutputTokens { get; set; }

        /// <summary>输入明细，含缓存命中量。</summary>
        [JsonPropertyName("input_tokens_details")]
        public ResponsesInputTokensDetails? InputTokensDetails { get; set; }
    }

    /// <summary>输入 token 明细。</summary>
    public class ResponsesInputTokensDetails
    {
        /// <summary>被前缀缓存命中的 token 数。</summary>
        [JsonPropertyName("cached_tokens")]
        public int CachedTokens { get; set; }
    }

    /// <summary>错误详情。</summary>
    public class ResponsesError
    {
        /// <summary>错误消息。</summary>
        [JsonPropertyName("message")]
        public string? Message { get; set; }

        /// <summary>错误码。</summary>
        [JsonPropertyName("code")]
        public string? Code { get; set; }

        /// <summary>错误类型。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }
    }
}
