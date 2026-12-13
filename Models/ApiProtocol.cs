using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// 线上 API 协议类型。
    /// 0 值保持为默认，兼容所有在引入协议维度之前持久化的旧配置。
    /// </summary>
    public enum ApiProtocol
    {
        /// <summary>OpenAI Chat Completions 兼容协议（DeepSeek 官方端点也属此类）。</summary>
        OpenAiChat = 0,

        /// <summary>Anthropic Messages 协议（POST /v1/messages）。</summary>
        AnthropicMessages = 1,

        /// <summary>OpenAI Responses 协议（POST /v1/responses）。</summary>
        OpenAiResponses = 2
    }

    /// <summary>
    /// <see cref="ApiProtocol"/> 的字符串标识、本地化键与容错解析辅助。
    /// 持久化一律使用稳定的 wireId 字符串，避免枚举值顺序变化破坏已保存的配置文件。
    /// </summary>
    public static class ApiProtocolExtensions
    {
        /// <summary>wireId：OpenAI Chat Completions 兼容协议。</summary>
        public const string OpenAiChatWireId = "openai-chat";

        /// <summary>wireId：Anthropic Messages 协议。</summary>
        public const string AnthropicMessagesWireId = "anthropic-messages";

        /// <summary>wireId：OpenAI Responses 协议。</summary>
        public const string OpenAiResponsesWireId = "openai-responses";

        private static readonly ApiProtocol[] AllProtocols =
        {
            ApiProtocol.OpenAiChat,
            ApiProtocol.AnthropicMessages,
            ApiProtocol.OpenAiResponses
        };

        /// <summary>
        /// 全部可选协议，供设置界面的协议下拉框按固定顺序绑定。
        /// 返回共享只读数组，调用方不得修改。
        /// </summary>
        public static IReadOnlyList<ApiProtocol> All => AllProtocols;

        /// <summary>
        /// 转为持久化用的稳定字符串标识。
        /// </summary>
        /// <param name="protocol">待转换的协议。</param>
        /// <returns>固定的 wireId 字符串；未知枚举值回退为 OpenAI Chat 的标识。</returns>
        public static string ToWireId(this ApiProtocol protocol)
        {
            switch (protocol)
            {
                case ApiProtocol.AnthropicMessages:
                    return AnthropicMessagesWireId;
                case ApiProtocol.OpenAiResponses:
                    return OpenAiResponsesWireId;
                case ApiProtocol.OpenAiChat:
                default:
                    // 未知枚举值（例如未来新增但本版本不认识的协议）一律按默认协议处理，
                    // 保证配置文件被新版本写入后回退到旧版本时仍可用。
                    return OpenAiChatWireId;
            }
        }

        /// <summary>
        /// 从持久化字符串解析协议。
        /// </summary>
        /// <param name="wireId">已保存的标识，可为 null、空或历史遗留的自由文本。</param>
        /// <returns>解析出的协议；null、空白或无法识别时回退 <see cref="ApiProtocol.OpenAiChat"/>。</returns>
        public static ApiProtocol FromWireId(string? wireId)
        {
            if (string.IsNullOrWhiteSpace(wireId))
                return ApiProtocol.OpenAiChat;

            var trimmed = wireId.Trim();

            // 兼容两种写法：稳定 wireId（openai-chat）与枚举名（OpenAiChat）。
            if (string.Equals(trimmed, OpenAiChatWireId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, nameof(ApiProtocol.OpenAiChat), StringComparison.OrdinalIgnoreCase))
            {
                return ApiProtocol.OpenAiChat;
            }

            if (string.Equals(trimmed, AnthropicMessagesWireId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, nameof(ApiProtocol.AnthropicMessages), StringComparison.OrdinalIgnoreCase))
            {
                return ApiProtocol.AnthropicMessages;
            }

            if (string.Equals(trimmed, OpenAiResponsesWireId, StringComparison.OrdinalIgnoreCase)
                || string.Equals(trimmed, nameof(ApiProtocol.OpenAiResponses), StringComparison.OrdinalIgnoreCase))
            {
                return ApiProtocol.OpenAiResponses;
            }

            return ApiProtocol.OpenAiChat;
        }

        /// <summary>
        /// 本地化资源键的末段，例如 "anthropicMessages"，
        /// 用于拼接 <c>DeepSeek.Chat.protocol.{key}</c> 形式的显示名。
        /// </summary>
        /// <param name="protocol">待取键的协议。</param>
        /// <returns>camelCase 形式的资源键后缀。</returns>
        public static string ToResourceKey(this ApiProtocol protocol)
        {
            switch (protocol)
            {
                case ApiProtocol.AnthropicMessages:
                    return "anthropicMessages";
                case ApiProtocol.OpenAiResponses:
                    return "openAiResponses";
                case ApiProtocol.OpenAiChat:
                default:
                    return "openAiChat";
            }
        }
    }

    /// <summary>
    /// 把 <see cref="ApiProtocol"/> 序列化为 wireId 字符串的 JSON 转换器。
    /// 读取时对未知值、数字越界与 null 全部容错回退，避免旧配置文件导致反序列化异常。
    /// </summary>
    public sealed class ApiProtocolJsonConverter : JsonConverter<ApiProtocol>
    {
        /// <summary>
        /// 读取协议值。
        /// </summary>
        /// <param name="reader">JSON 读取器，当前 Token 应为字符串或数字。</param>
        /// <param name="typeToConvert">目标类型（框架传入）。</param>
        /// <param name="options">序列化选项（框架传入）。</param>
        /// <returns>解析结果；无法识别时回退 <see cref="ApiProtocol.OpenAiChat"/>。</returns>
        public override ApiProtocol Read(
            ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String)
                return ApiProtocolExtensions.FromWireId(reader.GetString());

            if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out var numeric))
            {
                // 兼容早期可能写入的数字形式；越界值一律回退默认协议。
                return numeric switch
                {
                    1 => ApiProtocol.AnthropicMessages,
                    2 => ApiProtocol.OpenAiResponses,
                    _ => ApiProtocol.OpenAiChat
                };
            }

            if (reader.TokenType == JsonTokenType.Null)
                return ApiProtocol.OpenAiChat;

            // 其他 Token 类型（对象/数组等）说明配置已损坏，跳过该值并回退默认协议。
            reader.Skip();
            return ApiProtocol.OpenAiChat;
        }

        /// <summary>
        /// 写入协议值。
        /// </summary>
        /// <param name="writer">JSON 写入器。</param>
        /// <param name="value">待写入的协议。</param>
        /// <param name="options">序列化选项（框架传入）。</param>
        public override void Write(Utf8JsonWriter writer, ApiProtocol value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToWireId());
    }
}
