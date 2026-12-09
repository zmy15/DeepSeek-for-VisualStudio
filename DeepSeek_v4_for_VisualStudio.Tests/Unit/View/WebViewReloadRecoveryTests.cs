using System.Reflection;
using System.Threading;
using System.Windows.Input;
using DeepSeek_v4_for_VisualStudio.View;
using Microsoft.Web.WebView2.Wpf;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.View;

/// <summary>
/// 回归测试：修复「调试后聊天窗口变空白」。
/// <para>
/// 缺陷背景：VS 在启动/结束调试时会翻转工具窗口的可见性。实测日志证实该场景下
/// <c>unloaded</c> 从不发生——控件与页面 DOM 都还在（<c>_pageReady</c> 仍为 true），
/// 但 <c>WebView2CompositionControl</c> 的 D3D 合成链路（<c>GraphicsItemD3DImage</c>
/// 内部的帧池与捕获会话）会静默停摆，画面表现为整块纯背景色空白。
/// </para>
/// <para>
/// 本测试直接调用控件的生命周期处理器，验证各标志位的复位契约：
/// <c>Unloaded</c> 作废渲染状态并置位恢复标记，<c>Loaded</c> 消费该标记，
/// 可见性变化时正确维护停摆计数。
/// </para>
/// <para>
/// <see cref="DeepSeekChatControl"/> 派生自 WPF <c>UserControl</c>，构造需要 STA 线程；
/// 测试统一在专用 STA 线程上构造并释放控件（释放是必需的，见 RunOnStaThread 注释）。
/// </para>
/// </summary>
public class WebViewReloadRecoveryTests
{
    [Fact]
    public void Constructor_DoesNotRegisterHostPasteCommand()
    {
        RunOnStaThread(control =>
        {
            control.CommandBindings
                .OfType<CommandBinding>()
                .Should().NotContain(
                    binding => binding.Command == ApplicationCommands.Paste,
                    "宿主级 Paste 命令会把 WebView2 textarea 的原生文本粘贴吞掉");
        });
    }

    [Fact]
    public void ChatWebView_ShouldUseCommonInterfaceForRendererFallback()
    {
        var field = typeof(DeepSeekChatControl).GetField(
            "ChatWebView",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        field.Should().NotBeNull();
        field!.FieldType.Should().Be(
            typeof(IWebView2),
            "辅助功能禁截屏环境需要同时承载 Composition 与窗口式 WebView2");
    }

    /// <summary>
    /// 在专用 STA 线程上构造控件、执行测试体，然后必定释放控件。
    /// <para>
    /// 释放这一步是必需的，不是可选的清理：控件构造时会向全局单例
    /// LocalizationService.LanguageChanged 订阅一个同步回调（内部执行 Dispatcher.Invoke）。
    /// 本线程从不运行消息循环，若控件在此线程上构造却不退订，后续任何调用 SetLanguage 的测试
    /// （如 LocalizedAttributesTests）都会在 LanguageChanged?.Invoke 上永久阻塞——
    /// 表现为整个测试运行挂起、且失败数为 0。
    /// </para>
    /// </summary>
    private static void RunOnStaThread(Action<DeepSeekChatControl> testBody)
    {
        Exception? captured = null;

        var thread = new Thread(() =>
        {
            DeepSeekChatControl? control = null;
            try
            {
                control = new DeepSeekChatControl();
                testBody(control);
            }
            catch (Exception ex)
            {
                captured = ex;
            }
            finally
            {
                // 必须解绑全局单例上的订阅，否则会毒化后续测试（见方法注释）
                try { control?.Dispose(); }
                catch { /* 释放异常不影响测试结论 */ }
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        // 控件构造与标志位操作为纯内存行为；30 秒足以完成，
        // 超时说明发生死锁，直接失败而非让整个测试运行永久挂起。
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("STA 测试线程应在超时前完成");

        if (captured != null)
            throw new InvalidOperationException("STA 线程内断言失败", captured);
    }

    /// <summary>读取控件实例上的私有实例字段。</summary>
    private static T GetField<T>(DeepSeekChatControl control, string name)
    {
        var field = typeof(DeepSeekChatControl).GetField(
            name, BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"字段 {name} 应存在于 DeepSeekChatControl");
        return (T)field!.GetValue(control)!;
    }

    /// <summary>写入控件实例上的私有实例字段。</summary>
    private static void SetField(DeepSeekChatControl control, string name, object? value)
    {
        var field = typeof(DeepSeekChatControl).GetField(
            name, BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"字段 {name} 应存在于 DeepSeekChatControl");
        field!.SetValue(control, value);
    }

    /// <summary>调用控件的私有生命周期处理器（RoutedEventArgs 版本）。</summary>
    private static void InvokeHandler(DeepSeekChatControl control, string methodName)
    {
        var method = typeof(DeepSeekChatControl).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"方法 {methodName} 应存在于 DeepSeekChatControl");
        method!.Invoke(control, new object?[] { control, new System.Windows.RoutedEventArgs() });
    }

    private static T? FindVisualChild<T>(System.Windows.DependencyObject parent)
        where T : System.Windows.DependencyObject
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                return match;

            var nested = FindVisualChild<T>(child);
            if (nested != null)
                return nested;
        }

        return null;
    }

    /// <summary>调用控件的私有可见性处理器（DependencyPropertyChangedEventArgs 版本）。</summary>
    private static void InvokeVisibilityHandler(
        DeepSeekChatControl control, string methodName, bool newValue)
    {
        var method = typeof(DeepSeekChatControl).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"方法 {methodName} 应存在于 DeepSeekChatControl");

        var args = new System.Windows.DependencyPropertyChangedEventArgs(
            System.Windows.UIElement.VisibilityProperty, !newValue, newValue);

        method!.Invoke(control, new object?[] { control, args });
    }

