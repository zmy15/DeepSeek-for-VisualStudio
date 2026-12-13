using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    public sealed class McpServerToolSnapshot
    {
        public string ServerName { get; set; } = string.Empty;
        public string Transport { get; set; } = string.Empty;
        public IReadOnlyList<McpTool> Tools { get; set; } = Array.Empty<McpTool>();
    }

    public sealed class McpServerInitializationFailure
    {
        public string ServerName { get; set; } = string.Empty;
        public string Command { get; set; } = string.Empty;
        public Exception Exception { get; set; } = new InvalidOperationException();
    }

    public sealed class McpToolPermissionItem : INotifyPropertyChanged
    {
        private bool _ask;
        private bool _plan;
        private bool _explore;
        private bool _edit;
        private bool _build;

        public McpToolPermissionItem(
            string toolName,
            string description,
            IEnumerable<string> allowedAgents)
        {
            ToolName = toolName ?? string.Empty;
            Description = description ?? string.Empty;

            var allowed = new HashSet<string>(
                allowedAgents ?? Array.Empty<string>(),
                StringComparer.OrdinalIgnoreCase);
            _ask = allowed.Contains("Ask");
            _plan = allowed.Contains("Plan");
            _explore = allowed.Contains("Explore");
            _edit = allowed.Contains("Edit");
            _build = allowed.Contains("Build");
        }

        public string ToolName { get; }

        public string Description { get; }

        public bool Ask
        {
            get => _ask;
            set => SetField(ref _ask, value);
        }

        public bool Plan
        {
            get => _plan;
            set => SetField(ref _plan, value);
        }

        public bool Explore
        {
            get => _explore;
            set => SetField(ref _explore, value);
        }

        public bool Edit
        {
            get => _edit;
            set => SetField(ref _edit, value);
        }

        public bool Build
        {
            get => _build;
            set => SetField(ref _build, value);
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetAll(bool allowed)
        {
            Ask = allowed;
            Plan = allowed;
            Explore = allowed;
            Edit = allowed;
            Build = allowed;
        }

        public IReadOnlyList<string> GetAllowedAgents()
        {
            var agents = new List<string>(5);
            if (Ask) agents.Add("Ask");
            if (Plan) agents.Add("Plan");
            if (Explore) agents.Add("Explore");
            if (Edit) agents.Add("Edit");
            if (Build) agents.Add("Build");
            return agents;
        }

        private void SetField(ref bool field, bool value, [CallerMemberName] string? propertyName = null)
        {
            if (field == value)
                return;

            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }
    }

    public sealed class McpServerToolPermissionGroup : INotifyPropertyChanged
    {
        private string _statusText = string.Empty;
        private bool _isLoading;
        private bool _hasError;

        public McpServerToolPermissionGroup(McpServerConfig config)
        {
            Config = config;
        }

        public McpServerConfig Config { get; }

        public string ServerName => string.IsNullOrWhiteSpace(Config.Name)
            ? "(unnamed)"
            : Config.Name;

        public string TransportText => Config.Transport?.ToUpperInvariant() ?? "STDIO";

        public ObservableCollection<McpToolPermissionItem> Tools { get; } = new();

        public string StatusText
        {
            get => _statusText;
            set
            {
                if (_statusText == value)
                    return;
                _statusText = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(StatusText)));
            }
        }

        public bool IsLoading
        {
            get => _isLoading;
            set
            {
                if (_isLoading == value)
                    return;
                _isLoading = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsLoading)));
            }
        }

        public bool HasError
        {
            get => _hasError;
            set
            {
                if (_hasError == value)
                    return;
                _hasError = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasError)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;

        public void SetTools(IEnumerable<McpTool> tools)
        {
            Tools.Clear();
            foreach (McpTool tool in tools.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
            {
                var allowedAgents = McpToolAccessPolicy.GetAllowedAgentsForTool(Config, tool.Name);
                Tools.Add(new McpToolPermissionItem(tool.Name, tool.Description, allowedAgents));
            }
        }
    }
}
