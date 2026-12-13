using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Utils;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// Standalone permission editor that discovers each MCP server's tools and
    /// lets the user choose which Agents may call every tool.
    /// </summary>
    public partial class McpToolPermissionsDialog : Window
    {
        private readonly List<McpServerConfig> _servers;
        private readonly ObservableCollection<McpServerToolPermissionGroup> _serverGroups;
        private CancellationTokenSource? _loadCts;

        public McpToolPermissionsDialog(List<McpServerConfig> servers)
        {
            InitializeComponent();

            _servers = servers?.Select(CloneServer).ToList() ?? new List<McpServerConfig>();
            _serverGroups = new ObservableCollection<McpServerToolPermissionGroup>(
                _servers.Select(config => new McpServerToolPermissionGroup(config)));

            ServerGroupsItemsControl.ItemsSource = _serverGroups;
            EmptyHintText.Visibility = _serverGroups.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;

            if (ThemeService.Instance.IsLight)
                ApplyLightPalette();

            ApplyLocalization();
            LocalizationService.Instance.LanguageChanged += OnLanguageChanged;
            Loaded += OnLoaded;
            Closed += OnClosed;
        }

        public IReadOnlyList<McpServerConfig> UpdatedServers => _servers;

        public string LblSelectAll => LocalizationService.Instance["mcp.permissions.selectAll"];

        public string LblClearAll => LocalizationService.Instance["mcp.permissions.clearAll"];

        public string LblToolColumn => LocalizationService.Instance["mcp.permissions.toolColumn"];

        private void ApplyLocalization()
        {
            var L = LocalizationService.Instance;
            Title = L["mcp.permissions.title"];
            TitleLabel.Text = L["mcp.permissions.title"];
            DescriptionLabel.Text = L["mcp.permissions.description"];
            RefreshButton.Content = L["mcp.permissions.refresh"];
            EmptyHintText.Text = L["mcp.permissions.noServers"];
            SaveButton.Content = L["general.save"];
            CancelButton.Content = L["general.cancel"];
        }

        private void OnLanguageChanged(object? sender, EventArgs e)
        {
            _ = Dispatcher.BeginInvoke(new Action(() =>
            {
                ApplyLocalization();
                ServerGroupsItemsControl.Items.Refresh();
            }));
        }

        #pragma warning disable VSTHRD100 // WPF lifecycle events are async void
        private async void OnLoaded(object sender, RoutedEventArgs e)
        {
            await LoadAllServersAsync();
        }
        #pragma warning restore VSTHRD100

        private async Task LoadAllServersAsync()
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = new CancellationTokenSource();
            CancellationToken token = _loadCts.Token;

            var L = LocalizationService.Instance;
            var failures = new List<(string ServerName, string Reason)>();
            foreach (McpServerToolPermissionGroup group in _serverGroups)
            {
                if (token.IsCancellationRequested)
                    return;

                group.Tools.Clear();
                group.HasError = false;

                if (!group.Config.Enabled)
                {
                    group.StatusText = L["mcp.permissions.disabled"];
                    continue;
                }

                group.IsLoading = true;
                group.StatusText = L["mcp.permissions.loading"];

                try
                {
                    using var client = CreateClient(group.Config);
                    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(30));
                    await client.ConnectAsync(timeoutCts.Token);

                    group.SetTools(client.Tools);
                    group.StatusText = string.Format(
                        L["mcp.permissions.toolCount"],
                        group.Tools.Count);
                    Logger.Info($"[MCP Permissions] '{group.ServerName}' 加载 {group.Tools.Count} 个工具");
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    string reason = McpConnectionFailureFormatter.Format(ex, group.Config.Command);
                    group.HasError = true;
                    group.StatusText = string.Format(L["mcp.permissions.loadFailed"], reason);
                    failures.Add((group.ServerName, reason));
                    Logger.Error($"[MCP Permissions] '{group.ServerName}' 加载工具失败: {ex.Message}", ex);
                }
                finally
                {
                    group.IsLoading = false;
                }
            }

            if (failures.Count > 0)
            {
                string message = string.Join(
                    Environment.NewLine,
                    failures.Select(failure => string.Format(
                        L["mcp.permissions.failureDetail"],
                        failure.ServerName,
                        failure.Reason)));
                LocalizedMessageBox.ShowInfo(
                    this,
                    L["mcp.permissions.failureTitle"],
                    message);
            }
        }

        #pragma warning disable VSTHRD100 // WPF button events are async void
        private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        {
            await LoadAllServersAsync();
        }
        #pragma warning restore VSTHRD100

        private static IMcpClient CreateClient(McpServerConfig config)
        {
            return string.Equals(config.Transport, "http", StringComparison.OrdinalIgnoreCase)
                ? new McpHttpClient(config)
                : new McpStdioClient(config);
        }

        private void SelectAllToolsButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: McpServerToolPermissionGroup group })
            {
                foreach (McpToolPermissionItem tool in group.Tools)
                    tool.SetAll(true);
            }
        }

        private void ClearAllToolsButton_Click(object sender, RoutedEventArgs e)
        {
            if (sender is Button { Tag: McpServerToolPermissionGroup group })
            {
                foreach (McpToolPermissionItem tool in group.Tools)
                    tool.SetAll(false);
            }
        }

        private void SaveButton_Click(object sender, RoutedEventArgs e)
        {
            foreach (McpServerToolPermissionGroup group in _serverGroups)
            {
                if (group.Tools.Count == 0)
                    continue;

                foreach (McpToolPermissionItem tool in group.Tools)
                {
                    McpToolAccessPolicy.SetToolAgentPolicy(
                        group.Config,
                        tool.ToolName,
                        tool.GetAllowedAgents());
                }

                // The standalone editor is the source of truth once a server's
                // tools have been loaded. Clear legacy server/pattern rules.
                group.Config.AllowedAgents = null;
                group.Config.AllowedTools = null;
                group.Config.BlockedTools = null;
            }

            DialogResult = true;
            Close();
        }

        private void CancelButton_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
            Close();
        }

        private void OnClosed(object? sender, EventArgs e)
        {
            LocalizationService.Instance.LanguageChanged -= OnLanguageChanged;
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
        }

        private static McpServerConfig CloneServer(McpServerConfig source)
        {
            return new McpServerConfig
            {
                Name = source.Name,
                Transport = source.Transport,
                Command = source.Command,
                Args = source.Args,
                Url = source.Url,
                Enabled = source.Enabled,
                Environment = source.Environment,
                Env = source.Env != null
                    ? new Dictionary<string, string>(source.Env, StringComparer.OrdinalIgnoreCase)
                    : null,
                AllowedAgents = source.AllowedAgents != null
                    ? new List<string>(source.AllowedAgents)
                    : null,
                AllowedTools = source.AllowedTools != null
                    ? new List<string>(source.AllowedTools)
                    : null,
                BlockedTools = source.BlockedTools != null
                    ? new List<string>(source.BlockedTools)
                    : null,
                ToolAgentPolicies = McpToolAccessPolicy.CloneToolAgentPolicies(
                    source.ToolAgentPolicies),
            };
        }

        private void ApplyLightPalette()
        {
            var map = new Dictionary<System.Windows.Media.Color, System.Windows.Media.Color>
            {
                [System.Windows.Media.Color.FromRgb(0x25,0x25,0x26)] = System.Windows.Media.Color.FromRgb(0xF6,0xF6,0xF6),
                [System.Windows.Media.Color.FromRgb(0x2D,0x2D,0x2D)] = System.Windows.Media.Color.FromRgb(0xFF,0xFF,0xFF),
                [System.Windows.Media.Color.FromRgb(0x3C,0x3C,0x3C)] = System.Windows.Media.Color.FromRgb(0xEE,0xEE,0xEE),
                [System.Windows.Media.Color.FromRgb(0x50,0x50,0x50)] = System.Windows.Media.Color.FromRgb(0xDD,0xDD,0xDD),
                [System.Windows.Media.Color.FromRgb(0xD4,0xD4,0xD4)] = System.Windows.Media.Color.FromRgb(0x1E,0x1E,0x1E),
                [System.Windows.Media.Color.FromRgb(0x88,0x88,0x88)] = System.Windows.Media.Color.FromRgb(0x61,0x61,0x61),
            };
            RewriteBrushes(this, map);
        }

        private static void RewriteBrushes(
            DependencyObject root,
            Dictionary<System.Windows.Media.Color, System.Windows.Media.Color> map)
        {
            foreach (object? child in System.Windows.LogicalTreeHelper.GetChildren(root))
            {
                if (child is DependencyObject dependencyObject)
                {
                    Swap(dependencyObject, Control.BackgroundProperty, map);
                    Swap(dependencyObject, Control.BorderBrushProperty, map);
                    Swap(dependencyObject, Control.ForegroundProperty, map);
                    Swap(dependencyObject, System.Windows.Documents.TextElement.ForegroundProperty, map);
                    Swap(dependencyObject, System.Windows.Documents.TextElement.BackgroundProperty, map);
                    RewriteBrushes(dependencyObject, map);
                }
            }
        }

        private static void Swap(
            DependencyObject target,
            DependencyProperty property,
            Dictionary<System.Windows.Media.Color, System.Windows.Media.Color> map)
        {
            if (target.GetValue(property) is not System.Windows.Media.SolidColorBrush brush ||
                !map.TryGetValue(brush.Color, out System.Windows.Media.Color light))
            {
                return;
            }

            var replacement = new System.Windows.Media.SolidColorBrush(light);
            replacement.Freeze();
            target.SetValue(property, replacement);
        }
    }
}