    // ── 失效实例识别（本次修复的核心）────────────────────────────────
    // 一次 Unloaded 不能直接判定实例永久失效：VS 停靠 / 自动隐藏会短暂
    // 移出并重新挂载同一 WebView2。恢复时必须先尝试现有实例，只有探测失败
    // 或 CoreWebView2 访问异常时才设置 stale 并进入完整重建。

    /// <summary>调用 TryGetLiveCoreWebView 并返回其结果。</summary>
    private static bool InvokeTryGetLiveCoreWebView(DeepSeekChatControl control)
    {
        var method = typeof(DeepSeekChatControl).GetMethod(
            "TryGetLiveCoreWebView", BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull("TryGetLiveCoreWebView 应存在于 DeepSeekChatControl");

        object?[] args = { null };
        return (bool)method!.Invoke(control, args)!;
    }

    [Fact]
    public void Unloaded_ShouldNotImmediatelyMarkInstanceStale()
    {
        RunOnStaThread(control =>
        {
            GetField<bool>(control, "_webViewInstanceStale").Should().BeFalse(
                "新建控件不应处于失效状态");

            InvokeHandler(control, "ChatWebView_Unloaded");

            GetField<bool>(control, "_webViewInstanceStale").Should().BeFalse(
                "短暂停靠或布局切换触发的 Unloaded 不能直接判死");
            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeTrue(
                "仍应标记为待恢复，等到 Loaded 后探测现有实例");
        });
    }

    [Fact]
    public void TryGetLiveCoreWebView_ShouldRejectStaleInstance()
    {
        RunOnStaThread(control =>
        {
            // 标记为失效后，存活探测必须拒绝该实例——
            // 即使 CoreWebView2 属性仍可访问（这正是实测中误导我们的地方）。
            SetField(control, "_webViewInstanceStale", true);

            InvokeTryGetLiveCoreWebView(control).Should().BeFalse(
                "经历过卸载的控件实例必须被判为不可用，交由重建路径处理");
        });
    }

    [Fact]
    public void RebuildAttemptLimit_ShouldBeBounded()
    {
        // 重建风暴防护：连续重建次数必须有上限，否则会无限循环耗尽 UI 线程
        var field = typeof(DeepSeekChatControl).GetField(
            "MaxRebuildAttempts",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("MaxRebuildAttempts 常量应存在");

        int max = (int)field!.GetRawConstantValue()!;
        max.Should().BeGreaterThan(0);
        max.Should().BeLessThanOrEqualTo(10, "重试上限过大等于没有防护");
    }

    [Fact]
    public void NavigateToStringLimit_ShouldMatchWebView2Contract()
    {
        var field = typeof(DeepSeekChatControl).GetField(
            "WebViewNavigateToStringMaxBytes",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("WebViewNavigateToStringMaxBytes 常量应存在");

        int maxBytes = (int)field!.GetRawConstantValue()!;
        maxBytes.Should().Be(2 * 1024 * 1024,
            "CoreWebView2.NavigateToString 的官方上限是 2 MB");
    }

    [Fact]
    public void BuildNavigableInitialPageHtml_DefersMessagesWhenContentStillExceedsLimit()
    {
        RunOnStaThread(control =>
        {
            var messages = GetField<List<ChatMessage>>(control, "_messages");
            messages.Clear();
            for (int i = 0; i < 2; i++)
            {
                messages.Add(new ChatMessage
                {
                    Role = "user",
                    Content = $"MESSAGE_{i}_" + new string('x', 1_100_000),
                });
            }

            string emptyPage = ChatHtmlService.BuildInitialPageFromMessagesHtml(string.Empty);
            int maxBytes = DeepSeekChatControl.GetNavigateToStringPayloadBytes(emptyPage) + 120_000;

            string html = control.BuildNavigableInitialPageHtml(maxBytes);

            DeepSeekChatControl.GetNavigateToStringPayloadBytes(html).Should().BeLessOrEqualTo(maxBytes);
            html.Should().NotContain("MESSAGE_1_", "超限消息不能在 NavigateToString 中整段发送");
            GetField<string?>(control, "_pendingInitialHtml").Should().Contain(
                "MESSAGE_1_", "页面就绪后必须补发最新消息，不能让历史变空白");
            GetField<int>(control, "_lastRenderedMessagesLength").Should().Be(
                0, "分块注入完成前不能把消息误标为已渲染");
        });
    }

    [Fact]
    public void BuildInitialHtmlChunkMessages_ShouldPreserveHtmlAndStayBelowNavigationLimit()
    {
        string id = Guid.NewGuid().ToString("N");
        string html = "<div>前缀</div>" + new string('x', 80_000) + "😀<div>后缀</div>";

        var chunks = ChatHtmlService.BuildInitialHtmlChunkMessages(id, html, 16 * 1024).ToList();

        chunks.Should().HaveCountGreaterThan(1);
        chunks.Should().OnlyContain(json =>
            DeepSeekChatControl.GetNavigateToStringPayloadBytes(json)
            < DeepSeekChatControl.WebViewNavigateToStringMaxBytes,
            "每个 PostWebMessageAsString 分块都必须远低于单次导航上限");

        var parsed = chunks.Select(json =>
            System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json)).ToList();
        parsed[0].GetProperty("reset").GetBoolean().Should().BeTrue();
        parsed[parsed.Count - 1].GetProperty("final").GetBoolean().Should().BeTrue();
        parsed.Should().OnlyContain(e => e.GetProperty("id").GetString() == id);

        string reconstructed = string.Concat(parsed.Select(
            e => e.GetProperty("html").GetString() ?? string.Empty));
        reconstructed.Should().Be(html, "代理对不能被分块切开");
    }

    [Fact]
    public void GetNavigateToStringPayloadBytes_ShouldUseConservativeUtf16SizeForAscii()
    {
        string ascii = new('x', 600_000);

        DeepSeekChatControl.GetNavigateToStringPayloadBytes(ascii)
            .Should().BeGreaterOrEqualTo(ascii.Length * 2,
                "LPCWSTR 路径按 UTF-16 计长时，纯 ASCII 也不能只按 UTF-8 估算");
    }

    [Fact]
    public void DescribeNavigateToStringPayload_ShouldReportSizesAndInvalidCharactersWithoutLeakingContent()
    {
        string html = "SECRET<\0\uD800A\uDC00B\uFFFD中文>";

        string diagnostics = DeepSeekChatControl.DescribeNavigateToStringPayload(html);

        diagnostics.Should().Contain("chars=");
        diagnostics.Should().Contain("utf8=");
        diagnostics.Should().Contain("utf16=");
        diagnostics.Should().Contain("nul=1");
        diagnostics.Should().Contain("unpairedSurrogate=2");
        diagnostics.Should().Contain("replacement=1");
        diagnostics.Should().Contain("nonAscii=");
        diagnostics.Should().NotContain("SECRET", "诊断日志不能泄露聊天正文");
    }

    [Fact]
    public void BuildNavigableInitialPageHtml_ShouldFallbackForSingleOversizedMessage()
    {
        RunOnStaThread(control =>
        {
            var messages = GetField<List<ChatMessage>>(control, "_messages");
            messages.Clear();
            messages.Add(new ChatMessage
            {
                Role = "assistant",
                Content = new string('x', 3 * 1024 * 1024),
            });

            string html = control.BuildNavigableInitialPageHtml();

            DeepSeekChatControl.GetNavigateToStringPayloadBytes(html).Should().BeLessOrEqualTo(
                DeepSeekChatControl.WebViewNavigateToStringMaxBytes);
            GetField<string?>(control, "_pendingInitialHtml").Should().NotBeNullOrEmpty(
                "单条超大消息必须转入页面就绪后的分块注入路径");
        });
    }

    /// <summary>调用控件上的私有异步方法并同步等待其结果。</summary>
    private static T InvokeAsyncPrivate<T>(DeepSeekChatControl control, string methodName)
    {
        var method = typeof(DeepSeekChatControl).GetMethod(
            methodName, BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"方法 {methodName} 应存在于 DeepSeekChatControl");

        var task = (System.Threading.Tasks.Task<T>)method!.Invoke(control, Array.Empty<object?>())!;
        return task.GetAwaiter().GetResult();
    }

    // ── 卸载/重载路径的渲染状态复位契约 ──────────────────────────────

    [Fact]
    public void Unloaded_ShouldPreserveRenderingStateAndArmRestore()
    {
        RunOnStaThread(control =>
        {
            // 模拟「一切就绪」的调试前状态
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_pageReady", true);
            SetField(control, "_browserInitialized", true);
            SetField(control, "_webViewReloadNeedsRestore", false);

            InvokeHandler(control, "ChatWebView_Unloaded");

            // 暂时卸载不代表 DOM 已消失。保留状态，Loaded 后先探测现有实例；
            // 只有探测失败才由恢复路径复位这些标志并重建。
            GetField<bool>(control, "_webViewInitialized").Should().BeTrue();
            GetField<bool>(control, "_pageReady").Should().BeTrue();
            GetField<bool>(control, "_browserInitialized").Should().BeTrue();

            // 置位恢复标记，供 Loaded 判断这是一次真实的重载往返
            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeTrue();
        });
    }

    [Fact]
    public void IntentionalReattach_ShouldNotArmRestoreOrInvalidateState()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_pageReady", true);
            SetField(control, "_browserInitialized", true);
            SetField(control, "_isIntentionalWebViewReattach", true);

            InvokeHandler(control, "ChatWebView_Unloaded");

            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeFalse(
                "代码主动重挂只用于修复 D3D 合成链，不应升级为窗口恢复");
            GetField<bool>(control, "_webViewInstanceStale").Should().BeFalse();
            GetField<bool>(control, "_webViewInitialized").Should().BeTrue();
            GetField<bool>(control, "_pageReady").Should().BeTrue();
            GetField<bool>(control, "_browserInitialized").Should().BeTrue();
        });
    }

    [Fact]
    public void UpdateBrowser_WhenDetachedAfterInitialization_ShouldDeferWithoutRebuild()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_webViewRenderDirtyWhileDetached", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "UpdateBrowser", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull("UpdateBrowser 应存在");

            method!.Invoke(control, null);

            GetField<bool>(control, "_webViewRenderDirtyWhileDetached").Should().BeTrue(
                "暂时脱离视觉树期间应只记录待渲染状态");
            GetField<Task<bool>?>(control, "_webViewRebuildTask").Should().BeNull(
                "未挂载不能仅因 Parent/IsLoaded 为空就启动完整重建");
        });
    }

    [Fact]
    public void UpdateBrowser_WhenAlreadyRunning_ShouldCoalescePendingRequest()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_webViewInitialized", false);
            SetField(control, "_browserUpdateRunning", true);
            SetField(control, "_browserUpdatePending", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "UpdateBrowser", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);

            GetField<bool>(control, "_browserUpdatePending").Should().BeTrue(
                "并发渲染请求应合并为一次 pending，而不是同时执行 NavigateToString");
        });
    }

    [Fact]
    public void RenderedSampleMaxEdge_ShouldBeBounded()
    {
        var field = typeof(DeepSeekChatControl).GetField(
            "RenderedSampleMaxEdge",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull();

        int maxEdge = (int)field!.GetRawConstantValue()!;
        maxEdge.Should().BeGreaterThan(0);
        maxEdge.Should().BeLessThanOrEqualTo(512, "健康检查不能重新引入全尺寸位图分配");
    }

    [Fact]
    public void CanPostStreamingUpdateNow_WhenPageIsNotReady_ShouldBeFalse()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_pageReady", false);
            SetField(control, "_webViewInitialized", true);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "CanPostStreamingUpdateNow",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            bool canPost = (bool)method!.Invoke(control, null)!;
            canPost.Should().BeFalse("页面未就绪时流式更新必须继续积压");
        });
    }

    [Fact]
    public void ScheduleCompositionHealthCheck_ShouldCollapseDuplicateQueuedRequests()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_compositionHealthCheckQueued", false);
            SetField(control, "_compositionHealthCheckRunning", false);
            SetField(control, "_compositionHealthCheckRequested", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "ScheduleCompositionHealthCheck",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);
            method.Invoke(control, null);

            GetField<bool>(control, "_compositionHealthCheckQueued").Should().BeTrue();
            GetField<bool>(control, "_compositionHealthCheckRequested").Should().BeFalse(
                "尚在队列中的重复请求不需要再安排第二轮");
        });
    }

    [Fact]
    public void ScheduleCompositionHealthCheck_WhenRunning_ShouldRequestOneRerun()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_compositionHealthCheckQueued", false);
            SetField(control, "_compositionHealthCheckRunning", true);
            SetField(control, "_compositionHealthCheckRequested", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "ScheduleCompositionHealthCheck",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);

            GetField<bool>(control, "_compositionHealthCheckRequested").Should().BeTrue(
                "执行期间的新可见性变化只应合并成一次重跑");
        });
    }

    [Fact]
    public void ScheduleWebViewRestore_ShouldCollapseQueuedAndRunningRequests()
    {
        RunOnStaThread(control =>
        {
            var method = typeof(DeepSeekChatControl).GetMethod(
                "ScheduleWebViewRestoreAfterReload",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            SetField(control, "_webViewRestoreQueued", false);
            SetField(control, "_webViewRestoreRunning", false);
            SetField(control, "_webViewRestoreRequested", false);
            method!.Invoke(control, null);
            method.Invoke(control, null);
            GetField<bool>(control, "_webViewRestoreQueued").Should().BeTrue();
            GetField<bool>(control, "_webViewRestoreRequested").Should().BeFalse();

            SetField(control, "_webViewRestoreQueued", false);
            SetField(control, "_webViewRestoreRunning", true);
            method.Invoke(control, null);
            method.Invoke(control, null);
            GetField<bool>(control, "_webViewRestoreRequested").Should().BeTrue(
                "恢复执行期间的重复 Loaded/可见性事件只保留一次后续恢复");
        });
    }

    [Fact]
    public void BatchStreamingUpdate_WhenPageNotReady_ShouldPreservePendingDeltas()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_pageReady", false);
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_webViewRenderDirtyWhileDetached", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "BatchStreamingUpdate",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, new object?[]
            {
                0,
                null,
                null,
                false,
                "reasoning-delta",
                "content-delta",
                // 反射 Invoke 不会应用可选参数默认值，必须与 BatchStreamingUpdate 的形参个数严格一致
                "final-content",
            });

            var states = (System.Collections.IDictionary)GetField<object>(
                control, "_streamBatchStates");
            states.Count.Should().Be(1, "不可推送时不能丢弃流式批处理状态");
            GetField<bool>(control, "_webViewRenderDirtyWhileDetached").Should().BeTrue();
        });
    }

    [Fact]
    public void BatchStreamingUpdate_KeepsTimelineAndFinalAnswerInSeparateBuffers()
    {
        // 双通道契约：c 只装过程时间线（渲染在折叠块内），fc 只装最终答复（渲染在折叠块外）。
        // 二者一旦混在一个缓冲里，工具调用行会漏进答复区、答复文本也会留在折叠块内。
        RunOnStaThread(control =>
        {
            SetField(control, "_pageReady", false);
            SetField(control, "_webViewInitialized", true);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "BatchStreamingUpdate",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            // 第 1 帧：过程时间线快照 + 最终答复全文（收尾 / 工具边界的调用形态）
            method!.Invoke(control, new object?[]
            {
                0, "· 读取文件 A\n⟦think⟧思考⟦/think⟧", null, false, null, null, "结论文字",
            });
            // 第 2 帧：最终答复增量
            method.Invoke(control, new object?[]
            {
                0, null, null, false, null, "，继续", null,
            });

            var states = (System.Collections.IDictionary)GetField<object>(control, "_streamBatchStates");
            states.Count.Should().Be(1);
            var state = states[0]!;

            ReadStreamBuffer(state, "Content").Should().Be(
                "· 读取文件 A\n⟦think⟧思考⟦/think⟧",
                "c 通道只装过程时间线，最终答复不得混入折叠块");
            ReadStreamBuffer(state, "FinalContent").Should().Be(
                "结论文字，继续",
                "答复全文与答复增量都累积到 fc 通道，渲染在折叠块之外");
        });
    }

    private static string ReadStreamBuffer(object state, string field)
    {
        var info = state.GetType().GetField(field, BindingFlags.Public | BindingFlags.Instance);
        info.Should().NotBeNull($"StreamBatchState 应包含字段 {field}");
        return info!.GetValue(state)?.ToString() ?? string.Empty;
    }

    [Fact]
    public void FlushDeferredWebViewRendering_WhenStillHidden_ShouldKeepDirtyState()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_pageReady", false);
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_webViewRenderDirtyWhileDetached", true);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "FlushDeferredWebViewRendering",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);

            GetField<bool>(control, "_webViewRenderDirtyWhileDetached").Should().BeTrue(
                "页面仍不可见/未就绪时不能提前清除待渲染状态");
        });
    }

    [Fact]
    public void FlushDeferredWebViewRendering_WhenNothingIsDirty_ShouldNotScheduleBrowserUpdate()
    {
        RunOnStaThread(control =>
        {
            SetField(control, "_pageReady", true);
            SetField(control, "_webViewInitialized", true);
            SetField(control, "_webViewRenderDirtyWhileDetached", false);
            SetField(control, "_browserUpdateRunning", true);
            SetField(control, "_browserUpdatePending", false);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "FlushDeferredWebViewRendering",
                BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);

            GetField<bool>(control, "_browserUpdatePending").Should().BeFalse(
                "没有待渲染内容时不得启动新的浏览器更新");
        });
    }

    [Fact]
    public void UpdateBrowser_WhenContentUnchanged_ShouldSkipBeforeWebViewRecovery()
    {
        RunOnStaThread(control =>
        {
            var html = GetField<System.Text.StringBuilder>(control, "_messagesHtml");
            html.Clear();
            html.Append("<div>already-rendered</div>");

            SetField(control, "_browserInitialized", true);
            SetField(control, "_pendingInitialHtml", null);
            SetField(control, "_lastRenderedMessagesLength", html.Length);
            SetField(control, "_browserUpdateRunning", false);
            SetField(control, "_browserUpdatePending", false);
            SetField(control, "_rebuildAttemptCount", 0);

            var method = typeof(DeepSeekChatControl).GetMethod(
                "UpdateBrowser", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull();

            method!.Invoke(control, null);

            GetField<int>(control, "_rebuildAttemptCount").Should().Be(0,
                "内容未变化时不得探测/重建 WebView 或再次全量导航");
            GetField<bool>(control, "_browserUpdatePending").Should().BeFalse();
        });
    }

    [Fact]
    public void Dispose_ShouldStopAndReleaseFlushIdleTimer()
    {
        RunOnStaThread(control =>
        {
            var ensure = typeof(DeepSeekChatControl).GetMethod(
                "EnsureFlushIdleTimer",
                BindingFlags.Instance | BindingFlags.NonPublic);
            ensure.Should().NotBeNull();

            ensure!.Invoke(control, null);
            GetField<object>(control, "_flushIdleTimer").Should().NotBeNull();

            control.Dispose();

            GetField<object?>(control, "_flushIdleTimer").Should().BeNull();
            GetField<bool>(control, "_flushIdleTimerCreated").Should().BeFalse();
        });
    }

    [Fact]
    public void HistoryTheme_WhenLight_ShouldUseDarkTextAndLightScrollBars()
    {
        RunOnStaThread(control =>
        {
            var applyLight = typeof(DeepSeekChatControl).GetMethod(
                "ApplyWpfLightTheme",
                BindingFlags.Instance | BindingFlags.NonPublic);
            applyLight.Should().NotBeNull();

            applyLight!.Invoke(control, null);

            var historyList = GetField<System.Windows.Controls.ListBox>(
                control, "HistoryListBox");
            historyList.Style.Should().BeSameAs(
                control.Resources["HistoryListBoxStyle"],
                "历史列表必须显式使用专用模板，不能回退到 VS 深色 ScrollBar");
            control.Resources["HistoryScrollViewerStyle"]
                .Should().BeOfType<System.Windows.Style>();
            control.Resources["HistoryScrollBarStyle"]
                .Should().BeOfType<System.Windows.Style>();
            var textBrush = (System.Windows.Media.SolidColorBrush)historyList.Foreground;
            textBrush.Color.R.Should().BeLessThan(0x80,
                "浅色历史浮层必须使用深色标题，不能继承深色主题的浅灰文字");

            var track = (System.Windows.Media.SolidColorBrush)
                control.Resources["HistoryScrollTrackBrush"];
            var thumb = (System.Windows.Media.SolidColorBrush)
                control.Resources["HistoryScrollThumbBrush"];
            var hover = (System.Windows.Media.SolidColorBrush)
                control.Resources["TransparentButtonHoverBrush"];
            var tooltipBackground = (System.Windows.Media.SolidColorBrush)
                control.Resources["ToolTipBackgroundBrush"];
            var tooltipForeground = (System.Windows.Media.SolidColorBrush)
                control.Resources["ToolTipForegroundBrush"];
            var quickSettings = GetField<System.Windows.Controls.Button>(
                control, "QuickSettingsButton");
            track.Color.R.Should().BeGreaterThan(0xD0,
                "浅色主题滚动条轨道应为浅色");
            thumb.Color.R.Should().BeGreaterThan(0xA0,
                "浅色主题滚动条滑块应为中浅灰");
            hover.Color.R.Should().BeGreaterThan(0xD0,
                "浅色主题按钮悬停遮罩不能继续使用深色");
            tooltipBackground.Color.R.Should().BeGreaterThan(0xE0,
                "浅色主题 ToolTip 背景应为浅色");
            tooltipForeground.Color.R.Should().BeLessThan(0x80,
                "浅色主题 ToolTip 文字应为深色");
            ((System.Windows.Media.SolidColorBrush)quickSettings.Foreground)
                .Color.R.Should().BeLessThan(0x80,
                    "浅色主题快速设置图标必须使用高对比的前景色");
        });
    }

    [Fact]
    public void HistoryTheme_WhenDark_ShouldRestoreDarkScrollBarsAndHoverState()
    {
        RunOnStaThread(control =>
        {
            var applyDark = typeof(DeepSeekChatControl).GetMethod(
                "ApplyWpfDarkTheme",
                BindingFlags.Instance | BindingFlags.NonPublic);
            applyDark.Should().NotBeNull();

            applyDark!.Invoke(control, null);

            var track = (System.Windows.Media.SolidColorBrush)
                control.Resources["HistoryScrollTrackBrush"];
            var hover = (System.Windows.Media.SolidColorBrush)
                control.Resources["HistoryItemHoverBrush"];
            var tooltipBackground = (System.Windows.Media.SolidColorBrush)
                control.Resources["ToolTipBackgroundBrush"];
            var tooltipForeground = (System.Windows.Media.SolidColorBrush)
                control.Resources["ToolTipForegroundBrush"];
            track.Color.R.Should().BeLessThan(0x40,
                "深色主题滚动条轨道应保持深色");
            hover.Color.R.Should().BeLessThan(0x60,
                "深色主题条目悬停底色应保持深色");
            tooltipBackground.Color.R.Should().BeLessThan(0x60,
                "深色主题 ToolTip 背景应保持深色");
            tooltipForeground.Color.R.Should().BeGreaterThan(0xD0,
                "深色主题 ToolTip 文字应为浅色");
        });
    }

    [Fact]
    public void HistoryListBoxTemplate_ShouldUseThemedScrollViewerAndScrollBar()
    {
        RunOnStaThread(control =>
        {
            var historyList = GetField<System.Windows.Controls.ListBox>(
                control, "HistoryListBox");
            historyList.ApplyTemplate();
            historyList.Measure(new System.Windows.Size(320, 400));
            historyList.Arrange(new System.Windows.Rect(0, 0, 320, 400));
            historyList.UpdateLayout();

            var scrollViewer = FindVisualChild<System.Windows.Controls.ScrollViewer>(historyList);
            scrollViewer.Should().NotBeNull("HistoryListBox 模板必须包含显式 ScrollViewer");
            scrollViewer!.Style.Should().BeSameAs(control.Resources["HistoryScrollViewerStyle"]);

            var scrollBar = FindVisualChild<System.Windows.Controls.Primitives.ScrollBar>(
                scrollViewer);
            scrollBar.Should().NotBeNull("滚动区域必须使用主题化 ScrollBar");
            scrollBar!.Style.Should().BeSameAs(control.Resources["HistoryScrollBarStyle"]);
        });
    }

    [Fact]
    public void QuickSettingsLightPalette_ShouldUseDarkComboTextOnLightPopup()
    {
        RunOnStaThread(_ =>
        {
            var resources = new System.Windows.ResourceDictionary();
            QuickSettingsDialog.ApplyLightPaletteResources(resources);

            var foreground = (System.Windows.Media.SolidColorBrush)
                resources["QuickComboForeground"];
            var popup = (System.Windows.Media.SolidColorBrush)
                resources["QuickComboPopup"];
            var selection = (System.Windows.Media.SolidColorBrush)
                resources["QuickComboSelection"];

            foreground.Color.R.Should().BeLessThan(0x80,
                "浅色下拉项必须使用深色文字，包括稍后生成的 Popup 内容");
            popup.Color.R.Should().BeGreaterThan(0xE0,
                "浅色下拉菜单背景必须为浅色");
            selection.Color.R.Should().BeGreaterThan(0xB0,
                "选中项背景必须是浅蓝，不能继续使用深色主题色");
        });
    }

    [Fact]
    public void Loaded_WhenNeverUnloaded_ShouldNotArmRestore()
    {
        RunOnStaThread(control =>
        {
            // 首次挂载（启动路径）：恢复逻辑绝不能介入，
            // 否则会与 LoadAndShowAsync 的首次初始化竞争，创建出重复控件
            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeFalse();

            InvokeHandler(control, "ChatWebView_Loaded");

            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeFalse(
                "首次挂载不满足重载条件，不应排入恢复任务");
        });
    }

    [Fact]
    public void Loaded_AfterUnloaded_ShouldConsumeRestoreFlag()
    {
        RunOnStaThread(control =>
        {
            InvokeHandler(control, "ChatWebView_Unloaded");
            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeTrue();

            InvokeHandler(control, "ChatWebView_Loaded");

            // 标记被消费：同一次卸载-加载往返只触发一次恢复，
            // 避免 VS 布局抖动时反复重建控件
            GetField<bool>(control, "_webViewReloadNeedsRestore").Should().BeFalse();
        });
    }

    [Fact]
    public void PendingQuestion_ShouldSurviveForPageReadyReplayUntilAnswered()
    {
        RunOnStaThread(control =>
        {
            var request = new AgentQuestionRequest
            {
                Questions = new List<AgentQuestion>
                {
                    new()
                    {
                        Header = "确认",
                        Question = "继续吗？",
                        Options = new List<QuestionOption>
                        {
                            new() { Label = "是" },
                            new() { Label = "否" },
                        },
                    },
                },
                ResponseTcs = new TaskCompletionSource<string>(),
            };

            control.TrackPendingQuestionForPresentation(request).Should().BeTrue();
            control.TrackPendingQuestionForPresentation(request).Should().BeFalse(
                "重复事件不得重绘卡片并覆盖用户已选择的答案");

            control.GetLatestPendingQuestionForReplay().Should().BeSameAs(request,
                "WebView 重建后仍应能找到待回答的提问并重放卡片");

            control.CompletePendingQuestionForPresentation(request.RequestId);

            control.GetLatestPendingQuestionForReplay().Should().BeNull(
                "用户提交、关闭或取消后不得再次重放卡片");
        });
    }

    [Fact]
    public void RebuildSnapshot_ShouldCopyLiveStreamingReasoningAndContent()
    {
        RunOnStaThread(control =>
        {
            var message = new ChatMessage
            {
                Role = "assistant",
                Content = string.Empty,
                ReasoningContent = string.Empty,
                TimelineContent = string.Empty,
                IsStreaming = true,
            };

            GetField<List<ChatMessage>>(control, "_messages").Add(message);
            SetField(control, "_agentStreamingMessage", message);
            SetField(control, "_agentStreamingMsgIndex", 0);
            GetField<System.Text.StringBuilder>(control, "_streamingContent").Append("当前正文");
            GetField<System.Text.StringBuilder>(control, "_streamingReasoning").Append("当前思考过程");
            GetField<System.Text.StringBuilder>(control, "_agentTimelineContent").Append("工具时间线");

            control.SyncStreamingSnapshotToMessageForRebuild();

            message.Content.Should().Be("当前正文");
            message.ReasoningContent.Should().Be("当前思考过程");
            message.TimelineContent.Should().Be("工具时间线");
        });
    }

    [Fact]
    public void PendingApproval_ShouldRemainAvailableForPageReadyReplay()
    {
        RunOnStaThread(control =>
        {
            var queue = GetField<ApprovalRequestQueue>(control, "_approvalQueue");
            var request = new AgentPermissionRequest
            {
                RequestId = "permission-1",
                Title = "确认操作",
                Command = "dotnet build",
                ResponseTcs = new TaskCompletionSource<bool>(),
            };

            queue.Enqueue(request).Should().BeTrue();
            queue.TakeNext().Should().BeSameAs(request);

            control.GetCurrentApprovalForReplay().Should().BeSameAs(request,
                "WebView 重建后应能找回当前待审批卡片并重放");

            request.ResponseTcs.TrySetResult(true);
            control.GetCurrentApprovalForReplay().Should().BeNull(
                "审批已响应后不得再次重放卡片");
        });
    }

    [Fact]
    public void PendingInlineEdit_ShouldRemainAvailableForPageReadyReplay()
    {
        RunOnStaThread(control =>
        {
            GetField<List<ChatMessage>>(control, "_messages").Add(new ChatMessage
            {
                Role = "user",
                Content = "待编辑内容",
            });
            SetField(control, "_pendingEditMsgIndex", 0);

            control.TryGetPendingInlineEditState(out int index, out string content)
                .Should().BeTrue();
            index.Should().Be(0);
            content.Should().Be("待编辑内容");

            SetField(control, "_pendingEditMsgIndex", -1);
            control.TryGetPendingInlineEditState(out _, out _).Should().BeFalse(
                "未处于编辑状态时不得重放编辑框");
        });
    }

    [Fact]
    public void HasAnyTaskPanelInDomAsync_WithoutLiveWebView_ShouldReportAbsentSoStaleIdsGetDropped()
    {
        RunOnStaThread(control =>
        {
            // 加固契约：探测不到活页面时必须返回 false（判为「页面上已没有面板」）。
            // 这正是「切窗口回来触发重绘后任务面板不再显示」的自愈前提：
            // 页面被重新导航成空 DOM，而 _createdPlanIds 仍留着旧 PlanId，
            // 只有返回 false 才会丢弃集合、让 RebuildPersistedTaskPanelsAsync 重新创建面板。
            InvokeAsyncPrivate<bool>(control, "HasAnyTaskPanelInDomAsync").Should().BeFalse(
                "无可用 CoreWebView2 时不能谎报页面仍有面板，否则残留去重记录会永久阻断重建");

            var createdPlanIds = GetField<HashSet<string>>(control, "_createdPlanIds");
            createdPlanIds.Add("plan-stale");
            createdPlanIds.Should().Contain("plan-stale");

            createdPlanIds.Clear();
            createdPlanIds.Should().BeEmpty("自愈路径依赖清空集合，该操作必须有效");
        });
    }

    // ── 合成链路失效（真正的空白窗口成因）──────────────────────────────

    [Fact]
    public void IsVisibleChanged_ShouldNotThrow()
    {
        RunOnStaThread(control =>
        {
            // 变为可见时排入合成健康检查（这是空白恢复的入口）。
            // 未挂载到视觉树的控件 IsVisible 为 false，判定阶段会直接返回；
            // 隐藏时同样应安全返回。这里验证两个入口都不抛异常。
            InvokeVisibilityHandler(control, "ChatWebView_IsVisibleChanged", newValue: true);
            InvokeVisibilityHandler(control, "ChatWebView_IsVisibleChanged", newValue: false);
            InvokeVisibilityHandler(control, "ChatWebViewHost_IsVisibleChanged", newValue: true);
            InvokeVisibilityHandler(control, "ChatWebViewHost_IsVisibleChanged", newValue: false);
        });
    }

    [Fact]
    public void RenderedCoverageThreshold_ShouldBeSmallButPositive()
    {
        // 该阈值是「控件是否真的画出内容」的判定线，是本次修复的核心判据。
        // 实测：故障时覆盖率为 0.0%（全为背景色），正常时可达 20%~70%，
        // 因此阈值必须为正以区分「完全无画面」，又必须足够小以避免误判。
        var field = typeof(DeepSeekChatControl).GetField(
            "RenderedCoverageThreshold",
            BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull("RenderedCoverageThreshold 常量应存在");

        double threshold = (double)field!.GetRawConstantValue()!;
        threshold.Should().BeGreaterThan(0, "阈值必须为正，否则无法区分完全无画面的情形");
        threshold.Should().BeLessThan(20, "阈值过大会把正常渲染误判为空白");
    }

    [Fact]
    public void SampleRenderedCoverage_ShouldBeSafeWhenNoWebView()
    {
        RunOnStaThread(control =>
        {
            // 控件尚未初始化浏览器时采样不应抛异常，且应返回负值表示「无法判定」。
            // 负值是刻意的：调用方据此跳过判定，避免把「测不出来」误当作「画面正常」。
            var method = typeof(DeepSeekChatControl).GetMethod(
                "SampleRenderedCoverage", BindingFlags.Instance | BindingFlags.NonPublic);
            method.Should().NotBeNull("SampleRenderedCoverage 应存在于 DeepSeekChatControl");

            double coverage = (double)method!.Invoke(control, null)!;
            coverage.Should().BeNegative("无法采样时应返回负值，供调用方跳过判定");
        });
    }

    // ── 全局语言事件不得阻塞语言切换（历史缺陷：整个测试运行挂起）──────────

    /// <summary>
    /// 回归测试：在「从不运行消息循环」的 STA 线程上构造控件后，
    /// 语言切换必须仍能返回，而不是永久阻塞在 <c>LanguageChanged</c> 回调上。
    /// <para>
    /// 这正是截图中「1800 个测试跑到一半卡住、失败数为 0」的成因：
    /// 控件构造时向全局单例订阅了语言变更回调，回调内部同步等待该 STA 线程的
    /// Dispatcher（<c>Dispatcher.Invoke</c>）；而该线程从不泵消息，
    /// 于是后续任何 <c>SetLanguage</c> 都永久卡死。
    /// </para>
    /// <para>
    /// 这里刻意<b>不</b>在断言前释放控件，以覆盖「已释放才安全」之外的场景：
    /// 修复后处理器改用异步封送（<c>BeginInvoke</c>），无人泵消息时只是排队，
    /// 因此即便控件仍活着也不会拖住调用方。
    /// </para>
    /// </summary>
    [Fact]
    public void SetLanguage_WhenControlThreadNeverPumpsMessages_DoesNotHang()
    {
        DeepSeekChatControl? control = null;

        var staThread = new Thread(() => control = new DeepSeekChatControl())
        {
            IsBackground = true,
        };
        staThread.SetApartmentState(ApartmentState.STA);
        staThread.Start();
        staThread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("控件构造应在超时前完成");

        try
        {
            var original = LocalizationService.Instance.CurrentLanguage;

            // 语言切换放在独立线程上并施加超时：
            // 若回归，这里会超时失败，而不是让整个测试运行无声挂起。
            var switched = System.Threading.Tasks.Task.Run(() =>
            {
                LocalizationService.Instance.SetLanguage("en");
                LocalizationService.Instance.SetLanguage("zh-CN");
            });

            switched.Wait(TimeSpan.FromSeconds(20))
                .Should().BeTrue("语言切换不得因订阅者同步等待消息泵而永久阻塞");

            LocalizationService.Instance.CurrentLanguage.Should().Be("zh-CN");
            LocalizationService.Instance.SetLanguage(original);
        }
        finally
        {
            // 退订全局事件，避免污染后续测试
            try { control?.Dispose(); } catch { /* 释放异常不影响测试结论 */ }
        }
    }
}
