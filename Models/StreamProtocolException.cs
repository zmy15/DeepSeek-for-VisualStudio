using System;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// 流式响应中服务端返回协议级错误（Anthropic 的 error 事件、Responses 的 response.failed）。
    /// 单独定义类型是为了不被流式解析的容错 catch（仅捕获 JSON/格式/无效操作异常）吞掉，
    /// 确保错误能向上传播给调用方展示。
    /// </summary>
    public sealed class StreamProtocolException : Exception
    {
        /// <summary>
        /// 构造协议错误异常。
        /// </summary>
        /// <param name="message">服务端返回的错误消息。</param>
        public StreamProtocolException(string message) : base(message)
        {
        }
    }
}
