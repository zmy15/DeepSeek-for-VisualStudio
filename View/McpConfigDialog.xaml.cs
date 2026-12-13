using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Controls;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// MCP 服务器配置对话框。
    /// 支持从 Claude Desktop / VS Code / 自定义 JSON 格式导入，
    /// 以及对已配置服务器的增删改查和连接测试。
    /// </summary>
    public partial class McpConfigDialog : Window
    {
        private ObservableCollection<McpServerConfig> _servers;
        private readonly Action<List<McpServerConfig>> _onSaved;
        private readonly Func<IReadOnlyList<McpServerToolSnapshot>> _toolSnapshotProvider;

        /// <summary>
        /// 构造函数。
        /// </summary>
        /// <param name="currentServers">当前已配置的服务器列表</param>
        /// <param name="onSaved">保存后的回调，用于触发 MCP 重连</param>
        public McpConfigDialog(
            List<McpServerConfig> currentServers,
            Action<List<McpServerConfig>> onSaved,
            Func<IReadOnlyList<McpServerToolSnapshot>>? toolSnapshotProvider = null)
        {
            InitializeComponent();

            // 主题适配：XAML 默认为深色调色板；浅色 IDE 下运行时递归改写画刷
            if (Services.ThemeService.Instance.IsLight)
            {
                ApplyLightPalette();
            }

            // 应用本地化字符串
            ApplyLocalization();

            // 订阅语言变更事件以动态刷新
            LocalizationService.Instance.LanguageChanged += (_, _) => ApplyLocalization();

            _servers = new ObservableCollection<McpServerConfig>(
                currentServers?.Select(s => CloneForDisplay(s)) ?? new List<McpServerConfig>());

            ServersItemsControl.ItemsSource = _servers;
            _onSaved = onSaved;
            _toolSnapshotProvider = toolSnapshotProvider
                ?? (() => Array.Empty<McpServerToolSnapshot>());

            // 加载现有配置到 JSON 文本框（Claude Desktop 格式预览）
            if (_servers.Count > 0)
            {
                try
                {
                    JsonPasteTextBox.Text = McpConfigParser.SerializeToClaudeFormat(
                        _servers.Select(NormalizeForSave).ToList());
                }
                catch { }
            }
        }

        /// <summary>
        /// 应用当前语言的本地化字符串到对话框所有 UI 元素。
        /// <para>
        /// ItemsControl 的 DataTemplate 内元素无法通过 x:Name 访问，
        /// 因此模板内的标签改为绑定到本窗口的以下属性（见 XAML 中的 RelativeSource 绑定）。
        /// 这些属性每次读取都取当前语言，属性变更由 <see cref="ApplyLocalization"/>
        /// 触发的绑定刷新驱动。
        /// </para>
        /// </summary>
        private void ApplyLocalization()
        {
            var L = LocalizationService.Instance;

            // 窗口标题
            Title = L["mcp.title"];

            // 标题标签
            TitleLabel.Text = LocalizationService.Instance["mcp.title"];

            // JSON 粘贴区域
            PasteJsonLabel.Text = L["mcp.pasteJson"];

            // 按钮
            ParseJsonButton.Content = L["mcp.detectAndAdd"];
            ClearJsonButton.Content = L["general.delete"];
            AddServerButton.Content = "+ "+ L["mcp.addServer"];
            ToolPermissionsButton.Content = L["mcp.permissions.open"];
            SaveButton.Content = L["mcp.save"];
            CancelButton.Content = L["general.cancel"];

            // 服务器列表
            ServersLabel.Text = LocalizationService.Instance["mcp.configuredServers"];

            // ── 模板内标签：通知绑定重新求值 ──
            NotifyTemplateLabels();
        }

        /// <summary>
        /// 通知 DataTemplate 内绑定的标签属性重新求值。
        /// 属性值本身每次都从 LocalizationService 读取，故只需触发变更通知。
        /// </summary>
        private void NotifyTemplateLabels()
        {
            foreach (var name in TemplateLabelPropertyNames)
            {
                OnPropertyChanged(name);
            }
        }

        private static readonly string[] TemplateLabelPropertyNames =
        {
            nameof(LblEnable), nameof(LblServerName), nameof(LblTest),
            nameof(LblTestTip), nameof(LblDelete), nameof(LblDeleteTip),
            nameof(LblCommand), nameof(LblArgs), nameof(LblUrl), nameof(LblUrlTip),
            nameof(LblEnvironment), nameof(LblEnvFormatTip), nameof(LblTransport),
            nameof(LblPasteJsonTip),
        };

        /// <summary>实现属性变更通知，供模板内绑定刷新（本窗口仅用于本地化标签）。</summary>
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));

        // ── DataTemplate 内标签的本地化属性（每次读取都取当前语言）──
        // 优先复用既有的 mcp.* 键，避免重复维护同义文案
        public string LblEnable => LocalizationService.Instance["mcp.enableServerTip"];
        public string LblServerName => LocalizationService.Instance["mcp.serverName"];
        public string LblTest => LocalizationService.Instance["mcp.testConnection"];
        public string LblTestTip => LocalizationService.Instance["mcp.testTip"];
        public string LblDelete => LocalizationService.Instance["general.delete"];
        public string LblDeleteTip => LocalizationService.Instance["mcp.deleteTip"];
        public string LblCommand => LocalizationService.Instance["mcp.command"];
        public string LblArgs => LocalizationService.Instance["mcp.arguments"];
        public string LblUrl => LocalizationService.Instance["mcp.field.url"];
        public string LblUrlTip => LocalizationService.Instance["mcp.urlTip"];
        public string LblEnvironment => LocalizationService.Instance["mcp.environmentVariables"];
        public string LblEnvFormatTip => LocalizationService.Instance["mcp.envFormatTip"];
        public string LblTransport => LocalizationService.Instance["mcp.transport"];
        public string LblPasteJsonTip => LocalizationService.Instance["mcp.pasteJsonTip"];

        /// <summary>
        /// 克隆配置并确保环境变量在 UI 的 Environment 文本框中可见。
        /// Env 字典 → Environment 扁平字符串转换。
        /// </summary>
        private static McpServerConfig CloneForDisplay(McpServerConfig src)
        {
            var clone = new McpServerConfig
            {
                Name = src.Name,
                Command = src.Command,
                Args = src.Args,
                Transport = src.Transport,
                Url = src.Url,
                Enabled = src.Enabled,
                Env = src.Env != null ? new Dictionary<string, string>(src.Env) : null,
                AllowedAgents = src.AllowedAgents != null ? new List<string>(src.AllowedAgents) : null,
                AllowedTools = src.AllowedTools != null ? new List<string>(src.AllowedTools) : null,
                BlockedTools = src.BlockedTools != null ? new List<string>(src.BlockedTools) : null,
                ToolAgentPolicies = McpToolAccessPolicy.CloneToolAgentPolicies(src.ToolAgentPolicies),
            };

            // 将 Env 字典展开为 Environment 字符串（用于 UI 文本框显示）
            var envParts = new List<string>();

            // 先添加原有扁平字符串部分
            if (!string.IsNullOrWhiteSpace(src.Environment))
                envParts.Add(src.Environment);

            // 再追加 Env 字典内容（仅添加不在扁平字符串中的键）
            if (src.Env != null)
            {
                foreach (var kvp in src.Env)
                {
                    // 避免重复
                    if (!string.IsNullOrWhiteSpace(src.Environment) &&
                        src.Environment.IndexOf(kvp.Key + "=", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    envParts.Add($"{kvp.Key}={kvp.Value}");
                }
            }

            clone.Environment = string.Join(";", envParts);
            return clone;
        }

        /// <summary>
        /// 保存前规范化：将 Environment 字符串同步到 Env 字典。
        /// </summary>
        private static McpServerConfig NormalizeForSave(McpServerConfig src)
        {
            // 将 Environment 字符串解析合并到 Env 字典
            var envDict = src.Env != null ? new Dictionary<string, string>(src.Env) : new Dictionary<string, string>();

            if (!string.IsNullOrWhiteSpace(src.Environment))
            {
                foreach (var pair in src.Environment.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var eqIndex = pair.IndexOf('=');
                    if (eqIndex > 0)
                    {
                        var key = pair.Substring(0, eqIndex).Trim();
                        var value = pair.Substring(eqIndex + 1).Trim();
                        if (!string.IsNullOrEmpty(key))
                            envDict[key] = value;
                    }
                }
            }

            return new McpServerConfig
            {
                Name = src.Name,
                Command = src.Command,
                Args = src.Args,
                Transport = src.Transport,
                Url = src.Url,
                Enabled = src.Enabled,
                Env = envDict.Count > 0 ? envDict : null,
                Environment = string.Empty, // 清空扁平格式，统一用 Env 字典
                AllowedAgents = src.AllowedAgents != null
                    ? new List<string>(src.AllowedAgents)
                    : null,
                AllowedTools = src.AllowedTools != null
                    ? new List<string>(src.AllowedTools)
                    : null,
                BlockedTools = src.BlockedTools != null
                    ? new List<string>(src.BlockedTools)
                    : null,
                ToolAgentPolicies = McpToolAccessPolicy.CloneToolAgentPolicies(src.ToolAgentPolicies),
            };
        }

        #region Event Handlers

        private void ParseJsonButton_Click(object sender, RoutedEventArgs e)
        {
            var json = JsonPasteTextBox.Text?.Trim();
            if (string.IsNullOrWhiteSpace(json))
            {
                ParseStatusLabel.Text = LocalizationService.Instance["mcp.status.pasteJsonHint"];
                ParseStatusLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
                return;
            }

            try
            {
                var parsed = McpConfigParser.Parse(json);
                if (parsed.Count == 0)
                {
                    ParseStatusLabel.Text = LocalizationService.Instance["mcp.status.noServersDetected"];
                    ParseStatusLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
                    return;
                }

                // 合并：更新同名服务器，添加新服务器
                int added = 0, updated = 0;
                foreach (var server in parsed)
                {
                    var existing = _servers.FirstOrDefault(s =>
                        s.Name.Equals(server.Name, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.Command = server.Command;
                        existing.Args = server.Args;
                        existing.Transport = server.Transport;
                        existing.Url = server.Url;
                        existing.AllowedAgents = server.AllowedAgents != null
                            ? new List<string>(server.AllowedAgents)
                            : null;
                        existing.AllowedTools = server.AllowedTools != null
                            ? new List<string>(server.AllowedTools)
                            : null;
                        existing.BlockedTools = server.BlockedTools != null
                            ? new List<string>(server.BlockedTools)
                            : null;
                        existing.ToolAgentPolicies = McpToolAccessPolicy.CloneToolAgentPolicies(
                            server.ToolAgentPolicies);
                        // 合并 env：将新解析的 Env 也显示到 Environment 文本框
                        existing.Env = server.Env;
                        existing.Environment = CloneForDisplay(server).Environment;
                        updated++;
                    }
                    else
                    {
                        // 确保 env 字典在 UI 的 Environment 文本框中可见
                        _servers.Add(CloneForDisplay(server));
                        added++;
                    }
                }

                ParseStatusLabel.Text = string.Format(LocalizationService.Instance["mcp.dialog.detectSuccess"], string.Format(LocalizationService.Instance["mcp.dialog.detectDetail"], added, updated));
                ParseStatusLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0x4E, 0xC9, 0xB0));

                // Imported settings mutate existing instances directly, so rebuild the
                // item containers to refresh bindings that are not observable.
                ServersItemsControl.Items.Refresh();

                // 更新 JSON 预览
                JsonPasteTextBox.Text = McpConfigParser.SerializeToClaudeFormat(_servers.ToList());
            }
            catch (Exception ex)
            {
                ParseStatusLabel.Text = string.Format(" {0}: {1}", LocalizationService.Instance["mcp.status.parseFailed"], ex.Message);
                ParseStatusLabel.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xF4, 0x87, 0x71));
            }
        }

        private void ClearJsonButton_Click(object sender, RoutedEventArgs e)
        {
            JsonPasteTextBox.Text = string.Empty;
            ParseStatusLabel.Text = string.Empty;
        }

        private void AddServerButton_Click(object sender, RoutedEventArgs e)
        {
            var newServer = new McpServerConfig
            {
                Name = LocalizationService.Instance["mcp.newServerDefaultName"],
                Command = "npx",
                Args = "-y @anthropic/mcp-filesystem C:\\",
                Enabled = true,
                Transport = "stdio",
            };

            _servers.Add(newServer);

            // 滚动到新增项
            ServersItemsControl.UpdateLayout();
        }

        private void ToolPermissionsButton_Click(object sender, RoutedEventArgs e)
        {
            var snapshot = _servers.Select(NormalizeForSave).ToList();
            var dialog = new McpToolPermissionsDialog(snapshot, _toolSnapshotProvider)
            {
                Owner = this,
            };

            if (dialog.ShowDialog() != true)
                return;

            foreach (McpServerConfig updated in dialog.UpdatedServers)
            {
                McpServerConfig? existing = _servers.FirstOrDefault(server =>
                    string.Equals(server.Name, updated.Name, StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                    continue;

                existing.AllowedAgents = updated.AllowedAgents != null
                    ? new List<string>(updated.AllowedAgents)
                    : null;
                existing.AllowedTools = updated.AllowedTools != null
                    ? new List<string>(updated.AllowedTools)
                    : null;
                existing.BlockedTools = updated.BlockedTools != null
                    ? new List<string>(updated.BlockedTools)
                    : null;
                existing.ToolAgentPolicies = McpToolAccessPolicy.CloneToolAgentPolicies(
                    updated.ToolAgentPolicies);
            }

            ServersItemsControl.Items.Refresh();
            JsonPasteTextBox.Text = McpConfigParser.SerializeToClaudeFormat(
                _servers.Select(NormalizeForSave).ToList());
        }

        #pragma warning disable VSTHRD100 // async void 用于 WPF 按钮事件
        private async void TestServerButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is not Button btn || btn.Tag is not McpServerConfig config) return;

            // 显示进度条和状态
            btn.IsEnabled = false;
            btn.Content = "";
            TestStatusBorder.Visibility = Visibility.Visible;
            TestProgressBar.IsIndeterminate = true;
            TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.connecting"], config.Name);

            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));

                // 根据传输类型选择客户端
                bool isHttp = config.Transport?.ToLowerInvariant() == "http";
                using var client = isHttp
                    ? (IMcpClient)new McpHttpClient(config)
                    : new McpStdioClient(config);

                // 进度回调（ConnectAsync 在后台线程执行，用 Dispatcher 桥接 UI 更新）
                Action<string> progress = msg =>
                {
                    _ = Dispatcher.BeginInvoke(new Action(() =>
                    {
                        TestStatusText.Text = $" {msg}";
                    }));
                };

                await client.ConnectAsync(cts.Token, progress);

                if (client.IsConnected && client.Tools.Count > 0)
                {
                    var toolNames = string.Join(", ", client.Tools.Select(t => t.Name));
                    TestProgressBar.IsIndeterminate = false;
                    TestProgressBar.Value = 100;
                    TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.connected"],
                        config.Name,
                        client.ServerInfo?.ServerInfo?.Name ?? config.Name,
                        client.ServerInfo?.ServerInfo?.Version ?? LocalizationService.Instance["mcp.dialog.versionUnknown"],
                        client.Tools.Count,
                        toolNames);
                    TestStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x4E, 0xC9, 0xB0));
                    btn.Content = LocalizationService.Instance["mcp.dialog.testOk"];
                    btn.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0x4E, 0xC9, 0xB0));
                    Logger.Info($"[MCP Config] '{config.Name}' 测试成功: {client.Tools.Count} 工具");
                }
                else
                {
                    TestProgressBar.IsIndeterminate = false;
                    TestProgressBar.Value = 100;
                    TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.noTools"], config.Name);
                    TestStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
                    btn.Foreground = new System.Windows.Media.SolidColorBrush(
                        System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
                }
            }
            catch (OperationCanceledException)
            {
                TestProgressBar.IsIndeterminate = false;
                TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.timeout"], config.Name);
                TestStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
                btn.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xCE, 0x91, 0x78));
            }
            catch (McpException ex)
            {
                TestProgressBar.IsIndeterminate = false;
                TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.protocolError"], config.Name, ex.Message);
                TestStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xF4, 0x87, 0x71));
                btn.Content = LocalizationService.Instance["mcp.dialog.testFail"];
                btn.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xF4, 0x87, 0x71));
                Logger.Error($"[MCP Config] '{config.Name}' MCP 错误: {ex.Message}");
            }
            catch (Exception ex)
            {
                bool isHttp = config.Transport?.ToLowerInvariant() == "http";
                string errorHint = isHttp
                    ? string.Format(LocalizationService.Instance["mcp.dialog.urlCheckHint"], config.Url)
                    : string.Format(LocalizationService.Instance["mcp.dialog.commandCheckHint"], config.Command);

                TestProgressBar.IsIndeterminate = false;
                TestStatusText.Text = string.Format(LocalizationService.Instance["mcp.dialog.connectionFailed"], config.Name, ex.Message, errorHint);
                TestStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xF4, 0x87, 0x71));
                btn.Content = LocalizationService.Instance["mcp.dialog.testFail"];
                btn.Foreground = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromRgb(0xF4, 0x87, 0x71));
                Logger.Error($"[MCP Config] '{config.Name}' 测试失败: {ex.Message}", ex);
            }
            finally
            {
                btn.IsEnabled = true;
            }
        }

        private void DeleteServerButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button btn && btn.Tag is McpServerConfig config)
            {
                var result = MessageBox.Show(
                    string.Format(LocalizationService.Instance["mcp.confirmDeleteMessage"], config.Name),
                    LocalizationService.Instance["mcp.confirmDeleteTitle"],
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);

                if (result == MessageBoxResult.Yes)
                {
                    _servers.Remove(config);
                }
            }
        }

        private void SaveAndReconnectButton_Click(object sender, RoutedEventArgs e)
        {
            // 规范化：将 UI 的 Environment 字符串合并到 Env 字典
            var servers = _servers.Select(NormalizeForSave).ToList();

            // 触发保存回调
            _onSaved?.Invoke(servers);

            Logger.Info($"[MCP Config] 保存 {servers.Count} 个 MCP 服务器配置");
            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        #endregion

        private void ApplyLightPalette()
        {
            var map = new System.Collections.Generic.Dictionary<System.Windows.Media.Color, System.Windows.Media.Color>
            {
                [System.Windows.Media.Color.FromRgb(0x25,0x25,0x26)] = System.Windows.Media.Color.FromRgb(0xF6,0xF6,0xF6),
                [System.Windows.Media.Color.FromRgb(0x2D,0x2D,0x2D)] = System.Windows.Media.Color.FromRgb(0xFF,0xFF,0xFF),
                [System.Windows.Media.Color.FromRgb(0x3C,0x3C,0x3C)] = System.Windows.Media.Color.FromRgb(0xEE,0xEE,0xEE),
                [System.Windows.Media.Color.FromRgb(0x50,0x50,0x50)] = System.Windows.Media.Color.FromRgb(0xDD,0xDD,0xDD),
                [System.Windows.Media.Color.FromRgb(0x55,0x55,0x55)] = System.Windows.Media.Color.FromRgb(0xCC,0xCC,0xCC),
                [System.Windows.Media.Color.FromRgb(0xD4,0xD4,0xD4)] = System.Windows.Media.Color.FromRgb(0x1E,0x1E,0x1E),
                [System.Windows.Media.Color.FromRgb(0x88,0x88,0x88)] = System.Windows.Media.Color.FromRgb(0x61,0x61,0x61),
            };
            RewriteBrushes(this, map);
        }

        private static void RewriteBrushes(System.Windows.DependencyObject root, System.Collections.Generic.Dictionary<System.Windows.Media.Color, System.Windows.Media.Color> map)
        {
            foreach (object? child in System.Windows.LogicalTreeHelper.GetChildren(root))
            {
                if (child is System.Windows.DependencyObject d)
                {
                    Swap(d, System.Windows.Controls.Control.BackgroundProperty, map);
                    Swap(d, System.Windows.Controls.Control.BorderBrushProperty, map);
                    Swap(d, System.Windows.Controls.Control.ForegroundProperty, map);
                    Swap(d, System.Windows.Documents.TextElement.ForegroundProperty, map);
                    Swap(d, System.Windows.Documents.TextElement.BackgroundProperty, map);
                    RewriteBrushes(d, map);
                }
            }
        }

        private static void Swap(System.Windows.DependencyObject o, System.Windows.DependencyProperty dp, System.Collections.Generic.Dictionary<System.Windows.Media.Color, System.Windows.Media.Color> m)
        {
            if (o.GetValue(dp) is System.Windows.Media.SolidColorBrush b && m.TryGetValue(b.Color, out var light))
            {
                var nb = new System.Windows.Media.SolidColorBrush(light); nb.Freeze(); o.SetValue(dp, nb);
            }
        }
    }
}
