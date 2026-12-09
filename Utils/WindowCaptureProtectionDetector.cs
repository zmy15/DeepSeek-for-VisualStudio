using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DeepSeek_v4_for_VisualStudio.Utils
{
    /// <summary>
    /// Detects Windows display-affinity policies that block screen capture.
    /// <para>
    /// Some endpoint-protection products mark the Visual Studio window with
    /// <c>WDA_EXCLUDEFROMCAPTURE</c>. WebView2CompositionControl relies on a
    /// Windows Graphics Capture based composition path, so that policy can make
    /// the chat surface render as a black rectangle even though the page is alive.
    /// </para>
    /// </summary>
    internal static class WindowCaptureProtectionDetector
    {
        private const uint WdaMonitor = 0x00000001;
        private const uint WdaExcludeFromCapture = 0x00000011;
        private const int MaxWindowAncestors = 16;

        [DllImport("user32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

        [DllImport("user32.dll")]
        private static extern IntPtr GetParent(IntPtr hwnd);

        /// <summary>
        /// Returns true when the window or one of its ancestors is excluded from capture.
        /// Failures are treated as "not protected" so this diagnostic can never block startup.
        /// </summary>
        internal static bool IsCaptureProtected(Window? window)
        {
            if (window == null)
                return false;

            try
            {
                return IsCaptureProtected(new WindowInteropHelper(window).Handle);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Returns true when the HWND or one of its ancestors is excluded from capture.
        /// </summary>
        internal static bool IsCaptureProtected(IntPtr hwnd)
        {
            if (hwnd == IntPtr.Zero)
                return false;

            try
            {
                IntPtr current = hwnd;
                for (int depth = 0; depth < MaxWindowAncestors && current != IntPtr.Zero; depth++)
                {
                    if (GetWindowDisplayAffinity(current, out uint affinity)
                        && (affinity == WdaMonitor || affinity == WdaExcludeFromCapture))
                    {
                        return true;
                    }

                    current = GetParent(current);
                }
            }
            catch (DllNotFoundException)
            {
                // Older/minimal Windows environments do not support this API.
            }
            catch (EntryPointNotFoundException)
            {
                // Same as above: detection is best-effort.
            }
            catch
            {
                // A failed probe must never prevent the chat control from loading.
            }

            return false;
        }
    }
}
