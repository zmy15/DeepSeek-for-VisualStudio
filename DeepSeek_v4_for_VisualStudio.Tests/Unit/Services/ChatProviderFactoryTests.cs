using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Providers;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

/// <summary>
/// Provider 工厂测试：确认协议分支返回正确类型，且 OpenAI Chat 路径保持既有实现。
/// </summary>
public class ChatProviderFactoryTests
{
    [Fact]
    public void OpenAiChat_OfficialEndpoint_ReturnsDeepSeekProvider()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "deepseek-v4-pro", null, IsCustom: false);

        using var provider = ChatProviderFactory.Create(config, 60);

        provider.Should().BeOfType<DeepSeekProvider>();
        provider.ProviderId.Should().Be("DeepSeek");
        provider.Protocol.Should().Be(ApiProtocol.OpenAiChat);
    }

    [Fact]
    public void OpenAiChat_CustomEndpoint_StillReturnsDeepSeekProvider()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "relay-model", "https://relay.example.com/v1", IsCustom: true);

        using var provider = ChatProviderFactory.Create(config, 60);

        // 与协议维度引入前的行为完全一致
        provider.Should().BeOfType<DeepSeekProvider>();
        provider.Protocol.Should().Be(ApiProtocol.OpenAiChat);
    }

    [Fact]
    public void AnthropicMessages_ReturnsAnthropicProvider()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "claude-test", "https://api.anthropic.com/v1", IsCustom: true,
            Protocol: ApiProtocol.AnthropicMessages);

        using var provider = ChatProviderFactory.Create(config, 60);

        provider.Should().BeOfType<AnthropicProvider>();
        provider.ProviderId.Should().Be("Anthropic");
        provider.Protocol.Should().Be(ApiProtocol.AnthropicMessages);
    }

    [Fact]
    public void OpenAiResponses_ReturnsResponsesProvider()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "gpt-test", "https://api.openai.com/v1", IsCustom: true,
            Protocol: ApiProtocol.OpenAiResponses);

        using var provider = ChatProviderFactory.Create(config, 60);

        provider.Should().BeOfType<ResponsesProvider>();
        provider.ProviderId.Should().Be("OpenAI-Responses");
        provider.Protocol.Should().Be(ApiProtocol.OpenAiResponses);
    }

    [Fact]
    public void CreateDeepSeek_AlwaysReturnsDeepSeekProvider()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "model", "https://relay.example.com/v1", IsCustom: true,
            Protocol: ApiProtocol.AnthropicMessages);

        using var provider = ChatProviderFactory.CreateDeepSeek(config, 60);

        provider.Should().BeOfType<DeepSeekProvider>();
    }

    [Fact]
    public void UnknownProtocol_Throws()
    {
        var config = new DeepSeekEndpointConfig(
            "test-key", "model", "https://example.com/v1", IsCustom: true,
            Protocol: (ApiProtocol)99);

        var act = () => ChatProviderFactory.Create(config, 60);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
