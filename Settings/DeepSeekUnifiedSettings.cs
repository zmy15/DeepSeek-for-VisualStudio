using DeepSeek_v4_for_VisualStudio.Services;
using Microsoft.VisualStudio.Extensibility;
using Microsoft.VisualStudio.Extensibility.Settings;
#pragma warning disable VSEXTPREVIEW_SETTINGS // Settings API is experimental

namespace DeepSeek_v4_for_VisualStudio
{
    /// <summary>
    /// Declares the non-sensitive DeepSeek settings shown by VS2026 Unified Settings.
    /// API keys are stored in Visual Studio Credential Storage and intentionally stay
    /// out of Unified Settings.
    /// </summary>
    [VisualStudioContribution]
    internal static class DeepSeekUnifiedSettings
    {
        [VisualStudioContribution]
        internal static SettingCategory GeneralCategory { get; } =
            new("deepseekGeneral", "%DeepSeek.Chat.Settings.CategoryTitle%")
            {
                Description = "%DeepSeek.Chat.Settings.CategoryDescription%",
                GenerateObserverClass = true,
            };

        [VisualStudioContribution]
        internal static Setting.String About { get; } =
            new(
                "deepseekAbout",
                "%DeepSeek.Chat.Settings.AboutDisplayName%",
                GeneralCategory,
                defaultValue: "https://github.com/zmy15/DeepSeek-for-VisualStudio\nhttps://github.com/zmy15/DeepSeek-for-VisualStudio/issues")
            {
                Description = "%DeepSeek.Chat.Settings.AboutDescription%",
                SearchKeywords = new[] { "about", "repository", "issues", "star", "关于", "仓库" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.AboutStarMessage%"),
                },
            };

        [VisualStudioContribution]
        internal static Setting.String ApiBaseUrlGuide { get; } =
            new(
                "deepseekApiBaseUrlGuide",
                "%DeepSeek.Chat.settings.apiBaseUrl.displayName%",
                GeneralCategory,
                defaultValue: "工具 → 选项 → DeepSeek Chat → 模型设置")
            {
                Description = "%DeepSeek.Chat.Settings.ApiBaseUrlGuideDescription%",
                SearchKeywords = new[] { "URL", "endpoint", "baseUrl", "端点", "地址" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.LegacyModelSettingsGuideMessage%"),
                },
                EnabledWhen = SettingRule.FeatureFlag("DeepSeek.ApiBaseUrlGuideReadOnly", true),
            };

        /// <summary>
        /// 统一“模型设置”入口：新版设置界面无法承载属性网格表格，
        /// 仅作只读引导，指向旧版选项页中的统一模型表格。
        /// </summary>
        [VisualStudioContribution]
        internal static Setting.String ModelCatalogGuide { get; } =
            new(
                "deepseekModelCatalogGuide",
                "%DeepSeek.Chat.settings.modelCatalog.displayName%",
                GeneralCategory,
                defaultValue: "工具 → 选项 → DeepSeek Chat → 模型设置")
            {
                Description = "%DeepSeek.Chat.Settings.ModelCatalogGuideDescription%",
                SearchKeywords = new[] { "model", "model settings", "context", "token", "vision", "模型", "设置", "上下文", "视觉" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.LegacyModelSettingsGuideMessage%"),
                },
                EnabledWhen = SettingRule.FeatureFlag("DeepSeek.ModelCatalogGuideReadOnly", true),
            };

        [VisualStudioContribution]
        internal static Setting.String CustomApiKeyGuide { get; } =
            new(
                "deepseekCustomApiKeyGuide",
                "%DeepSeek.Chat.settings.customApiKey.displayName%",
                GeneralCategory,
                defaultValue: "工具 → 选项 → DeepSeek Chat → 模型设置")
            {
                Description = "%DeepSeek.Chat.Settings.CustomApiKeyGuideDescription%",
                SearchKeywords = new[] { "API", "密钥", "ApiKey", "Key", "custom", "自定义" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.ApiKeyGuideMessage%"),
                },
                EnabledWhen = SettingRule.FeatureFlag("DeepSeek.CustomApiKeyGuideReadOnly", true),
            };

