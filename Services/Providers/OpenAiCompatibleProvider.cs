using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Context;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Normalization;
using DeepSeek_v4_for_VisualStudio.Services.Providers.Streaming;
using DeepSeek_v4_for_VisualStudio.Services.Telemetry;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DeepSeek_v4_for_VisualStudio.Services.Providers
{
    public class OpenAiCompatibleProvider : IChatCompletionProvider
    {
        protected readonly HttpClient _httpClient;
        /// <summary>通用 OpenAI 兼容端点的默认 Base URL。</summary>
        public const string DefaultOpenAiBaseUrl = "https://api.openai.com/v1";
        // 注意：相对路径不能以 / 开头 —— HttpClient 对以 / 开头的相对 URI 会
        // 从主机根开始拼接，丢失 BaseAddress 中的路径段（如自定义端点的 /v1）。
        protected const string ChatEndpoint = "chat/completions";

        /// <summary>
        /// 聊天补全端点相对路径。基类为 OpenAI Chat Completions 的 chat/completions，
        /// 协议子类覆写为 messages（Anthropic）或 responses（OpenAI Responses）。
        /// </summary>
        protected virtual string ChatEndpointPath => ChatEndpoint;

        private readonly string _defaultBaseUrl;
        protected readonly string ProviderName;

        /// <summary>当前 API Key。协议子类在请求级注入认证头时需要（如 Anthropic 的 x-api-key）。</summary>
        private string _apiKey = string.Empty;

        /// <summary>本次流式请求实际使用的模型名，供默认流解析实现做成本统计。</summary>
        private string _currentRequestModel = string.Empty;

        /// <summary>Provider 标识，供路由、诊断和后续协议选择使用。</summary>
        public string ProviderId => ProviderName;

        /// <summary>当前 Provider 使用的线上协议，默认 OpenAI Chat 兼容协议。</summary>
        public ApiProtocol Protocol { get; protected set; } = ApiProtocol.OpenAiChat;

        /// <summary>当前使用的 API 端点 Base URL（实例级别，支持运行时热切换）。</summary>
        private volatile string _baseUrl;

        /// <summary>ServicePointManager 是否已配置（全局一次性初始化）</summary>
        private static volatile bool _servicePointConfigured;
        private static readonly object _spInitLock = new object();

        private string _model;

        /// <summary>
        /// 前缀缓存稳定性管理器（可选注入）。
        /// 设置后，每次 ChatStreamAsync 调用前会自动检查前缀指纹并记录漂移。
        /// </summary>
        public PrefixCacheManager? PrefixCache { get; set; }

        /// <summary>
        /// 最近一次 API 调用的 Usage 信息（含 Cache 命中统计）。
        /// 流式调用结束后更新，非流式调用后立即可用。
        /// </summary>
        public DeepSeekUsage? LastUsage { get; protected set; }

        /// <summary>
        /// 最近一次流式调用的结束原因（stop / tool_calls / length 等）。
        /// 协议子类在解析自家事件时写入，基类收尾逻辑统一读取。
        /// </summary>
        public string? LastFinishReason { get; protected set; }

        /// <summary>
        /// 每次 ChatStreamAsync 正常完成后触发。UI 可据此刷新上下文与 Token 统计。
        /// </summary>
        public event Action? RequestCompleted;

        /// <summary>
        /// 最近一次 Chat API 实际发送的消息列表（清洗/规则处理后的最终版本）。
        /// Handoff 时优先转发此快照，确保目标 Agent 使用与服务器缓存完全一致的 messages 长度和字段。
        /// </summary>
        public IReadOnlyList<ChatApiMessage>? LastSentMessages { get; private set; }

        // ── 线程安全的累计统计字段（使用 Interlocked 保证多 Agent 并行调用时正确累加）──
        private long _totalCacheHitTokens;
        private long _totalCacheMissTokens;
        private long _totalPromptTokens;
        private long _totalCompletionTokens;
        protected double TotalSessionCostYuanValue;
        protected double TotalSessionCostUsdValue;

        /// <summary>
        /// 累计 Chat API 统计（跨所有 API 调用汇总，含 Agent 内部调用）。
        /// 在每次 API 调用后自动累加。调用 <see cref="ResetAccumulatedStats"/> 重置。
        /// </summary>
        public long TotalCacheHitTokens => Interlocked.Read(ref _totalCacheHitTokens);
        public long TotalCacheMissTokens => Interlocked.Read(ref _totalCacheMissTokens);
        public long TotalPromptTokens => Interlocked.Read(ref _totalPromptTokens);
        public long TotalCompletionTokens => Interlocked.Read(ref _totalCompletionTokens);

        /// <summary>
        /// 累计费用（元，人民币，国内价目）。每次 API 调用按"实际模型 × 调用时点的高峰/空闲时段"单价计价后累加。
        /// </summary>
        public double TotalSessionCostYuan => Volatile.Read(ref TotalSessionCostYuanValue);

        /// <summary>
        /// 累计费用（美元，国际价目）。与人民币双轨累计，显示时按账户币种取用。
        /// </summary>
        public double TotalSessionCostUsd => Volatile.Read(ref TotalSessionCostUsdValue);

        /// <summary>
        /// 累计 Cache 命中率（0.0 ~ 1.0）。
        /// </summary>
        public double TotalCacheHitRate
        {
            get
            {
                long hit = Interlocked.Read(ref _totalCacheHitTokens);
                long miss = Interlocked.Read(ref _totalCacheMissTokens);
                long total = hit + miss;
                return total > 0 ? (double)hit / total : 0;
            }
        }

        /// <summary>
        /// 重置累计 Chat 统计（新会话开始时调用）。
        /// 账户币种为账户级属性，不随会话重置。
        /// </summary>
        public void ResetAccumulatedStats()
        {
            Interlocked.Exchange(ref _totalCacheHitTokens, 0);
            Interlocked.Exchange(ref _totalCacheMissTokens, 0);
            Interlocked.Exchange(ref _totalPromptTokens, 0);
            Interlocked.Exchange(ref _totalCompletionTokens, 0);
            Interlocked.Exchange(ref TotalSessionCostYuanValue, 0.0);
            Interlocked.Exchange(ref TotalSessionCostUsdValue, 0.0);
        }

        /// <summary>
        /// 通知监听方：本次 ChatStreamAsync 已正常结束。
        /// 事件处理异常不能影响 API 流本身。
        /// </summary>
        protected void RaiseRequestCompleted()
        {
            try
            {
                RequestCompleted?.Invoke();
            }
            catch (Exception ex)
            {
                Logger.Warn($"[API] RequestCompleted 事件处理失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 从持久化数据恢复累计 Chat 统计（重启后调用）。
        /// </summary>
        public void RestoreAccumulatedStats(long hitTokens, long missTokens, long promptTokens, long completionTokens, double costYuan, double costUsd)
        {
            Interlocked.Exchange(ref _totalCacheHitTokens, hitTokens);
            Interlocked.Exchange(ref _totalCacheMissTokens, missTokens);
            Interlocked.Exchange(ref _totalPromptTokens, promptTokens);
            Interlocked.Exchange(ref _totalCompletionTokens, completionTokens);
            Interlocked.Exchange(ref TotalSessionCostYuanValue, costYuan);
            Interlocked.Exchange(ref TotalSessionCostUsdValue, costUsd);
        }

        // ── 单轮统计快照（用于显示"本次问答"的 Cache 命中率，而非整个 Session 累计值）──
        private long _snapshotCacheHitTokens;
        private long _snapshotCacheMissTokens;
        private long _snapshotPromptTokens;
        private long _snapshotCompletionTokens;

        /// <summary>
        /// 对当前累计值拍摄快照，后续调用 <see cref="GetCacheDelta"/> 可获取自快照以来的增量。
        /// 应在每次用户消息/Agent 工作流开始时调用。
        /// </summary>
        public void TakeCacheSnapshot()
        {
            Interlocked.Exchange(ref _snapshotCacheHitTokens, Interlocked.Read(ref _totalCacheHitTokens));
            Interlocked.Exchange(ref _snapshotCacheMissTokens, Interlocked.Read(ref _totalCacheMissTokens));
            Interlocked.Exchange(ref _snapshotPromptTokens, Interlocked.Read(ref _totalPromptTokens));
            Interlocked.Exchange(ref _snapshotCompletionTokens, Interlocked.Read(ref _totalCompletionTokens));
        }

        /// <summary>
        /// 获取自上次快照以来的 Cache 统计增量（本次问答的 Token 消耗）。
        /// 返回 (hitTokens, missTokens, promptTokens, completionTokens)。
        /// </summary>
        public (long Hit, long Miss, long Prompt, long Completion) GetCacheDelta()
        {
            long currentHit = Interlocked.Read(ref _totalCacheHitTokens);
            long currentMiss = Interlocked.Read(ref _totalCacheMissTokens);
            long currentPrompt = Interlocked.Read(ref _totalPromptTokens);
            long currentCompletion = Interlocked.Read(ref _totalCompletionTokens);

            long deltaHit = currentHit - Interlocked.Read(ref _snapshotCacheHitTokens);
            long deltaMiss = currentMiss - Interlocked.Read(ref _snapshotCacheMissTokens);
            long deltaPrompt = currentPrompt - Interlocked.Read(ref _snapshotPromptTokens);
            long deltaCompletion = currentCompletion - Interlocked.Read(ref _snapshotCompletionTokens);

            return (deltaHit, deltaMiss, deltaPrompt, deltaCompletion);
        }

        /// <summary>
        /// 线程安全地累加一次 API 调用的 Usage 统计到累计值（Chat API）。
        /// 同时按"本次调用的实际模型 × 调用结束时点的高峰/空闲时段"单价，以国内（¥）和国际（$）
        /// 两套价目双轨累计费用；显示时按账户币种（余额 API 自动捕获）取用，
        /// 避免首次余额查询前或账户类型判定前后出现混币种累加。
        /// </summary>
        /// <param name="usage">本次调用的 usage</param>
        /// <param name="effectiveModel">本次调用实际使用的模型；为空时使用实例当前模型</param>
        protected void AccumulateStats(DeepSeekUsage usage, string? effectiveModel = null)
        {
            Interlocked.Add(ref _totalCacheHitTokens, usage.EffectiveHitTokens);
            Interlocked.Add(ref _totalCacheMissTokens, usage.EffectiveMissTokens);
            Interlocked.Add(ref _totalPromptTokens, usage.PromptTokens);
            Interlocked.Add(ref _totalCompletionTokens, usage.CompletionTokens);
            AccumulateProviderCost(usage, effectiveModel);
        }

        /// <summary>由具体 Provider 根据自身计价规则累加费用；通用实现默认不收费。</summary>
        protected virtual void AccumulateProviderCost(DeepSeekUsage usage, string? effectiveModel) { }

        /// <summary>
        /// 线程安全地累加费用（double 无 Interlocked.Add 重载，使用 CAS 循环）。
        /// </summary>
        protected void AddAccumulatedCost(double costYuan, double costUsd)
        {
            AddAccumulatedCost(ref TotalSessionCostYuanValue, costYuan);
            AddAccumulatedCost(ref TotalSessionCostUsdValue, costUsd);
        }

        /// <summary>CAS 循环累加单个 double 字段。</summary>
        private static void AddAccumulatedCost(ref double field, double cost)
        {
            if (cost <= 0) return;
            double initial, updated;
            do
            {
                initial = Volatile.Read(ref field);
                updated = initial + cost;
            } while (Interlocked.CompareExchange(ref field, updated, initial) != initial);
        }

        public OpenAiCompatibleProvider(string apiKey, string model = "gpt-4o-mini",
            int? requestTimeoutSeconds = null, string? baseUrl = null,
            bool isVision = false, bool isCustom = false,
            ApiProtocol protocol = ApiProtocol.OpenAiChat)
            : this(apiKey, model, requestTimeoutSeconds, baseUrl, isVision, isCustom,
                DefaultOpenAiBaseUrl, "OpenAI-compatible", protocol)
        {
        }

        protected OpenAiCompatibleProvider(string apiKey, string model,
            int? requestTimeoutSeconds, string? baseUrl, bool isVision, bool isCustom,
            string defaultBaseUrl, string providerName,
            ApiProtocol protocol = ApiProtocol.OpenAiChat)
        {
            _defaultBaseUrl = defaultBaseUrl;
            ProviderName = providerName;
            Protocol = protocol;
            _model = model;
            CurrentIsVision = isVision;
            CurrentIsCustom = isCustom;
            _baseUrl = NormalizeBaseUrl(baseUrl, _defaultBaseUrl);

            // ── 确保全局 ServicePoint 配置仅初始化一次 ──
            ConfigureServicePointManagerOnce();

            // ── 创建优化的 HttpClientHandler ──
            //     目标：最大化 Agent 间 TCP 连接复用，提高服务端缓存亲和性概率。
            //     同一 HttpClient 实例的所有请求共享连接池；
            //     所有 Agent 通过 AgentFactory 共享同一个 DeepSeekProvider → 同一个 HttpClient。
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = true,
            };

            // ── LLM 请求超时可配置（P2，序号 22）；默认保持原行为 5 分钟 ──
            int timeoutSeconds = NormalizeRequestTimeoutSeconds(requestTimeoutSeconds);

            _httpClient = new HttpClient(handler)
            {
                BaseAddress = new Uri(_baseUrl),
                Timeout = TimeSpan.FromSeconds(timeoutSeconds)
            };

            _apiKey = apiKey ?? string.Empty;
            _httpClient.DefaultRequestHeaders.Authorization =
                new AuthenticationHeaderValue("Bearer", apiKey);

            ApplyProviderHeaders(_httpClient, _baseUrl);

            Logger.Info($"[HTTP] {ProviderName} HttpClient 创建完成 (" +
                $"DefaultConnectionLimit={ServicePointManager.DefaultConnectionLimit}, " +
                $"MaxIdleTime={ServicePointManager.MaxServicePointIdleTime}ms)");
        }

        /// <summary>
        /// 测试用构造函数 — 接受外部 HttpClient（用于 Mock HTTP 处理程序）。
        /// </summary>
        public OpenAiCompatibleProvider(HttpClient httpClient, string model = "gpt-4o-mini",
            string? baseUrl = null, bool isVision = false, bool isCustom = false,
            ApiProtocol protocol = ApiProtocol.OpenAiChat)
            : this(httpClient, model, baseUrl, isVision, isCustom,
                DefaultOpenAiBaseUrl, "OpenAI-compatible", protocol)
        {
        }

        protected OpenAiCompatibleProvider(HttpClient httpClient, string model,
            string? baseUrl, bool isVision, bool isCustom,
            string defaultBaseUrl, string providerName,
            ApiProtocol protocol = ApiProtocol.OpenAiChat)
        {
            _defaultBaseUrl = defaultBaseUrl;
            ProviderName = providerName;
            Protocol = protocol;
            _model = model;
            CurrentIsVision = isVision;
            CurrentIsCustom = isCustom;
            _baseUrl = NormalizeBaseUrl(baseUrl, _defaultBaseUrl);
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            if (_httpClient.BaseAddress == null)
                _httpClient.BaseAddress = new Uri(_baseUrl);
        }

        /// <summary>
        /// 规范化 Base URL：
        /// 1. 用户粘贴完整 chat 端点（/chat/completions 结尾）→ 剥离；
        /// 2. 确保以 / 结尾 —— HttpClient 的 BaseAddress 必须以 / 结尾，
        ///    相对请求路径（不带前导 /）才能正确追加，否则会丢失路径段（如 /v1）。
        /// </summary>
        private static string NormalizeBaseUrl(string? baseUrl, string defaultBaseUrl)
        {
            var trimmed = string.IsNullOrWhiteSpace(baseUrl)
                ? defaultBaseUrl
                : baseUrl.Trim();
            if (trimmed.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase))
                trimmed = trimmed.Substring(0, trimmed.Length - "/chat/completions".Length);
            return trimmed.TrimEnd('/') + "/";
        }

        /// <summary>当前使用的 API 端点 Base URL。</summary>
        public string BaseUrl => _baseUrl;

        protected virtual void ApplyProviderHeaders(HttpClient httpClient, string baseUrl) { }

        // ── 协议扩展点 ─────────────────────────────────────────────────────────
        // 设计意图：ChatStreamAsync 的重试、读超时、诊断转储、内容缓冲等骨架逻辑
        // 对所有协议一致；各协议（OpenAI Chat / Anthropic Messages / OpenAI Responses）
        // 的差异只体现在端点路径、请求体形状、请求头、SSE 行格式与事件解析上。
        // 因此子类只覆写下列钩子，不得整体重写 ChatStreamAsync —— 否则会绕过
        // 读超时保护与统一重试策略。
        // ─────────────────────────────────────────────────────────────────────

        /// <summary>
        /// 流开始前的重置钩子。协议子类在此清理事件名状态与累积缓冲；
        /// 基类本身无跨行状态，故默认实现为空。
        /// </summary>
        protected virtual void OnStreamStarting()
        {
        }

        /// <summary>
        /// 把协议中立的请求对象映射为线上请求体。
        /// 默认原样返回，即发送 OpenAI Chat Completions 形状。
        /// </summary>
        /// <param name="request">已由基类填充并完成消息规范化的协议中立请求。</param>
        /// <param name="isStreaming">是否为流式调用，决定 stream 字段取值。</param>
        /// <returns>待序列化的线上请求体对象。</returns>
        protected virtual object BuildRequestBody(DeepSeekChatRequest request, bool isStreaming) => request;

        /// <summary>
        /// 在具体 HTTP 请求上注入协议专有请求头（认证方式、API 版本等）。
        /// 必须落在请求级而非 HttpClient 默认头上，避免多协议 Provider 之间相互污染。
        /// </summary>
        /// <param name="httpRequest">即将发送的 HTTP 请求。</param>
        /// <param name="apiKey">当前 API Key。</param>
        protected virtual void ApplyProtocolHeaders(HttpRequestMessage httpRequest, string apiKey)
        {
        }

        /// <summary>
        /// 预处理一行 SSE 文本，输出待解析的 JSON 载荷。
        /// 默认仅接受 OpenAI 兼容的 "data: " 前缀格式。
        /// </summary>
        /// <param name="line">原始行，可能为空行、event 行或注释行。</param>
        /// <param name="jsonData">待解析的 JSON 载荷；返回 false 时无意义。</param>
        /// <returns>该行是否携带可解析载荷。</returns>
        protected virtual bool HandleSseLine(string line, out string? jsonData)
        {
            jsonData = null;
            if (string.IsNullOrEmpty(line) || !line.StartsWith("data: "))
                return false;

            jsonData = line.Substring(6);
            return true;
        }

        /// <summary>
        /// 是否为本协议的流终止标记。基类为 OpenAI 的 [DONE]；
        /// 无 [DONE] 的协议覆写为 false，由终止事件收尾。
        /// </summary>
        /// <param name="jsonData">已剥离前缀的 JSON 载荷。</param>
        /// <returns>为 true 时结束流并执行收尾。</returns>
        protected virtual bool IsStreamDone(string jsonData) => jsonData == "[DONE]";

        /// <summary>
        /// 解析一条 JSON 载荷并填充中立结果。
        /// 默认实现解析 OpenAI Chat Completions 的 chunk 形状，并在此完成用量记账
        /// （<c>LastUsage</c>、累计统计与缓存遥测）。
        /// </summary>
        /// <param name="jsonData">SSE 行内的 JSON 载荷。</param>
        /// <param name="result">待填充的中立结果，调用前已由基类 Reset。</param>
        /// <returns>该行是否产生可产出的内容或状态；false 表示跳过。</returns>
        /// <exception cref="System.Text.Json.JsonException">
        /// 载荷不是合法 JSON 时抛出，由调用方捕获并跳过该行。
        /// </exception>
        protected virtual bool TryParseStreamLine(string jsonData, StreamParseResult result)
        {
            var chunk = JsonSerializer.Deserialize<DeepSeekStreamChunk>(jsonData);

            // P3-7：空 choices 数组（如仅携带 usage 的尾包）会令索引器抛
            // ArgumentOutOfRangeException 且不在调用方 catch 白名单内，直接击穿流迭代器。
            if (chunk?.Choices is { Count: > 0 })
            {
                string? finishReason = chunk.Choices[0]?.FinishReason;
                if (!string.IsNullOrEmpty(finishReason))
                {
                    result.FinishReason = finishReason;
                    LastFinishReason = finishReason;
                    Logger.Info($"[API] 流式响应结束原因: {finishReason}");
                }
            }

            var delta = chunk?.Choices is { Count: > 0 } ? chunk.Choices[0]?.Delta : null;
            if (delta != null)
            {
                result.ReasoningDelta = delta.ReasoningContent;
                result.ContentDelta = delta.Content;
                result.Title = delta.Title;
                if (delta.ToolCalls != null && delta.ToolCalls.Count > 0)
                    result.ToolCallJson = JsonSerializer.Serialize(delta.ToolCalls);
            }

            if (chunk?.Usage != null)
            {
                LastUsage = chunk.Usage;
                result.Usage = chunk.Usage;
                AccumulateStats(chunk.Usage, _currentRequestModel);
                // [CACHE] 伪前缀已移除：缓存统计改由遥测接收端消费，不再进入字符串流
                CacheHitTelemetrySink.Instance.OnCacheStats(
                    (int)chunk.Usage.EffectiveHitTokens,
                    (int)chunk.Usage.PromptTokens);
            }

            return true;
        }

        /// <summary>
        /// 流收尾钩子，用于协议特有的结束处理（如 Anthropic 两段式 usage 合并）。
        /// 基类随后统一执行缓存诊断、转储摘要与 <c>RequestCompleted</c> 事件，
        /// 因此默认实现为空。
        /// </summary>
        /// <param name="finishReason">本次流的结束原因。</param>
        /// <param name="usage">本次流捕获到的用量快照，未捕获时为 null。</param>
        /// <param name="hadTerminalEvent">是否由协议终止事件结束（而非流自然结束）。</param>
        protected virtual void OnStreamCompleted(string? finishReason, DeepSeekUsage? usage, bool hadTerminalEvent)
        {
        }

        /// <summary>
        /// 描述协议映射对请求体做的结构性改写（system 抽取、工具折叠、图片处理等），
        /// 供诊断日志定位跨协议的前缀漂移。基类不做映射，返回空字符串。
        /// </summary>
        /// <param name="request">已填充完成的协议中立请求。</param>
        /// <returns>单行摘要；返回空字符串表示无需输出。</returns>
        protected virtual string DescribeProtocolMapping(DeepSeekChatRequest request) => string.Empty;

        /// <summary>
        /// 图片加载 400 的降级入口：从协议中立请求中剥离图片块。
        /// 默认剥离 image_url 内容块；协议子类按自家图片块形状覆写。
        /// </summary>
        /// <param name="request">待就地修改的协议中立请求。</param>
        /// <param name="strippedCount">被剥离的图片块数量。</param>
        /// <returns>确实剥离了图片时返回 true。</returns>
        protected virtual bool TryStripImageBlocksFromRequest(DeepSeekChatRequest request, out int strippedCount)
            => TryStripImageBlocks(request.Messages, out strippedCount);

        /// <summary>
        /// 全局 ServicePointManager 一次性配置 — 优化 TCP 连接复用。
        /// 
        /// 在 .NET Framework 4.7.2 上，TCP 连接池由 ServicePointManager 全局管理。
        /// 默认 MaxIdleTime=100s, DefaultConnectionLimit=2 对高频 API 调用场景偏保守。
        /// 
        /// 优化策略：
        ///   - DefaultConnectionLimit=10: 提高并发连接数，避免 Agent 切换时等待新连接
        ///   - MaxServicePointIdleTime=300s: 延长空闲连接存活时间，提高 Agent 间复用概率
        ///   - ReusePort=true: 允许端口复用，减少 TIME_WAIT
        /// </summary>
        private static void ConfigureServicePointManagerOnce()
        {
            if (_servicePointConfigured) return;
            lock (_spInitLock)
            {
                if (_servicePointConfigured) return;
                try
                {
                    ServicePointManager.DefaultConnectionLimit = 10;
                    ServicePointManager.MaxServicePointIdleTime = 300_000; // 5 分钟
                    ServicePointManager.Expect100Continue = true;
                    ServicePointManager.ReusePort = true;
                    _servicePointConfigured = true;
                    Logger.Info($"[HTTP] ServicePointManager 全局配置完成: " +
                        $"DefaultConnectionLimit={ServicePointManager.DefaultConnectionLimit}, " +
                        $"MaxIdleTime={ServicePointManager.MaxServicePointIdleTime}ms");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[HTTP] ServicePointManager 配置失败: {ex.Message}");
                }
            }
        }

        public void UpdateModel(string model) => _model = model;

        /// <summary>当前 LLM 请求超时，供运行时设置校验和测试读取。</summary>
        internal TimeSpan RequestTimeout => _httpClient.Timeout;

        /// <summary>
        /// 运行时更新 LLM 请求超时。HttpClient 在后续请求中立即采用新值。
        /// </summary>
        public void UpdateRequestTimeout(int requestTimeoutSeconds)
        {
            int timeoutSeconds = NormalizeRequestTimeoutSeconds(requestTimeoutSeconds);
            _httpClient.Timeout = TimeSpan.FromSeconds(timeoutSeconds);
            Logger.Info($"[HTTP] {ProviderName} 请求超时已更新: {timeoutSeconds}s");
        }

        internal static int NormalizeRequestTimeoutSeconds(int? requestTimeoutSeconds)
        {
            int timeoutSeconds = requestTimeoutSeconds ?? 300;
            if (timeoutSeconds < 30) return 30;     // 下限：避免误配导致请求必失败
            if (timeoutSeconds > 3600) return 3600; // 上限：1 小时
            return timeoutSeconds;
        }

        /// <summary>
        /// 运行时一次性应用端点配置（Key/BaseUrl/Model/IsCustom/IsVision）。
        /// 替代 UpdateApiKey + UpdateBaseUrl + UpdateModel 三连调用，并同步能力标志。
        /// </summary>
        public void UpdateEndpoint(DeepSeekEndpointConfig config)
        {
            UpdateApiKey(config.ApiKey);
            UpdateBaseUrl(config.BaseUrl);
            UpdateModel(config.Model);
            CurrentIsCustom = config.IsCustom;
            CurrentIsVision = config.IsVision;
            Protocol = config.Protocol;
            Logger.Info($"[API] 端点配置已更新: model={config.Model}, isCustom={config.IsCustom}, isVision={config.IsVision}, protocol={config.Protocol}");
        }

        /// <summary>
        /// 运行期配置思考能力与思考强度。基类忽略该配置，
        /// 由支持思考的协议子类（DeepSeek / Anthropic / Responses）覆写。
        /// </summary>
        /// <param name="enabled">是否启用思考。</param>
        /// <param name="reasoningEffort">思考强度（low / medium / high），可为 null。</param>
        public virtual void ConfigureThinking(bool enabled, string? reasoningEffort = "high")
        {
        }

        /// <summary>由具体 Provider 按协议写入思考相关请求参数。</summary>
        protected virtual void ApplyProviderRequestOptions(
            DeepSeekChatRequest request,
            bool? thinkingEnabled)
        {
        }

        /// <summary>由具体 Provider 按端点能力改写通用请求字段。</summary>
        protected virtual void ApplyProviderEndpointShaping(
            DeepSeekChatRequest request,
            bool isStreaming)
        {
            if (request.Tools == null || request.Tools.Count == 0)
            {
                request.ToolChoice = null;
                request.ParallelToolCalls = null;
            }
        }

        /// <summary>
        /// 当前 Provider 是否支持 DeepSeek 官方会话标题字段。
        /// 通用 OpenAI 兼容端点默认关闭，避免把非标准 title 字段发给未知上游。
        /// </summary>
        protected virtual bool SupportsConversationTitleRequest => false;

        /// <summary>
        /// 当前请求是否要求所有历史 assistant 消息都携带 reasoning_content。
        /// 默认关闭；仅由需要严格回传思考内容的 Provider（如 DeepSeek 思考模式）覆写。
        /// </summary>
        protected virtual bool RequiresReasoningContentForAllAssistants(DeepSeekChatRequest request)
            => false;

        /// <summary>运行时更新 API Key（P1：选项页保存后即时生效，无需重启）。</summary>
        public void UpdateApiKey(string apiKey)
        {
            _apiKey = apiKey ?? string.Empty;
            _httpClient.DefaultRequestHeaders.Authorization =
                new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey ?? string.Empty);
        }

        /// <summary>运行时更新 API 端点 Base URL（选项页保存后即时生效，无需重启）。</summary>
        public void UpdateBaseUrl(string? baseUrl)
        {
            _baseUrl = NormalizeBaseUrl(baseUrl, _defaultBaseUrl);
            OnBaseUrlChanged(_baseUrl);
            Logger.Info($"[API] Base URL 已更新: {_baseUrl}");
        }

        protected virtual void OnBaseUrlChanged(string baseUrl) { }

        /// <summary>
        /// 构造绝对请求地址。HttpClient 在首个请求后不允许修改 BaseAddress，
        /// 因此运行时端点热切换必须每次根据当前 BaseUrl 显式解析请求 URI。
        /// </summary>
        protected Uri BuildRequestUri(string relativeOrAbsolutePath)
            => Uri.TryCreate(relativeOrAbsolutePath, UriKind.Absolute, out var absolutePath)
                ? absolutePath
                : new Uri(new Uri(_baseUrl, UriKind.Absolute), relativeOrAbsolutePath);

        /// <summary>当前使用的模型标识（用于视觉模型等能力分支判断）。</summary>
        public string CurrentModel => _model;

        /// <summary>当前模型是否具备多模态（视觉）能力，由端点解析器权威赋值。</summary>
        public bool CurrentIsVision { get; protected set; }

        /// <summary>当前是否为自定义端点（resolver 权威值，区别于 IsDeepSeekEndpoint 的 URL 推断）。</summary>
        public bool CurrentIsCustom { get; protected set; }

        /// <summary>
        /// 连接复用诊断日志 — 记录 ServicePoint 当前连接状态。
        /// 
        /// 用途：监控 Agent 间是否复用同一 TCP 连接。
        ///   - CurrentConnections 持续为 1 且无新建 → 连接被复用 
        ///   - CurrentConnections 频繁升降 → 连接在回收重建 
        ///   - 每次请求都是新 ServicePoint → 连接未曾复用 
        /// </summary>
        private void LogConnectionReuseDiagnostics()
        {
            try
            {
                var sp = ServicePointManager.FindServicePoint(new Uri(_baseUrl));
                // IdleSince 返回 DateTime（空闲开始的绝对时间），计算空闲时长
                double idleMs = (DateTime.Now - sp.IdleSince).TotalMilliseconds;
                Logger.Info($"[HTTP] 连接复用诊断: " +
                    $"CurrentConnections={sp.CurrentConnections}, " +
                    $"IdleSince={idleMs:F0}ms, " +
                    $"ConnectionLimit={sp.ConnectionLimit}, " +
                    $"SupportsPipelining={sp.SupportsPipelining}, " +
                    $"Provider={ProviderName}");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[HTTP] 连接复用诊断失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 可选的事件接收端。非 null 时，<see cref="ChatStreamAsync"/> 在产出字符串前缀的同时
        /// 投递对应的结构化事件（<see cref="ReasoningDeltaEvent"/> / <see cref="ToolCallDeltaEvent"/>）。
        /// <para>
        /// 字符串通道保持不变：UI 增量渲染与既有测试仍按前缀解析，因此本字段为 null 时行为完全不变。
        /// </para>
        /// </summary>
        public IChatStreamSink? StreamSink { get; set; }

        public async IAsyncEnumerable<string> ChatStreamAsync(
            IEnumerable<ChatApiMessage> messages,
            List<ToolDefinition>? tools = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default,
            int? maxTokens = null,
            string? toolChoice = null,
            double? temperature = null,
            string? model = null,
            bool? thinkingEnabled = null,
            bool requestConversationTitle = false)
        {
            LastFinishReason = null;
            // 协议子类在此重置事件名状态与累积缓冲；基类无跨行状态，默认实现为空。
            OnStreamStarting();

            // ── 工具 Schema 规范化：按名称排序，消除注册顺序对缓存的影响 ──
            //     参考 CodeWhale prefix_cache.rs:316-331
            List<ToolDefinition>? normalizedTools = tools == null
                ? null
                : ToolSchemaNormalizer.NormalizeForApi(tools);

            // toolChoice 优先级: 显式传入 > 有 tools 时 auto > null(不发送)
            string? effectiveToolChoice = toolChoice
                ?? (normalizedTools != null && normalizedTools.Count > 0 ? "auto" : null);

            string effectiveModel = model ?? _model;
            // 供默认流解析实现做成本统计（显式传入的 model 优先于实例模型）。
            _currentRequestModel = effectiveModel;
            var request = new DeepSeekChatRequest
            {
                Model = effectiveModel,
                Messages = new List<ChatApiMessage>(messages),
                Stream = true,
                Tools = normalizedTools,
                ToolChoice = effectiveToolChoice,
                MaxTokens = maxTokens,
                Temperature = temperature
            };
            if (requestConversationTitle && SupportsConversationTitleRequest)
            {
                request.Title = new ConversationTitleOptions { Enabled = true };
            }
            ApplyProviderRequestOptions(request, thinkingEnabled);
            ApplyProviderEndpointShaping(request, isStreaming: true);
            Logger.Info($"[Reasoning] Provider={ProviderName}, 端点={_baseUrl}, 模型={request.Model}");

            // ── 消息清理：交由规范化管道执行（规则顺序即语义）──
            //   1 移除无 tool_call_id 的 tool → 2 移除空 assistant → 3 补 reasoning_content
            //   → 4 合并连续同角色 → 5 剥离未配对 tool_calls → 6 移除孤立 tool
            //
            //  缓存关键：管道内部整体深克隆，绝不修改调用方（ConversationContextManager）
            //  持有的消息实例，确保下次请求前缀不变，DeepSeek Prefix Cache 可持续命中。
            bool requiresReasoningReplay = RequiresReasoningContentForAllAssistants(request);
            var requestMode = normalizedTools is { Count: > 0 }
                ? ChatRequestMode.ToolEnabled
                : ChatRequestMode.ToolDisabled;

            // ── 分层回退开关：关闭时跳过规范化，消息原样上行 ──
            //    注意：ProtocolV2=false 的语义是「不做清洗」，不等同于旧的内联实现
            //    （旧内联代码已删除），仅在排障时用于排除规则集干扰。
            if (ContextPipelineFlags.ProtocolV2)
            {
                request.Messages = MessageNormalizer.Default.Normalize(
                    request.Messages,
                    requestMode,
                    // Logger.Warn 带 CallerMemberName 可选参数，方法组无法直接转成 Action<string>，此处显式包装
                    new NormalizationContext(requiresReasoningReplay, message => Logger.Warn(message)));
            }


            // ── 保存本次实际发送的消息快照，供 Handoff 复用 ──
            LastSentMessages = ChatMessageCloner.CloneAll(request.Messages);

            // ── 预序列化请求体，供重试时复用 ──
            // 协议中立请求 → 线上请求体：基类默认原样返回，保持 OpenAI 行为不变。
            var requestBody = BuildRequestBody(request, isStreaming: true);
            var requestJson = SerializeRequest(requestBody);
            var requestBodyBytes = Encoding.UTF8.GetBytes(requestJson);

            // ── 开发者调试：为本次调用分配转储文件（未开启时零开销）──
            var dumpScope = ApiDebugDumpService.BeginCall(ProviderName);
            var callStopwatch = System.Diagnostics.Stopwatch.StartNew();
            // LastUsage 承载的是「上一次调用」的值，转储摘要必须只认本次真正收到的 usage。
            bool usageCaptured = false;
            // 本次流中解析到的用量快照。收尾时必须用它而非 LastUsage：
            // 异构协议（Anthropic / Responses）在收尾回调里才把用量写入 LastUsage。
            DeepSeekUsage? capturedUsage = null;
            if (dumpScope.Enabled)
            {
                ApiDebugDumpService.WriteRequest(dumpScope, requestJson);
                Logger.Info($"[ApiDump] 已开启报文转储: {Path.GetFileName(dumpScope.RequestPath)}");
            }

            // ── 本地函数：把本次调用的 usage / finish_reason / 耗时写成转储摘要。
            //     定义在重试循环之前，使 HTTP 失败等提前退出的路径也能留下记录。──
            void FlushDumpSummary(string outcome)
            {
                if (!dumpScope.Enabled) return;

                try
                {
                    var sb = new StringBuilder();
                    sb.AppendLine($"outcome={outcome}");
                    sb.AppendLine($"provider={ProviderName}");
                    sb.AppendLine($"model={request.Model}");
                    sb.AppendLine($"endpoint={BuildRequestUri(ChatEndpointPath)}");
                    sb.AppendLine($"requestBytes={requestBodyBytes.Length}");
                    sb.AppendLine($"messages={request.Messages.Count}");
                    sb.AppendLine($"tools={normalizedTools?.Count ?? 0}");
                    sb.AppendLine($"elapsedMs={callStopwatch.ElapsedMilliseconds}");
                    sb.AppendLine($"finishReason={LastFinishReason ?? "<none>"}");

                    var usage = usageCaptured ? LastUsage : null;
                    if (usage == null)
                    {
                        sb.Append("usage=<none>");
                    }
                    else
                    {
                        sb.AppendLine($"promptTokens={usage.PromptTokens}");
                        sb.AppendLine($"completionTokens={usage.CompletionTokens}");
                        sb.AppendLine($"cacheHitTokens={usage.EffectiveHitTokens}");
                        sb.AppendLine($"cacheMissTokens={usage.EffectiveMissTokens}");

                        int cacheableTotal = usage.EffectiveHitTokens + usage.EffectiveMissTokens;
                        double hitRate = cacheableTotal > 0
                            ? (double)usage.EffectiveHitTokens / cacheableTotal
                            : 0;
                        sb.Append($"cacheHitRate={hitRate:P1}");
                    }

                    ApiDebugDumpService.WriteSummary(dumpScope, sb.ToString());
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[ApiDump] 写入调用摘要失败: {ex.Message}");
                }
            }

            // ── 请求诊断：合并为单条日志 ──
            //   Logger 每条都是同步 File.AppendAllText（约 1ms/行）。本函数原先每笔请求写
            //   6~7 条诊断，交接/首包时这些毫秒全落在关键路径上；合并后信息不变，文件只开一次。
            //   同时复用静态 JsonSerializerOptions —— 每次 new 选项都会让 STJ 重建类型元数据，
            //   而这里原本每笔请求要 new 两次、并对 141KB 的历史做两次完整序列化。
            int diagSys = request.Messages.Count(m => m.Role == "system");
            int diagUser = request.Messages.Count(m => m.Role == "user");
            int diagAst = request.Messages.Count(m => m.Role == "assistant");
            int diagTool = request.Messages.Count(m => m.Role == "tool");
            int diagAstTc = request.Messages.Count(m => m.Role == "assistant" && m.ToolCalls != null && m.ToolCalls.Count > 0);
            var diag = new StringBuilder(512);
            diag.Append("[API] 发送请求: ").Append(requestBodyBytes.Length / 1024).Append("KB, 消息数=")
                .Append(request.Messages.Count).Append(", 工具数=").Append(tools?.Count ?? 0)
                .Append(", maxTokens=").Append(maxTokens)
                .Append("\n[API] 消息结构(清洗后): system=").Append(diagSys)
                .Append(", user=").Append(diagUser)
                .Append(", assistant=").Append(diagAst)
                .Append(", tool=").Append(diagTool)
                .Append(" (含工具调用=").Append(diagAstTc).Append(')');

            // ── 协议映射摘要：跨协议排查前缀漂移时，先确认线上请求体是否发生结构性改写 ──
            string protocolSummary = DescribeProtocolMapping(request);
            if (!string.IsNullOrEmpty(protocolSummary))
                diag.Append("\n[API] 协议映射: ").Append(protocolSummary);

            // ── messages 前缀分段诊断（DeepSeek 缓存仅匹配 messages 字段）──
            int msg0Length = 0;   // 供 FlushCacheDiagnostics 估算 messages[0] 的 token 占比
            try
            {
                if (request.Messages.Count > 0)
                {
                    msg0Length = JsonSerializer.SerializeToUtf8Bytes(
                        request.Messages[0], DiagnosticsJsonOptions).Length;
                    int allMsgLength = JsonSerializer.SerializeToUtf8Bytes(
                        request.Messages, DiagnosticsJsonOptions).Length;

                    diag.Append("\n[Cache] 前缀分段: messages[0]≈")
                        .Append((msg0Length / 1024.0).ToString("F1")).Append("KB")
                        .Append(" | 全部messages≈").Append((allMsgLength / 1024.0).ToString("F1")).Append("KB")
                        .Append(" | 总请求体=").Append((requestBodyBytes.Length / 1024.0).ToString("F1")).Append("KB")
                        .Append(" | 工具数=").Append(tools?.Count ?? 0).Append("(不参与缓存)");
                }
            }
            catch { }

            // ── 前缀缓存稳定性检查（v1.1.9）──
            //     在发送前对比 system prompt + tool catalog 的 SHA-256 指纹，
            //     检测前缀漂移并记录日志，保障 V4 自动前缀缓存命中率可观测。
            //     
            //      v1.1.11：仅对使用标准 SharedImmutablePrefix 的调用执行检查。
            //     非标准调用（如代码变更总结、API Key 验证等）使用自定义短 prompt，
            //     不应污染 PrefixCache 的 pinned 基准，避免导致后续正常调用误判漂移。
            if (PrefixCache != null)
            {
                string? systemPrompt = request.Messages.Count > 0 && request.Messages[0].Role == "system"
                    ? request.Messages[0].Content
                    : null;

                bool isStandardPrefix = systemPrompt != null
                    && systemPrompt == AiPrompts.SharedImmutablePrefix;

                if (isStandardPrefix)
                {
                    var driftInfo = PrefixCache.CheckCurrentPrefix(systemPrompt, normalizedTools);

                    if (!driftInfo.IsInitialPin)
                    {
                        string driftTag = driftInfo.HasDrift ? " 漂移" : " 稳定";
                        diag.Append("\n[Cache] 前缀指纹状态: ").Append(driftTag)
                            .Append(" | 稳定性=").Append(PrefixCache.StabilityRatio.ToString("P1"))
                            .Append(" (").Append(PrefixCache.StableChecks).Append('/')
                            .Append(PrefixCache.TotalChecks).Append(')');
                    }
                }
                else
                {
                    diag.Append("\n[Cache] 前缀指纹检查跳过: 非标准前缀 (len=")
                        .Append(systemPrompt?.Length ?? 0)
                        .Append("), 不参与 PrefixCache 基准");
                }
            }
            else
            {
                Logger.Warn("[Cache] PrefixCache 未注入，无法进行前缀稳定性监控");
            }

            // ── 消息前缀哈希日志（v1.1.11）──
            //     计算 messages 在关键前缀边界 [0]、[0..1]、[0..2]、[0..all] 处的 SHA-256 哈希。
            //     跨调用对比哈希值可精确定位缓存断裂发生的位置：
            //     - [0] 变化 → 稳定 system（共享前缀+fixedPrompt）不一致（不应发生）
            //     - [0..1] 变化 → 动态上下文（压缩摘要/记忆）变化
            //     - [0..2] 变化 → 对话历史增长或压缩
            //     - [0..all] 变化 → 对话历史增长或压缩
            try
            {
                var prefixHashes = PrefixCacheManager.ComputeMessagePrefixHashes(request.Messages);
                if (prefixHashes.Count > 0)
                {
                    string hashLog = PrefixCacheManager.FormatPrefixHashes(prefixHashes, request.Messages.Count);
                    diag.Append("\n[Cache] 消息前缀哈希: ").Append(hashLog);
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Cache] 消息前缀哈希计算失败: {ex.Message}");
            }

            Logger.Info(diag.ToString());

            // ── 统一 HTTP 重试策略（指数退避，次数来自设置）──
            HttpResponseMessage? response = null;
            int sendAttempt = 0;
            int maxSendAttempts = ApiRetryPolicy.GetMaxAttempts();

            // 图片加载类 400 的降级重试：只允许剥离一次，避免无限循环。
            bool imageBlocksStripped = false;

            while (sendAttempt < maxSendAttempts)
            {
                response = null;
                string requestContext =
                    $"provider={ProviderName}, model={request.Model}, endpoint={BuildRequestUri(ChatEndpointPath)}, " +
                    $"messages={request.Messages.Count}, tools={normalizedTools?.Count ?? 0}, " +
                    $"requestBytes={requestBodyBytes.Length}, attempt={sendAttempt + 1}/{maxSendAttempts}";

                try
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, BuildRequestUri(ChatEndpointPath))
                    {
                        Content = new ByteArrayContent(requestBodyBytes)
                    };
                    req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                    // 协议专有头（如 Anthropic 的 x-api-key / anthropic-version）在请求级注入，
                    // 不放 HttpClient 默认头，避免多协议 Provider 共享实例时相互污染。
                    ApplyProtocolHeaders(req, _apiKey);

                    response = await _httpClient.SendAsync(
                        req,
                        HttpCompletionOption.ResponseHeadersRead,
                        cancellationToken);
                    if (!response.IsSuccessStatusCode)
                    {
                        string responseBody = await ReadResponseBodySafelyAsync(response);
                        string preparedDetails = BuildHttpErrorDetails(response, requestContext, responseBody);
                        ApiRetryDecision retryDecision =
                            ApiRetryPolicy.Evaluate((int)response.StatusCode, responseBody);
                        var statusException = ApiRequestFailure.Create(
                            $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}",
                            (int)response.StatusCode,
                            retryDecision.ErrorCode,
                            retryDecision.IsRetryable,
                            preparedDetails);
                        throw statusException;
                    }

                    // ── 连接复用诊断（v1.1.11）：追踪 ServicePoint 连接状态 ──
                    //     帮助判断 Agent 间是否复用同一 TCP 连接，从而影响缓存亲和性。
                    LogConnectionReuseDiagnostics();

                    break; // success
                }
                catch (HttpRequestException ex) when (!ShouldRetry(ex, (int)(response?.StatusCode ?? 0)))
                {
                    bool hasFailureInfo = ApiRequestFailure.TryGet(ex, out ApiRequestFailureInfo failureInfo);
                    int statusCode = hasFailureInfo
                        ? failureInfo.StatusCode
                        : (int)(response?.StatusCode ?? 0);
                    string details = GetErrorDetails(ex, response, requestContext);

                    // ── 图片加载类 400 的兜底降级 ──
                    // 服务端取图失败（代理不可达 / 图床限制 / 源站防盗链）会以
                    // "An exception occurred while loading IMAGE data at index N" 返回 400，
                    // 且 400 不重试 → 一张配图直接打断整轮对话。
                    // 此处剥离全部 image_url 内容块后重试一次（纯文本仍可作答），
                    // 保证对话不中断；不影响任何非图片类 400（原样抛出）。
                    if (statusCode == (int)HttpStatusCode.BadRequest &&
                        !imageBlocksStripped &&
                        IsImageLoadingError(details) &&
                        TryStripImageBlocksFromRequest(request, out int strippedCount))
                    {
                        imageBlocksStripped = true;
                        response?.Dispose();
                        response = null;

                        // 剥离后请求体变化，需重新序列化并重算字节数（前缀缓存诊断用）。
                        string strippedRequestJson = SerializeRequest(BuildRequestBody(request, isStreaming: true));
                        requestBodyBytes = Encoding.UTF8.GetBytes(strippedRequestJson);
                        ApiDebugDumpService.WriteRequest(dumpScope, strippedRequestJson);
                        Logger.Warn(
                            $"[API] 检测到服务端图片加载失败（HTTP {statusCode}），" +
                            $"已剥离 {strippedCount} 张图片后重试一次（不中断本轮对话）。\n{details}");

                        // 不递增 sendAttempt：这是同一次逻辑尝试的降级重发。
                        continue;
                    }

                    Logger.Error($"[API] HTTP {statusCode} 属于不可重试错误，放弃重试。\n{details}");
                    response?.Dispose();
                    response = null;
                    ApiDebugDumpService.AppendResponseLine(
                        dumpScope,
                        $"===== HTTP {statusCode} (no retry) =====\n{details}");
                    FlushDumpSummary($"http-error-{statusCode}");
                    throw ApiRequestFailure.Create(
                        $"{ProviderName} API 请求失败 (HTTP {statusCode})，该错误不可重试。\n{details}",
                        statusCode,
                        hasFailureInfo ? failureInfo.ErrorCode : null,
                        isRetryable: false,
                        details,
                        ex);
                }
                catch (HttpRequestException ex) when (sendAttempt < maxSendAttempts - 1)
                {
                    int statusCode = (int)(response?.StatusCode ?? 0);
                    sendAttempt++;
                    string retryDetails = GetErrorDetails(ex, response, requestContext);
                    response?.Dispose();
                    response = null;
                    TimeSpan backoff = ApiRetryPolicy.GetBackoffDelay(sendAttempt);
                    Logger.Warn(
                        $"[API] HTTP {statusCode} 请求失败 (尝试 {sendAttempt + 1}/{maxSendAttempts})，{backoff.TotalSeconds:0}s 后重试…\n" +
                        retryDetails);
                    await Task.Delay(backoff, cancellationToken);
                }
                catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested && sendAttempt < maxSendAttempts - 1)
                {
                    // 超时（非用户取消）
                    sendAttempt++;
                    response?.Dispose();
                    TimeSpan backoff = ApiRetryPolicy.GetBackoffDelay(sendAttempt);
                    Logger.Warn($"[API] 请求超时 (尝试 {sendAttempt + 1}/{maxSendAttempts})，{backoff.TotalSeconds:0}s 后重试…\n请求: {requestContext}");
                    await Task.Delay(backoff, cancellationToken);
                }
                catch (HttpRequestException ex)
                {
                    bool hasFailureInfo = ApiRequestFailure.TryGet(ex, out ApiRequestFailureInfo failureInfo);
                    int statusCode = hasFailureInfo
                        ? failureInfo.StatusCode
                        : (int)(response?.StatusCode ?? 0);
                    string details = GetErrorDetails(ex, response, requestContext);
                    Logger.Error($"[API] HTTP {statusCode} 请求失败，已停止重试。\n{details}");
                    response?.Dispose();
                    response = null;
                    ApiDebugDumpService.AppendResponseLine(dumpScope, $"===== HTTP {statusCode} (retries exhausted) =====\n{details}");
                    FlushDumpSummary($"http-failed-{statusCode}");
                    throw ApiRequestFailure.Create(
                        $"{ProviderName} API 请求失败 (HTTP {statusCode})。\n{details}",
                        statusCode,
                        hasFailureInfo ? failureInfo.ErrorCode : null,
                        isRetryable: true,
                        details,
                        ex);
                }
            }

            if (response == null)
                throw new InvalidOperationException("HTTP request failed after all retries");

            using (response)
            {
            using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);

            // ── 开发者调试：响应流就绪，记录 HTTP 状态与响应头 ──
            if (dumpScope.Enabled)
            {
                ApiDebugDumpService.AppendResponseLine(
                    dumpScope,
                    $"===== HTTP {(int)response.StatusCode} {response.ReasonPhrase} =====");
                foreach (var header in response.Headers)
                {
                    ApiDebugDumpService.AppendResponseLine(
                        dumpScope, $"# {header.Key}: {string.Join(", ", header.Value)}");
                }
            }

            // ── 缓冲聚合：减少 yield return 迭代次数 ──
            var contentBatch = new StringBuilder(512);
            const int ContentFlushThreshold = 100;
            // 单实例复用，避免每行一次分配；由 TryParseStreamLine 钩子填充。
            var streamParseResult = new StreamParseResult();

            // ── 本地函数：输出缓存诊断 + 磁盘转储 ──
            void FlushCacheDiagnostics()
            {
                try
                {
                    if (LastUsage == null) return;
                    int hit = LastUsage.EffectiveHitTokens;
                    int miss = LastUsage.EffectiveMissTokens;
                    int cacheableTotal = hit + miss;
                    if (cacheableTotal <= 0)
                    {
                        Logger.Info($"[Cache]  API调用完成: 无可缓存数据 (prompt {LastUsage.PromptTokens:N0} tokens)");
                        return;
                    }

                    double rate = (double)hit / cacheableTotal;
                    string level = rate >= 0.90 ? "🟢" : rate >= 0.50 ? "🟡" : rate >= 0.20 ? "🟠" : "🔴";

                    // 非 DeepSeek 原生命名（cached_tokens 别名或守恒回退）时标注来源，
                    // 便于排查第三方端点的 usage 字段命名差异。
                    string compatNote = LastUsage.UsesCompatCacheFields
                        ? " [来源: OpenAI 语义 cached_tokens / 守恒回退]"
                        : "";

                    const int bytesPerToken = 3;
                    int msg0TokenEstimate = msg0Length / bytesPerToken;
                    string missBoundary;
                    if (msg0Length > 0 && hit >= msg0TokenEstimate * 0.8)
                        missBoundary = $"messages[0] 命中 → miss 在对话历史/动态块之后";
                    else if (msg0Length > 0)
                        missBoundary = $"messages[0] 未完全命中！命中={hit} tokens, messages[0]≈{msg0TokenEstimate} tokens → SharedImmutablePrefix 可能已变化";
                    else
                        missBoundary = "（无分段数据）";

                    Logger.Info($"[Cache] {level} API调用完成: 命中率={rate * 100:F1}% (命中 {hit:N0} / 未命中 {miss:N0} / 可缓存 {cacheableTotal:N0} / prompt {LastUsage.PromptTokens:N0} tokens){compatNote}\n" +
                        $"        ↳ 边界: {missBoundary}");
                    }
                catch (Exception ex)
                {
                    Logger.Warn($"[Cache] 缓存诊断输出异常: {ex.Message}");
                }
            }

            // ── SSE 流读取超时保护（v1.1.10）──
            // 问题：.NET Framework 4.7.2 的 ReadLineAsync 不接受 CancellationToken，
            // 当网络静默断开（TCP 无 RST/FIN）时 ReadLineAsync 会永久挂起。
            // 修复：创建 linked CTS，每收到一条数据重置超时计时器，
            // 超时后 Dispose 底层流使 ReadLineAsync 抛出 ObjectDisposedException，
            // 调用方将其转为可重试异常。
            // 用户取消 (ct) 仍正常传递 → 释放流 → 退出循环。
            const int sseReadTimeoutSeconds = 120; // 2 分钟无数据视为断连
            using var readTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(sseReadTimeoutSeconds));

            // 注册：任一取消源触发时释放流，打断 ReadLineAsync
            using (readTimeoutCts.Token.Register(() =>
            {
                try { stream.Dispose(); } catch { }
            }))
            {
            string? line;
            while ((line = await reader.ReadLineAsync().ConfigureAwait(false)) != null)
            {
                // 用户主动取消立即抛出
                cancellationToken.ThrowIfCancellationRequested();

                // 每次成功读到数据，重置无数据超时计时器
                readTimeoutCts.CancelAfter(TimeSpan.FromSeconds(sseReadTimeoutSeconds));

                // ── 开发者调试：原样记录每一条响应行（含空行与 event: 行）──
                if (dumpScope.Enabled)
                    ApiDebugDumpService.AppendResponseLine(dumpScope, line);

                // 行前缀识别交由协议钩子处理（Anthropic 需要 event: 与 data: 配对）。
                if (!HandleSseLine(line, out var jsonData) || jsonData == null)
                    continue;

                if (IsStreamDone(jsonData))
                {
                    // 结束前刷出残余缓冲
                    if (contentBatch.Length > 0)
                    {
                        yield return contentBatch.ToString();
                        contentBatch.Clear();
                    }
                    // ── 在 [DONE] 处立即输出缓存诊断 + 磁盘转储 ──
                    // 协议特有收尾（如 Anthropic 两段式 usage 合并）先执行，基类随后统一收尾。
                    OnStreamCompleted(LastFinishReason, capturedUsage, hadTerminalEvent: true);
                    FlushCacheDiagnostics();
                    FlushDumpSummary("stream-done");
                    RaiseRequestCompleted();
                    yield break;
                }

                // 解析 chunk...
                string? reasoning = null;
                string? content = null;
                string? toolCallJson = null;
                string? conversationTitle = null;
                // 协议中立解析：基类默认解析 OpenAI chunk，子类覆写钩子解析自家事件。
                streamParseResult.Reset();
                try
                {
                    if (!TryParseStreamLine(jsonData, streamParseResult))
                        continue;

                    reasoning = streamParseResult.ReasoningDelta;
                    content = streamParseResult.ContentDelta;
                    toolCallJson = streamParseResult.ToolCallJson;
                    conversationTitle = streamParseResult.Title;
                    if (streamParseResult.Usage != null)
                    {
                        capturedUsage = streamParseResult.Usage;
                        usageCaptured = true;
                    }
                }
                catch (Exception ex) when (ex is JsonException || ex is FormatException || ex is InvalidOperationException)
                {
                    Logger.Warn($"[API] 流式数据解析失败，跳过该 chunk: {ex.Message} (data={jsonData.Truncate(200)})");
                    continue;
                }

                // ── 元数据（thinking/tool_call）到来前先刷出已聚合的内容 ──
                bool hasMeta = !string.IsNullOrEmpty(reasoning) || !string.IsNullOrEmpty(toolCallJson);
                if (hasMeta && contentBatch.Length > 0)
                {
                    yield return contentBatch.ToString();
                    contentBatch.Clear();
                }

                if (!string.IsNullOrEmpty(reasoning))
                {
                    yield return $"[THINKING]{reasoning}";
                    StreamSink?.OnEvent(new ReasoningDeltaEvent(reasoning));
                }
                if (!string.IsNullOrEmpty(toolCallJson))
                {
                    yield return $"[TOOL_CALL]{toolCallJson}";
                    // 事件通道与字符串通道由同一份 payload 驱动，避免两套判别逻辑。
                    // 仅在挂了 sink 时反序列化，不挂时不产生额外开销。
                    if (StreamSink != null)
                    {
                        try
                        {
                            var streamDeltas = JsonSerializer.Deserialize<List<ToolCallDelta>>(toolCallJson);
                            if (streamDeltas != null)
                            {
                                foreach (var streamDelta in streamDeltas)
                                {
                                    StreamSink.OnEvent(new ToolCallDeltaEvent(
                                        streamDelta.Index, streamDelta.Id,
                                        streamDelta.Function?.Name, streamDelta.Function?.Arguments));
                                }
                            }
                        }
                        catch (JsonException ex)
                        {
                            Logger.Warn($"[API] 事件通道解析 tool_call 增量失败: {ex.Message}");
                        }
                    }
                }
                if (!string.IsNullOrEmpty(conversationTitle))
                {
                    // 会话标题属元数据，由既有 title 回调消费，不进内容事件通道
                    yield return $"[TITLE]{conversationTitle}";
                }

                // ── 普通内容：聚合到缓冲区，达到阈值再 yield ──
                if (!string.IsNullOrEmpty(content))
                {
                    contentBatch.Append(content);
                    if (contentBatch.Length >= ContentFlushThreshold)
                    {
                        yield return contentBatch.ToString();
                        contentBatch.Clear();
                    }
                }
            }
            } // using(ctr) — 取消令牌注册已释放

            // 流结束，刷出残余
            if (contentBatch.Length > 0)
                yield return contentBatch.ToString();

            // ── 流正常结束（无 [DONE] 时）输出缓存诊断 ──
            OnStreamCompleted(LastFinishReason, capturedUsage, hadTerminalEvent: false);
            FlushCacheDiagnostics();
            FlushDumpSummary("stream-end");
            RaiseRequestCompleted();
            } // using(response) — 重试块闭合
        }
        /// <summary>
        /// 合并连续的用户消息，同时保留视觉内容块。视觉模型的 content 是数组，
        /// 不能像纯文本一样直接字符串拼接，否则 image_url 块会丢失。
        /// </summary>
        internal static List<ChatContentPart> MergeUserContentParts(
            ChatApiMessage first,
            ChatApiMessage second)
        {
            var result = new List<ChatContentPart>();
            var seenImageUrls = new HashSet<string>(StringComparer.Ordinal);
            var seenText = new HashSet<string>(StringComparer.Ordinal);

            if (first.MultimodalContent is { Count: > 0 } firstParts)
                AddContentPartsDeduplicated(result, firstParts, seenImageUrls, seenText);
            else if (!string.IsNullOrWhiteSpace(first.Content))
                AddTextDeduplicated(result, first.Content, seenText);

            if (second.MultimodalContent is { Count: > 0 } secondParts)
                AddContentPartsDeduplicated(result, secondParts, seenImageUrls, seenText);
            else if (!string.IsNullOrWhiteSpace(second.Content))
                AddTextDeduplicated(result, second.Content, seenText);

            return result;
        }

        #region 请求序列化与图片降级

        /// <summary>
        /// 序列化线上请求体（统一选项，供首发与降级重发复用）。
        /// 按对象的运行时类型序列化，使协议子类返回的自定义 DTO 形状真正生效。
        /// </summary>
        /// <param name="requestBody">待序列化的请求体对象。</param>
        /// <returns>UTF-8 JSON 文本。</returns>
        private static string SerializeRequest(object requestBody)
            => requestBody == null
                ? "{}"
                : JsonSerializer.Serialize(requestBody, requestBody.GetType(), RequestJsonOptions);

        private static readonly JsonSerializerOptions RequestJsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>
        /// 请求诊断用的序列化选项（仅用于统计字节数）。
        /// 必须是静态单例：每次 new 选项都会让 System.Text.Json 重建类型元数据，
        /// 而诊断代码每笔请求要序列化两次 messages（最大 141KB）。
        /// </summary>
        private static readonly JsonSerializerOptions DiagnosticsJsonOptions = new JsonSerializerOptions
        {
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };

        /// <summary>
        /// 判断 400 响应体是否为「服务端加载图片失败」。
        /// 服务端在无法下载 image_url 指向的图片时返回该错误，
        /// 典型文案：An exception occurred while loading IMAGE data at index N。
        /// 这类错误与请求结构无关，剥离图片后重发即可恢复。
        /// </summary>
        public static bool IsImageLoadingError(string? details)
        {
            if (string.IsNullOrWhiteSpace(details))
                return false;

            return details.IndexOf("loading IMAGE data", StringComparison.OrdinalIgnoreCase) >= 0
                || details.IndexOf("while loading image", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 剥离消息中所有 image_url 内容块（保留文本块）。
        /// 消息剥离后若无文本内容，用占位文本占位，避免出现空 content 导致新的 400。
        /// </summary>
        /// <param name="messages">待处理消息（原地修改）。</param>
        /// <param name="strippedCount">被剥离的图片块数量。</param>
        /// <returns>确实剥离了图片时返回 true。</returns>
        public static bool TryStripImageBlocks(
            List<ChatApiMessage> messages, out int strippedCount)
        {
            strippedCount = 0;
            if (messages == null || messages.Count == 0)
                return false;

            foreach (var message in messages)
            {
                if (message.MultimodalContent is not { Count: > 0 } parts)
                    continue;

                var kept = new List<ChatContentPart>(parts.Count);
                int removedInMessage = 0;
                foreach (var part in parts)
                {
                    if (part.Type == "image_url")
                    {
                        removedInMessage++;
                        continue;
                    }
                    kept.Add(part);
                }

                // 本消息没有图片：原样保留（不能用累计值判断，否则后续消息会被误改）。
                if (removedInMessage == 0)
                    continue;

                strippedCount += removedInMessage;

                if (kept.Count == 0)
                {
                    // 原本只有图片：改为纯文本占位，避免空 content 触发新的 400。
                    message.MultimodalContent = null;
                    if (string.IsNullOrWhiteSpace(message.Content))
                        message.Content = "[图片已省略：服务端无法加载该图片]";
                }
                else
                {
                    message.MultimodalContent = kept;

                    // 多模态消息若同时带有字符串 Content，序列化时会与新内容块冲突，
                    // 这里把文本统一收敛到内容块中。
                    if (!string.IsNullOrWhiteSpace(message.Content))
                    {
                        bool hasTextPart = kept.Any(p => p.Type == "text");
                        if (!hasTextPart)
                        {
                            kept.Insert(0, new ChatContentPart { Type = "text", Text = message.Content });
                        }
                        message.Content = null;
                    }
                }
            }

            return strippedCount > 0;
        }

        #endregion

        private static void AddContentPartsDeduplicated(
            List<ChatContentPart> target,
            IEnumerable<ChatContentPart> parts,
            HashSet<string> seenImageUrls,
            HashSet<string> seenText)
        {
            foreach (var part in parts)
            {
                if (part.Type == "image_url" && part.ImageUrl?.Url != null)
                {
                    if (seenImageUrls.Add(part.ImageUrl.Url))
                    {
                        target.Add(new ChatContentPart
                        {
                            Type = part.Type,
                            ImageUrl = new ChatImageUrl
                            {
                                Url = part.ImageUrl.Url,
                                Detail = part.ImageUrl.Detail,
                            },
                        });
                    }
                    continue;
                }

                if (part.Type == "text")
                {
                    AddTextDeduplicated(target, part.Text ?? string.Empty, seenText);
                    continue;
                }

                target.Add(ChatMessageCloner.CloneContentParts(new List<ChatContentPart> { part })![0]);
            }
        }

        private static void AddTextDeduplicated(
            List<ChatContentPart> target,
            string text,
            HashSet<string> seenText)
        {
            if (string.IsNullOrWhiteSpace(text))
                return;
            if (seenText.Add(text))
                target.Add(TextContentPart(text));
        }

        private static ChatContentPart TextContentPart(string text)
        {
            return new ChatContentPart
            {
                Type = "text",
                Text = text,
            };
        }

        /// <summary>
        /// 深克隆一条消息（连同 ToolCalls / MultimodalContent 内元素一并新建）。
        /// 用于保证 API 消息清理（Rule5/6、ReasoningContent 注入）只改动克隆对象，
        /// 绝不污染调用方（ConversationContextManager）持有的消息实例。
        /// </summary>
        internal static ChatApiMessage CloneMessage(ChatApiMessage m)
            => ChatMessageCloner.Clone(m);

        /// <summary>
        /// 合并连续 assistant 消息的 ToolCalls，按 tool_call_id 去重。
        /// </summary>
        internal static void MergeAssistantToolCalls(ChatApiMessage target, ChatApiMessage source)
        {
            if (source.ToolCalls == null || source.ToolCalls.Count == 0)
                return;

            if (target.ToolCalls == null || target.ToolCalls.Count == 0)
            {
                target.ToolCalls = source.ToolCalls;
                return;
            }

            var seenIds = new HashSet<string>(
                target.ToolCalls
                    .Where(tc => !string.IsNullOrEmpty(tc.Id))
                    .Select(tc => tc.Id!),
                StringComparer.Ordinal);

            foreach (var toolCall in source.ToolCalls)
            {
                if (string.IsNullOrEmpty(toolCall.Id) || seenIds.Add(toolCall.Id))
                    target.ToolCalls.Add(toolCall);
            }
        }

        /// <summary>
        /// 非流式调用 API，用于搜索查询优化等需要快速完整响应的场景。
        /// </summary>
        /// <param name="messages">消息列表</param>
        /// <param name="cancellationToken">取消令牌</param>
        /// <returns>AI 返回的完整文本内容</returns>
        public virtual async Task<string> CompleteAsync(
            IEnumerable<ChatApiMessage> messages,
            CancellationToken cancellationToken = default)
        {
            var request = new DeepSeekChatRequest
            {
                Model = _model,
                // P1-3 修复：非流式路径同样深克隆，避免对调用方消息对象就地修改（ReasoningContent 注入）
                Messages = messages.Select(m => CloneMessage(m)).ToList(),
                Stream = false
            };
            ApplyProviderRequestOptions(request, thinkingEnabled: false);
            ApplyProviderEndpointShaping(request, isStreaming: false);

            // Defensive check for non-streaming path as well
            foreach (var msg in request.Messages)
            {
                if (msg.Role == "assistant" && msg.ToolCalls != null && msg.ToolCalls.Count > 0 && msg.ReasoningContent == null)
                {
                    Logger.Warn("[API] (CompleteAsync) assistant message contains tool_calls but missing ReasoningContent — injecting empty string to avoid 400");
                    msg.ReasoningContent = string.Empty;
                }
            }

            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BuildRequestUri(ChatEndpointPath))
            {
                // 非流式路径同样走协议映射，避免子类的请求体形状被绕过。
                Content = new StringContent(
                    SerializeRequest(BuildRequestBody(request, isStreaming: false)),
                    Encoding.UTF8,
                    "application/json")
            };
            ApplyProtocolHeaders(httpRequest, _apiKey);

            using var response = await _httpClient.SendAsync(httpRequest, cancellationToken);
            await ValidateResponseStatusAsync(
                response,
                $"model={request.Model}, endpoint={BuildRequestUri(ChatEndpointPath)}, messages={request.Messages.Count}");
            response.EnsureSuccessStatusCode();

            var responseJson = await response.Content.ReadAsStringAsync();
            var result = JsonSerializer.Deserialize<DeepSeekChatResponse>(responseJson);

            // ── 捕获 Usage 信息（含 Cache 命中统计）──
            if (result?.Usage != null)
            {
                LastUsage = result.Usage;
                AccumulateStats(result.Usage);
            }

            // P3-7：空 choices 数组防索引越界（与流式路径同一守卫）
            return result?.Choices is { Count: > 0 } ? result.Choices[0]?.Message?.Content ?? string.Empty : string.Empty;
        }

        /// <summary>
        /// 验证 API Key 是否有效。发送一个最小请求，检查响应。
        /// </summary>
        /// <returns>null 表示有效，否则返回错误描述</returns>
        public virtual async Task<string?> ValidateApiKeyAsync()
        {
            try
            {
                var request = new DeepSeekChatRequest
                {
                    Model = _model,
                    Messages = new List<ChatApiMessage>
                    {
                        new ChatApiMessage { Role = "user", Content = "hi" }
                    },
                    Stream = false,
                    MaxTokens = 1,
                };
                ApplyProviderRequestOptions(request, thinkingEnabled: false);
                ApplyProviderEndpointShaping(request, isStreaming: false);

                using var httpRequest = new HttpRequestMessage(HttpMethod.Post, BuildRequestUri(ChatEndpointPath))
                {
                    // 验证密钥同样按协议映射请求体与认证头（Anthropic 需要 x-api-key）。
                    Content = new StringContent(
                        SerializeRequest(BuildRequestBody(request, isStreaming: false)),
                        Encoding.UTF8,
                        "application/json")
                };
                ApplyProtocolHeaders(httpRequest, _apiKey);

                using var response = await _httpClient.SendAsync(httpRequest);
                await ValidateResponseStatusAsync(
                    response,
                    $"model={request.Model}, endpoint={BuildRequestUri(ChatEndpointPath)}");
                return null; // 有效
            }
            catch (ApiKeyInvalidException ex)
            {
                return ex.Message;
            }
            catch (Exception ex)
            {
                return $"API 连接失败: {ex.Message}";
            }
        }

        private const int MaxErrorBodyChars = 4096;
        private const int MaxResponseHeaderChars = 2048;

        private static bool ShouldRetry(HttpRequestException exception, int statusCode)
        {
            if (ApiRequestFailure.TryGet(exception, out ApiRequestFailureInfo failureInfo))
                return failureInfo.IsRetryable;

            // 状态码 0 表示 SendAsync 在收到 HTTP 响应前失败（DNS/TCP/TLS 等）。
            return statusCode <= 0 || ApiRetryPolicy.IsRetryableStatusCode(statusCode);
        }

        private static string GetErrorDetails(
            HttpRequestException exception,
            HttpResponseMessage? response,
            string requestContext)
        {
            if (ApiRequestFailure.TryGet(exception, out ApiRequestFailureInfo failureInfo) &&
                !string.IsNullOrWhiteSpace(failureInfo.ErrorDetails))
            {
                return failureInfo.ErrorDetails;
            }

            return response != null
                ? BuildHttpErrorDetails(
                    response,
                    requestContext,
                    "<响应体已读取，详情不可用>")
                : $"请求: {requestContext}\n异常: {exception.GetType().Name}: {exception.Message}";
        }

        /// <summary>
        /// 读取错误响应体；读取失败或为空时返回可诊断的占位文本。
        /// </summary>
        internal static async Task<string> ReadResponseBodySafelyAsync(
            HttpResponseMessage response,
            int maxChars = MaxErrorBodyChars)
        {
            if (response.Content == null) return string.Empty;

            try
            {
                string body = await response.Content.ReadAsStringAsync();
                return TruncateForDiagnostics(body, maxChars);
            }
            catch (Exception ex)
            {
                return $"<读取响应体失败: {ex.GetType().Name}: {ex.Message}>";
            }
        }

        /// <summary>
        /// 构造包含状态、请求上下文、响应头和响应体的错误详情。
        /// </summary>
        internal static string BuildHttpErrorDetails(
            HttpResponseMessage response,
            string? requestContext,
            string? responseBody)
        {
            var sb = new StringBuilder();
            sb.Append("状态: HTTP ").Append((int)response.StatusCode);
            if (!string.IsNullOrWhiteSpace(response.ReasonPhrase))
                sb.Append(' ').Append(response.ReasonPhrase);

            if (!string.IsNullOrWhiteSpace(requestContext))
                sb.Append("\n请求: ").Append(requestContext.Trim());

            if (response.RequestMessage?.RequestUri != null)
            {
                sb.Append("\n请求 URI: ")
                  .Append(response.RequestMessage.Method)
                  .Append(' ')
                  .Append(response.RequestMessage.RequestUri);
            }

            sb.Append("\n响应头: ").Append(FormatResponseHeaders(response));
            sb.Append("\n响应体: ")
              .Append(string.IsNullOrWhiteSpace(responseBody) ? "<empty>" : responseBody.Trim());
            return sb.ToString();
        }

        private static string FormatResponseHeaders(HttpResponseMessage response)
        {
            var parts = new List<string>();

            foreach (var header in response.Headers)
            {
                if (string.Equals(header.Key, "Set-Cookie", StringComparison.OrdinalIgnoreCase))
                    continue;
                parts.Add($"{header.Key}={string.Join(",", header.Value)}");
            }

            if (response.Content != null)
            {
                foreach (var header in response.Content.Headers)
                {
                    parts.Add($"{header.Key}={string.Join(",", header.Value)}");
                }
            }

            string result = parts.Count == 0 ? "<none>" : string.Join("; ", parts);
            return TruncateForDiagnostics(result, MaxResponseHeaderChars);
        }

        private static string TruncateForDiagnostics(string value, int maxChars)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= maxChars) return value;
            return value.Substring(0, maxChars) + $"…(截断，原始长度 {value.Length})";
        }

        /// <summary>
        /// 检查 HTTP 响应状态，对认证错误抛出 ApiKeyInvalidException.
        /// </summary>
        protected async Task ValidateResponseStatusAsync(
            HttpResponseMessage response,
            string? requestContext = null)
        {
            if (response.IsSuccessStatusCode) return;

            int statusCode = (int)response.StatusCode;
            string body = await ReadResponseBodySafelyAsync(response);
            string details = BuildHttpErrorDetails(response, requestContext, body);
            Logger.Error($"[API] {ProviderName} 返回错误 HTTP {statusCode}。\n{details}");

            if (statusCode == 401 || statusCode == 403)
            {
                string detail = ExtractErrorMessage(body);
                throw new ApiKeyInvalidException(
                    $"{ProviderName} API Key 无效或已过期 (HTTP {statusCode})。\n" +
                    $"请通过 工具 → 选项 → DeepSeek Chat 重新配置 API Key。\n" +
                    (string.IsNullOrEmpty(detail) ? "" : $"详情: {detail}\n") +
                    details);
            }

            if (statusCode == 429)
            {
                throw new ApiKeyInvalidException(
                    $"{ProviderName} API 请求频率超限 (HTTP 429)，请稍后重试。\n{details}");
            }

            if (statusCode >= 500)
            {
                throw new ApiKeyInvalidException(
                    $"{ProviderName} 服务器错误 (HTTP {statusCode})，请稍后重试。\n{details}");
            }

            // 其他 4xx 客户端错误：抛出带完整诊断上下文的异常，便于定位请求格式问题。
            if (statusCode >= 400 && statusCode < 500)
            {
                string detail = ExtractErrorMessage(body);
                throw new InvalidOperationException(
                    $"{ProviderName} API 返回 HTTP {statusCode}:" +
                    (string.IsNullOrEmpty(detail) ? "" : $" {detail}") +
                    $"\n{details}");
            }
        }

        /// <summary>
        /// 从 API 错误响应中提取可读的错误消息。
        /// </summary>
        private static string ExtractErrorMessage(string responseBody)
        {
            if (string.IsNullOrWhiteSpace(responseBody)) return string.Empty;
            try
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("error", out var error))
                {
                    if (error.ValueKind == JsonValueKind.String)
                        return error.GetString() ?? string.Empty;

                    if (error.TryGetProperty("message", out var msg))
                        return msg.GetString() ?? string.Empty;

                    if (error.TryGetProperty("detail", out var errorDetail))
                        return errorDetail.GetString() ?? string.Empty;
                }

                if (doc.RootElement.TryGetProperty("message", out var rootMessage))
                    return rootMessage.GetString() ?? string.Empty;

                if (doc.RootElement.TryGetProperty("detail", out var rootDetail))
                    return rootDetail.GetString() ?? string.Empty;
            }
            catch { }
            return responseBody.Length > 200 ? responseBody.Substring(0, 200) : responseBody;
        }

        public virtual void Dispose() => _httpClient?.Dispose();
    }
}
