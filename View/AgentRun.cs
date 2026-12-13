using System;
using System.Text;
using System.Threading;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.View
{
    /// <summary>
    /// 承载单次 Agent 执行的完整运行态。
    /// <para>
    /// 设计目的：把执行状态从控件级单例（<c>_isGenerating</c> / <c>_currentStreamingCts</c> /
    /// <c>_streamingContent</c> 等）搬到独立对象上，使「切换到别的会话」只影响当前展示，
    /// 不影响任务继续执行；同时为多会话并发（方案 B）预留按会话索引的结构。
    /// </para>
    /// <para>
    /// 生命周期：任务开始时由执行入口创建并注册到会话 Id 索引表，收尾时移出索引表。
    /// 本对象只在「执行入口 + 流式回调 + 会话切换」三处被访问，访问方需自行保证线程安全。
    /// </para>
    /// </summary>
    internal sealed class AgentRun
    {
        /// <summary>
        /// 发起该次执行的会话 Id。
        /// 收尾落盘时据此定位会话，而不是依赖「当前显示的是哪个会话」。
        /// </summary>
        public string SessionId { get; }

        /// <summary>
        /// 发起该次执行的会话对象快照引用。
        /// <remarks>
        /// 落盘前必须按 <see cref="SessionId"/> 在会话容器中重新解析：会话切换/解决方案重载
        /// 可能替换容器内对象，直接使用本引用会写到过期实例上。
        /// </remarks>
        /// </summary>
        public ChatSession Session { get; set; }

        /// <summary>
        /// 本次执行对应的助手消息对象，是流式正文与计划 JSON 的写入目标。
        /// <remarks>
        /// 切换会话会从会话快照反序列化出**新的**消息对象，导致本引用脱离当前消息列表，
        /// 因此切回时必须通过重绑定（按稳定标识重新定位或重新挂回树）来恢复写入目标。
        /// </remarks>
        /// </summary>
        public ChatMessage AssistantMessage { get; set; }

        /// <summary>
        /// 本次执行的取消源。取消只作用于本对象对应的任务，不再使用控件级共享 CTS，
        /// 这样「取消某个会话的任务」不会误伤其它会话。
        /// </summary>
        public CancellationTokenSource Cts { get; }

        /// <summary>本次执行使用的 Agent 类型，收尾时用于决定后续提示与按钮注入。</summary>
        public AgentType AgentType { get; set; }

        /// <summary>
        /// 最近一次收到的执行计划对象，供进度事件与收尾序列化共用。
        /// 为 null 表示尚未收到计划（如纯问答任务不会产生计划）。
        /// </summary>
        public AgentTaskPlan? ActivePlan { get; set; }

        /// <summary>
        /// 正文流式缓冲：切走期间持续追加，切回时据此回填完整文字，
        /// 不依赖页面是否仍在接收增量。
        /// </summary>
        public StringBuilder StreamingContent { get; } = new StringBuilder();

        /// <summary>
        /// 执行时间线缓冲（思考过程、工具调用摘要、步骤预告）。
        /// 与正文分开保存：时间线只进折叠块，正文只进答复区。
        /// </summary>
        public StringBuilder TimelineContent { get; } = new StringBuilder();

        /// <summary>
        /// 推理（思考）内容缓冲。与正文分开保存，因为二者渲染位置与持久化字段都不同。
        /// </summary>
        public StringBuilder StreamingReasoning { get; } = new StringBuilder();

        /// <summary>
        /// 已推送到前端的推理内容长度，用于增量追加时只取尚未推送的部分。
        /// 不能用清空缓冲的方式代替：推理原文还要作为消息字段持久化。
        /// </summary>
        public int ReasoningFlushedLength { get; set; }

        /// <summary>尚未合并进 <see cref="StreamingContent"/> 的正文增量，用于降低高频锁竞争。</summary>
        public StringBuilder PendingContentDelta { get; } = new StringBuilder();

        /// <summary>尚未合并进 <see cref="StreamingReasoning"/> 的推理增量。</summary>
        public StringBuilder PendingReasoningDelta { get; } = new StringBuilder();

        /// <summary>
        /// 切走期间模型已更新、但未能推送到页面。
        /// 为 true 时，切回或重新绑定后需要触发一次全量同步（正文、时间线、任务面板）。
        /// </summary>
        public bool NeedsUiSync { get; set; }

        /// <summary>
        /// 本轮执行分配到的轮次标识，与助手消息的 <c>TurnId</c> 同源。
        /// <para>
        /// 必须由运行态自己持有：切走会话后控件级「当前轮次」会被新任务覆盖，
        /// 切回时若从控件字段取值，会把这一轮的过程折叠块错挂到别的轮次上。
        /// </para>
        /// </summary>
        public string? TurnId { get; set; }

        /// <summary>
        /// 上一次已序列化写入消息 <c>PlanJson</c> 的计划快照。
        /// 用于比较节流：只在计划内容真正变化时才重新序列化，避免每个流式增量都付出序列化开销。
        /// </summary>
        public string? LastPersistedPlanSnapshot { get; set; }

        /// <summary>执行开始时间，用于会话角标提示与执行时长展示。</summary>
        public DateTime StartedAt { get; } = DateTime.Now;

        /// <summary>执行结束时间；为 null 表示任务仍在执行中。</summary>
        public DateTime? FinishedAt { get; private set; }

        /// <summary>
        /// 当前是否仍在执行（尚未调用 <see cref="MarkFinished"/>）。
        /// 注册表用它判断「全局是否还有活跃任务」，会话角标也据此显示。
        /// </summary>
        public bool IsActive => FinishedAt == null;

        /// <summary>
        /// 初始化一个运行态对象，各缓冲以空实例起步。
        /// </summary>
        /// <param name="sessionId">发起该次执行的会话 Id，不能为空。</param>
        /// <param name="session">发起该次执行的会话对象，不能为 null。</param>
        /// <param name="assistantMessage">承载本次输出的助手消息对象，不能为 null。</param>
        /// <param name="agentType">本次执行使用的 Agent 类型。</param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="sessionId"/> 为 null 或空白、<paramref name="session"/> 或
        /// <paramref name="assistantMessage"/> 为 null 时抛出。
        /// </exception>
        public AgentRun(string sessionId, ChatSession session, ChatMessage assistantMessage, AgentType agentType)
        {
            if (string.IsNullOrWhiteSpace(sessionId))
                throw new ArgumentNullException(nameof(sessionId));
            if (session == null)
                throw new ArgumentNullException(nameof(session));
            if (assistantMessage == null)
                throw new ArgumentNullException(nameof(assistantMessage));

            SessionId = sessionId;
            Session = session;
            AssistantMessage = assistantMessage;
            AgentType = agentType;
            Cts = new CancellationTokenSource();
        }

        /// <summary>
        /// 标记本次执行已收尾（正常完成、取消或异常均视为收尾）。
        /// <para>
        /// 该方法幂等：重复调用保留首次记录的结束时间，避免收尾路径被重复触发时冲刷真实耗时。
        /// </para>
        /// </summary>
        public void MarkFinished()
        {
            if (FinishedAt == null)
                FinishedAt = DateTime.Now;
        }

        /// <summary>
        /// 把尚未合并的增量并入各自的缓冲，切换会话前调用。
        /// <para>
        /// 必要性：正文与推理增量先暂存在 <see cref="PendingContentDelta"/> 等字段里以减少锁竞争，
        /// 若切换会话时直接解绑，这些尾部落差会留在暂存字段中，切回后回填的内容就会比真实输出少一截。
        /// </para>
        /// </summary>
        public void MergePendingDeltas()
        {
            if (PendingContentDelta.Length > 0)
            {
                StreamingContent.Append(PendingContentDelta);
                PendingContentDelta.Clear();
            }

            if (PendingReasoningDelta.Length > 0)
            {
                StreamingReasoning.Append(PendingReasoningDelta);
                PendingReasoningDelta.Clear();
            }
        }
    }
}
