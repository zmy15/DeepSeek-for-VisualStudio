using System;
using System.Collections.Generic;
using System.Linq;

namespace DeepSeek_v4_for_VisualStudio.Models
{
    /// <summary>
    /// 生成过程中发送的追加消息处理模式。
    /// </summary>
    public enum AppendMessageMode
    {
        /// <summary>当前任务完全结束后，作为下一轮新会话自动发送。</summary>
        Queue,

        /// <summary>在当前思考与工具调用循环的下一轮边界插入，用于引导当前任务。</summary>
        Guidance,
    }

    /// <summary>
    /// 追加消息的运行时状态。
    /// </summary>
    public enum AppendMessageState
    {
        Pending,
        Dispatched,
    }

    /// <summary>
    /// 一条等待处理的生成中追加消息。
    /// </summary>
    public sealed class PendingAppendMessage
    {
        public string Id { get; } = Guid.NewGuid().ToString("N");

        public long Sequence { get; internal set; }

        public string Text { get; internal set; }

        public string Model { get; }

        public AppendMessageMode Mode { get; internal set; }

        public AppendMessageState State { get; internal set; }

        /// <summary>
        /// 入队时输入区附件（图片 / PDF / 其他文件）的路径快照。
        /// 与 <see cref="Text"/> 一同排队，保证排队项派发时仍能携带附件。
        /// </summary>
        public IReadOnlyList<string> AttachedFilePaths { get; }

        public PendingAppendMessage(
            string text,
            string model,
            AppendMessageMode mode,
            IReadOnlyList<string>? attachedFilePaths = null)
        {
            Text = text ?? string.Empty;
            Model = model ?? string.Empty;
            Mode = mode;
            // 复制一份快照：入队后输入区的附件列表还会被清空/重新添加，不能持有原引用。
            AttachedFilePaths = attachedFilePaths == null
                ? Array.Empty<string>()
                : attachedFilePaths.Where(path => !string.IsNullOrWhiteSpace(path)).ToList();
        }
    }

    /// <summary>
    /// 线程安全的追加消息协调器。UI 与 AgentContext 共享同一实例：
    /// Agent 循环只消费引导项，工作流收尾只消费排队项。
    /// </summary>
    public sealed class PendingAppendMessageStore
    {
        private readonly object _sync = new();
        private readonly List<PendingAppendMessage> _items = new();
        private long _sequence;

        /// <summary>
        /// 新增一条待处理追加消息。
        /// </summary>
        /// <param name="text">消息文本，可为空（仅附件时）。</param>
        /// <param name="model">发送时使用的模型名。</param>
        /// <param name="mode">追加模式（排队 / 引导）。</param>
        /// <param name="attachedFilePaths">入队时输入区附件路径的快照，可为 null。</param>
        /// <returns>新建的排队项。</returns>
        public PendingAppendMessage Add(
            string text,
            string model,
            AppendMessageMode mode,
            IReadOnlyList<string>? attachedFilePaths = null)
        {
            lock (_sync)
            {
                var item = new PendingAppendMessage(text, model, mode, attachedFilePaths)
                {
                    Sequence = ++_sequence,
                };
                _items.Add(item);
                return item;
            }
        }

        public IReadOnlyList<PendingAppendMessage> Snapshot()
        {
            lock (_sync)
            {
                return _items.OrderBy(item => item.Sequence).ToList();
            }
        }

        public bool ToggleMode(string id)
        {
            lock (_sync)
            {
                var item = _items.FirstOrDefault(candidate =>
                    string.Equals(candidate.Id, id, StringComparison.Ordinal));
                if (item == null || item.State != AppendMessageState.Pending)
                    return false;

                // 引导项只以纯文本插入当前任务的上下文，带附件的消息切到引导会丢图，直接拒绝。
                if (item.Mode == AppendMessageMode.Queue && item.AttachedFilePaths.Count > 0)
                    return false;

                item.Mode = item.Mode == AppendMessageMode.Queue
                    ? AppendMessageMode.Guidance
                    : AppendMessageMode.Queue;
                return true;
            }
        }

        /// <summary>
        /// 更新一条尚未派发消息的文本。已派发或已移除的消息返回 false。
        /// </summary>
        public bool TryUpdateText(string id, string text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            lock (_sync)
            {
                var item = FindPending(id);
                if (item == null)
                    return false;

                item.Text = text.Trim();
                return true;
            }
        }

        /// <summary>
        /// 撤销一条尚未派发的消息。已派发或已移除的消息返回 false。
        /// </summary>
        public bool TryRemove(string id)
        {
            lock (_sync)
            {
                var item = FindPending(id);
                if (item == null)
                    return false;

                _items.Remove(item);
                return true;
            }
        }

        /// <summary>
        /// 取出最早的一条引导消息并从待处理集合移除。
        /// 一次只消费一条，使多条引导能够依次形成独立轮次。
        /// </summary>
        public PendingAppendMessage? TakeNextGuidance()
        {
            lock (_sync)
            {
                var item = FindNextPending(AppendMessageMode.Guidance);
                if (item == null)
                    return null;

                item.State = AppendMessageState.Dispatched;
                _items.Remove(item);
                return item;
            }
        }

        /// <summary>
        /// 取出最早的一条排队消息并标记为已派发；没有排队项时返回 null。
        /// </summary>
        public PendingAppendMessage? TakeNextQueued()
        {
            lock (_sync)
            {
                var item = FindNextPending(AppendMessageMode.Queue);
                if (item == null)
                    return null;

                item.State = AppendMessageState.Dispatched;
                _items.Remove(item);
                return item;
            }
        }

        /// <summary>
        /// 兜底取出尚未被工具循环消费的引导项，转为下一轮发送。
        /// 用于任务在引导到达的同一瞬间结束、已经没有下一轮可插入的场景。
        /// </summary>
        public PendingAppendMessage? TakeNextUndeliveredGuidance()
        {
            lock (_sync)
            {
                var item = FindNextPending(AppendMessageMode.Guidance);
                if (item == null)
                    return null;

                item.State = AppendMessageState.Dispatched;
                _items.Remove(item);
                return item;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                _items.Clear();
                _sequence = 0;
            }
        }

        private PendingAppendMessage? FindNextPending(AppendMessageMode mode)
        {
            return _items
                .Where(candidate =>
                    candidate.Mode == mode
                    && candidate.State == AppendMessageState.Pending)
                .OrderBy(candidate => candidate.Sequence)
                .FirstOrDefault();
        }

        private PendingAppendMessage? FindPending(string id)
        {
            return _items.FirstOrDefault(candidate =>
                candidate.State == AppendMessageState.Pending
                && string.Equals(candidate.Id, id, StringComparison.Ordinal));
        }
    }
}
