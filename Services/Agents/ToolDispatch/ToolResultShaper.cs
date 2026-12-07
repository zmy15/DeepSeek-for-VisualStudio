using System;
using DeepSeek_v4_for_VisualStudio.Services;

namespace DeepSeek_v4_for_VisualStudio.Services.Agents.ToolDispatch
{
    /// <summary>
    /// 工具结果整形：统一入口，委托既有 <see cref="ToolResultCompactor"/> 的分级裁剪策略。
    /// <para>
    /// 本类型只做「分流与委托」，不改动裁剪规则本身：
    /// 永不截断工具（runSubagent / web_search / fetch_webpage）的豁免、
    /// head-tail 保留比例、大窗口放大倍数均由 <see cref="ToolResultCompactor"/> 决定。
    /// </para>
    /// <para>
    /// 与计划签名的差异：计划的形态是 (toolName, rawResult, contextWindowTokens)，
    /// 但既有裁剪器依据「模型标识」而非窗口数值判定分支，故此处保留 model 参数以避免语义漂移。
    /// </para>
    /// </summary>
    internal sealed class ToolResultShaper
    {
        private readonly IToolResultCompactor _compactor;

        /// <summary>构造整形器。</summary>
        /// <param name="compactor">既有裁剪器实例，不能为 null。</param>
        /// <exception cref="ArgumentNullException"><paramref name="compactor"/> 为 null。</exception>
        /// <remarks>
        /// 参数类型为接口而非具体类：<c>BuiltInToolService.ToolResultCompactor</c> 的公开类型就是
        /// <see cref="IToolResultCompactor"/>，取具体类会强制调用方向下转型。
        /// </remarks>
        public ToolResultShaper(IToolResultCompactor compactor)
        {
            _compactor = compactor ?? throw new ArgumentNullException(nameof(compactor));
        }

        /// <summary>
        /// 裁剪工具结果。
        /// </summary>
        /// <param name="toolName">工具名。</param>
        /// <param name="rawResult">原始结果。</param>
        /// <param name="model">当前模型标识，决定大窗口放大倍数。</param>
        /// <returns>裁剪后的结果；无需裁剪时原样返回。</returns>
        public string Shape(string toolName, string rawResult, string model)
            => _compactor.CompactToolResultForContext(toolName, rawResult, model);
    }
}
