using DeepSeek_v4_for_VisualStudio.Utils;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Utils;

/// <summary>
/// Capture-protection detection is a best-effort compatibility probe. It must
/// never throw or report protection for an absent window.
/// </summary>
public class WindowCaptureProtectionDetectorTests
{
    [Fact]
    public void IsCaptureProtected_ZeroHandle_ReturnsFalse()
    {
        WindowCaptureProtectionDetector.IsCaptureProtected(IntPtr.Zero)
            .Should().BeFalse();
    }

    [Fact]
    public void IsCaptureProtected_NullWindow_ReturnsFalse()
    {
        WindowCaptureProtectionDetector.IsCaptureProtected((System.Windows.Window?)null)
            .Should().BeFalse();
    }
}
