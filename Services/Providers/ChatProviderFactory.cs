using DeepSeek_v4_for_VisualStudio.Models;
using System;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers
{
    /// <summary>
    /// 按端点配置中声明的协议创建对应 <see cref="IChatCompletionProvider"/>。
    /// 装配层（DI 注册、UI 初始化、基准程序）统一走本工厂，
    /// 避免各处散落 new 导致协议分支遗漏。
    /// </summary>
    public static class ChatProviderFactory
    {
        /// <summary>
        /// 创建协议对应的 Provider 实例。
        /// </summary>
        /// <param name="config">端点解析结果，含 BaseUrl、Key、Model 与协议标识。</param>
        /// <param name="requestTimeoutSeconds">请求超时秒数，null 表示沿用各 Provider 默认值。</param>
        /// <returns>
        /// <see cref="ApiProtocol.OpenAiChat"/> 恒返回 <see cref="DeepSeekProvider"/>（含自定义端点场景，
        /// 与协议维度引入前的行为完全一致）；其余协议返回对应的新实现。
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> 为 null 时抛出。</exception>
        /// <exception cref="ArgumentOutOfRangeException">协议取值超出已知范围时抛出。</exception>
        public static IChatCompletionProvider Create(DeepSeekEndpointConfig config, int? requestTimeoutSeconds)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            switch (config.Protocol)
            {
                case ApiProtocol.AnthropicMessages:
                    return new AnthropicProvider(
                        config.ApiKey, config.Model, requestTimeoutSeconds,
                        config.BaseUrl, config.IsVision, isCustom: true);

                case ApiProtocol.OpenAiResponses:
                    return new ResponsesProvider(
                        config.ApiKey, config.Model, requestTimeoutSeconds,
                        config.BaseUrl, config.IsVision, isCustom: true);

                case ApiProtocol.OpenAiChat:
                    return CreateDeepSeek(config, requestTimeoutSeconds);

                default:
                    throw new ArgumentOutOfRangeException(
                        nameof(config), config.Protocol, "未知的 API 协议类型");
            }
        }

        /// <summary>
        /// 创建 <see cref="DeepSeekProvider"/> 具体实例。
        /// 供需要 <see cref="IDeepSeekApiService"/> 专有能力（余额、FIM、计价）的调用点使用。
        /// </summary>
        /// <param name="config">端点解析结果。</param>
        /// <param name="requestTimeoutSeconds">请求超时秒数。</param>
        /// <returns>DeepSeek Provider 实例。</returns>
        /// <exception cref="ArgumentNullException"><paramref name="config"/> 为 null 时抛出。</exception>
        public static DeepSeekProvider CreateDeepSeek(DeepSeekEndpointConfig config, int? requestTimeoutSeconds)
        {
            if (config == null)
                throw new ArgumentNullException(nameof(config));

            return new DeepSeekProvider(
                config.ApiKey, config.Model, requestTimeoutSeconds,
                config.BaseUrl, config.IsVision, config.IsCustom,
                ApiProtocol.OpenAiChat);
        }
    }
}
