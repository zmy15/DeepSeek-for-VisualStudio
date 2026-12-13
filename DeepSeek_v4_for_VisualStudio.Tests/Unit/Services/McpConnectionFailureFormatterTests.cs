namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class McpConnectionFailureFormatterTests
{
    [Fact]
    public void CommandNotFound_ReturnsShortReasonWithCommand()
    {
        var exception = new McpException(
            "找不到命令 'uvx'。\n\n请确保已安装该工具并将其所在目录添加到系统 PATH 环境变量中。\n" +
            "Exception: DeepSeek_v4_for_VisualStudio.Services.McpException: long details");

        string reason = McpConnectionFailureFormatter.Format(exception, "uvx");

        reason.Should().Contain("uvx");
        reason.Should().NotContain("\n");
        reason.Should().NotContain("Exception:");
        reason.Length.Should().BeLessThan(160);
    }

    [Fact]
    public void Timeout_ReturnsLocalizedShortReason()
    {
        string reason = McpConnectionFailureFormatter.Format(
            new OperationCanceledException(),
            "uvx");

        reason.Should().NotBeNullOrWhiteSpace();
        reason.Should().NotContain("\n");
    }

    [Fact]
    public void GenericError_UsesOnlyFirstLineAndTruncatesLongDetails()
    {
        string longFirstLine = new string('x', 260);
        var exception = new InvalidOperationException(
            longFirstLine + "\nInternal stack-like details that must not be shown.");

        string reason = McpConnectionFailureFormatter.Format(exception, "server");

        reason.Should().NotContain("Internal stack-like details");
        reason.Should().NotContain("\n");
        reason.Should().EndWith("...");
        reason.Length.Should().BeLessThanOrEqualTo(200);
    }
}