        [VisualStudioContribution]
        internal static Setting.String DeepSeekApiKeyGuide { get; } =
            new(
                "deepseekApiKeyGuide",
                "%DeepSeek.Chat.settings.apiKey.displayName%",
                GeneralCategory,
                defaultValue: "工具 → 选项 → DeepSeek Chat → 模型设置")
            {
                Description = "%DeepSeek.Chat.Settings.DeepSeekApiKeyGuideDescription%",
                SearchKeywords = new[] { "API", "密钥", "ApiKey", "Key", "DeepSeek" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.ApiKeyGuideMessage%"),
                },
                EnabledWhen = SettingRule.FeatureFlag("DeepSeek.ApiKeyGuideReadOnly", true),
            };

        [VisualStudioContribution]
        internal static Setting.String TestConnectionGuide { get; } =
            new(
                "deepseekTestConnectionGuide",
                "%DeepSeek.Chat.settings.testConnection.displayName%",
                GeneralCategory,
                defaultValue: "工具 → 选项 → DeepSeek Chat → 模型设置")
            {
                Description = "%DeepSeek.Chat.Settings.TestConnectionGuideDescription%",
                SearchKeywords = new[] { "test", "connection", "测试", "连接" },
                Messages = new[]
                {
                    new SettingMessage("%DeepSeek.Chat.Settings.EndpointToolsGuideMessage%"),
                },
                EnabledWhen = SettingRule.FeatureFlag("DeepSeek.TestConnectionGuideReadOnly", true),
            };

        [VisualStudioContribution]
        internal static Setting.Boolean ThinkingEnabled { get; } =
            new("deepseekThinking", "%DeepSeek.Chat.settings.enableThinking.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableThinking.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Enum ReasoningEffort { get; } =
            new(
                "deepseekReasoningEffort",
                "%DeepSeek.Chat.settings.reasoningEffort.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("low", "Low"),
                    new EnumSettingEntry("high", "High"),
                    new EnumSettingEntry("max", "Max"),
                },
                defaultValue: "high")
            {
                Description = "%DeepSeek.Chat.settings.reasoningEffort.description%",
            };

        [VisualStudioContribution]
        internal static Setting.String SelectedModel { get; } =
            new(
                "deepseekModel",
                "%DeepSeek.Chat.settings.selectedModel.displayName%",
                GeneralCategory,
                defaultValue: string.Empty)
            {
                Description = "%DeepSeek.Chat.settings.selectedModel.description%",
                SearchKeywords = new[] { "model", "models", "模型" },
            };

        [VisualStudioContribution]
        internal static Setting.String SystemPrompt { get; } =
            new("deepseekSystemPrompt", "%DeepSeek.Chat.settings.systemPrompt.displayName%", GeneralCategory, defaultValue: string.Empty)
            {
                Description = "%DeepSeek.Chat.settings.systemPrompt.description%",
            };

