namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Streaming
{
    /// <summary>
    /// 流事件接收端。
    /// <para>
    /// 编排层实现本接口接收正文 / 思维链 / 工具增量，替代原先「把伪前缀拼进 content
    /// 再由上层按字符串前缀解析」的做法。
    /// </para>
    /// <para>
    /// 迁移状态：接口已就绪，待 <c>ChatStreamAsync</c> 签名切换时接入。
    /// </para>
    /// </summary>
    public interface IChatStreamSink
    {
        /// <summary>接收一个流事件。</summary>
        /// <param name="streamEvent">结构化事件，不能为 null。</param>
        void OnEvent(ChatStreamEvent streamEvent);
    }
}
