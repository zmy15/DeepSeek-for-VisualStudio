using System.Reflection;
using System.Threading;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.View;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.View;

/// <summary>
/// 回归测试：Agent 任务收尾后必须退出运行态注册表。
/// 否则 HasAnyActiveRun() 会永久为 true，状态栏虽显示“就绪”，下一轮发送仍被拦截。
/// </summary>
public class AgentRunLifecycleTests
{
    [Fact]
    public void FinishAgentRun_MarksFinishedAndRemovesRegistration()
    {
        RunOnStaThread(control =>
        {
            var session = new ChatSession();
            var message = new ChatMessage
            {
                Role = "assistant",
                Content = "done",
                IsStreaming = false,
            };
            var run = new AgentRun(session.Id, session, message, AgentType.Ask);

            Invoke(control, "TryRegisterRun", run).Should().Be(true);
            Invoke(control, "HasAnyActiveRun").Should().Be(true);

            Invoke(control, "FinishAgentRun", run);

            run.IsActive.Should().BeFalse("任务收尾后运行态必须标记为完成");
            Invoke(control, "GetRunBySessionId", session.Id).Should().BeNull(
                "完成的任务不得继续留在运行态注册表中");
            Invoke(control, "HasAnyActiveRun").Should().Be(false,
                "没有后台任务时发送入口不应再被全局运行态拦截");
        });
    }

    [Fact]
    public void FinishStaleActiveSessionRunIfIdle_RecoversOldStuckState()
    {
        RunOnStaThread(control =>
        {
            var session = new ChatSession();
            SetField(control, "_activeSession", session);

            var run = new AgentRun(
                session.Id,
                session,
                new ChatMessage { Role = "assistant", Content = "done", IsStreaming = false },
                AgentType.Ask);
            Invoke(control, "TryRegisterRun", run).Should().Be(true);
            Invoke(control, "HasAnyActiveRun").Should().Be(true);

            // _isGenerating 默认为 false，模拟旧版本遗留的 IsActive=true 运行态。
            Invoke(control, "FinishStaleActiveSessionRunIfIdle").Should().BeSameAs(run);

            Invoke(control, "HasAnyActiveRun").Should().Be(false,
                "用户无需重启 VS，下一次发送应能自动回收残留运行态");
        });
    }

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
                try { control?.Dispose(); } catch { }
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(30)).Should().BeTrue("STA 测试线程应在超时前完成");

        if (captured != null)
            throw new InvalidOperationException("STA 线程内断言失败", captured);
    }

    private static object? Invoke(DeepSeekChatControl control, string methodName, params object?[] args)
    {
        var method = typeof(DeepSeekChatControl).GetMethod(
            methodName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        method.Should().NotBeNull($"方法 {methodName} 应存在于 DeepSeekChatControl");
        return method!.Invoke(control, args);
    }

    private static void SetField(DeepSeekChatControl control, string fieldName, object? value)
    {
        var field = typeof(DeepSeekChatControl).GetField(
            fieldName,
            BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull($"字段 {fieldName} 应存在于 DeepSeekChatControl");
        field!.SetValue(control, value);
    }
}
