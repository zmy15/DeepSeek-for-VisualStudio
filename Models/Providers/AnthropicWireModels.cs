using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeek_v4_for_VisualStudio.Models.Providers
{
    /// <summary>
    /// Anthropic Messages API 的请求体。
    /// 与 OpenAI Chat Completions 的关键差异：system 是顶层字段、max_tokens 必填、
    /// 工具定义用 input_schema、tool_choice 是对象、thinking 需要 budget_tokens。
    /// </summary>
    public class AnthropicRequest
    {
        /// <summary>模型标识，例如 claude-sonnet-4-5。</summary>
        [JsonPropertyName("model")]
        public string Model { get; set; } = string.Empty;

        /// <summary>系统提示词，必须是顶层字段而不能留在 messages 数组中。</summary>
        [JsonPropertyName("system")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? System { get; set; }

        /// <summary>对话消息（仅 user / assistant 角色）。</summary>
        [JsonPropertyName("messages")]
        public List<AnthropicMessage> Messages { get; set; } = new();

        /// <summary>最大输出 token 数，Anthropic 要求必填。</summary>
        [JsonPropertyName("max_tokens")]
        public int MaxTokens { get; set; } = 4096;

        /// <summary>是否流式返回。</summary>
        [JsonPropertyName("stream")]
        public bool Stream { get; set; } = true;

        /// <summary>采样温度；思考模式下与 thinking 互斥，需置 null。</summary>
        [JsonPropertyName("temperature")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public double? Temperature { get; set; }

        /// <summary>工具定义列表。</summary>
        [JsonPropertyName("tools")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<AnthropicTool>? Tools { get; set; }

        /// <summary>工具选择策略对象。</summary>
        [JsonPropertyName("tool_choice")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AnthropicToolChoice? ToolChoice { get; set; }

        /// <summary>扩展思考配置。</summary>
        [JsonPropertyName("thinking")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AnthropicThinking? Thinking { get; set; }
    }

    /// <summary>Anthropic 对话消息：角色 + 内容块数组。</summary>
    public class AnthropicMessage
    {
        /// <summary>角色，取值为 user 或 assistant。</summary>
        [JsonPropertyName("role")]
        public string Role { get; set; } = "user";

        /// <summary>内容块数组；text 与 tool_use / tool_result 可混排。</summary>
        [JsonPropertyName("content")]
        public List<AnthropicContentBlock> Content { get; set; } = new();
    }

    /// <summary>
    /// Anthropic 内容块。type 为判别字段，其余字段按需填充，
    /// 未识别字段通过 <see cref="ExtraFields"/> 兜底，避免协议扩展导致反序列化失败。
    /// </summary>
    public class AnthropicContentBlock
    {
        /// <summary>块类型：text / image / tool_use / tool_result / thinking。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "text";

        /// <summary>text 块的正文。</summary>
        [JsonPropertyName("text")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Text { get; set; }

        /// <summary>tool_use 块的工具调用 id。</summary>
        [JsonPropertyName("id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Id { get; set; }

        /// <summary>tool_use 块的函数名。</summary>
        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }

        /// <summary>tool_use 块的入参对象（JSON 对象而非字符串）。</summary>
        [JsonPropertyName("input")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public JsonElement? Input { get; set; }

        /// <summary>tool_result 块对应的 tool_use id。</summary>
        [JsonPropertyName("tool_use_id")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? ToolUseId { get; set; }

        /// <summary>tool_result 块的结果内容（字符串或内容块数组）。</summary>
        [JsonPropertyName("content")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public object? Content { get; set; }

        /// <summary>image 块的图片来源。</summary>
        [JsonPropertyName("source")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public AnthropicImageSource? Source { get; set; }

        /// <summary>协议扩展字段兜底。</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtraFields { get; set; }
    }

    /// <summary>图片块来源：base64 内联数据或远程 URL 二选一。</summary>
    public class AnthropicImageSource
    {
        /// <summary>来源类型：base64 或 url。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "base64";

        /// <summary>媒体类型，base64 来源必填，例如 image/png。</summary>
        [JsonPropertyName("media_type")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? MediaType { get; set; }

        /// <summary>base64 编码的图片数据（不含 data URL 前缀）。</summary>
        [JsonPropertyName("data")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Data { get; set; }

        /// <summary>远程图片地址，url 来源必填。</summary>
        [JsonPropertyName("url")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Url { get; set; }
    }

    /// <summary>Anthropic 工具定义：name + description + input_schema。</summary>
    public class AnthropicTool
    {
        /// <summary>函数名。</summary>
        [JsonPropertyName("name")]
        public string Name { get; set; } = string.Empty;

        /// <summary>函数用途说明。</summary>
        [JsonPropertyName("description")]
        public string Description { get; set; } = string.Empty;

        /// <summary>入参 JSON Schema。</summary>
        [JsonPropertyName("input_schema")]
        public object InputSchema { get; set; } = new { type = "object", properties = new Dictionary<string, object>() };
    }

    /// <summary>Anthropic 工具选择策略：auto / any / tool / none。</summary>
    public class AnthropicToolChoice
    {
        /// <summary>策略类型。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "auto";

        /// <summary>指定具体工具时的函数名（type=tool 时必填）。</summary>
        [JsonPropertyName("name")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Name { get; set; }
    }

    /// <summary>扩展思考配置：budget_tokens 为思考预算，必须为数字。</summary>
    public class AnthropicThinking
    {
        /// <summary>固定为 enabled。</summary>
        [JsonPropertyName("type")]
        public string Type { get; set; } = "enabled";

        /// <summary>思考预算 token 数。</summary>
        [JsonPropertyName("budget_tokens")]
        public int BudgetTokens { get; set; } = 4096;
    }

    /// <summary>Anthropic SSE 事件。事件类型在 JSON 的 type 字段中。</summary>
    public class AnthropicStreamEvent
    {
        /// <summary>事件类型，例如 message_start / content_block_delta / message_stop。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>内容块索引，content_block_* 事件使用。</summary>
        [JsonPropertyName("index")]
        public int? Index { get; set; }

        /// <summary>message_start 事件携带的消息体（含首段 usage）。</summary>
        [JsonPropertyName("message")]
        public AnthropicMessagePayload? Message { get; set; }

        /// <summary>content_block_start 事件携带的块起始信息。</summary>
        [JsonPropertyName("content_block")]
        public AnthropicContentBlockStart? ContentBlock { get; set; }

        /// <summary>content_block_delta / message_delta 事件的增量。</summary>
        [JsonPropertyName("delta")]
        public AnthropicDelta? Delta { get; set; }

        /// <summary>message_delta 事件携带的末段 usage。</summary>
        [JsonPropertyName("usage")]
        public AnthropicUsage? Usage { get; set; }

        /// <summary>error 事件的错误详情。</summary>
        [JsonPropertyName("error")]
        public AnthropicError? Error { get; set; }

        /// <summary>协议扩展字段兜底。</summary>
        [JsonExtensionData]
        public Dictionary<string, JsonElement>? ExtraFields { get; set; }
    }

    /// <summary>message_start 事件中的消息体。</summary>
    public class AnthropicMessagePayload
    {
        /// <summary>消息 id。</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        /// <summary>模型标识。</summary>
        [JsonPropertyName("model")]
        public string? Model { get; set; }

        /// <summary>首段用量：输入与缓存读写量。</summary>
        [JsonPropertyName("usage")]
        public AnthropicUsage? Usage { get; set; }
    }

    /// <summary>content_block_start 事件中的块起始信息。</summary>
    public class AnthropicContentBlockStart
    {
        /// <summary>块类型。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>tool_use 块的调用 id。</summary>
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        /// <summary>tool_use 块的函数名。</summary>
        [JsonPropertyName("name")]
        public string? Name { get; set; }
    }

    /// <summary>事件增量：文本、思考、工具入参分片或结束原因。</summary>
    public class AnthropicDelta
    {
        /// <summary>增量类型：text_delta / thinking_delta / input_json_delta 等。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>正文增量。</summary>
        [JsonPropertyName("text")]
        public string? Text { get; set; }

        /// <summary>思考内容增量。</summary>
        [JsonPropertyName("thinking")]
        public string? Thinking { get; set; }

        /// <summary>工具入参 JSON 分片。</summary>
        [JsonPropertyName("partial_json")]
        public string? PartialJson { get; set; }

        /// <summary>结束原因：end_turn / tool_use / max_tokens / stop_sequence。</summary>
        [JsonPropertyName("stop_reason")]
        public string? StopReason { get; set; }
    }

    /// <summary>Anthropic 用量。输入与缓存量在 message_start 给出，输出量在 message_delta 给出。</summary>
    public class AnthropicUsage
    {
        /// <summary>输入 token 数（不含缓存读写量）。</summary>
        [JsonPropertyName("input_tokens")]
        public int InputTokens { get; set; }

        /// <summary>输出 token 数。</summary>
        [JsonPropertyName("output_tokens")]
        public int OutputTokens { get; set; }

        /// <summary>写入缓存的输入 token 数。</summary>
        [JsonPropertyName("cache_creation_input_tokens")]
        public int CacheCreationInputTokens { get; set; }

        /// <summary>命中缓存的输入 token 数。</summary>
        [JsonPropertyName("cache_read_input_tokens")]
        public int CacheReadInputTokens { get; set; }
    }

    /// <summary>error 事件的错误详情。</summary>
    public class AnthropicError
    {
        /// <summary>错误类型。</summary>
        [JsonPropertyName("type")]
        public string? Type { get; set; }

        /// <summary>错误消息。</summary>
        [JsonPropertyName("message")]
        public string? Message { get; set; }
    }
}
