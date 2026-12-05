using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Services.Telemetry
{
    /// <summary>
    /// 前缀缓存命中遥测接收端。
    /// <para>
    /// 原 <c>[CACHE]</c> 伪前缀只承载诊断信息，改为结构化回调后仅由本类消费，
    /// 不进入任何消息历史，也不会污染发送给模型的 content。
    /// </para>
    /// </summary>
    public interface ICacheHitTelemetrySink
    {
        /// <summary>记录一次缓存命中统计。</summary>
        /// <param name="cachedTokens">命中缓存的 token 数。</param>
        /// <param name="promptTokens">prompt 总 token 数。</param>
        void OnCacheStats(int cachedTokens, int promptTokens);
    }

    /// <summary>默认实现：写入 Logger 诊断日志。</summary>
    public sealed class CacheHitTelemetrySink : ICacheHitTelemetrySink
    {
        /// <summary>单例实例（无状态，可安全共享）。</summary>
        public static CacheHitTelemetrySink Instance { get; } = new CacheHitTelemetrySink();

        /// <inheritdoc />
        public void OnCacheStats(int cachedTokens, int promptTokens)
        {
            int total = promptTokens <= 0 ? 0 : promptTokens;
            if (total == 0)
                return;

            double rate = (double)cachedTokens / total;
            Logger.Info($"[Cache] 命中 {cachedTokens}/{total} tokens ({rate:P0})");
        }
    }
}
