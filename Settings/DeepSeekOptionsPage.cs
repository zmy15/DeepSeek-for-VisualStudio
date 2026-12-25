using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;
using Microsoft.VisualStudio.Shell;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing.Design;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace DeepSeek_v4_for_VisualStudio.Settings
{
    /// <summary>
    /// DeepSeek 选项页，对标共享项目 OptionPageGridGeneral。
    /// 通过 Tools → Options → DeepSeek Chat 访问。
    /// </summary>
    public class DeepSeekOptionsPage : DialogPage
    {
        private const string LegacyCustomEndpointId = "legacy-custom-endpoint";
        private static readonly JsonSerializerOptions CustomEndpointJsonOptions = new()
        {
            WriteIndented = false,
        };

        internal const int MinInputBoxHeight = 50;
        internal const int MaxInputBoxHeight = 500;
        internal const int DefaultInputBoxHeight = 50;
        internal const int MinBottomAreaScalePercent = 50;
        internal const int MaxBottomAreaScalePercent = 300;
        internal const int DefaultBottomAreaScalePercent = 100;
        internal const int MinWebView2ZoomPercent = 50;
        internal const int MaxWebView2ZoomPercent = 300;
        internal const int DefaultWebView2ZoomPercent = 100;
        internal const bool DefaultEnableAutoSkillRouting = false;
        internal const bool DefaultEnableTurnFold = true;
        internal const AppendMessageMode DefaultAppendMessageMode = Models.AppendMessageMode.Queue;
        internal const int DefaultTokenBudgetPercent = ModelTokenLimitService.DefaultBudgetPercent;
        internal const int MinApiMaxRetryCount = 0;
        internal const int MaxApiMaxRetryCount = 10;
        internal const int DefaultApiMaxRetryCount = 3;
        internal const string DefaultOfficialOcrPurpose =
            DeepSeekOcrClient.TextRecognitionPurpose;

        /// <summary>
        /// 推理强度兜底档位。官方模型以 /models 的 effort.supported_levels 为准，
        /// 该列表仅在接口未提供（自定义端点、旧服务端）时使用。
        /// </summary>
        internal static readonly IReadOnlyList<string> DefaultReasoningEfforts =
            new[] { "low", "high", "max" };

        /// <summary>
        /// 静态构造：订阅语言变更，刷新属性描述符缓存。
        /// 说明：
        /// - 属性名（DisplayName）会随语言实时切换；
        /// - 属性描述（Description）与分组标题（Category）被 .NET Framework 的
        ///   MemberDescriptor 缓存，必须调用 LocalizedPropertyGridRefresh 清掉缓存；
        /// - 分类属性自身也会同步刷新，属性网格刷新后可读取当前语言的分组标题。
        /// </summary>
        static DeepSeekOptionsPage()
        {
            LocalizationService.Instance.LanguageChanged += (_, _) =>
            {
                LocalizedPropertyGridRefresh.Refresh(typeof(DeepSeekOptionsPage));
            };
        }

        /// <summary>
        /// 当用户在 Options 对话框中点击"确定"或"应用"时触发。
        /// 订阅此事件可实现设置热切换，无需重启聊天窗口。
        /// </summary>
        public static event Action? SettingsChanged;
        /// <summary>
        /// 触发一次设置热更新（Unified Settings 桥接 SetValue 后调用）。
        /// </summary>
        internal void ApplyRuntimeHotUpdates()
        {
            ThemeService.Instance.UserThemeMode = ThemeMode;

            // Language affects resource loading before general subscribers refresh the UI.
            ApplyLanguageSetting();
            NotifySettingsChanged();
        }

        /// <summary>
        /// Raises the runtime settings change notification.
        /// Keep publication in one place so every settings surface follows the same path.
        /// </summary>
        internal static void NotifySettingsChanged()
        {
            SettingsChanged?.Invoke();
        }

        private string _loadedApiKey = string.Empty;
        private string _loadedCustomApiKey = string.Empty;
        private string _loadedBaiduApiKey = string.Empty;
        private string _loadedBingApiKey = string.Empty;
        private bool _apiKeysDirty;
        private bool _apiKeysMigrationPending;
        private int _tokenBudgetPercent = ModelTokenLimitService.DefaultBudgetPercent;

        /// <summary>
        /// 全局实例引用，在 Package 初始化时设置，方便静态工具类读取设置。
        /// </summary>
        public static DeepSeekOptionsPage? Instance
        {
            get => Volatile.Read(ref _instance);
            set
            {
                if (ReferenceEquals(Volatile.Read(ref _instance), value))
                    return;

                Volatile.Write(ref _instance, value);
                InstanceChanged?.Invoke();
            }
        }

        private static DeepSeekOptionsPage? _instance;

        /// <summary>
        /// 持久化装载会把启动阶段的内存默认选项替换为真正的 DialogPage。
        /// 已绑定到旧实例的编辑器组件通过此事件重新读取当前设置。
        /// </summary>
        internal static event Action? InstanceChanged;

        /// <summary>关于扩展、仓库和 Issue 地址。</summary>
        [LocalizedCategory("settings.category.about")]
        [LocalizedDisplayName("settings.about.displayName")]
        [LocalizedDescription("settings.about.description")]
        [Browsable(false)] // 统一放入快速设置。
        [Editor(typeof(AboutEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string About
        {
            get => AboutInfo.RepositoryUrl + Environment.NewLine + AboutInfo.IssuesUrl;
            set { }
        }

        /// <summary>解析自定义模型列表，保留输入顺序并去重（忽略大小写与首尾空白）。</summary>
        internal static IReadOnlyList<string> ParseCustomModels(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return Array.Empty<string>();

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var models = new List<string>();
            foreach (var part in value.Split(
                new[] { '\r', '\n', ';', '；', ',', '，' },
                StringSplitOptions.RemoveEmptyEntries))
            {
                var model = part.Trim();
                if (model.Length == 0 || !seen.Add(model))
                    continue;
                models.Add(model);
            }

            return models;
        }

        internal IReadOnlyList<string> GetCustomModels()
        {
            var models = ParseCustomModels(CustomModelName).ToList();
            var seen = new HashSet<string>(models, StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in GetCustomEndpoints())
            {
                foreach (var model in endpoint.Models)
                {
                    if (!string.IsNullOrWhiteSpace(model) && seen.Add(model))
                        models.Add(model);
                }
            }
            return models;
        }

        /// <summary>
        /// Reads configured custom endpoints. Legacy single-endpoint settings are exposed as
        /// one synthetic endpoint until the user saves the multi-endpoint configuration.
        /// </summary>
        internal IReadOnlyList<CustomEndpointConfig> GetCustomEndpoints()
        {
            var endpoints = ParseCustomEndpoints(CustomEndpointsData)
                .Select(CloneWithUnprotectedKey)
                .ToList();
            if (endpoints.Count > 0)
            {
                var normalized = NormalizeCustomEndpoints(endpoints).ToList();
                if (normalized.Count > 0)
                {
                    var first = normalized[0];
                    string visibleBaseUrl = (ApiBaseUrl ?? string.Empty).Trim();
                    if (visibleBaseUrl.Length > 0 &&
                        !string.Equals(first.BaseUrl, visibleBaseUrl, StringComparison.Ordinal))
                    {
                        first.BaseUrl = visibleBaseUrl;
                    }

                    string visibleApiKey = ApiKeyProtection.Unprotect(CustomApiKey);
                    if (visibleApiKey.Length > 0)
                        first.ApiKey = visibleApiKey;
                    return normalized;
                }
            }

            string legacyBaseUrl = (ApiBaseUrl ?? string.Empty).Trim();
            if (legacyBaseUrl.Length == 0)
                return Array.Empty<CustomEndpointConfig>();

            return new[]
            {
                new CustomEndpointConfig(
                    LegacyCustomEndpointId,
                    InferCustomEndpointName(legacyBaseUrl),
                    legacyBaseUrl,
                    ApiKeyProtection.Unprotect(CustomApiKey),
                    ParseCustomModels(CustomModelName)),
            };
        }

        /// <summary>
        /// Stores all endpoints and keeps the legacy single-endpoint fields pointed at the
        /// first endpoint so older callers and credential backup remain usable.
        /// </summary>
        internal void SetCustomEndpoints(IEnumerable<CustomEndpointConfig> endpoints)
        {
            var normalized = NormalizeCustomEndpoints(endpoints ?? Array.Empty<CustomEndpointConfig>());
            CustomEndpointsData = FormatCustomEndpoints(normalized);

            var models = normalized
                .SelectMany(endpoint => endpoint.Models)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            CustomModelName = string.Join(Environment.NewLine, models);

            var first = normalized.FirstOrDefault();
            ApiBaseUrl = first?.BaseUrl ?? string.Empty;
            CustomApiKey = first?.ApiKey ?? string.Empty;

            if (normalized.Count == 0)
            {
                ActiveCustomEndpointId = string.Empty;
                return;
            }

            if (normalized.All(endpoint =>
                    !string.Equals(endpoint.Id, ActiveCustomEndpointId, StringComparison.Ordinal)))
            {
                ActiveCustomEndpointId = normalized[0].Id;
            }
        }

        internal IReadOnlyList<CustomEndpointModelEntry> GetCustomModelEntries()
        {
            var endpoints = GetCustomEndpoints();
            if (endpoints.Count == 0)
            {
                return ParseCustomModels(CustomModelName)
                    .Select(model => new CustomEndpointModelEntry(string.Empty, string.Empty, model))
                    .ToList();
            }

            var entries = new List<CustomEndpointModelEntry>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var endpoint in endpoints)
            {
                foreach (var model in endpoint.Models)
                {
                    string key = endpoint.Id + "\0" + model;
                    if (seen.Add(key))
                        entries.Add(new CustomEndpointModelEntry(endpoint.Id, endpoint.Name, model));
                }
            }
            return entries;
        }

        internal CustomEndpointConfig? FindCustomEndpointForModel(
            string? endpointId,
            string? model)
        {
            var endpoints = GetCustomEndpoints();
            string id = (endpointId ?? string.Empty).Trim();
            string targetModel = (model ?? string.Empty).Trim();

            var endpoint = endpoints.FirstOrDefault(candidate =>
                string.Equals(candidate.Id, id, StringComparison.Ordinal));
            if (endpoint != null &&
                (targetModel.Length == 0 ||
                 endpoint.Models.Any(candidate =>
                     string.Equals(candidate, targetModel, StringComparison.OrdinalIgnoreCase))))
            {
                return endpoint;
            }

            if (targetModel.Length > 0)
            {
                endpoint = endpoints.FirstOrDefault(candidate =>
                    candidate.Models.Any(modelName =>
                        string.Equals(modelName, targetModel, StringComparison.OrdinalIgnoreCase)));
                if (endpoint != null)
                    return endpoint;
            }

            return endpoints.FirstOrDefault();
        }

        internal static IReadOnlyList<CustomEndpointConfig> ParseCustomEndpoints(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return Array.Empty<CustomEndpointConfig>();

            try
            {
                var parsed = JsonSerializer.Deserialize<List<CustomEndpointConfig>>(
                    value,
                    CustomEndpointJsonOptions);
                return parsed != null
                    ? parsed
                    : Array.Empty<CustomEndpointConfig>();
            }
            catch (JsonException ex)
            {
                Logger.Warn($"[Settings] 自定义端点配置解析失败: {ex.Message}");
                return Array.Empty<CustomEndpointConfig>();
            }
        }

        internal static string FormatCustomEndpoints(
            IEnumerable<CustomEndpointConfig> endpoints)
        {
            var protectedEndpoints = NormalizeCustomEndpoints(endpoints)
                .Select(endpoint => new CustomEndpointConfig(
                    endpoint.Id,
                    endpoint.Name,
                    endpoint.BaseUrl,
                    ApiKeyProtection.Protect(endpoint.ApiKey),
                    endpoint.Models))
                .ToList();
            return protectedEndpoints.Count == 0
                ? string.Empty
                : JsonSerializer.Serialize(protectedEndpoints, CustomEndpointJsonOptions);
        }

        internal static IReadOnlyList<CustomEndpointConfig> NormalizeCustomEndpoints(
            IEnumerable<CustomEndpointConfig>? endpoints)
        {
            var result = new List<CustomEndpointConfig>();
            var seenIds = new HashSet<string>(StringComparer.Ordinal);
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var source in endpoints ?? Array.Empty<CustomEndpointConfig>())
            {
                if (source == null)
                    continue;

                string baseUrl = (source.BaseUrl ?? string.Empty).Trim();
                string name = (source.Name ?? string.Empty).Trim();
                if (baseUrl.Length == 0)
                    continue;

                string id = (source.Id ?? string.Empty).Trim();
                if (id.Length == 0 || !seenIds.Add(id))
                    id = Guid.NewGuid().ToString("N");
                seenIds.Add(id);

                if (name.Length == 0)
                    name = InferCustomEndpointName(baseUrl);
                string uniqueName = name;
                for (int suffix = 2; !seenNames.Add(uniqueName); suffix++)
                    uniqueName = $"{name} ({suffix})";
                name = uniqueName;

                var models = ParseCustomModels(
                    string.Join(
                        Environment.NewLine,
                        source.Models ?? new List<string>()));
                result.Add(new CustomEndpointConfig(
                    id,
                    name,
                    baseUrl,
                    (source.ApiKey ?? string.Empty).Trim(),
                    models));
            }

            return result;
        }

        internal static string InferCustomEndpointName(string? baseUrl)
        {
            if (Uri.TryCreate((baseUrl ?? string.Empty).Trim(), UriKind.Absolute, out var uri) &&
                !string.IsNullOrWhiteSpace(uri.Host))
            {
                return uri.Host;
            }

            return (baseUrl ?? string.Empty).Trim();
        }

        private static CustomEndpointConfig CloneWithUnprotectedKey(CustomEndpointConfig endpoint)
            => new(
                endpoint.Id,
                endpoint.Name,
                endpoint.BaseUrl,
                ApiKeyProtection.Unprotect(endpoint.ApiKey ?? string.Empty),
                endpoint.Models);

        /// <summary>
        /// 解析自定义端点模型的扩展元数据。每行格式：
        /// <c>模型名=展示名称=输出上限=推理档位</c>，推理档位以 <c>/</c> 分隔，空字段表示未设置。
        /// </summary>
        internal static IReadOnlyDictionary<string, ModelExtraMetadata> ParseCustomModelMetadata(
            string? value)
        {
            var result = new Dictionary<string, ModelExtraMetadata>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrWhiteSpace(value))
                return result;

            foreach (var rawLine in value.Split(
                new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var line = rawLine.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                    continue;

                // 以 '=' 分段：模型名 / 展示名称 / 输出上限 / 推理档位；多余段忽略。
                var parts = line.Split('=');
                var model = parts[0].Trim();
                if (model.Length == 0)
                    continue;

                string displayName = parts.Length > 1 ? parts[1].Trim() : string.Empty;
                int maxOutput = 0;
                if (parts.Length > 2 &&
                    ModelTokenLimitService.TryParseTokenCount(parts[2].Trim(), out int parsed))
                {
                    maxOutput = parsed;
                }

                IReadOnlyList<string> effortLevels = Array.Empty<string>();
                if (parts.Length > 3)
                {
                    effortLevels = parts[3]
                        .Split(new[] { '/', '|', ';', ',', '；', '，' },
                            StringSplitOptions.RemoveEmptyEntries)
                        .Select(level => level.Trim())
                        .Where(level => level.Length > 0)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                }

                if (displayName.Length > 0 || maxOutput > 0 || effortLevels.Count > 0)
                    result[model] = new ModelExtraMetadata(displayName, maxOutput, effortLevels);
            }

            return result;
        }

        /// <summary>把自定义模型的扩展元数据回写为持久化字符串（与 <see cref="ParseCustomModelMetadata"/> 互逆）。</summary>
        internal static string FormatCustomModelMetadata(
            IEnumerable<(string Model, ModelExtraMetadata Metadata)> entries)
        {
            var lines = new List<string>();
            foreach (var (model, metadata) in entries)
            {
                if (string.IsNullOrWhiteSpace(model) || metadata.IsEmpty)
                    continue;

                var modelName = model.Trim();
                if (modelName.Length == 0)
                    continue;

                string effort = string.Join("/", metadata.EffortLevels);
                string maxOutput = metadata.MaxOutputTokens > 0
                    ? metadata.MaxOutputTokens.ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                lines.Add($"{modelName}={metadata.DisplayName}={maxOutput}={effort}");
            }
            return string.Join(Environment.NewLine, lines);
        }

        /// <summary>自定义端点模型的扩展元数据（展示名称、输出上限、推理档位）。</summary>
        internal sealed record ModelExtraMetadata(
            string DisplayName,
            int MaxOutputTokens,
            IReadOnlyList<string> EffortLevels)
        {
            internal bool IsEmpty
                => string.IsNullOrWhiteSpace(DisplayName)
                   && MaxOutputTokens <= 0
                   && (EffortLevels == null || EffortLevels.Count == 0);
        }

        /// <summary>
        /// 获取指定模型的最大 Token：官方模型取 /models 声明的 context_window，
        /// 自定义模型取用户配置，均无值时默认 1M。
        /// </summary>
        internal int GetModelMaxTokens(string? model)
            => ModelTokenLimitService.GetMaxTokens(model, ModelMaxTokenLimits);

        /// <summary>按当前模型最大 Token × 全局预算百分比计算有效上下文预算。</summary>
        internal int GetEffectiveTokenBudget(string? model = null)
        {
            string effectiveModel = string.IsNullOrWhiteSpace(model)
                ? DeepSeekEndpointResolver.Resolve(this).Model
                : model;
            return ModelTokenLimitService.CalculateBudget(
                effectiveModel,
                TokenBudget,
                ModelMaxTokenLimits);
        }

        /// <summary>解析用户手动勾选的多模态模型名单（官方与自定义模型共用）。</summary>
        internal IReadOnlyList<string> GetVisionModels()
            => ParseCustomModels(CustomVisionModels);

        /// <summary>归一化并写入用户勾选的多模态模型名单。</summary>
        internal void SetVisionModels(IEnumerable<string> models)
        {
            CustomVisionModels = string.Join(
                Environment.NewLine,
                ParseCustomModels(string.Join(Environment.NewLine, models)));
        }

        /// <summary>返回“选择模型”下拉框的统一显示文本。</summary>
        internal string GetSelectedModelChoice()
        {
            var config = DeepSeekEndpointResolver.Resolve(this);
            if (config.Model.Length == 0)
                return string.Empty;

            if (config.IsCustom)
            {
                var metadata = ParseCustomModelMetadata(CustomModelMetadata);
                metadata.TryGetValue(config.Model, out var extra);
                return FormatCustomModelChoice(
                    config.Model,
                    extra?.DisplayName,
                    config.EndpointName);
            }

            var official = OfficialModelCatalogService.TryGetMetadata(config.Model);
            return official != null && !string.IsNullOrWhiteSpace(official.DisplayName)
                ? official.DisplayName!.Trim()
                : config.Model;
        }

        /// <summary>
        /// 写入统一模型选择：官方条目更新 SelectedModel，自定义条目更新
        /// ActiveCustomModel，并自动切换实际端点来源。
        /// </summary>
        internal void SetSelectedModelChoice(string? value)
        {
            var choice = value?.Trim() ?? string.Empty;
            foreach (var customChoice in BuildCustomModelChoiceMap())
            {
                if (!string.Equals(customChoice.Key, choice, StringComparison.OrdinalIgnoreCase))
                    continue;

                ActiveCustomEndpointId = customChoice.Value.EndpointId;
                ActiveCustomModel = customChoice.Value.Model;
                ActiveModelSource = "custom";
                return;
            }

            string customSuffix = GetCustomModelSuffix();
            if (customSuffix.Length > 0 &&
                choice.EndsWith(customSuffix, StringComparison.OrdinalIgnoreCase))
            {
                // 下拉项可能是展示名称（不含模型 id），需要还原出真实模型 id。
                var label = choice.Substring(0, choice.Length - customSuffix.Length).Trim();
                var model = ResolveModelFromChoice(
                    label, GetCustomModels(), BuildCustomDisplayNames()) ?? label;
                if (model.Length > 0)
                {
                    var models = GetCustomModels()
                        .Union(new[] { model }, StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    SetCustomModels(models);
                    ActiveCustomModel = model;
                    ActiveCustomEndpointId =
                        FindCustomEndpointForModel(ActiveCustomEndpointId, model)?.Id
                        ?? ActiveCustomEndpointId;
                    ActiveModelSource = "custom";
                }
                return;
            }

            SelectedModel = ResolveModelFromChoice(
                choice, OfficialModelCatalogService.GetModels(), BuildOfficialDisplayNames())
                ?? choice;
            ActiveModelSource = "official";
        }

        /// <summary>
        /// 从下拉显示文本还原模型 id：先按已知模型精确匹配，再按展示名称匹配，
        /// 最后兼容旧的“展示名称 · 模型名”格式（模型名在最后一段）。
        /// </summary>
        internal static string? ResolveModelFromChoice(
            string label,
            IReadOnlyList<string> knownModels,
            IReadOnlyDictionary<string, string>? displayNames = null)
        {
            if (label.Length == 0)
                return null;

            var exact = knownModels.FirstOrDefault(
                model => string.Equals(model, label, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;

            // 展示名称 → 模型 id（新格式：下拉框只显示展示名称）。
            if (displayNames != null &&
                displayNames.TryGetValue(label, out var mapped) &&
                !string.IsNullOrWhiteSpace(mapped))
            {
                return mapped;
            }

            // 旧格式“展示名称 · 模型名”：取最后一段仍能命中的模型名。
            int separator = label.LastIndexOf(" · ", StringComparison.Ordinal);
            if (separator < 0)
                return null;

            var tail = label.Substring(separator + 3).Trim();
            if (tail.Length == 0)
                return null;

            return knownModels.FirstOrDefault(
                       model => string.Equals(model, tail, StringComparison.OrdinalIgnoreCase))
                   ?? tail;
        }

        /// <summary>官方模型的 展示名称 → 模型 id 映射（仅包含填写了展示名称的条目）。</summary>
        private IReadOnlyDictionary<string, string> BuildOfficialDisplayNames()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var metadata in OfficialModelCatalogService.GetMetadata())
            {
                var name = (metadata.DisplayName ?? string.Empty).Trim();
                if (name.Length > 0 && !map.ContainsKey(name))
                    map[name] = metadata.Id;
            }
            return map;
        }

        /// <summary>自定义模型的 展示名称 → 模型 id 映射（仅包含填写了展示名称的条目）。</summary>
        private IReadOnlyDictionary<string, string> BuildCustomDisplayNames()
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in ParseCustomModelMetadata(CustomModelMetadata))
            {
                var name = (pair.Value.DisplayName ?? string.Empty).Trim();
                if (name.Length > 0 && !map.ContainsKey(name))
                    map[name] = pair.Key;
            }
            return map;
        }

        /// <summary>官方模型 + 自定义模型（自定义条目带来源后缀，避免同名冲突）。</summary>
        internal IReadOnlyList<string> GetModelChoices()
        {
            var choices = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var metadata in OfficialModelCatalogService.GetMetadata())
            {
                var display = metadata.Display;
                if (seen.Add(display))
                    choices.Add(display);
            }

            var customMetadata = ParseCustomModelMetadata(CustomModelMetadata);
            foreach (var entry in GetCustomModelEntries())
            {
                var model = entry.Model;
                customMetadata.TryGetValue(model, out var extra);
                var display = FormatCustomModelChoice(
                    model,
                    extra?.DisplayName,
                    entry.EndpointName);
                if (seen.Add(display))
                    choices.Add(display);
            }

            var current = GetSelectedModelChoice();
            if (current.Length > 0 && seen.Add(current))
                choices.Add(current);

            return choices;
        }

        private static string GetCustomModelSuffix()
            => LocalizationService.Instance["chat.model.customSuffix"] ?? string.Empty;

        /// <summary>下拉显示文本：填写了展示名称就只显示展示名称，否则回退到模型名。</summary>
        internal static string FormatModelChoice(string model, string? displayName)
        {
            var name = (displayName ?? string.Empty).Trim();
            return name.Length > 0 ? name : model;
        }

        private static string FormatCustomModelChoice(
            string model,
            string? displayName = null,
            string? endpointName = null)
        {
            string label = FormatModelChoice(model, displayName);
            string endpoint = (endpointName ?? string.Empty).Trim();
            return endpoint.Length > 0
                ? $"{label} · {endpoint}{GetCustomModelSuffix()}"
                : label + GetCustomModelSuffix();
        }

        private IReadOnlyDictionary<string, CustomEndpointModelEntry> BuildCustomModelChoiceMap()
        {
            var result = new Dictionary<string, CustomEndpointModelEntry>(
                StringComparer.OrdinalIgnoreCase);
            var metadata = ParseCustomModelMetadata(CustomModelMetadata);
            foreach (var entry in GetCustomModelEntries())
            {
                metadata.TryGetValue(entry.Model, out var extra);
                string display = FormatCustomModelChoice(
                    entry.Model,
                    extra?.DisplayName,
                    entry.EndpointName);
                if (!result.ContainsKey(display))
                    result[display] = entry;
            }
            return result;
        }

        /// <summary>返回当前应请求的自定义模型；激活项失效时回退列表第一项。</summary>
        internal string GetActiveCustomModel()
        {
            var models = GetCustomModels();
            var active = ActiveCustomModel?.Trim() ?? string.Empty;
            if (active.Length > 0)
            {
                var match = models.FirstOrDefault(model =>
                    string.Equals(model, active, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                    return match;
            }

            return models.FirstOrDefault() ?? string.Empty;
        }

        /// <summary>归一化并写入模型列表；激活模型保留在列表中，否则回退到第一项。</summary>
        internal void SetCustomModels(IEnumerable<string> models)
        {
            var modelList = models?.Where(model => !string.IsNullOrWhiteSpace(model))
                .Select(model => model.Trim())
                .ToArray() ?? Array.Empty<string>();
            CustomModelName = string.Join(Environment.NewLine, modelList);
            ActiveCustomModel = GetActiveCustomModel();
        }

        /// <summary>
        /// VS 在用户应用设置更改时调用此方法。
        /// 我们在此触发 SettingsChanged 事件以通知订阅者刷新配置。
        /// </summary>
        protected override void OnApply(PageApplyEventArgs e)
        {
            base.OnApply(e);
            if (e.ApplyBehavior == ApplyKind.Apply)
            {
                // ── 同步静态 Instance 到被 VS 实际应用的规范 DialogPage 实例 ──
                // 避免后续通过 Options/Instance 读取到包初始化阶段的过期内存实例。
                if (!ReferenceEquals(Instance, this))
                {
                    Instance = this;
                }

                // ── 语言设置：直接读取本页被 VS 应用后的最新 Language 值，立即生效 ──
                // 不能依赖静态 DeepSeekOptionsPage.Instance（它可能是尚未同步到
                // 规范 DialogPage 的过期实例），否则用户手动选择的语言会被静默丢弃、
                // 回退到自动检测（中文），表现为"切换失效"。
                ApplyLanguageSetting();
                NotifySettingsChanged();

                // ── 旧页改动 → 推送到 Unified Settings（新版设置 UI 同步）──
                UnifiedSettingsSync.PushFromPage(this);
            }
        }

        /// <summary>
        /// 将本页当前的 Language 设置应用到 LocalizationService。
        /// 在 OnApply 中调用，读取的一定是 VS 刚刚写入本页的最新值。
        /// </summary>
        private void ApplyLanguageSetting()
        {
            try
            {
                string language = Language;
                if (string.IsNullOrEmpty(language) ||
                    string.Equals(language, "auto", StringComparison.OrdinalIgnoreCase))
                {
                    LocalizationService.Instance.Initialize(null);
                    Logger.Info($"[I18n] 语言设置已应用: auto → {LocalizationService.Instance.CurrentLanguage}");
                }
                else
                {
                    LocalizationService.Instance.SetLanguage(language);
                    Logger.Info($"[I18n] 语言设置已应用: {language}");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[I18n] 应用语言设置失败: {ex.Message}");
            }
        }

        /// <summary>
        /// 安全加载设置存储。捕获因 VS 版本兼容性（如 IVsProfileLazyImportControl
        /// 在部分 VS 版本不可用）导致的 InvalidCastException，回退到默认值。
        /// </summary>
        public override void LoadSettingsFromStorage()
        {
            try
            {
                base.LoadSettingsFromStorage();
                LoadApiKeysFromCredentialStore();

                // 持久化装载后同步运行期开关：VC 设置存储反序列化走的是字段赋值，
                // 不会经过属性 setter，必须在此显式同步一次，否则重启后转储开关失效。
                Services.ApiDebugDumpService.Enabled = EnableApiDebugDump;

                bool promptsUpgraded = UpgradeLegacyDefaultSystemPrompts();
                bool searchDefaultMigrated = MigrateLegacyWebSearchDefault();
                if (promptsUpgraded || searchDefaultMigrated)
                {
                    SaveSettingsToStorage();
                    UnifiedSettingsSync.PushFromPage(this);
                }
            }
            catch (InvalidCastException ex)
            {
                Logger.Warn($"[Settings] LoadSettingsFromStorage 失败（VS 版本兼容性）: {ex.Message}");
            }
        }

        /// <summary>
        /// 旧版本「搜索引擎」默认值是 DuckDuckGo，它同样会被 DialogPage 持久化，
        /// 无法与用户显式选择区分。首次升级时把该旧默认值迁移为 DeepSeek：
        /// 官方 API 来源默认使用官方搜索接口，自定义端点仍会自动回退 DuckDuckGo。
        /// 迁移只执行一次；此后用户在界面上的任何选择都会被长期尊重。
        /// </summary>
        private bool MigrateLegacyWebSearchDefault()
        {
            if (WebSearchDefaultMigrated)
                return false;

            // 先置标记：迁移只发生一次，标记本身也需要被持久化。
            WebSearchDefaultMigrated = true;

            if (!string.Equals(SearchProvider, "DuckDuckGo", StringComparison.OrdinalIgnoreCase))
                return true;

            SearchProvider = DefaultSearchProvider;
            Logger.Info("[Settings] 搜索引擎默认值由 DuckDuckGo 迁移为 DeepSeek（官方 API 使用官方搜索，自定义端点仍回退 DuckDuckGo）");
            return true;
        }

        /// <summary>
        /// 旧版内置提示词不会自动更新，因为 DialogPage 会把当次默认值持久化。
        /// 仅当中英文值仍与旧版内置文本完全一致时升级，避免覆盖用户自定义提示词。
        /// </summary>
        private bool UpgradeLegacyDefaultSystemPrompts()
        {
            bool changed = false;

            if (IsLegacyDefaultSystemPrompt(SystemPrompt))
            {
                SystemPrompt = AiPrompts.DefaultSystemPrompt;
                Logger.Info("[Settings] 已将旧版内置中文系统提示词升级为当前默认版本");
                changed = true;
            }

            if (IsLegacyDefaultSystemPromptEn(SystemPromptEn))
            {
                SystemPromptEn = AiPrompts.DefaultSystemPromptEn;
                Logger.Info("[Settings] 已将旧版内置英文系统提示词升级为当前默认版本");
                changed = true;
            }

            return changed;
        }

        internal static bool IsLegacyDefaultSystemPrompt(string? prompt)
        {
            const string legacy =
                "你是 DeepSeek Chat，一个深度集成在 Visual Studio 中的 AI 编程助手。你的核心能力包括：解释代码逻辑、定位并修复 Bug、重构优化代码、生成单元测试、回答各类技术问题。请遵循以下准则：\n" +
                "- 回答应简洁、准确、直接，优先给出可运行的代码方案。\n" +
                "- 涉及代码修改时，明确指出文件路径和具体行号。\n" +
                "- 优先使用用户项目已有的框架和库，不引入不必要的依赖。\n" +
                "- 如果用户的问题模糊不清，先追问澄清再给出建议。\n" +
                "- 使用中文回答，代码中的注释也使用中文。\n" +
                "- 当用户需要获取实时信息、操作文件系统或执行特定任务时，积极使用可用的工具（tools）来完成任务。";

            string normalizedPrompt = NormalizePrompt(prompt);
            return string.Equals(
                       normalizedPrompt,
                       NormalizePrompt(legacy),
                       StringComparison.Ordinal)
                   || string.Equals(
                       normalizedPrompt,
                       NormalizePrompt(AiPrompts.PreviousDefaultSystemPrompt),
                       StringComparison.Ordinal);
        }

        internal static bool IsLegacyDefaultSystemPromptEn(string? prompt)
            => string.Equals(
                NormalizePrompt(prompt),
                NormalizePrompt(AiPrompts.PreviousDefaultSystemPromptEn),
                StringComparison.Ordinal);

        private static string NormalizePrompt(string? prompt)
            => (prompt ?? string.Empty)
                .Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Trim();

        /// <summary>
        /// API Key 采用双持久化：优先读写 Visual Studio Credential Storage，
        /// 同时保留 DPAPI 加密备份，避免 keychain 瞬时故障导致密钥丢失。
        /// </summary>
        public override void SaveSettingsToStorage()
        {
            string apiKey = ApiKey;
            string customApiKey = CustomApiKey;
            string baiduApiKey = BaiduApiKey;
            string bingApiKey = BingApiKey;
            var credentialStore = VisualStudioApiKeyStore.Current;
            // DialogPage hosts can save before OnApply, so detect changes from the loaded
            // baseline here. OnApply is too late to influence credential writes.
            _apiKeysDirty = HasApiKeyChanges(apiKey, customApiKey, baiduApiKey, bingApiKey);
            bool shouldWriteCredentialStore = _apiKeysDirty || _apiKeysMigrationPending;
            bool credentialStoreUpdated = shouldWriteCredentialStore
                && credentialStore != null
                && SaveCredential(credentialStore, ApiKeyKind.DeepSeek, apiKey)
                && SaveCredential(credentialStore, ApiKeyKind.Custom, customApiKey)
                && SaveCredential(credentialStore, ApiKeyKind.Baidu, baiduApiKey)
                && SaveCredential(credentialStore, ApiKeyKind.Bing, bingApiKey);

            // Keep the DPAPI-encrypted DialogPage backup at all times. The VS keychain is
            // preferred at runtime, but this backup prevents a transient keychain failure
            // from turning into permanent credential loss.
            try
            {
                ApiKey = ApiKeyProtection.Protect(apiKey);
                CustomApiKey = ApiKeyProtection.Protect(customApiKey);
                BaiduApiKey = ApiKeyProtection.Protect(baiduApiKey);
                BingApiKey = ApiKeyProtection.Protect(bingApiKey);
                base.SaveSettingsToStorage();
            }
            finally
            {
                ApiKey = apiKey;
                CustomApiKey = customApiKey;
                BaiduApiKey = baiduApiKey;
                BingApiKey = bingApiKey;
            }

            if (_apiKeysDirty)
            {
                _loadedApiKey = apiKey;
                _loadedCustomApiKey = customApiKey;
                _loadedBaiduApiKey = baiduApiKey;
                _loadedBingApiKey = bingApiKey;
                _apiKeysDirty = false;
            }

            if (_apiKeysMigrationPending && credentialStoreUpdated)
            {
                _apiKeysMigrationPending = false;
            }
        }

        private void LoadApiKeysFromCredentialStore()
        {
            string legacyApiKey = ApiKeyProtection.Unprotect(ApiKey);
            string legacyCustomApiKey = ApiKeyProtection.Unprotect(CustomApiKey);
            string legacyBaiduApiKey = ApiKeyProtection.Unprotect(BaiduApiKey);
            string legacyBingApiKey = ApiKeyProtection.Unprotect(BingApiKey);

            var store = VisualStudioApiKeyStore.Current;
            if (store == null)
            {
                ApiKey = legacyApiKey;
                CustomApiKey = legacyCustomApiKey;
                BaiduApiKey = legacyBaiduApiKey;
                BingApiKey = legacyBingApiKey;
                _apiKeysMigrationPending =
                    !string.IsNullOrWhiteSpace(legacyApiKey) ||
                    !string.IsNullOrWhiteSpace(legacyCustomApiKey) ||
                    !string.IsNullOrWhiteSpace(legacyBaiduApiKey) ||
                    !string.IsNullOrWhiteSpace(legacyBingApiKey);
                _loadedApiKey = ApiKey;
                _loadedCustomApiKey = CustomApiKey;
                _loadedBaiduApiKey = BaiduApiKey;
                _loadedBingApiKey = BingApiKey;
                _apiKeysDirty = false;
                return;
            }

            ApiKey = GetCredentialOrMigrateLegacy(store, ApiKeyKind.DeepSeek, legacyApiKey);
            CustomApiKey = GetCredentialOrMigrateLegacy(store, ApiKeyKind.Custom, legacyCustomApiKey);
            BaiduApiKey = GetCredentialOrMigrateLegacy(store, ApiKeyKind.Baidu, legacyBaiduApiKey);
            BingApiKey = GetCredentialOrMigrateLegacy(store, ApiKeyKind.Bing, legacyBingApiKey);

            _loadedApiKey = ApiKey;
            _loadedCustomApiKey = CustomApiKey;
            _loadedBaiduApiKey = BaiduApiKey;
            _loadedBingApiKey = BingApiKey;
            _apiKeysDirty = false;
            _apiKeysMigrationPending =
                (!string.IsNullOrWhiteSpace(legacyApiKey) && !store.TryGet(ApiKeyKind.DeepSeek, out _)) ||
                (!string.IsNullOrWhiteSpace(legacyCustomApiKey) && !store.TryGet(ApiKeyKind.Custom, out _)) ||
                (!string.IsNullOrWhiteSpace(legacyBaiduApiKey) && !store.TryGet(ApiKeyKind.Baidu, out _)) ||
                (!string.IsNullOrWhiteSpace(legacyBingApiKey) && !store.TryGet(ApiKeyKind.Bing, out _));
        }

        private static string GetCredentialOrMigrateLegacy(
            IApiKeyStore store,
            ApiKeyKind kind,
            string legacyValue)
        {
            if (store.TryGet(kind, out string value))
            {
                // 旧版本曾把 DPAPI 备份密文同步进 Credential Storage。Keychain 是
                // 运行时主来源，因此这里必须保证返回明文；解密失败时按未配置处理。
                // 注：解密失败时直接返回空串而不回退 legacyValue —— DPAPI 备份与
                // Keychain 内的是同一密钥加密的密文，两者解密成败一致，回退无收益。
                return ApiKeyProtection.Unprotect(value);
            }

            if (string.IsNullOrWhiteSpace(legacyValue))
            {
                return string.Empty;
            }

            // Keep the legacy value usable even if the keychain write fails; Save will then
            // fall back to DPAPI instead of losing the user's key.
            store.Set(kind, legacyValue);
            return legacyValue;
        }

        private bool SaveCredential(IApiKeyStore store, ApiKeyKind kind, string value)
        {
            var runtimeValue = ApiKeyProtection.Unprotect(value);

            // An empty in-memory value can also mean "the credential store was not readable
            // during startup". Only clear it when the user explicitly edited this page.
            if (string.IsNullOrWhiteSpace(value))
            {
                return !_apiKeysDirty || store.Clear(kind);
            }

            // value 非空但解密结果为空 → DPAPI 解密失败（跨用户/凭据变更），
            // 绝不能 Clear 删除用户的密钥，视为本次未写入，保留原凭据等待下次成功。
            if (string.IsNullOrWhiteSpace(runtimeValue))
            {
                Logger.Warn($"[Settings] {kind} 解密失败，Keychain 写入中止（保留原凭据）");
                return true;
            }

            return store.Set(kind, runtimeValue);
        }

        private bool HasApiKeyChanges(string apiKey, string customApiKey, string baiduApiKey, string bingApiKey)
        {
            return !string.Equals(apiKey, _loadedApiKey, StringComparison.Ordinal) ||
                !string.Equals(customApiKey, _loadedCustomApiKey, StringComparison.Ordinal) ||
                !string.Equals(baiduApiKey, _loadedBaiduApiKey, StringComparison.Ordinal) ||
                !string.Equals(bingApiKey, _loadedBingApiKey, StringComparison.Ordinal);
        }

        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.apiKey.displayName")]
        [LocalizedDescription("settings.apiKey.description")]
        [Browsable(false)] // 统一在「05. 模型设置」的端点管理中维护。
        [PasswordPropertyText(true)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string ApiKey { get; set; } = string.Empty;

        /// <summary>
        /// 首个自定义端点的 API 密钥，与 DeepSeek 官方密钥分离存储。
        /// 其余端点密钥随 <see cref="CustomEndpointsData"/> 一起以 DPAPI 密文保存。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.customApiKey.displayName")]
        [LocalizedDescription("settings.customApiKey.description")]
        [Browsable(false)] // 统一在「05. 模型设置」的端点管理中维护。
        [PasswordPropertyText(true)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string CustomApiKey { get; set; } = string.Empty;

        /// <summary>
        /// 首个自定义端点 (Base URL)，OpenAI chat/completions 协议兼容。
        /// 多端点配置由 <see cref="CustomEndpointsData"/> 保存；该字段保留用于兼容
        /// 旧版单端点配置和首个端点的凭据备份。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.apiBaseUrl.displayName")]
        [LocalizedDescription("settings.apiBaseUrl.description")]
        [Browsable(false)] // 统一在「05. 模型设置」的端点管理中维护。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string ApiBaseUrl { get; set; } = string.Empty;

        /// <summary>
        /// 自定义端点可用的模型列表；支持换行、英文分号/逗号和中文分号/逗号分隔。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [Browsable(false)] // 已并入统一「模型设置」表格（ModelCatalog），不再单独展示。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string CustomModelName { get; set; } = string.Empty;

        /// <summary>
        /// 各模型的最大上下文 Token。每行格式：模型名=最大Token。
        /// 官方模型改由 /models 声明的 context_window 提供（不再落盘）；该配置仅承载自定义端点模型。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [Browsable(false)] // 已并入统一「模型设置」表格（ModelCatalog），不再单独展示。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string ModelMaxTokenLimits { get; set; } = string.Empty;

        /// <summary>
        /// 用户手动勾选为支持图片/PDF 直传（多模态）的模型名单。
        /// 官方模型的视觉能力以 /models 的 input_modalities 为准（不落盘），
        /// 该名单仅承载自定义端点模型，以及接口未提供模态信息时的官方回退。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [Browsable(false)] // 已并入统一「模型设置」表格（ModelCatalog），不再单独展示。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string CustomVisionModels { get; set; } = string.Empty;

        /// <summary>
        /// 自定义端点模型的扩展元数据，每行格式：模型名=展示名称=输出上限=推理档位（以 / 分隔）。
        /// 官方模型的这些字段由 /models 接口提供（不落盘），该配置仅承载自定义模型；
        /// 空白字段表示未设置。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [Browsable(false)] // 已并入统一「模型设置」表格（ModelCatalog），不再单独展示。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string CustomModelMetadata { get; set; } = string.Empty;

        /// <summary>
        /// 统一「模型设置」入口：在一个表格中维护多个自定义端点、模型列表及各模型元数据。
        /// 点击属性网格的 … 打开 <see cref="ModelCatalogDialog"/>。该属性本身不持久化值，
        /// 后端写入 <see cref="CustomEndpointsData"/> 及兼容用的模型字符串。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.modelCatalog.displayName")]
        [LocalizedDescription("settings.modelCatalog.description")]
        [Editor(typeof(ModelCatalogEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string ModelCatalog
        {
            // 表格编辑器自行读写三个底层字符串，这里只作为不持久化的入口（与 CustomModelPicker 同模式）。
            get => string.Empty;
            set { /* 值由 ModelCatalogEditor 写入底层三个属性。 */ }
        }

        /// <summary>自定义模型列表中的当前激活模型；聊天窗口选择自定义条目时更新。</summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ActiveCustomModel { get; set; } = string.Empty;

        /// <summary>当前激活的自定义端点 ID；用于区分不同端点下的同名模型。</summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ActiveCustomEndpointId { get; set; } = string.Empty;

        /// <summary>
        /// 多自定义端点配置（JSON）。API Key 以 DPAPI 密文保存，仅在读取配置时解密。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string CustomEndpointsData { get; set; } = string.Empty;

        /// <summary>属性网格中的“从自定义端点添加模型”入口；不持久化自身值。</summary>
        [LocalizedCategory("settings.category.model")]
        [Browsable(false)] // 已并入统一「模型设置」表格（ModelCatalog）的“+ 添加模型”按钮。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string CustomModelPicker
        {
            get => string.Empty;
            set { /* 值由 ModelPickerEditor 写入模型列表。 */ }
        }

        /// <summary>属性网格中的“测试连接”入口；不持久化自身值。</summary>
        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.testConnection.displayName")]
        [LocalizedDescription("settings.testConnection.description")]
        [Browsable(false)] // 测试入口并入统一端点管理，不再单独占用属性网格行。
        [Editor(typeof(TestConnectionEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string TestConnection
        {
            get => string.Empty;
            set { /* 值由 TestConnectionEditor 读取当前端点配置并执行校验。 */ }
        }

        [LocalizedCategory("settings.category.api")]
        [LocalizedDisplayName("settings.systemPrompt.displayName")]
        [LocalizedDescription("settings.systemPrompt.description")]
        [Editor(typeof(System.ComponentModel.Design.MultilineStringEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string SystemPrompt { get; set; } = AiPrompts.DefaultSystemPrompt;

        [LocalizedCategory("settings.category.api")]
        [LocalizedDisplayName("settings.systemPromptEn.displayName")]
        [LocalizedDescription("settings.systemPromptEn.description")]
        [Editor(typeof(System.ComponentModel.Design.MultilineStringEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string SystemPromptEn { get; set; } = AiPrompts.DefaultSystemPromptEn;

        [LocalizedCategory("settings.category.api")]
        [LocalizedDisplayName("settings.restoreDefaults.displayName")]
        [LocalizedDescription("settings.restoreDefaults.description")]
        [Editor(typeof(RestoreDefaultSettingsEditor), typeof(UITypeEditor))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string RestoreDefaultSettings
        {
            get => string.Empty;
            set { }
        }

        /// <summary>
        /// Unified Settings 中的一次性恢复开关。勾选后立即执行恢复，并自动复位为 false。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool RestoreDefaultSettingsTrigger { get; set; }

        /// <summary>
        /// 根据当前语言设置获取有效的 System Prompt。
        /// - 英文模式（Language == "en"）：优先使用 SystemPromptEn，为空时回退英文默认值。
        /// - 中文/自动模式：优先使用 SystemPrompt，为空时回退当前语言默认值。
        /// </summary>
        public string GetEffectiveSystemPrompt()
        {
            bool isEnglish = string.Equals(Language, "en", StringComparison.OrdinalIgnoreCase);
            if (isEnglish)
            {
                string enPrompt = SystemPromptEn ?? string.Empty;
                return !string.IsNullOrWhiteSpace(enPrompt) ? enPrompt : AiPrompts.DefaultSystemPromptEn;
            }
            string prompt = SystemPrompt ?? string.Empty;
            return !string.IsNullOrWhiteSpace(prompt) ? prompt : AiPrompts.DefaultSystemPrompt;
        }

        /// <summary>
        /// 将非敏感设置恢复为全新实例的默认值，保留 API 密钥等凭据。
        /// </summary>
        internal void RestoreDefaultsPreservingCredentials()
        {
            // 连接与模型配置视为用户凭据的一部分，恢复默认时保留：
            // ApiKey / CustomApiKey / BaiduApiKey / BingApiKey /
            // ApiBaseUrl / SelectedModel / CustomModelName / ModelMaxTokenLimits / CustomVisionModels /
            // CustomModelMetadata / ActiveCustomModel / ActiveModelSource /
            // CustomEndpointsData / ActiveCustomEndpointId。
            SystemPrompt = AiPrompts.DefaultSystemPrompt;
            SystemPromptEn = AiPrompts.DefaultSystemPromptEn;
            IsThinkingEnabled = true;
            ReasoningEffort = "high";
            EnableWebSearch = true;
            SearchProvider = DefaultSearchProvider;
            WebFetchMode = DefaultWebFetchMode;
            ShowDiffMarkersInEditor = true;
            OcrEngine = "Windows Built-in";
            OfficialOcrPurpose = DefaultOfficialOcrPurpose;
            AutoCompleteEnabled = false;
            AutoCompleteDelay = 800;
            AutoCompleteContinueAfterAccept = true;
            TokenBudget = DefaultTokenBudgetPercent;
            EnableAutoCompression = true;
            EnableTurnFold = DefaultEnableTurnFold;
            CompressionThreshold = 85;
            PreserveRecentTurns = 3;
            ShowContextStats = true;
            EnableTelemetryExport = true;
            EnableIdeContextInjection = true;
            LlmTimeoutSeconds = 300;
            ApiMaxRetryCount = DefaultApiMaxRetryCount;
            Language = "auto";
            MaxToolCallRounds = 200;
            MaxRepeatedSameCall = 5;
            MaxConsecutiveErrors = 5;
            AgentMaxWallTimeSeconds = 0;
            AgentSubagentTimeoutSeconds = 900;
            AgentMaxTotalTokens = 0;
            AgentMaxToolCalls = 400;
            AgentMaxDepth = 3;
            AgentNoProgressRounds = 5;
            EnableAutoBuild = true;
            EnableAutoSkillRouting = DefaultEnableAutoSkillRouting;
            AppendMessageMode = DefaultAppendMessageMode;
            ApprovalMode = "SmartBlock";
            ThemeMode = ThemeMode.Auto;
            InputBoxHeight = DefaultInputBoxHeight;
            BottomAreaScalePercent = DefaultBottomAreaScalePercent;
            WebView2ZoomPercent = DefaultWebView2ZoomPercent;
            EnableEvaluationExport = false;
            RestoreDefaultSettingsTrigger = false;
        }

        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string SelectedModel { get; set; } = string.Empty;

        /// <summary>
        /// 设置页使用的统一模型选择器；官方与自定义条目共用，
        /// 实际值分别落到 SelectedModel / ActiveCustomModel 与 ActiveModelSource。
        /// </summary>
        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.selectedModel.displayName")]
        [LocalizedDescription("settings.selectedModel.description")]
        [TypeConverter(typeof(ModelListConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string SelectedModelChoice
        {
            get => GetSelectedModelChoice();
            set => SetSelectedModelChoice(value);
        }

        /// <summary>
        /// 模型来源：auto 跟随端点配置（填写了自定义端点即用自定义）；
        /// official 强制 DeepSeek 官方服务；custom 强制自定义端点。
        /// 聊天窗口模型下拉框选择官方/自定义条目时自动更新。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string ActiveModelSource { get; set; } = "auto";

        /// <summary>
        /// 解析后的实际模型来源，供 Unified Settings 控制官方 OCR 项可见性。
        /// official/custom/unavailable 三态避免把未配置官方 Key 的情况误判为可用。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public string EffectiveModelSource
        {
            get
            {
                var config = DeepSeekEndpointResolver.Resolve(this);
                if (config.IsCustom) return "custom";
                return string.IsNullOrWhiteSpace(config.ApiKey) ? "unavailable" : "official";
            }
        }

        /// <summary>当前模型是否为视觉模型，供 Unified Settings 隐藏不可用的官方 OCR 开关。</summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
        public bool EffectiveVisionModel => DeepSeekEndpointResolver.Resolve(this).IsVision;

        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.enableThinking.displayName")]
        [LocalizedDescription("settings.enableThinking.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public bool IsThinkingEnabled { get; set; } = true;

        [LocalizedCategory("settings.category.model")]
        [LocalizedDisplayName("settings.reasoningEffort.displayName")]
        [LocalizedDescription("settings.reasoningEffort.description")]
        [TypeConverter(typeof(ReasoningEffortConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)] // Fix for WFO1000
        public string ReasoningEffort { get; set; } = "high";

        [LocalizedCategory("settings.category.webSearch")]
        [LocalizedDisplayName("settings.enableWebSearch.displayName")]
        [LocalizedDescription("settings.enableWebSearch.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableWebSearch { get; set; } = true;

        [LocalizedCategory("settings.category.webSearch")]
        [LocalizedDisplayName("settings.searchProvider.displayName")]
        [LocalizedDescription("settings.searchProvider.description")]
        [TypeConverter(typeof(SearchProviderConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string SearchProvider { get; set; } = DefaultSearchProvider;

        /// <summary>默认搜索引擎：官方 API 来源用 DeepSeek 官方搜索，自定义端点自动回退 DuckDuckGo。</summary>
        public const string DefaultSearchProvider = "DeepSeek";

        /// <summary>
        /// 网页抓取（fetch_webpage）的正文获取方式（两个选项）：
        ///   official — DeepSeek 官方 Fetch 接口（默认；仅官方 API 来源可用，自定义端点自动回退本地）
        ///   local    — 本地抓取 HTML 并自行解析
        /// </summary>
        [LocalizedCategory("settings.category.webSearch")]
        [LocalizedDisplayName("settings.webFetchMode.displayName")]
        [LocalizedDescription("settings.webFetchMode.description")]
        [TypeConverter(typeof(WebFetchModeConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string WebFetchMode { get; set; } = DefaultWebFetchMode;

        /// <summary>网页抓取方式默认值：官方 Fetch 接口（自定义端点自动回退本地解析）。</summary>
        public const string DefaultWebFetchMode = "official";

        /// <summary>
        /// 搜索引擎默认值一次性迁移标记（旧默认值 DuckDuckGo → DeepSeek）。
        /// DialogPage 会把默认值一并持久化，因此旧版的 "DuckDuckGo" 无法与用户显式选择区分；
        /// 升级后按「官方 API 来源默认使用官方搜索」迁移一次，之后用户的选择不再被覆盖。
        /// 必须加 DesignerSerializationVisibility(Visible) 才会被 DialogPage 序列化。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool WebSearchDefaultMigrated { get; set; } = false;

        [LocalizedCategory("settings.category.webSearch")]
        [LocalizedDisplayName("settings.baiduApiKey.displayName")]
        [LocalizedDescription("settings.baiduApiKey.description")]
        [PasswordPropertyText(true)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string BaiduApiKey { get; set; } = string.Empty;

        [LocalizedCategory("settings.category.webSearch")]
        [LocalizedDisplayName("settings.bingApiKey.displayName")]
        [LocalizedDescription("settings.bingApiKey.description")]
        [PasswordPropertyText(true)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string BingApiKey { get; set; } = string.Empty;

        [LocalizedCategory("settings.category.editor")]
        [LocalizedDisplayName("settings.showDiffMarkers.displayName")]
        [LocalizedDescription("settings.showDiffMarkers.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool ShowDiffMarkersInEditor { get; set; } = true;

        [LocalizedCategory("settings.category.ocr")]
        [LocalizedDisplayName("settings.ocrEngine.displayName")]
        [LocalizedDescription("settings.ocrEngine.description")]
        [TypeConverter(typeof(OcrEngineConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string OcrEngine { get; set; } = "Windows Built-in";

        /// <summary>
        /// Unified Settings 使用的官方 OCR 开关；仅当当前模型来源为官方 API 时显示。
        /// 经典属性页通过 OcrEngine 下拉框选择，不重复展示该布尔项。
        /// </summary>
        [Browsable(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool UseDeepSeekOfficialOcr
        {
            get => string.Equals(OcrEngine, "DeepSeek Official", StringComparison.Ordinal);
            set
            {
                if (value)
                {
                    OcrEngine = "DeepSeek Official";
                }
                else if (string.Equals(OcrEngine, "DeepSeek Official", StringComparison.Ordinal))
                {
                    OcrEngine = "Windows Built-in";
                }
            }
        }

        /// <summary>
        /// DeepSeek 官方 OCR 的返回模式。仅在 OcrEngine 选择 DeepSeek Official 时生效。
        /// </summary>
        [LocalizedCategory("settings.category.ocr")]
        [LocalizedDisplayName("settings.officialOcrPurpose.displayName")]
        [LocalizedDescription("settings.officialOcrPurpose.description")]
        [TypeConverter(typeof(OfficialOcrPurposeConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string OfficialOcrPurpose { get; set; } = DefaultOfficialOcrPurpose;

        internal static string NormalizeOfficialOcrPurpose(string? purpose)
            => DeepSeekOcrClient.NormalizePurpose(purpose);

        // ═══════════════════════════════════════════════
        //  DeepSeek 自动补全（幽灵文本）设置
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.autocomplete")]
        [LocalizedDisplayName("settings.autocompleteEnabled.displayName")]
        [LocalizedDescription("settings.autocompleteEnabled.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool AutoCompleteEnabled { get; set; } = false;

        [LocalizedCategory("settings.category.autocomplete")]
        [LocalizedDisplayName("settings.autocompleteDelay.displayName")]
        [LocalizedDescription("settings.autocompleteDelay.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AutoCompleteDelay { get; set; } = 800;

        [LocalizedCategory("settings.category.autocomplete")]
        [LocalizedDisplayName("settings.autocompleteContinueAfterAccept.displayName")]
        [LocalizedDescription("settings.autocompleteContinueAfterAccept.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool AutoCompleteContinueAfterAccept { get; set; } = true;

        // ═══════════════════════════════════════════════
        //  上下文管理设置（DeepSeek 1M 上下文窗口）
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.tokenBudget.displayName")]
        [LocalizedDescription("settings.tokenBudget.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int TokenBudget
        {
            get => _tokenBudgetPercent;
            set => _tokenBudgetPercent = ModelTokenLimitService.NormalizeBudgetPercent(value);
        }

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.enableAutoCompression.displayName")]
        [LocalizedDescription("settings.enableAutoCompression.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableAutoCompression { get; set; } = true;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.enableTurnFold.displayName")]
        [LocalizedDescription("settings.enableTurnFold.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableTurnFold { get; set; } = DefaultEnableTurnFold;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.compressionThreshold.displayName")]
        [LocalizedDescription("settings.compressionThreshold.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int CompressionThreshold { get; set; } = 85;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.preserveRecentTurns.displayName")]
        [LocalizedDescription("settings.preserveRecentTurns.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int PreserveRecentTurns { get; set; } = 3;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.showContextStats.displayName")]
        [LocalizedDescription("settings.showContextStats.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool ShowContextStats { get; set; } = true;

        /// <summary>旧实例设置迁移已完成标记（防止迁移值再次覆盖新版本中用户手动修改的设置）。</summary>
        /// P1-5b：必须加 DesignerSerializationVisibility(Visible) 才会被 DialogPage 序列化，
        /// 否则每次启动复位为 false，导致迁移反复执行、反复用旧值覆盖用户新改的设置。
        [System.ComponentModel.Browsable(false)]
        [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Visible)]
        public bool LegacySettingsMigrated { get; set; } = false;

        // ═══════════════════════════════════════════════
        //  可观测性 (Telemetry) 设置 — P0
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.enableTelemetryExport.displayName")]
        [LocalizedDescription("settings.enableTelemetryExport.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableTelemetryExport { get; set; } = true;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.enableIdeContextInjection.displayName")]
        [LocalizedDescription("settings.enableIdeContextInjection.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableIdeContextInjection { get; set; } = true;

        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.llmTimeoutSeconds.displayName")]
        [LocalizedDescription("settings.llmTimeoutSeconds.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int LlmTimeoutSeconds { get; set; } = 300;

        /// <summary>
        /// 网络请求失败后的额外重试次数（不含首次请求）。0 表示不重试。
        /// </summary>
        [LocalizedCategory("settings.category.context")]
        [LocalizedDisplayName("settings.apiMaxRetryCount.displayName")]
        [LocalizedDescription("settings.apiMaxRetryCount.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int ApiMaxRetryCount { get; set; } = DefaultApiMaxRetryCount;

        // ═══════════════════════════════════════════════
        //  国际化 (i18n) 设置
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.i18n")]
        [LocalizedDisplayName("settings.language.displayName")]
        [LocalizedDescription("settings.language.description")]
        [TypeConverter(typeof(LanguageConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string Language { get; set; } = "auto";

        // ═══════════════════════════════════════════════
        //  Agent 行为设置
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.maxToolCallRounds.displayName")]
        [LocalizedDescription("settings.maxToolCallRounds.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int MaxToolCallRounds { get; set; } = 200;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.maxRepeatedSameCall.displayName")]
        [LocalizedDescription("settings.maxRepeatedSameCall.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int MaxRepeatedSameCall { get; set; } = 5;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.maxConsecutiveErrors.displayName")]
        [LocalizedDescription("settings.maxConsecutiveErrors.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int MaxConsecutiveErrors { get; set; } = 5;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentMaxWallTimeSeconds.displayName")]
        [LocalizedDescription("settings.agentMaxWallTimeSeconds.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentMaxWallTimeSeconds { get; set; } = 0;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentSubagentTimeoutSeconds.displayName")]
        [LocalizedDescription("settings.agentSubagentTimeoutSeconds.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentSubagentTimeoutSeconds { get; set; } = 900;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentMaxTotalTokens.displayName")]
        [LocalizedDescription("settings.agentMaxTotalTokens.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentMaxTotalTokens { get; set; } = 0;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentMaxToolCalls.displayName")]
        [LocalizedDescription("settings.agentMaxToolCalls.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentMaxToolCalls { get; set; } = 400;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentMaxDepth.displayName")]
        [LocalizedDescription("settings.agentMaxDepth.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentMaxDepth { get; set; } = 3;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.agentNoProgressRounds.displayName")]
        [LocalizedDescription("settings.agentNoProgressRounds.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int AgentNoProgressRounds { get; set; } = 5;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.enableAutoBuild.displayName")]
        [LocalizedDescription("settings.enableAutoBuild.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableAutoBuild { get; set; } = true;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.enableAutoSkillRouting.displayName")]
        [LocalizedDescription("settings.enableAutoSkillRouting.description")]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableAutoSkillRouting { get; set; } = DefaultEnableAutoSkillRouting;

        [LocalizedCategory("settings.category.agent")]
        [LocalizedDisplayName("settings.appendMessageMode.displayName")]
        [LocalizedDescription("settings.appendMessageMode.description")]
        [TypeConverter(typeof(AppendMessageModeConverter))]
        [Browsable(false)] // 统一放入快速设置。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public AppendMessageMode AppendMessageMode { get; set; } = DefaultAppendMessageMode;

        // ═══════════════════════════════════════════════
        //  审批模式设置
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.approval")]
        [LocalizedDisplayName("settings.approvalMode.displayName")]
        [LocalizedDescription("settings.approvalMode.description")]
        [TypeConverter(typeof(ApprovalModeConverter))]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ApprovalMode { get; set; } = "SmartBlock";

        // ═══════════════════════════════════════════════
        //  界面主题设置
        // ═══════════════════════════════════════════════

        [LocalizedCategory("settings.category.appearance")]
        [LocalizedDisplayName("settings.themeMode.displayName")]
        [LocalizedDescription("settings.themeMode.description")]
        [TypeConverter(typeof(ThemeModeConverter))]
        [DefaultValue(ThemeMode.Auto)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public string ThemeModeString
        {
            get => ThemeMode switch
            {
                ThemeMode.Dark => "Dark",
                ThemeMode.Light => "Light",
                _ => "Auto",
            };
            set => ThemeMode = value switch
            {
                "Dark" => ThemeMode.Dark,
                "Light" => ThemeMode.Light,
                _ => ThemeMode.Auto,
            };
        }

        private int _inputBoxHeight = DefaultInputBoxHeight;

        [LocalizedCategory("settings.category.appearance")]
        [LocalizedDisplayName("settings.inputBoxHeight.displayName")]
        [LocalizedDescription("settings.inputBoxHeight.description")]
        [DefaultValue(DefaultInputBoxHeight)]
        [Browsable(false)] // 统一放入快速设置。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int InputBoxHeight
        {
            get => _inputBoxHeight;
            set => _inputBoxHeight = NormalizeInputBoxHeight(value);
        }

        internal static int NormalizeInputBoxHeight(int value)
        {
            if (value < MinInputBoxHeight) return MinInputBoxHeight;
            if (value > MaxInputBoxHeight) return MaxInputBoxHeight;
            return value;
        }

        private int _bottomAreaScalePercent = DefaultBottomAreaScalePercent;

        [LocalizedCategory("settings.category.appearance")]
        [LocalizedDisplayName("settings.bottomAreaScale.displayName")]
        [LocalizedDescription("settings.bottomAreaScale.description")]
        [DefaultValue(DefaultBottomAreaScalePercent)]
        [Browsable(false)] // 统一放入快速设置。
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int BottomAreaScalePercent
        {
            get => _bottomAreaScalePercent;
            set => _bottomAreaScalePercent = NormalizeBottomAreaScalePercent(value);
        }

        internal static int NormalizeBottomAreaScalePercent(int value)
        {
            if (value < MinBottomAreaScalePercent) return MinBottomAreaScalePercent;
            if (value > MaxBottomAreaScalePercent) return MaxBottomAreaScalePercent;
            return value;
        }

        private int _webView2ZoomPercent = DefaultWebView2ZoomPercent;

        /// <summary>
        /// WebView2 页面缩放百分比（50-300）。由用户在 WebView2 中缩放时自动更新，
        /// 用于页面重建/重启后恢复相同比例。
        /// </summary>
        [Browsable(false)]
        [DefaultValue(DefaultWebView2ZoomPercent)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public int WebView2ZoomPercent
        {
            get => _webView2ZoomPercent;
            set => _webView2ZoomPercent = NormalizeWebView2ZoomPercent(value);
        }

        internal static int NormalizeWebView2ZoomPercent(int value)
        {
            if (value < MinWebView2ZoomPercent) return MinWebView2ZoomPercent;
            if (value > MaxWebView2ZoomPercent) return MaxWebView2ZoomPercent;
            return value;
        }

        // ═══════════════════════════════════════════════
        //  开发者调试设置
        // ═══════════════════════════════════════════════

        private bool _enableEvaluationExport;

        /// <summary>
        /// 开发者调试：允许在已完成的助手回复上导出完整 turn 评测数据。
        /// 导出内容包含 prompt、代码、工具参数和结果，默认关闭。
        /// </summary>
        [LocalizedCategory("settings.category.developer")]
        [LocalizedDisplayName("settings.enableEvaluationExport.displayName")]
        [LocalizedDescription("settings.enableEvaluationExport.description")]
        [DefaultValue(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableEvaluationExport
        {
            get => _enableEvaluationExport;
            set => _enableEvaluationExport = value;
        }

        private bool _enableApiDebugDump;

        /// <summary>
        /// 开发者调试：把每次 API 调用的完整请求体与完整响应流（原始 SSE）落盘，
        /// 用于分析缓存命中、工具调用与消息清洗结果。
        ///
        /// 报文包含完整 prompt 与代码，且一次调用可能数 MB，默认关闭。
        /// 开启后由 <see cref="Services.ApiDebugDumpService"/> 同步运行期开关。
        /// </summary>
        [LocalizedCategory("settings.category.developer")]
        [LocalizedDisplayName("settings.apiDebugDump.displayName")]
        [LocalizedDescription("settings.apiDebugDump.description")]
        [DefaultValue(false)]
        [DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)]
        public bool EnableApiDebugDump
        {
            get => _enableApiDebugDump;
            set
            {
                _enableApiDebugDump = value;
                Services.ApiDebugDumpService.Enabled = value;
            }
        }

        private ThemeMode _themeMode = ThemeMode.Auto;

        /// <summary>
        /// 主题模式：Auto 跟随 VS，Dark/Light 强制扩展界面主题。
        /// </summary>
        [System.ComponentModel.Browsable(false)]
        public ThemeMode ThemeMode
        {
            get => _themeMode;
            set => _themeMode = value;
        }

        /// <summary>当前配置是否可使用 DeepSeek 官方 OCR。</summary>
        internal static bool IsDeepSeekOfficialOcrAvailable(DeepSeekOptionsPage? page)
        {
            if (page == null) return false;
            var config = DeepSeekEndpointResolver.Resolve(page);
            return IsDeepSeekOfficialOcrAvailable(config);
        }

        internal static bool IsDeepSeekOfficialOcrAvailable(DeepSeekEndpointConfig config)
            => !config.IsCustom && !config.IsVision && !string.IsNullOrWhiteSpace(config.ApiKey);
    }

    /// <summary>
    /// 模型列表下拉选项。
    /// </summary>
    internal class ModelListConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(context?.Instance is DeepSeekOptionsPage page
                ? page.GetModelChoices().ToList()
                : OfficialModelCatalogService.GetModels().ToList());
    }

    /// <summary>
    /// 推理强度下拉选项：优先使用当前官方模型在 /models 中声明的 effort 档位，
    /// 接口未提供时回退 low / high / max。
    /// </summary>
    internal class ReasoningEffortConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
        {
            var levels = context?.Instance is DeepSeekOptionsPage page
                ? GetEffortLevelsForModel(page)
                : null;
            return new(levels is { Count: > 0 }
                ? levels.ToList()
                : DeepSeekOptionsPage.DefaultReasoningEfforts.ToList());
        }

        /// <summary>当前生效模型的 effort 档位；接口未声明时返回空列表。</summary>
        internal static IReadOnlyList<string> GetEffortLevelsForModel(DeepSeekOptionsPage page)
        {
            string model = DeepSeekEndpointResolver.Resolve(page).Model;
            return OfficialModelCatalogService.GetEffortLevels(model);
        }
    }

    /// <summary>
    /// 搜索提供商下拉选项。
    /// </summary>
    internal class SearchProviderConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[] { "DeepSeek", "Baidu", "Bing", "DuckDuckGo" });
    }

    /// <summary>
    /// 网页抓取方式（fetch_webpage）：官方 API 接口 / 本地自行解析。
    /// </summary>
    internal class WebFetchModeConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[] { "official", "local" });
    }

    /// <summary>
    /// OCR 引擎下拉选项。DeepSeek 官方 OCR 仅在官方端点和官方 Key 均可用时显示。
    /// </summary>
    internal class OcrEngineConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
        {
            var values = new List<string> { "Windows Built-in", "PaddleOCR-Sharp" };
            var page = context?.Instance as DeepSeekOptionsPage
                ?? DeepSeekOptionsPage.Instance;
            if (page != null &&
                DeepSeekOptionsPage.IsDeepSeekOfficialOcrAvailable(page))
            {
                values.Add("DeepSeek Official");
            }
            return new(values);
        }
    }

    /// <summary>
    /// DeepSeek 官方 OCR 的两种识别模式。
    /// </summary>
    internal class OfficialOcrPurposeConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[]
            {
                DeepSeekOcrClient.TextRecognitionPurpose,
                DeepSeekOcrClient.RichLayoutRecognitionPurpose,
            });
    }

    /// <summary>
    /// 语言选择下拉选项。
    /// </summary>
    internal class LanguageConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[] { "auto", "zh-CN", "en" });
    }

    /// <summary>
    /// 主题模式下拉选项。
    /// </summary>
    internal class ThemeModeConverter : StringConverter
    {
        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;
        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[] { "Auto", "Dark", "Light" });
    }

    /// <summary>
    /// 生成中追加消息模式：旧版属性网格显示本地化名称，底层仍存储 enum 值。
    /// </summary>
    internal class AppendMessageModeConverter : EnumConverter
    {
        public AppendMessageModeConverter()
            : base(typeof(AppendMessageMode))
        {
        }

        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

        public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => true;

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(new[]
            {
                AppendMessageMode.Queue,
                AppendMessageMode.Guidance,
            });

        public override object? ConvertTo(
            ITypeDescriptorContext? context,
            CultureInfo? culture,
            object? value,
            Type destinationType)
        {
            if (destinationType == typeof(string) && value is AppendMessageMode mode)
            {
                return LocalizationService.Instance[
                    mode == AppendMessageMode.Guidance
                        ? "settings.appendMessageMode.guidance"
                        : "settings.appendMessageMode.queue"];
            }

            return base.ConvertTo(context, culture, value, destinationType);
        }

        public override object? ConvertFrom(
            ITypeDescriptorContext? context,
            CultureInfo? culture,
            object value)
        {
            if (value is string text)
            {
                if (MatchesLocalizedValue(text, "settings.appendMessageMode.guidance")
                    || string.Equals(text, nameof(AppendMessageMode.Guidance), StringComparison.OrdinalIgnoreCase))
                {
                    return AppendMessageMode.Guidance;
                }

                if (MatchesLocalizedValue(text, "settings.appendMessageMode.queue")
                    || string.Equals(text, nameof(AppendMessageMode.Queue), StringComparison.OrdinalIgnoreCase))
                {
                    return AppendMessageMode.Queue;
                }

                // 兼容旧版本/其他语言写入的本地化文本，避免语言切换时设置页崩溃。
                return DeepSeekOptionsPage.DefaultAppendMessageMode;
            }

            return base.ConvertFrom(context, culture, value);
        }

        private static bool MatchesLocalizedValue(string text, string resourceKey)
        {
            return string.Equals(
                       text,
                       LocalizationService.Instance[resourceKey],
                       StringComparison.OrdinalIgnoreCase)
                   || string.Equals(
                       text,
                       LocalizationService.Instance.GetValueForLocale(resourceKey, "zh-CN"),
                       StringComparison.OrdinalIgnoreCase)
                   || string.Equals(
                       text,
                       LocalizationService.Instance.GetValueForLocale(resourceKey, "en"),
                       StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>
    /// 审批模式下拉选项：属性网格显示本地化名称，存储值保持 Raw 字符串。
    /// </summary>
    internal class ApprovalModeConverter : StringConverter
    {
        private static readonly string[] StoredValues =
        {
            "BlockAll",
            "AllowAll",
            "SmartBlock",
        };

        public override bool GetStandardValuesSupported(ITypeDescriptorContext? context) => true;

        public override bool GetStandardValuesExclusive(ITypeDescriptorContext? context) => true;

        public override StandardValuesCollection GetStandardValues(ITypeDescriptorContext? context)
            => new(StoredValues.Select(GetLocalizedValue).ToArray());

        public override object? ConvertTo(
            ITypeDescriptorContext? context,
            CultureInfo? culture,
            object? value,
            Type destinationType)
        {
            if (destinationType == typeof(string) && value is string storedValue)
                return GetLocalizedValue(storedValue);

            return base.ConvertTo(context, culture, value, destinationType);
        }

        public override object? ConvertFrom(
            ITypeDescriptorContext? context,
            CultureInfo? culture,
            object value)
        {
            if (value is string text)
            {
                foreach (string storedValue in StoredValues)
                {
                    if (string.Equals(text, storedValue, StringComparison.OrdinalIgnoreCase)
                        || MatchesLocalizedValue(text, GetResourceKey(storedValue)))
                    {
                        return storedValue;
                    }
                }
            }

            return base.ConvertFrom(context, culture, value);
        }

        private static string GetLocalizedValue(string storedValue)
        {
            foreach (string candidate in StoredValues)
            {
                if (string.Equals(storedValue, candidate, StringComparison.OrdinalIgnoreCase)
                    || MatchesLocalizedValue(storedValue, GetResourceKey(candidate)))
                {
                    return LocalizationService.Instance[GetResourceKey(candidate)];
                }
            }

            return storedValue;
        }

        private static string GetResourceKey(string storedValue)
            => storedValue switch
            {
                "BlockAll" => "approval.blockAll",
                "AllowAll" => "approval.allowAll",
                _ => "approval.smartBlock",
            };

        private static bool MatchesLocalizedValue(string text, string resourceKey)
        {
            return string.Equals(
                       text,
                       LocalizationService.Instance[resourceKey],
                       StringComparison.OrdinalIgnoreCase)
                   || string.Equals(
                       text,
                       LocalizationService.Instance.GetValueForLocale(resourceKey, "zh-CN"),
                       StringComparison.OrdinalIgnoreCase)
                   || string.Equals(
                       text,
                       LocalizationService.Instance.GetValueForLocale(resourceKey, "en"),
                       StringComparison.OrdinalIgnoreCase);
        }
    }
}
