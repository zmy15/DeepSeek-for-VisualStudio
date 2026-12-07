namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 流式批处理的正文累积规则（从 UI 批处理中拆出，便于单测）。
    ///
    /// 背景：流式帧分两条互不混合的通道——
    ///   c  = 过程时间线快照（工具调用、思考片段、中间步骤），只进过程折叠块；
    ///   fc = 最终答复全文，只进折叠块之外的答复区。
    /// 旧实现把「时间线 + 正文」合并成一个 c，于是答复文本跟着工具调用行一起
    /// 留在折叠块里；答复增量还会被整段快照挤掉，表现为「有工具调用时最终回答不流式」。
    /// 通道拆开后这里只剩刷新节流的增长量判定。
    /// </summary>
    internal static class StreamBatchContentRules
    {
        /// <summary>
        /// 过程区是否已增长到值得重推整段。按"自上次刷新以来的增长量"判定，
        /// 不能用绝对长度——否则时间线一旦超过阈值就会每次增量都触发整段重推。
        /// </summary>
        public static bool GrewEnough(int currentLength, int lastFlushedLength, int interval)
            => currentLength - lastFlushedLength >= interval;
    }
}
