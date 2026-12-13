using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using Microsoft.Extensions.DependencyInjection;
using System.Collections.Generic;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 服务注册扩展 — 将所有服务注册到 DI 容器。
    /// </summary>
    public static class ServiceCollectionExtensions
    {
        /// <summary>
        /// 注册所有 DeepSeek Chat 服务。
        /// </summary>
        public static IServiceCollection AddDeepSeekServices(this IServiceCollection services)
        {
            // ── 核心 API 服务（延迟初始化 API Key）──
            // 协议由端点配置决定：OpenAI Chat 走 DeepSeekProvider，其余协议走对应实现。
            services.AddSingleton<IChatCompletionProvider>(sp =>
            {
                var options = Settings.DeepSeekOptionsPage.Instance;
                var config = DeepSeekEndpointResolver.Resolve(options);
                var provider = ChatProviderFactory.Create(config, options?.LlmTimeoutSeconds);

                // 配置思考模式
                if (options != null)
                {
                    provider.ConfigureThinking(
                        options.IsThinkingEnabled,
                        options.ReasoningEffort);
                }

                // ── 注入前缀缓存管理器（v1.1.9 前缀缓存优化）──
                var prefixCache = sp.GetService<IPrefixCacheManager>() as PrefixCacheManager;
                if (prefixCache != null)
                {
                    provider.PrefixCache = prefixCache;
                }

                return provider;
            });

            // DeepSeek 专有能力（余额 / FIM / 计价）仅在 OpenAI Chat 协议下可用。
            services.AddSingleton<IDeepSeekApiService>(sp =>
                sp.GetRequiredService<IChatCompletionProvider>() as IDeepSeekApiService
                ?? throw new System.InvalidOperationException(
                    "当前端点协议不支持 DeepSeek 专有能力（余额 / FIM / 计价），请改用 OpenAI Chat 兼容协议。"));

            // ── 文件解析服务（适配器包装静态类） ──
            services.AddSingleton<IFileParserService, FileParserServiceAdapter>();

            // ── 编辑补丁服务 ──
            services.AddSingleton<IEditPatchService>(sp =>
            {
                return new EditPatchService(sp.GetRequiredService<IChatCompletionProvider>());
            });

            // ── 上下文管理 ──
            services.AddSingleton<IConversationContextManager, ConversationContextManager>();
            services.AddSingleton<IPrefixCacheManager, PrefixCacheManager>();
            services.AddSingleton<IContextCompressorService>(sp =>
            {
                // ContextCompressorService 可选 LLM 摘要器（通过 DeepSeekProvider）
                var apiService = sp.GetRequiredService<IDeepSeekApiService>();
                return new ContextCompressorService(
                    summarizer: async (messages, ct) =>
                    {
                        return await apiService.CompleteAsync(messages, ct);
                    });
            });

            // ── Skill 服务 ──
            services.AddSingleton<ISkillService>(_ => SkillService.Instance);

            // ── 搜索 ──
            services.AddSingleton<IWebSearchService, WebSearchService>();

            // ── 记忆服务 ──
            services.AddSingleton<IMemoryService, MemoryService>();

            // ── MCP 服务 ──
            services.AddSingleton<IMcpManagerService, McpManagerService>();

            // ── 构建服务 ──
            services.AddSingleton<IBuildService, BuildService>();

            // ── 测试服务 ──
            services.AddSingleton<ITestService, TestService>();

            // ── 内置工具服务 ──
            services.AddSingleton<IBuiltInToolService>(sp =>
            {
                var mcpManager = sp.GetService<IMcpManagerService>() as McpManagerService;
                var webSearch = sp.GetService<IWebSearchService>() as WebSearchService;
                var buildService = sp.GetService<IBuildService>();
                var testService = sp.GetService<ITestService>();
                var memoryService = sp.GetService<IMemoryService>();
                var skillService = sp.GetRequiredService<ISkillService>();
                return new BuiltInToolService(mcpManager, webSearch, buildService, memoryService, skillService, testService);
            });

            // ── 持久化服务（适配器包装静态类） ──
            services.AddSingleton<IChatPersistenceService, ChatPersistenceServiceAdapter>();

            // ── Toast 通知服务 ──
            services.AddSingleton<ToastNotificationService>();

            // ── Agent 工厂 ──
            services.AddSingleton<AgentFactory>(sp =>
            {
                var provider = sp.GetRequiredService<IChatCompletionProvider>();
                var builtInTools = sp.GetService<IBuiltInToolService>() as BuiltInToolService;
                var mcpManager = sp.GetService<IMcpManagerService>() as McpManagerService;

                var factory = new AgentFactory(
                    provider, builtInTools, mcpManager, deepSeekSpecific: provider as DeepSeekProvider);
                return factory;
            });

            return services;
        }
    }
}
