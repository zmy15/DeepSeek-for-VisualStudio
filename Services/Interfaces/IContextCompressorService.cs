using DeepSeek_v4_for_VisualStudio.Models;
using System.Collections.Generic;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 上下文压缩服务接口 — 当 Token 预算接近上限时把早期消息压缩为摘要。
    /// <para>
    /// 实现方为无状态策略：只产出摘要，不保存摘要；
    /// 摘要的存储与生命周期由会话存储（<c>SessionHistory</c>）统一负责。
    /// </para>
    /// </summary>
    public interface IContextCompressorService
    {
        /// <summary>压缩配置（阈值、保留轮次、提示词模板等）。</summary>
        CompressionConfig Config { get; }
    }
}