        [VisualStudioContribution]
        internal static Setting.String SystemPromptEn { get; } =
            new("deepseekSystemPromptEn", "%DeepSeek.Chat.settings.systemPromptEn.displayName%", GeneralCategory, defaultValue: string.Empty)
            {
                Description = "%DeepSeek.Chat.settings.systemPromptEn.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableWebSearch { get; } =
            new("deepseekWebSearch", "%DeepSeek.Chat.chat.html.webSearchLabel%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableWebSearch.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Enum SearchProvider { get; } =
            new(
                "deepseekSearchProvider",
                "%DeepSeek.Chat.settings.searchProvider.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("DeepSeek", "DeepSeek"),
                    new EnumSettingEntry("Baidu", "Baidu"),
                    new EnumSettingEntry("Bing", "Bing"),
                    new EnumSettingEntry("DuckDuckGo", "%DeepSeek.Chat.websearch.searchEngine.duckduckgo%"),
                },
                defaultValue: "DeepSeek")
            {
                Description = "%DeepSeek.Chat.settings.searchProvider.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Enum WebFetchMode { get; } =
            new(
                "deepseekWebFetchMode",
                "%DeepSeek.Chat.settings.webFetchMode.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("official", "%DeepSeek.Chat.webFetchMode.official%"),
                    new EnumSettingEntry("local", "%DeepSeek.Chat.webFetchMode.local%"),
                },
                defaultValue: "official")
            {
                Description = "%DeepSeek.Chat.settings.webFetchMode.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean ShowDiffMarkers { get; } =
            new("deepseekShowDiffMarkers", "%DeepSeek.Chat.settings.showDiffMarkers.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.showDiffMarkers.description%",
            };

        /// <summary>
        /// 开发者调试：把每次 API 调用的完整请求体与响应流落盘，供离线分析缓存命中、
        /// 工具调用与消息清洗结果。默认关闭——报文含完整 prompt / 代码且体积可达数 MB。
        /// </summary>
        [VisualStudioContribution]
        internal static Setting.Boolean EvaluationExport { get; } =
            new(
                "deepseekEvaluationExport",
                "%DeepSeek.Chat.settings.enableEvaluationExport.displayName%",
                GeneralCategory,
                defaultValue: false)
            {
                Description = "%DeepSeek.Chat.settings.enableEvaluationExport.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean ApiDebugDump { get; } =
            new("deepseekApiDebugDump", "%DeepSeek.Chat.settings.apiDebugDump.displayName%", GeneralCategory, defaultValue: false)
            {
                Description = "%DeepSeek.Chat.settings.apiDebugDump.description%",
                SearchKeywords = new[] { "debug", "api", "dump", "cache", "trace", "调试", "报文", "缓存" },
            };

        [VisualStudioContribution]
        internal static Setting.Enum OcrEngine { get; } =
            new(
                "deepseekOcrEngine",
                "%DeepSeek.Chat.settings.ocrEngine.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("Windows Built-in", "%DeepSeek.Chat.Settings.OcrWindowsBuiltIn%"),
                    new EnumSettingEntry("PaddleOCR-Sharp", "%DeepSeek.Chat.Settings.OcrPaddleLocal%"),
                },
                defaultValue: "Windows Built-in")
            {
                Description = "%DeepSeek.Chat.settings.ocrEngine.description%",
            };

        /// <summary>
        /// 内部模型来源标记（official/custom/unavailable），仅用于驱动官方 OCR 项的可见性。
        /// 通过永不匹配的规则对用户隐藏。
        /// </summary>
        [VisualStudioContribution]
        internal static Setting.Enum EffectiveModelSource { get; } =
            new(
                "deepseekEffectiveModelSource",
                "%DeepSeek.Chat.Settings.EffectiveModelSourceInternal%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("official", "%DeepSeek.Chat.Settings.ModelSourceOfficial%"),
                    new EnumSettingEntry("custom", "%DeepSeek.Chat.Settings.ModelSourceCustom%"),
                    new EnumSettingEntry("unavailable", "%DeepSeek.Chat.Settings.ModelSourceUnavailable%"),
                },
                defaultValue: "unavailable")
            {
                VisibleWhen = SettingRule.Equal(SelectedModel, "__deepseek_internal_model_source_never__"),
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EffectiveVisionModel { get; } =
            new(
                "deepseekEffectiveVisionModel",
                "%DeepSeek.Chat.Settings.EffectiveVisionModelInternal%",
                GeneralCategory,
                defaultValue: false)
            {
                VisibleWhen = SettingRule.Equal(SelectedModel, "__deepseek_internal_vision_model_never__"),
            };

        [VisualStudioContribution]
        internal static Setting.Boolean UseDeepSeekOfficialOcr { get; } =
            new(
                "deepseekUseOfficialOcr",
                "%DeepSeek.Chat.settings.useDeepSeekOfficialOcr.displayName%",
                GeneralCategory,
                defaultValue: false)
            {
                Description = "%DeepSeek.Chat.settings.useDeepSeekOfficialOcr.description%",
                SearchKeywords = new[] { "OCR", "DeepSeek", "official", "image", "text recognition" },
                VisibleWhen = SettingRule.And(
                    SettingRule.Equal(EffectiveModelSource, "official"),
                    SettingRule.Equal(EffectiveVisionModel, false)),
            };

        [VisualStudioContribution]
        internal static Setting.Enum OfficialOcrPurpose { get; } =
            new(
                "deepseekOfficialOcrPurpose",
                "%DeepSeek.Chat.settings.officialOcrPurpose.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry(
                        DeepSeekOcrClient.TextRecognitionPurpose,
                        "%DeepSeek.Chat.Settings.OcrPurposeTextRecognition%"),
                    new EnumSettingEntry(
                        DeepSeekOcrClient.RichLayoutRecognitionPurpose,
                        "%DeepSeek.Chat.Settings.OcrPurposeRichLayoutRecognition%"),
                },
                defaultValue: DeepSeekOcrClient.TextRecognitionPurpose)
            {
                Description = "%DeepSeek.Chat.settings.officialOcrPurpose.description%",
                SearchKeywords = new[]
                {
                    "OCR", "DeepSeek", "purpose", "layout", "recognition",
                    "文字", "版面", "布局", "坐标",
                },
                VisibleWhen = SettingRule.And(
                    SettingRule.Equal(UseDeepSeekOfficialOcr, true),
                    SettingRule.And(
                        SettingRule.Equal(EffectiveModelSource, "official"),
                        SettingRule.Equal(EffectiveVisionModel, false))),
            };

