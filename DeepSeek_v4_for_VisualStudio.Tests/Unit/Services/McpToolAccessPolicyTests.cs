namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class McpToolAccessPolicyTests
{
    [Fact]
    public void EmptyPolicy_AllowsEveryAgentAndTool()
    {
        var config = new McpServerConfig();

        foreach (string agent in McpToolAccessPolicy.AgentNames)
        {
            McpToolAccessPolicy.IsAgentAllowed(config, agent).Should().BeTrue();
        }

        McpToolAccessPolicy.IsToolAllowed(config, "search_objects").Should().BeTrue();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "put_doc_article").Should().BeTrue();
    }

    [Fact]
    public void AllowedAgents_RestrictsOnlyListedAgents()
    {
        var config = new McpServerConfig
        {
            AllowedAgents = new List<string> { "Ask", "plan" },
        };

        McpToolAccessPolicy.IsAgentAllowed(config, "Ask").Should().BeTrue();
        McpToolAccessPolicy.IsAgentAllowed(config, "Plan").Should().BeTrue();
        McpToolAccessPolicy.IsAgentAllowed(config, "Edit").Should().BeFalse();
    }

    [Fact]
    public void EmptyAllowedAgents_DeniesEveryAgent()
    {
        var config = new McpServerConfig
        {
            AllowedAgents = new List<string>(),
        };

        McpToolAccessPolicy.IsAgentAllowed(config, "Ask").Should().BeFalse();
    }

    [Fact]
    public void ToolPatterns_SupportGlobAndCaseInsensitiveMatching()
    {
        var config = new McpServerConfig
        {
            AllowedTools = new List<string> { "get_*", "search_?" },
        };

        McpToolAccessPolicy.IsToolAllowed(config, "GET_CODE").Should().BeTrue();
        McpToolAccessPolicy.IsToolAllowed(config, "search_A").Should().BeTrue();
        McpToolAccessPolicy.IsToolAllowed(config, "put_doc_article").Should().BeFalse();
    }

    [Fact]
    public void BlockedTools_TakePrecedenceOverAllowedTools()
    {
        var config = new McpServerConfig
        {
            AllowedTools = new List<string> { "search_*" },
            BlockedTools = new List<string> { "*_subobjects" },
        };

        McpToolAccessPolicy.IsToolAllowed(config, "search_objects").Should().BeTrue();
        McpToolAccessPolicy.IsToolAllowed(config, "search_subobjects").Should().BeFalse();
    }

    [Fact]
    public void ToolAgentPolicies_RestrictIndividualTools()
    {
        var config = new McpServerConfig
        {
            ToolAgentPolicies = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["search_objects"] = new() { "Explore", "Edit" },
                ["put_doc_article"] = new(),
            },
        };

        McpToolAccessPolicy.IsAllowed(config, "Explore", "search_objects").Should().BeTrue();
        McpToolAccessPolicy.IsAllowed(config, "Edit", "search_objects").Should().BeTrue();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "search_objects").Should().BeFalse();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "put_doc_article").Should().BeFalse();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "get_code").Should().BeTrue();
    }

    [Fact]
    public void SetToolAgentPolicy_StoresRestrictionsAndRemovesDefaultAll()
    {
        var config = new McpServerConfig();

        McpToolAccessPolicy.SetToolAgentPolicy(
            config,
            "compile_check",
            new[] { "Edit", "Build" });

        config.ToolAgentPolicies.Should().ContainKey("compile_check");
        McpToolAccessPolicy.IsAllowed(config, "Build", "compile_check").Should().BeTrue();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "compile_check").Should().BeFalse();

        McpToolAccessPolicy.SetToolAgentPolicy(
            config,
            "compile_check",
            McpToolAccessPolicy.AgentNames);

        config.ToolAgentPolicies.Should().BeNull();
        McpToolAccessPolicy.IsAllowed(config, "Ask", "compile_check").Should().BeTrue();
    }

    [Fact]
    public void JsonRoundTrip_PreservesToolAccessPolicy()
    {
        var server = new McpServerConfig
        {
            Name = "corporate-plm",
            Command = "plm-mcp",
            AllowedAgents = new List<string> { "Explore", "Edit" },
            AllowedTools = new List<string> { "get_*", "compile_check" },
            BlockedTools = new List<string> { "get_secret_*" },
            ToolAgentPolicies = new Dictionary<string, List<string>>
            {
                ["compile_check"] = new() { "Edit", "Build" },
            },
        };

        string json = McpConfigParser.SerializeToClaudeFormat(new List<McpServerConfig> { server });
        var parsed = McpConfigParser.Parse(json).Single();

        parsed.AllowedAgents.Should().BeEquivalentTo("Explore", "Edit");
        parsed.AllowedTools.Should().BeEquivalentTo("get_*", "compile_check");
        parsed.BlockedTools.Should().BeEquivalentTo("get_secret_*");
        parsed.ToolAgentPolicies.Should().ContainKey("compile_check");
        parsed.ToolAgentPolicies!["compile_check"].Should().BeEquivalentTo("Edit", "Build");
    }
}
