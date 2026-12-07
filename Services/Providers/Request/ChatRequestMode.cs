namespace DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization
{
    /// <summary>
    /// 请求形态：决定历史 reasoning_content 的回传规则。
    /// <para>
    /// 依据 DeepSeek 官方 thinking_mode 文档：
    /// 请求携带 tools 时，历史轮次的 reasoning_content 必须全量回传，且会被拼接进上下文，
    /// 未正确回传会返回 HTTP 400；请求不携带 tools 时该字段无需回传，传了也会被忽略。
    /// </para>
    /// <para>
    /// 因此本枚举是「协议约束」而非「裁剪策略」：由装配阶段的工具集是否为空唯一决定，
    /// 禁止在规范化内部做运行时启发式推断。
    /// 归入 Normalization 命名空间是因为它直接决定规则集的行为（是否需要 reasoning 回传）。
    /// </para>
    /// </summary>
    public enum ChatRequestMode
    {
        /// <summary>携带工具定义。默认值，与重构前行为一致。</summary>
        ToolEnabled = 0,

        /// <summary>不携带工具定义。</summary>
        ToolDisabled = 1
    }
}