        [VisualStudioContribution]
        internal static Setting.Boolean AutoCompleteEnabled { get; } =
            new("deepseekAutoCompleteEnabled", "%DeepSeek.Chat.settings.autocompleteEnabled.displayName%", GeneralCategory, defaultValue: false)
            {
                Description = "%DeepSeek.Chat.settings.autocompleteEnabled.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer AutoCompleteDelay { get; } =
            new("deepseekAutoCompleteDelay", "%DeepSeek.Chat.settings.autocompleteDelay.displayName%", GeneralCategory, defaultValue: 800)
            {
                Description = "%DeepSeek.Chat.settings.autocompleteDelay.description%",
                Minimum = 100,
                Maximum = 5000,
            };

        [VisualStudioContribution]
        internal static Setting.Boolean AutoCompleteContinueAfterAccept { get; } =
            new("deepseekAutoCompleteContinueAfterAccept", "%DeepSeek.Chat.settings.autocompleteContinueAfterAccept.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.autocompleteContinueAfterAccept.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer TokenBudget { get; } =
            new("deepseekTokenBudget", "%DeepSeek.Chat.settings.tokenBudget.displayName%", GeneralCategory, defaultValue: 90)
            {
                Description = "%DeepSeek.Chat.settings.tokenBudget.description%",
                Minimum = 1,
                Maximum = 100,
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableAutoCompression { get; } =
            new("deepseekAutoCompression", "%DeepSeek.Chat.settings.enableAutoCompression.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableAutoCompression.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableTurnFold { get; } =
            new("deepseekEnableTurnFold", "%DeepSeek.Chat.settings.enableTurnFold.displayName%", GeneralCategory, defaultValue: Settings.DeepSeekOptionsPage.DefaultEnableTurnFold)
            {
                Description = "%DeepSeek.Chat.settings.enableTurnFold.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer CompressionThreshold { get; } =
            new("deepseekCompressionThreshold", "%DeepSeek.Chat.settings.compressionThreshold.displayName%", GeneralCategory, defaultValue: 85)
            {
                Description = "%DeepSeek.Chat.settings.compressionThreshold.description%",
                Minimum = 1,
                Maximum = 100,
            };

        [VisualStudioContribution]
        internal static Setting.Integer PreserveRecentTurns { get; } =
            new("deepseekPreserveRecentTurns", "%DeepSeek.Chat.settings.preserveRecentTurns.displayName%", GeneralCategory, defaultValue: 3)
            {
                Description = "%DeepSeek.Chat.settings.preserveRecentTurns.description%",
                Minimum = 1,
                Maximum = 100,
            };

        [VisualStudioContribution]
        internal static Setting.Boolean ShowContextStats { get; } =
            new("deepseekContextStats", "%DeepSeek.Chat.settings.showContextStats.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.showContextStats.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableIdeContextInjection { get; } =
            new("deepseekIdeContext", "%DeepSeek.Chat.settings.enableIdeContextInjection.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableIdeContextInjection.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableTelemetryExport { get; } =
            new("deepseekTelemetryExport", "%DeepSeek.Chat.settings.enableTelemetryExport.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableTelemetryExport.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer LlmTimeoutSeconds { get; } =
            new("deepseekLlmTimeoutSeconds", "%DeepSeek.Chat.settings.llmTimeoutSeconds.displayName%", GeneralCategory, defaultValue: 300)
            {
                Description = "%DeepSeek.Chat.settings.llmTimeoutSeconds.description%",
                Minimum = 10,
                Maximum = 3600,
            };

        [VisualStudioContribution]
        internal static Setting.Integer ApiMaxRetryCount { get; } =
            new(
                "deepseekApiMaxRetryCount",
                "%DeepSeek.Chat.settings.apiMaxRetryCount.displayName%",
                GeneralCategory,
                defaultValue: Settings.DeepSeekOptionsPage.DefaultApiMaxRetryCount)
            {
                Description = "%DeepSeek.Chat.settings.apiMaxRetryCount.description%",
                Minimum = Settings.DeepSeekOptionsPage.MinApiMaxRetryCount,
                Maximum = Settings.DeepSeekOptionsPage.MaxApiMaxRetryCount,
            };

        [VisualStudioContribution]
        internal static Setting.Enum Language { get; } =
            new(
                "deepseekLanguage",
                "%DeepSeek.Chat.settings.language.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("auto", "%DeepSeek.Chat.skills.help.typeAuto%"),
                    new EnumSettingEntry("zh-CN", "%DeepSeek.Chat.Settings.LanguageChineseSimplified%"),
                    new EnumSettingEntry("en", "English"),
                },
                defaultValue: "auto")
            {
                Description = "%DeepSeek.Chat.settings.language.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer MaxToolCallRounds { get; } =
            new("deepseekMaxToolCallRounds", "%DeepSeek.Chat.settings.maxToolCallRounds.displayName%", GeneralCategory, defaultValue: 200)
            {
                Description = "%DeepSeek.Chat.settings.maxToolCallRounds.description%",
                Minimum = 1,
                Maximum = 1000,
            };

        [VisualStudioContribution]
        internal static Setting.Integer MaxRepeatedSameCall { get; } =
            new("deepseekMaxRepeatedSameCall", "%DeepSeek.Chat.settings.maxRepeatedSameCall.displayName%", GeneralCategory, defaultValue: 5)
            {
                Description = "%DeepSeek.Chat.settings.maxRepeatedSameCall.description%",
                Minimum = 1,
                Maximum = 100,
            };

        [VisualStudioContribution]
        internal static Setting.Integer MaxConsecutiveErrors { get; } =
            new("deepseekMaxConsecutiveErrors", "%DeepSeek.Chat.settings.maxConsecutiveErrors.displayName%", GeneralCategory, defaultValue: 5)
            {
                Description = "%DeepSeek.Chat.settings.maxConsecutiveErrors.description%",
                Minimum = 1,
                Maximum = 100,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentMaxWallTimeSeconds { get; } =
            new("deepseekAgentMaxWallTimeSeconds", "%DeepSeek.Chat.settings.agentMaxWallTimeSeconds.displayName%", GeneralCategory, defaultValue: 0)
            {
                Description = "%DeepSeek.Chat.settings.agentMaxWallTimeSeconds.description%",
                Minimum = 0,
                Maximum = 7200,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentSubagentTimeoutSeconds { get; } =
            new("deepseekAgentSubagentTimeoutSeconds", "%DeepSeek.Chat.settings.agentSubagentTimeoutSeconds.displayName%", GeneralCategory, defaultValue: 900)
            {
                Description = "%DeepSeek.Chat.settings.agentSubagentTimeoutSeconds.description%",
                Minimum = 0,
                Maximum = 7200,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentMaxTotalTokens { get; } =
            new("deepseekAgentMaxTotalTokens", "%DeepSeek.Chat.settings.agentMaxTotalTokens.displayName%", GeneralCategory, defaultValue: 0)
            {
                Description = "%DeepSeek.Chat.settings.agentMaxTotalTokens.description%",
                Minimum = 0,
                Maximum = 2_000_000,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentMaxToolCalls { get; } =
            new("deepseekAgentMaxToolCalls", "%DeepSeek.Chat.settings.agentMaxToolCalls.displayName%", GeneralCategory, defaultValue: 400)
            {
                Description = "%DeepSeek.Chat.settings.agentMaxToolCalls.description%",
                Minimum = 1,
                Maximum = 10_000,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentMaxDepth { get; } =
            new("deepseekAgentMaxDepth", "%DeepSeek.Chat.settings.agentMaxDepth.displayName%", GeneralCategory, defaultValue: 3)
            {
                Description = "%DeepSeek.Chat.settings.agentMaxDepth.description%",
                Minimum = 1,
                Maximum = 10,
            };

        [VisualStudioContribution]
        internal static Setting.Integer AgentNoProgressRounds { get; } =
            new("deepseekAgentNoProgressRounds", "%DeepSeek.Chat.settings.agentNoProgressRounds.displayName%", GeneralCategory, defaultValue: 5)
            {
                Description = "%DeepSeek.Chat.settings.agentNoProgressRounds.description%",
                Minimum = 1,
                Maximum = 50,
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableAutoBuild { get; } =
            new("deepseekEnableAutoBuild", "%DeepSeek.Chat.settings.enableAutoBuild.displayName%", GeneralCategory, defaultValue: true)
            {
                Description = "%DeepSeek.Chat.settings.enableAutoBuild.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean EnableAutoSkillRouting { get; } =
            new("deepseekEnableAutoSkillRouting", "%DeepSeek.Chat.settings.enableAutoSkillRouting.displayName%", GeneralCategory, defaultValue: Settings.DeepSeekOptionsPage.DefaultEnableAutoSkillRouting)
            {
                Description = "%DeepSeek.Chat.settings.enableAutoSkillRouting.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Enum AppendMessageMode { get; } =
            new(
                "deepseekAppendMessageMode",
                "%DeepSeek.Chat.settings.appendMessageMode.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("Queue", "%DeepSeek.Chat.settings.appendMessageMode.queue%"),
                    new EnumSettingEntry("Guidance", "%DeepSeek.Chat.settings.appendMessageMode.guidance%"),
                },
                defaultValue: "Queue")
            {
                Description = "%DeepSeek.Chat.settings.appendMessageMode.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Boolean RestoreDefaultSettings { get; } =
            new(
                "deepseekRestoreDefaultSettings",
                "%DeepSeek.Chat.settings.restoreDefaults.displayName%",
                GeneralCategory,
                defaultValue: false)
            {
                Description = "%DeepSeek.Chat.settings.restoreDefaults.description%",
                SearchKeywords = new[] { "reset", "restore", "default", "恢复", "默认" },
            };

        [VisualStudioContribution]
        internal static Setting.Enum ApprovalMode { get; } =
            new(
                "deepseekApprovalMode",
                "%DeepSeek.Chat.settings.approvalMode.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("BlockAll", "%DeepSeek.Chat.approval.blockAll%"),
                    new EnumSettingEntry("AllowAll", "%DeepSeek.Chat.approval.allowAll%"),
                    new EnumSettingEntry("SmartBlock", "%DeepSeek.Chat.approval.smartBlock%"),
                },
                defaultValue: "SmartBlock")
            {
                Description = "%DeepSeek.Chat.settings.approvalMode.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Enum ThemeMode { get; } =
            new(
                "deepseekThemeMode",
                "%DeepSeek.Chat.settings.themeMode.displayName%",
                GeneralCategory,
                new[]
                {
                    new EnumSettingEntry("Auto", "%DeepSeek.Chat.Settings.ThemeFollowVS%"),
                    new EnumSettingEntry("Dark", "%DeepSeek.Chat.theme.dark%"),
                    new EnumSettingEntry("Light", "%DeepSeek.Chat.theme.light%"),
                },
                defaultValue: "Auto")
            {
                Description = "%DeepSeek.Chat.settings.themeMode.description%",
            };

        [VisualStudioContribution]
        internal static Setting.Integer InputBoxHeight { get; } =
            new("deepseekInputBoxHeight", "%DeepSeek.Chat.settings.inputBoxHeight.displayName%", GeneralCategory, defaultValue: Settings.DeepSeekOptionsPage.DefaultInputBoxHeight)
            {
                Description = "%DeepSeek.Chat.settings.inputBoxHeight.description%",
                Minimum = Settings.DeepSeekOptionsPage.MinInputBoxHeight,
                Maximum = Settings.DeepSeekOptionsPage.MaxInputBoxHeight,
            };

        [VisualStudioContribution]
        internal static Setting.Integer BottomAreaScalePercent { get; } =
            new("deepseekBottomAreaScalePercent", "%DeepSeek.Chat.settings.bottomAreaScale.displayName%", GeneralCategory, defaultValue: Settings.DeepSeekOptionsPage.DefaultBottomAreaScalePercent)
            {
                Description = "%DeepSeek.Chat.settings.bottomAreaScale.description%",
                Minimum = Settings.DeepSeekOptionsPage.MinBottomAreaScalePercent,
                Maximum = Settings.DeepSeekOptionsPage.MaxBottomAreaScalePercent,
            };

        [VisualStudioContribution]
        internal static Setting.Integer WebView2ZoomPercent { get; } =
            new("deepseekWebView2ZoomPercent", "%DeepSeek.Chat.Settings.WebView2ZoomTitle%", GeneralCategory, defaultValue: Settings.DeepSeekOptionsPage.DefaultWebView2ZoomPercent)
            {
                Description = "%DeepSeek.Chat.Settings.WebView2ZoomDescription%",
                Minimum = Settings.DeepSeekOptionsPage.MinWebView2ZoomPercent,
                Maximum = Settings.DeepSeekOptionsPage.MaxWebView2ZoomPercent,
            };
    }
}
