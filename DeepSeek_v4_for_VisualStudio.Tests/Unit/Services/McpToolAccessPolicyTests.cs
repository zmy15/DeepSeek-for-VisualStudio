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

        config.AllowAskAgent.Should().BeFalse();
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
    public void AgentCheckboxes_DefaultToAllAndCanRestrictSelection()
    {
        var config = new McpServerConfig();

        config.AllowAskAgent.Should().BeTrue();
        config.AllowPlanAgent.Should().BeTrue();
        config.AllowExploreAgent.Should().BeTrue();
        config.AllowEditAgent.Should().BeTrue();
        config.AllowBuildAgent.Should().BeTrue();

        config.AllowPlanAgent = false;
        config.AllowBuildAgent = false;

        config.AllowPlanAgent.Should().BeFalse();
        config.AllowedAgents.Should().BeEquivalentTo("Ask", "Explore", "Edit");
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
        };

        string json = McpConfigParser.SerializeToClaudeFormat(new List<McpServerConfig> { server });
        var parsed = McpConfigParser.Parse(json).Single();

        parsed.AllowedAgents.Should().BeEquivalentTo("Explore", "Edit");
        parsed.AllowedTools.Should().BeEquivalentTo("get_*", "compile_check");
        parsed.BlockedTools.Should().BeEquivalentTo("get_secret_*");
    }
}
