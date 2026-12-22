using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Utils;
using Markdig;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace DeepSeek_v4_for_VisualStudio.Services
{
    /// <summary>
    /// 将聊天消息列表构建为 HTML 页面，用于 WebView2 (Chromium) 渲染。
    /// 支持增量渲染：初始全页 NavigateToString + 后续 ExecuteScriptAsync 增量追加，
    /// 消除流式输出时的全页刷新闪烁。
    /// </summary>
    public static partial class ChatHtmlService
    {
        #region Constants

        /// <summary>
        /// i18n 便捷访问器。
        /// </summary>
        private static LocalizationService L => LocalizationService.Instance;

        private static MarkdownPipeline? _markdownPipeline;
        private static readonly object MarkdownPipelineLock = new();

        /// <summary>
        /// Markdig 解析管道：启用高级扩展，禁用原生 HTML（防 XSS）。
        /// 懒加载，避免 Markdig/桥接程序集加载失败时触发 TypeInitializationException。
        /// </summary>
        private static MarkdownPipeline? MarkdownPipeline
        {
            get
            {
                lock (MarkdownPipelineLock)
                {
                    if (_markdownPipeline != null)
                        return _markdownPipeline;

                    try
                    {
                        _markdownPipeline = new MarkdownPipelineBuilder()
                            .UseAdvancedExtensions()
                            .UseSoftlineBreakAsHardlineBreak()
                            .DisableHtml()
                            .Build();
                    }
                    catch (Exception ex)
                    {
                        DiagnosticLog.Write($"[ChatHtml] Markdig pipeline init failed: {ex.GetType().Name}: {ex.Message}");
                    }

                    return _markdownPipeline;
                }
            }
        }

        /// <summary>
        /// XSS 纵深防护正则（Markdig DisableHtml() 之外的额外防线）。
        /// </summary>
        private static readonly Regex ScriptTagRegex = new(
            @"<script[\s>/>]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex ScriptCloseRegex = new(
            @"</script>", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex EventHandlerRegex = new(
            @"\bon\w+\s*=", RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 为 Markdig 生成的表格增加横向滚动容器，防止宽表或超长路径撑破消息气泡。
        /// </summary>
        private static readonly Regex MarkdownTableRegex = new(
            @"<table\b[^>]*>.*?</table>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        /// <summary>
        /// Mermaid 图表的首行关键字也可能直接作为 Markdown fence 语言使用，
        /// 例如 ```erDiagram / ```architecture-beta。这里统一提升为 Mermaid 代码块。
        /// </summary>
        private static readonly HashSet<string> MermaidDiagramFenceLanguages = new(
            StringComparer.OrdinalIgnoreCase)
        {
            "mermaid",
            "flowchart",
            "flowchart-elk",
            "graph",
            "sequenceDiagram",
            "classDiagram",
            "classDiagram-v2",
            "stateDiagram",
            "stateDiagram-v2",
            "erDiagram",
            "journey",
            "gantt",
            "pie",
            "quadrantChart",
            "requirementDiagram",
            "gitGraph",
            "mindmap",
            "timeline",
            "zenuml",
            "sankey-beta",
            "xychart-beta",
            "block-beta",
            "packet-beta",
            "architecture-beta",
            "C4Context",
            "C4Container",
            "C4Component",
            "C4Dynamic",
            "C4Deployment",
            "radar-beta",
            "treemap-beta",
            "kanban",
            "wardley-beta",
            "venn-beta",
            "ishikawa-beta",
        };

        private static readonly Regex MermaidDiagramCodeBlockRegex = new(
            @"<pre>\s*<code\s+class=""language-(?<language>[^""\s]+)""[^>]*>(?<content>.*?)</code>\s*</pre>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex SvgCodeBlockRegex = new(
            @"<pre>\s*<code\s+class=""language-(?<language>svg|xml|html)""[^>]*>(?<content>.*?)</code>\s*</pre>",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled);

        private static readonly Regex SvgCssUrlRegex = new(
            @"url\s*\(\s*(?<url>[^)]*)\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex XychartXAxisLineRegex = new(
            @"^(?<prefix>\s*x-axis\b[^\r\n\[]*)\[(?<labels>[^\]\r\n]*)\]",
            RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

        private static readonly HashSet<string> UnsafeSvgElementNames = new(
            StringComparer.OrdinalIgnoreCase)
        {
            "script",
            "foreignObject",
            "iframe",
            "object",
            "embed",
            "audio",
            "video",
            "canvas",
            "form",
            "input",
            "button",
            "textarea",
        };

        private const int MaxInlineSvgBytes = 2 * 1024 * 1024;
        private const string SvgNamespace = "http://www.w3.org/2000/svg";


        #endregion

        #region Public Methods

        /// <summary>
        /// 构建初始完整 HTML 页面（用于首次 NavigateToString）。
        /// 包含所有消息 + 内嵌 JS 基础设施（增量追加、流式更新、自动滚动等）。
        /// </summary>
        public static string BuildInitialPage(IReadOnlyList<ChatMessage> messages)
        {
            var branchNavByAssistantIndex = BuildBranchNavByAssistantIndex(messages);
            var sb = new StringBuilder();
            for (int i = 0; i < messages.Count; i++)
            {
                var msg = messages[i];
                if (msg.Role == "user")
                {
                    // 缩略图 base64 不落盘：加载历史后 AttachedImageDataUris 为空，按图片路径现场重建
                    var thumbnails = ResolveUserImageThumbnails(msg);
                    AppendUserMessageHtml(
                        sb,
                        msg.Content ?? string.Empty,
                        msg.AttachedFiles,
                        i,
                        thumbnails.DataUris,
                        thumbnails.FileNames,
                        thumbnails.Paths);

                    // ── 分支导航兜底：仅当编辑分叉的用户消息还没有后续助手回复时，
                    //    仍在用户气泡下方渲染；否则统一挂到下方助手消息的操作行。──
                    if (msg.SiblingCount > 1 &&
                        (i + 1 >= messages.Count || messages[i + 1]?.Role != "assistant"))
                    {
                        sb.Append(BuildBranchNavHtml(msg, i));
                    }
                }
                else if (msg.Role == "assistant")
                {
                    string branchNavHtml = branchNavByAssistantIndex.TryGetValue(i, out var nav)
                        ? nav
                        : BuildBranchNavHtml(msg, i);
                    AppendAssistantMessageHtml(sb, msg, i, branchNavHtml);
                }
            }

            return BuildInitialPageFromMessagesHtml(sb.ToString());
        }

        /// <summary>
        /// 使用已渲染的消息 HTML 片段构建初始完整页面。
        /// 首次导航必须复用窗口化后的片段，避免把全部历史传给 NavigateToString
        /// 并触发 WebView2 的 2 MB 内容限制。
        /// </summary>
        internal static string BuildInitialPageFromMessagesHtml(string messagesHtml)
        {
            return WrapFullPage(messagesHtml, hasStreamingMessage: true);
        }

        /// <summary>
        /// 计算每个助手消息应显示的分支导航（键为助手消息的索引）。
        /// 场景1：编辑分叉 → 用户消息自身有兄弟，导航挂到其后的助手消息。
        /// 场景2：重试分叉 → 下一个助手消息自身有兄弟，导航挂到该助手消息。
        /// </summary>
        private static Dictionary<int, string> BuildBranchNavByAssistantIndex(
            IReadOnlyList<ChatMessage> messages)
        {
            var result = new Dictionary<int, string>();

            for (int i = 0; i < messages.Count; i++)
            {
                var msg = messages[i];
                if (msg?.Role != "user") continue;

                // ── 场景1：编辑分叉 ──
                if (msg.SiblingCount > 1)
                {
                    int assistantIdx = i + 1;
                    if (assistantIdx < messages.Count &&
                        messages[assistantIdx]?.Role == "assistant")
                    {
                        result[assistantIdx] = BuildBranchNavHtml(msg, i);
                    }
                    continue;
                }

                // ── 场景2：重试分叉 ──
                int nextIdx = i + 1;
                if (nextIdx < messages.Count)
                {
                    var nextMsg = messages[nextIdx];
                    if (nextMsg?.Role == "assistant" && nextMsg.SiblingCount > 1)
                    {
                        result[nextIdx] = BuildBranchNavHtml(nextMsg, nextIdx);
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// 构建单条用户消息的 HTML 片段（用于增量追加）。
        /// </summary>
        public static string BuildUserMessageHtml(
            string content,
            List<FileParseResult>? attachedFiles = null,
            int messageIndex = -1,
            List<string>? attachedImageDataUris = null,
            List<string>? attachedImageFileNames = null,
            List<string>? attachedImagePaths = null)
        {
            var sb = new StringBuilder();
            AppendUserMessageHtml(
                sb,
                content,
                attachedFiles,
                messageIndex,
                attachedImageDataUris,
                attachedImageFileNames,
                attachedImagePaths);
            return sb.ToString();
        }

        /// <summary>
        /// 构建单条 AI 消息的 HTML 片段（用于增量追加）。
        /// </summary>
        public static string BuildAssistantMessageHtml(ChatMessage msg, int index)
        {
            var sb = new StringBuilder();
            AppendAssistantMessageHtml(sb, msg, index);
            return sb.ToString();
        }

        /// <summary>
        /// 合并 Agent 执行时间线与最终答复，使工具调用、中间文本和最终结果在同一个气泡中按顺序显示。
        /// </summary>
        internal static string BuildAssistantDisplayContent(string? timelineContent, string? finalContent)
        {
            string timeline = (timelineContent ?? string.Empty).Trim();
            string final = (finalContent ?? string.Empty).Trim();

            if (timeline.Length == 0) return final;
            if (final.Length == 0) return timeline;
            return timeline + "\n" + final;
        }

        #region 高性能流式消息（PostWebMessageAsString 非阻塞通道）

        /// <summary>
        /// 构建流式增量更新的 JSON 消息（用于 PostWebMessageAsString）。
        /// 短键名减少序列化开销：i=msgIndex,
        /// c=过程时间线快照（工具调用 / 思考片段 / 中间步骤，<b>不含最终答复</b>）,
        /// cd=content delta（答复增量，兼容通道），r=reasoning, rd=reasoning delta,
        /// fc=final content（最终答复全文，渲染在过程折叠块之外）, f=isFinished。
        /// </summary>
        public static string BuildStreamUpdateJson(int messageIndex, string? streamingContent,
            string? reasoningContent, bool isComplete,
            string? reasoningDelta = null, string? contentDelta = null,
            string? finalContent = null)
        {
            // 使用手动拼接 JSON 避免 System.Text.Json 的分配开销（高频调用场景）
            var sb = new StringBuilder(256);
            sb.Append("{\"type\":\"stream\",\"i\":");
            sb.Append(messageIndex);
            if (streamingContent != null)
            {
                sb.Append(",\"c\":");
                AppendJsonString(sb, streamingContent);
            }
            if (!string.IsNullOrEmpty(contentDelta))
            {
                sb.Append(",\"cd\":");
                AppendJsonString(sb, contentDelta);
            }
            // fc = 最终答复：折叠块之外只渲染它；
            // c 只承载过程时间线，二者互不混入，答复不会漏进过程区、过程行也不会漏到答复区
            if (finalContent != null)
            {
                sb.Append(",\"fc\":");
                AppendJsonString(sb, finalContent);
            }
            if (!string.IsNullOrEmpty(reasoningContent))
            {
                sb.Append(",\"r\":");
                AppendJsonString(sb, reasoningContent);
            }
            if (!string.IsNullOrEmpty(reasoningDelta))
            {
                sb.Append(",\"rd\":");
                AppendJsonString(sb, reasoningDelta);
            }
            if (isComplete)
                sb.Append(",\"f\":true");
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>
        /// 构建流式最终完成的 JSON 消息（含 Markdown 渲染 HTML）。
        /// 注意：Markdown 渲染在 C# 侧完成（Markdig），JS 侧直接 innerHTML。
        /// </summary>
        public static string BuildStreamEndJson(int messageIndex, string fullContent,
            string reasoningContent, string? extraFooterHtml = null,
            string? timelineContent = null,
            string? turnId = null, bool isProcessMessage = false,
            int toolCallCount = 0, int turnDurationSeconds = 0)
        {
            string displayContent = BuildAssistantDisplayContent(timelineContent, fullContent);

            // ── 过程内容与最终总结分开渲染：与静态渲染路径（AppendAssistantMessageHtml）保持一致，
            //    否则流式结束的 innerHTML 覆盖会丢掉过程容器结构 ──
            string bodyHtml;
            string processTimeline = (timelineContent ?? string.Empty).Trim();
            // ── 时间线非空即视为过程内容 ──
            // isProcessMessage 是「本轮跑过工具/步骤」的语义标记，但历史消息与会话切换恢复出的
            // 消息可能缺失该标记；此时若仍按 false 处理，整段「时间线 + 正文」会被拼成普通 Markdown，
            // ⟦think⟧ 标记与工具调用行原样裸露。时间线本身才是过程存在的直接证据。
            if (processTimeline.Length > 0)
            {
                string processHtml = RenderTimelineHtml(processTimeline);
                string finalHtml = string.IsNullOrWhiteSpace(fullContent)
                    ? string.Empty
                    : RenderMarkdownToHtml(fullContent);

                // 过程内容平铺常显：不再包 details/summary，用户无需点击即可看到工具调用过程。
                // 最终答复紧跟其后，保持「先过程、后结论」的阅读顺序。
                bodyHtml = RenderTurnProcessPanelHtml(processHtml, turnDurationSeconds) + finalHtml;
            }
            else
            {
                bodyHtml = RenderMarkdownToHtml(displayContent);
            }
            // 思考内容不再单独输出：已由时间线的 think 片段承载，随 bodyHtml 一并渲染
            var sb = new StringBuilder(512);
            sb.Append("{\"type\":\"streamEnd\",\"i\":");
            sb.Append(messageIndex);
            sb.Append(",\"html\":");
            AppendJsonString(sb, bodyHtml);
            if (!string.IsNullOrEmpty(extraFooterHtml))
            {
                sb.Append(",\"footerHtml\":");
                AppendJsonString(sb, extraFooterHtml);
            }
            // 原始内容（供复制按钮读取，避免复制渲染后的 HTML 文本）
            sb.Append(",\"rawContent\":");
            AppendJsonString(sb, displayContent);
            // 轮次标识：供宿主在任务结束后定位并收起该轮的过程折叠块
            if (!string.IsNullOrEmpty(turnId))
            {
                sb.Append(",\"turnId\":");
                AppendJsonString(sb, turnId);
            }
            // 本地化按钮文本
            sb.Append(",\"retryLabel\":");
            AppendJsonString(sb, L["chat.html.retryButton"]);
            sb.Append(",\"retryTitle\":");
            AppendJsonString(sb, L["chat.html.retryButtonTitle"]);
            sb.Append(",\"copyBtn\":");
            AppendJsonString(sb, L["chat.html.copyButton"]);
            sb.Append(",\"copyLabel\":");
            AppendJsonString(sb, L["chat.html.copyButtonTitle"]);
            sb.Append(",\"copyFeedback\":");
            AppendJsonString(sb, L["chat.html.copySuccessButton"]);
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>
        /// 向 StringBuilder 追加 JSON 字符串值（手动转义，避免分配）。
        /// </summary>
        /// <summary>
        /// 「加载更早的消息」按钮 HTML（窗口化分页，P1 性能）。
        /// </summary>
        public static string BuildLoadEarlierButtonHtml(int remainCount)
        {
            var L = LocalizationService.Instance;
            string label = L["chat.loadEarlier"];
            string more = string.Format(L["chat.loadEarlierMore"], remainCount);
            return "<div id='load-earlier-wrap' style='text-align:center;padding:8px 0;'>"
                 + "<button id='load-earlier-btn' class='msg-action-btn' onclick='window.__loadEarlier()' "
                 + "style='padding:4px 14px;font-size:11px;'>"
                 + EscapeHtml(label + "（" + more + "）")
                 + "</button></div>";
        }

        /// <summary>
        /// 构造前插历史批次的 webview 消息（prependHtml，P1 窗口化分页）。
        /// </summary>
        public static string BuildPrependOlderJson(string html, bool hasMore, int insertedCount)
        {
            var sb = new StringBuilder(256 + html.Length);
            sb.Append("{\"type\":\"prependHtml\",\"hasMore\":").Append(hasMore ? "true" : "false");
            sb.Append(",\"inserted\":").Append(insertedCount);
            sb.Append(",\"html\":");
            AppendJsonString(sb, html);
            sb.Append('}');
            return sb.ToString();
        }

        /// <summary>
        /// 将大段消息 HTML 构造为可经 PostWebMessageAsString 分块发送的 JSON 消息。
        /// 每块使用独立的 UTF-16 安全边界，避免拆开代理对；JS 侧收齐后再一次性解析 DOM。
        /// </summary>
        internal static IEnumerable<string> BuildInitialHtmlChunkMessages(
            string deliveryId,
            string html,
            int maxChunkChars)
        {
            if (string.IsNullOrEmpty(deliveryId))
                throw new ArgumentException("分块投递 ID 不能为空", nameof(deliveryId));
            if (html == null)
                throw new ArgumentNullException(nameof(html));
            if (maxChunkChars <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxChunkChars));

            if (html.Length == 0)
            {
                yield return JsonSerializer.Serialize(new
                {
                    type = "htmlChunk",
                    id = deliveryId,
                    reset = true,
                    final = true,
                    html = string.Empty,
                });
                yield break;
            }

            int offset = 0;
            bool reset = true;
            while (offset < html.Length)
            {
                int chunkLength = Math.Min(maxChunkChars, html.Length - offset);

                // 不在代理对中间切分，否则 JSON 序列化/反序列化后会变成替换字符。
                if (chunkLength > 1 && char.IsHighSurrogate(html[offset + chunkLength - 1]))
                    chunkLength--;

                bool final = offset + chunkLength >= html.Length;
                string chunk = html.Substring(offset, chunkLength);
                yield return JsonSerializer.Serialize(new
                {
                    type = "htmlChunk",
                    id = deliveryId,
                    reset,
                    final,
                    html = chunk,
                });

                offset += chunkLength;
                reset = false;
            }
        }

        private static void AppendJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    default:
                        if (c < 0x20)
                            sb.Append($"\\u{(int)c:X4}");
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        #endregion

        /// <summary>
        /// 构建 Handoff 按钮的 JavaScript 注入脚本。
        /// 在计划面板底部渲染"执行当前计划"按钮，点击后触发 Agent Handoff。
        /// </summary>
        /// <param name="messageIndex">消息索引，用于生成按钮唯一 ID</param>
        /// <param name="targetAgent">目标 Agent 类型（如 "Edit"）</param>
        /// <param name="label">按钮显示文本</param>
        /// <returns>JavaScript 脚本字符串</returns>
        public static string BuildHandoffButtonJs(int messageIndex, string targetAgent, string label)
        {
            string escapedLabel = EscapeJsString(label);
            string escapedTarget = EscapeJsString(targetAgent);
            return $@"
(function(){{
    var panel=document.querySelector('[id^=""agent-task-panel-""]');
    if(!panel) return;
    if(panel.getAttribute('data-plan-source')!=='PlanAgent') return;
    var existingBtn=panel.querySelector('.handoff-btn');
    if(existingBtn) return;

    var btn=document.createElement('button');
    btn.id='handoff-btn-{messageIndex}';
    btn.className='msg-action-btn handoff-btn task-handoff-btn';
    btn.textContent={escapedLabel};
    btn.title={EscapeJsString(L["chat.html.handoffButtonTitle"])};
    btn.style.cssText='display:block;width:100%;box-sizing:border-box;background:#28a745;color:#fff;border:none;padding:9px 20px;border-radius:6px;cursor:pointer;font-size:14px;margin:10px 0 2px 0;font-weight:600;opacity:1;';
    btn.onmouseover=function(){{this.style.background='#218838';}};
    btn.onmouseout=function(){{this.style.background='#28a745';}};
    btn.onclick=function(){{window.__executeHandoff({escapedTarget},{escapedLabel});}};

    var actions=panel.querySelector('.agent-task-panel-actions');
    if(!actions){{
        actions=document.createElement('div');
        actions.className='agent-task-panel-actions';
        panel.appendChild(actions);
    }}
    actions.appendChild(btn);
}})();";
        }

        /// <summary>
        /// 构建将所有 Handoff 按钮切换为执行中状态的 JavaScript。
        /// 输入“开始”与点击按钮必须共用同一视觉状态。
        /// </summary>
        public static string BuildSetHandoffButtonsExecutingJs(string label)
        {
            return $@"(function(){{
    var btns=document.querySelectorAll('.handoff-btn');
    for(var i=0;i<btns.length;i++){{
        btns[i].disabled=true;
        btns[i].textContent={EscapeJsString(label)};
        btns[i].style.opacity='0.6';
    }}
}})();";
        }

        /// <summary>构建移除所有 Handoff 按钮的 JavaScript。</summary>
        public static string BuildRemoveHandoffButtonsJs()
        {
            return @"(function(){
    var btns=document.querySelectorAll('.handoff-btn');
    for(var i=0;i<btns.length;i++){
        if(btns[i].parentNode)btns[i].parentNode.removeChild(btns[i]);
    }
    var actions=document.querySelectorAll('.agent-task-panel-actions');
    for(var j=0;j<actions.length;j++){
        if(actions[j].querySelectorAll('.handoff-btn').length===0 && actions[j].parentNode)
            actions[j].parentNode.removeChild(actions[j]);
    }
})();";
        }

        /// <summary>
        /// 构建 Cache 命中率统计卡片 HTML。
        /// 用于注入到 AI 回复底部，展示本轮请求的 Prompt Cache 命中情况。
        /// </summary>
        /// <param name="hitTokens">缓存命中 token 数</param>
        /// <param name="missTokens">缓存未命中 token 数</param>
        /// <param name="promptTokens">Prompt 总 token 数</param>
        /// <param name="completionTokens">Completion 总 token 数</param>
        /// <param name="roundCount">多轮工具调用的轮次数（≥1）</param>
        /// <returns>Cache 统计卡片的 HTML，若无数据则返回空字符串</returns>
        public static string BuildCacheHitFooterHtml(long hitTokens, long missTokens, long promptTokens, long completionTokens, int roundCount = 1)
        {
            long cacheable = hitTokens + missTokens;
            if (cacheable == 0) return string.Empty;

            double rate = (double)hitTokens / cacheable;
            string level = rate >= 0.90 ? "high" : rate >= 0.50 ? "medium" : rate >= 0.20 ? "low" : "critical";
            string icon = rate >= 0.90 ? "🟢" : rate >= 0.50 ? "🟡" : rate >= 0.20 ? "🟠" : "🔴";

            // 命中率百分比
            string rateText = $"{rate * 100:F1}%";

            string roundInfo = roundCount > 1 ? $" · {roundCount} {L["chat.html.cacheRound"]}" : "";

            var sb = new StringBuilder();
            sb.Append("<div class='cache-stat-card'>");
            sb.Append($"<span class='cache-icon'>{icon}</span>");
            sb.Append($"<span class='cache-rate {level}'>{rateText}</span>");
            sb.Append("<div class='cache-bar-wrap'>");
            sb.Append($"<div class='cache-bar-fill {level}' style='width:{rate * 100:F0}%'></div>");
            sb.Append("</div>");
            sb.Append("<span class='cache-detail'>");
            sb.Append($"<span>{hitTokens:N0}</span> {L["chat.html.cacheHit"]} / <span>{missTokens:N0}</span> {L["chat.html.cacheMiss"]}");
            sb.Append($" · {L["chat.html.promptTokens"]} <span>{promptTokens:N0}</span> · {L["chat.html.completionTokens"]} <span>{completionTokens:N0}</span>");
            sb.Append(roundInfo);
            sb.Append("</span>");
            sb.Append("</div>");

            return sb.ToString();
        }

        /// <summary>
        /// 生成消息 footer 的容器 HTML（缓存统计条、执行过程等挂在其中）。
        ///
        /// 两条渲染路径必须经过这里或与之保持同一结构：静态重灌走 AppendAssistantMessageHtml，
        /// 流式结束走内嵌脚本里的 streamEnd 分支。此前两处各自拼一层裸 &lt;div&gt;，
        /// 只要一边漏改，footer 就会从 .msg-content 内掉到外面，页面重建后变成独立卡片。
        /// </summary>
        /// <param name="footerHtml">footer 内容 HTML，可为空。</param>
        /// <returns>包裹后的 HTML 片段；无内容时返回空字符串。</returns>
        private static string BuildFooterContainerHtml(string? footerHtml)
            => string.IsNullOrEmpty(footerHtml)
                ? string.Empty
                : "<div class='msg-footer'>" + footerHtml + "</div>";

        /// <summary>
        /// 构建内联编辑区域的 JS 脚本。
        /// 在用户消息气泡中用 textarea + 保存/取消按钮替换正文区域。
        /// </summary>
        public static string BuildInlineEditJs(int messageIndex, string originalContent)
        {
            // 对文本进行 HTML 编码后嵌入 JS 字符串（防止 </textarea> 等标签注入）
            string safeText = System.Net.WebUtility.HtmlEncode(originalContent ?? string.Empty);
            string escapedText = EscapeJsString(safeText);

            // 编辑按钮的 onclick 中需要 JSON 字符串化新文本
            string escapedOnclickText = EscapeJsString(originalContent ?? string.Empty);

            return $@"
(function(){{
    // ── 以编辑按钮为锚点定位，不依赖全局 msg-body-{{messageIndex}} ID ──
    // 避免增量更新或 DOM 状态不一致时命中其他气泡（如 AI 回复气泡）
    var editBtn=document.getElementById('edit-btn-{messageIndex}');
    if(!editBtn)return;
    editBtn.style.display='none';

    // 在同一 msg-bubble 内查找 msg-content
    var msgBubble=editBtn.closest('.msg-bubble');
    if(!msgBubble)return;
    var msgBody=msgBubble.querySelector('.msg-content');
    if(!msgBody)return;

    // 移除已有的内联编辑区
    var existing=msgBubble.querySelector('.inline-edit-area');
    if(existing)existing.remove();

    // 创建内联编辑区
    var editArea=document.createElement('div');
    editArea.className='inline-edit-area';

    var ta=document.createElement('textarea');
    ta.id='inline-textarea-{messageIndex}';
    ta.textContent={escapedText};
    editArea.appendChild(ta);

    var actions=document.createElement('div');
    actions.className='edit-actions';

    var saveBtn=document.createElement('button');
    saveBtn.className='inline-edit-btn-save';
    saveBtn.textContent='{EscapeJsString(L["chat.html.confirmEditButton"])}';
    saveBtn.onclick=function(){{
        var textEl=document.getElementById('inline-textarea-{messageIndex}');
        var val=textEl?textEl.value:'';
        window.__editMessageConfirm({messageIndex},val);
    }};
    actions.appendChild(saveBtn);

    var cancelBtn=document.createElement('button');
    cancelBtn.className='inline-edit-btn-cancel';
    cancelBtn.textContent='{EscapeJsString(L["chat.html.cancelButton"])}';
    cancelBtn.onclick=function(){{window.__editMessageCancel({messageIndex});}};
    actions.appendChild(cancelBtn);

    editArea.appendChild(actions);

    // 用编辑区替换正文内容
    msgBody.innerHTML='';
    msgBody.appendChild(editArea);

    // 自动聚焦 textarea 并选中全部文字
    setTimeout(function(){{
        var taEl=document.getElementById('inline-textarea-{messageIndex}');
        if(taEl){{taEl.focus();taEl.select();}}
    }},50);

    // Esc 键取消编辑
    document.addEventListener('keydown',function handler(e){{
        if(e.key==='Escape'){{
            var taEl=document.getElementById('inline-textarea-{messageIndex}');
            if(taEl && document.activeElement===taEl){{
                window.__editMessageCancel({messageIndex});
                document.removeEventListener('keydown',handler);
            }}
        }}
    }});

    window.__scrollToBottom('smooth');
}})();";
        }

        /// <summary>
        /// 构建恢复用户消息正文的 JS 脚本（取消内联编辑时使用）。
        /// </summary>
        public static string BuildRestoreMessageJs(int messageIndex, string originalContent)
        {
            // 正文由 C# 侧预生成：与用户消息首次渲染复用同一条着色路径，
            // 否则「取消编辑」重建 innerHTML 后 @ / token 的蓝色 span 会丢失。
            // 转义顺序必须是先生成含 <span> 的 HTML、再做 JS 字符串转义，
            // 绝不能把 <span> 本身丢进 HTML 转义流程。
            string escapedBodyHtml = EscapeJsString(BuildUserMessageHtmlWithMentions(originalContent));

            return $@"
(function(){{
    // ── 以编辑按钮为锚点定位，不依赖全局 msg-body-{{messageIndex}} ID ──
    var editBtn=document.getElementById('edit-btn-{messageIndex}');
    if(!editBtn)return;

    var msgBubble=editBtn.closest('.msg-bubble');
    if(!msgBubble)return;
    var msgBody=msgBubble.querySelector('.msg-content');
    if(!msgBody)return;

    // 移除内联编辑区
    var editArea=msgBubble.querySelector('.inline-edit-area');
    if(editArea)editArea.remove();

    // 恢复原始正文（HTML 已由宿主预生成，内含 @ / 着色 span）
    msgBody.innerHTML={escapedBodyHtml};

    // 恢复编辑按钮
    editBtn.style.display='';
}})();";
        }

        #endregion

        #region Private Methods - Message HTML Builders

        /// <summary>
        /// 解析用户消息的图片缩略图 data URI（含文件名与路径，三者一一对齐）。
        /// <para>
        /// 缩略图 base64 不落盘（树写盘时排除了 <see cref="ChatMessage.AttachedImageDataUris"/>），
        /// 加载历史后为空；此时按 <see cref="ChatMessage.AttachedImagePaths"/> 现场生成缩略图，
        /// 全部生成成功时写回内存缓存供后续渲染复用（仍不落盘）。
        /// </para>
        /// </summary>
        /// <param name="msg">用户消息。</param>
        /// <returns>对齐后的 (DataUris, FileNames, Paths)；无图片时三项均为 null。</returns>
        internal static (List<string>? DataUris, List<string>? FileNames, List<string>? Paths) ResolveUserImageThumbnails(ChatMessage msg)
        {
            if (msg.AttachedImageDataUris.Count > 0)
            {
                return (
                    msg.AttachedImageDataUris,
                    msg.AttachedImageFileNames.Count > 0 ? msg.AttachedImageFileNames : null,
                    msg.AttachedImagePaths.Count > 0 ? msg.AttachedImagePaths : null);
            }

            if (msg.AttachedImagePaths.Count == 0)
                return (null, null, null);

            var dataUris = new List<string>(msg.AttachedImagePaths.Count);
            var fileNames = new List<string>(msg.AttachedImagePaths.Count);
            var paths = new List<string>(msg.AttachedImagePaths.Count);
            for (int i = 0; i < msg.AttachedImagePaths.Count; i++)
            {
                string path = msg.AttachedImagePaths[i];
                string? dataUri = LocalImageRef.TryBuildThumbnailDataUri(path);
                if (string.IsNullOrEmpty(dataUri))
                    continue;

                dataUris.Add(dataUri!);
                fileNames.Add(i < msg.AttachedImageFileNames.Count
                    ? msg.AttachedImageFileNames[i]
                    : Path.GetFileName(path));
                paths.Add(path);
            }

            if (dataUris.Count == 0)
                return (null, null, null);

            // 仅当全部图片都生成成功时才写回内存缓存，保证与 AttachedImageFileNames / AttachedImagePaths 下标对齐
            if (dataUris.Count == msg.AttachedImagePaths.Count)
                msg.AttachedImageDataUris = dataUris;

            return (dataUris, fileNames, paths);
        }

        private static void AppendUserMessageHtml(
            StringBuilder sb,
            string content,
            List<FileParseResult>? attachedFiles = null,
            int messageIndex = -1,
            List<string>? attachedImageDataUris = null,
            List<string>? attachedImageFileNames = null,
            List<string>? attachedImagePaths = null)
        {
            // ── 编辑按钮（仅在有索引时渲染） ──
            string editBtnHtml = messageIndex >= 0
                ? $"<button id='edit-btn-{messageIndex}' class='msg-action-btn edit-btn' onclick='window.__editMessage({messageIndex})' title='{L["chat.html.editButtonTitle"]}'>{EscapeHtml(L["chat.html.editButton"])}</button>"
                : "";

            // ── 文件附件 ──
            // 图片已经通过 attached-images 渲染为缩略图时，不再重复显示“按需读取”文件标签。
            string fileBlocksHtml = BuildFileAttachmentHtml(
                FilterFileAttachmentsForThumbnails(
                    attachedFiles,
                    attachedImageFileNames,
                    attachedImagePaths));
            string imagePreviewHtml = BuildImageThumbnailHtml(
                attachedImageDataUris,
                attachedImageFileNames,
                attachedImagePaths);

            // ── 提取 @agent 路由前缀，渲染为彩色徽章 ──
            string cleanContent = content ?? string.Empty;
            string agentBadgeHtml = "";
            if (cleanContent.StartsWith("@"))
            {
                int firstSpace = cleanContent.IndexOf(' ');
                if (firstSpace > 1)
                {
                    string agentPrefix = cleanContent.Substring(0, firstSpace);     // e.g. "@ask"
                    string agentName = agentPrefix.Substring(1);                    // e.g. "ask"
                    cleanContent = cleanContent.Substring(firstSpace + 1).TrimStart();
                    agentBadgeHtml = $"<div class='agent-route-badge'> {System.Net.WebUtility.HtmlEncode(agentName)}</div>";
                }
            }

            // 用户消息正文需要给 @ / token 着色：先按未转义文本分词，再逐段转义拼接，
            // 既保证转义结果不被破坏，也不会引入 XSS
            string body = BuildUserMessageHtmlWithMentions(cleanContent.Trim());

            // ── 气泡 + 头像水平对齐（无标签）
            sb.Append("<div class='msg-wrapper user'>");
            sb.Append("<div class='msg-bubble user'>");
            // 蓝色气泡必须包住附件缩略图和正文；编辑按钮保留在气泡外。
            sb.Append("<div class='user-message-bubble'>");
            sb.Append(fileBlocksHtml);
            sb.Append(imagePreviewHtml);
            sb.Append(agentBadgeHtml);
            sb.Append($"<div class='msg-content' id='msg-body-{messageIndex}'>{body}</div>");
            sb.Append("</div>");
            sb.Append(editBtnHtml);
            sb.Append("</div>");
            sb.Append("<div class='msg-avatar user'>U</div>");
            sb.Append("</div>");
        }

        /// <summary>
        /// 把用户消息原文转义为 HTML，并把 @ / 提及 token 包裹为蓝色 span。
        /// 先对未转义文本分词（保证索引正确），再按区间切分、逐段转义，
        /// 因此不会破坏转义结果、不会产生嵌套标签、不引入 XSS。
        /// </summary>
        /// <param name="rawText">用户消息原始文本（未转义）。</param>
        /// <returns>可直接嵌入气泡容器的安全 HTML 片段。</returns>
        private static string BuildUserMessageHtmlWithMentions(string rawText)
        {
            if (string.IsNullOrEmpty(rawText))
                return string.Empty;

            var tokens = MentionTokenizer.FindTokens(rawText);

            // 无命中时直接复用既有转义（含 \n → <br>），保证输出与旧实现逐字符一致
            if (tokens.Count == 0)
                return EscapeHtmlWithBreaks(rawText);

            var sb = new StringBuilder(rawText.Length + tokens.Count * 48);

            var cursor = 0;
            foreach (var token in tokens)
            {
                // 普通段：原样转义，不加包裹
                if (token.Start > cursor)
                    sb.Append(EscapeHtmlWithBreaks(rawText.Substring(cursor, token.Start - cursor)));

                // 提及段：类名区分 Agent 与 Skill，具体配色由主题 CSS 提供
                var kindClass = token.Kind == MentionTokenKind.Agent ? "mention-agent" : "mention-skill";
                sb.Append("<span class=\"mention ").Append(kindClass).Append("\">");
                sb.Append(EscapeHtmlWithBreaks(rawText.Substring(token.Start, token.Length)));
                sb.Append("</span>");

                cursor = token.End;
            }

            // 末尾剩余的普通文本
            if (cursor < rawText.Length)
                sb.Append(EscapeHtmlWithBreaks(rawText.Substring(cursor)));

            return sb.ToString();
        }

        /// <summary>
        /// 构建图片附件缩略图 HTML，直接在用户气泡中显示。
        /// </summary>
        private static string BuildImageThumbnailHtml(
            IReadOnlyList<string>? dataUris,
            IReadOnlyList<string>? fileNames,
            IReadOnlyList<string>? filePaths)
        {
            if (dataUris == null || dataUris.Count == 0)
                return string.Empty;

            var p = Palette;
            var sb = new StringBuilder();
            sb.Append("<div class='attached-images' style='display:flex;flex-wrap:wrap;gap:6px;margin-bottom:6px'>");
            for (int i = 0; i < dataUris.Count; i++)
            {
                string name = i < (fileNames?.Count ?? 0)
                    ? fileNames![i]
                    : string.Empty;
                string escapedName = System.Net.WebUtility.HtmlEncode(name);
                string escapedSrc = System.Net.WebUtility.HtmlEncode(dataUris[i]);
                string path = i < (filePaths?.Count ?? 0)
                    ? filePaths![i]
                    : string.Empty;
                string escapedPath = System.Net.WebUtility.HtmlEncode(path);
                // 按原始宽高比缩放（不裁剪、不变形）：固定高度、宽度自适应，超宽图用 max-width 限幅，
                // object-fit:contain 保证即使被 max-width 截住也只留白不拉伸。
                sb.Append($"<img class='attached-image-thumb' src=\"{escapedSrc}\" alt=\"{escapedName}\" title=\"{escapedName}\" data-path=\"{escapedPath}\" style=\"height:96px;width:auto;max-width:200px;object-fit:contain;border-radius:4px;border:1px solid {p.Accent};cursor:pointer\" onclick=\"window.__openAttachment(this.getAttribute('data-path'))\" />");
            }
            sb.Append("</div>");
            return sb.ToString();
        }

        /// <summary>
        /// 过滤已经由缩略图展示的图片附件，避免同一图片同时出现文件标签和缩略图。
        /// 只按路径或文件名匹配，不影响普通文件、PDF 或尚未生成缩略图的图片。
        /// </summary>
        private static List<FileParseResult>? FilterFileAttachmentsForThumbnails(
            List<FileParseResult>? attachedFiles,
            IReadOnlyList<string>? imageFileNames,
            IReadOnlyList<string>? imagePaths)
        {
            if (attachedFiles == null || attachedFiles.Count == 0)
                return null;

            var thumbnailPaths = new HashSet<string>(
                (imagePaths ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)),
                StringComparer.OrdinalIgnoreCase);
            var thumbnailNames = new HashSet<string>(
                (imageFileNames ?? Array.Empty<string>()).Where(n => !string.IsNullOrWhiteSpace(n)),
                StringComparer.OrdinalIgnoreCase);

            if (thumbnailPaths.Count == 0 && thumbnailNames.Count == 0)
                return attachedFiles;

            var filtered = attachedFiles.Where(file =>
            {
                string extension = string.IsNullOrWhiteSpace(file.FileExtension)
                    ? Path.GetExtension(file.FileName)
                    : file.FileExtension;
                if (!IsImageExtension(extension))
                    return true;

                bool hasThumbnail = (!string.IsNullOrWhiteSpace(file.FilePath)
                        && thumbnailPaths.Contains(file.FilePath))
                    || (!string.IsNullOrWhiteSpace(file.FileName)
                        && thumbnailNames.Contains(file.FileName));
                return !hasThumbnail;
            }).ToList();

            return filtered.Count > 0 ? filtered : null;
        }

        /// <summary>
        /// 构建文件附件 HTML（提取为独立方法，供用户消息和增量追加复用）。
        /// </summary>
        private static string BuildFileAttachmentHtml(List<FileParseResult>? attachedFiles)
        {
            if (attachedFiles == null || attachedFiles.Count == 0)
                return string.Empty;

            var blocks = new StringBuilder();
            blocks.Append("<div style='margin-bottom:6px;text-align:left'>");
            foreach (var file in attachedFiles)
            {
                string escapedFileName = System.Net.WebUtility.HtmlEncode(file.FileName);
                if (!file.Success)
                {
                    string errorMsg = System.Net.WebUtility.HtmlEncode(file.Error ?? L["chat.html.fileParseFailed"]);
                    blocks.Append("<div style='display:inline-block;background:#5c1a1a;color:#e07878;padding:2px 8px;border-radius:3px;font-size:10px;margin:2px'> ");
                    blocks.Append(escapedFileName).Append(" — ").Append(errorMsg);
                    blocks.Append("</div>");
                    continue;
                }

                bool isImage = IsImageExtension(file.FileExtension);
                bool isPdf = string.Equals(file.FileExtension, ".pdf", StringComparison.OrdinalIgnoreCase);
                if (string.IsNullOrEmpty(file.Content))
                {
                    string referenceIcon = isImage ? "🖼️" : isPdf ? "📄" : "📎";
                    string escapedPath = System.Net.WebUtility.HtmlEncode(file.FilePath ?? string.Empty);
                    blocks.Append($"<span class='file-attachment-reference' data-path=\"{escapedPath}\" title=\"{escapedPath}\" onclick=\"window.__openAttachment(this.getAttribute('data-path'))\" style='display:inline-block;cursor:pointer;background:#1f2937;color:#9cdcfe;border:1px solid #4b5563;border-radius:4px;padding:3px 8px;font-size:11px;margin:2px'>{referenceIcon} {escapedFileName} <span style='color:#9ca3af;font-size:9px'>({System.Net.WebUtility.HtmlEncode(L["chat.html.fileReadOnDemand"])})</span></span>");
                    continue;
                }

                string lang = isImage ? string.Empty : GetLanguageFromExtension(file.FileExtension);
                string borderColor = isImage ? "#6b3fa0" : isPdf ? "#8b4513" : "#3a5a3a";
                string bgColor = isImage ? "#1a1a2e" : isPdf ? "#1e150a" : "#1a2e1a";
                string summaryColor = isImage ? "#b98eff" : isPdf ? "#d4a76a" : "#7ec87e";
                string icon = isImage ? "🖼️" : isPdf ? "📄" : "📎";
                string tag = isImage ? "OCR" : isPdf ? "PDF" : (file.Truncated ? L["chat.html.fileTruncated"] : "");

                string escapedContent = System.Net.WebUtility.HtmlEncode(
                    (file.Truncated && file.TruncationNote != null
                        ? file.TruncationNote + "\n\n" + file.Content
                        : file.Content) ?? string.Empty);

                blocks.Append($"<details class='file-attachment' style='margin-bottom:3px;border:1px solid {borderColor};border-radius:4px;background:{bgColor};overflow:hidden'>");
                blocks.Append($"<summary style='cursor:pointer;padding:3px 8px;color:{summaryColor};font-size:11px;font-weight:600;list-style:none'>{icon} {escapedFileName}");
                if (!string.IsNullOrEmpty(tag))
                    blocks.Append($" <span style='color:#c8a84e;font-size:9px'>({tag})</span>");
                blocks.Append("</summary>");
                blocks.Append("<div style='padding:4px 8px;max-height:300px;overflow-y:auto'><pre style='margin:0;background:transparent;border:none;font-size:10px;line-height:1.3;max-height:280px'>");
                if (!string.IsNullOrEmpty(lang))
                    blocks.Append($"<code class='language-{lang}'>");
                blocks.Append(escapedContent);
                if (!string.IsNullOrEmpty(lang))
                    blocks.Append("</code>");
                blocks.Append("</pre></div></details>");
            }
            blocks.Append("</div>");
            return blocks.ToString();
        }

        /// <summary>
        /// 构建分支导航 HTML（根据 ForkReason 决定放在用户/助手气泡下）。
        /// </summary>
        public static string BuildBranchNavHtml(ChatMessage msg, int msgIndex)
        {
            if (msg == null || msg.SiblingCount <= 1) return "";

            int curIdx = msg.SiblingIndex;
            bool isFirst = curIdx <= 1;
            bool isLast = curIdx >= msg.SiblingCount;
            string nodeId = System.Net.WebUtility.HtmlEncode(msg.NodeId ?? "");

            string prevTitle = L["chat.html.branchPrev"];
            string branchLabel = string.Format(L["chat.html.branchLabel"], curIdx, msg.SiblingCount);
            string nextTitle = L["chat.html.branchNext"];

            return
                $"<div class='branch-nav'>" +
                $"<button class='branch-nav-btn' onclick='window.__navigateBranch(\"{nodeId}\",-1)' title='{prevTitle}' {(isFirst ? "disabled" : "")}>&#8249;</button>" +
                $"<span class='branch-nav-label'>{branchLabel}</span>" +
                $"<button class='branch-nav-btn' onclick='window.__navigateBranch(\"{nodeId}\",1)' title='{nextTitle}' {(isLast ? "disabled" : "")}>&#8250;</button>" +
                $"</div>";
        }

        private static void AppendAssistantMessageHtml(
            StringBuilder sb, ChatMessage msg, int idx, string branchNavHtml = "")
        {
            // ── 过程内容（Agent 时间线）与最终总结分开渲染：
            //    时间线平铺常显，最终总结排在其后 ──
            string timelineContent = (msg.TimelineContent ?? string.Empty).Trim();
            // ── 时间线非空即渲染过程块 ──
            // IsProcessMessage 可能因历史数据或会话切换恢复而缺失；若此时按 false 处理，
            // 「时间线 + 正文」会被整体交给 Markdown 渲染，⟦think⟧ 标记与工具调用行裸露在气泡里。
            // 时间线本身即为过程存在的直接证据，不能只依赖语义标记。
            bool hasProcessPanel = timelineContent.Length > 0;

            // 复制/重试按钮与 data-raw-content 使用「过程 + 总结」的完整文本，保持原有语义
            string displayContent = BuildAssistantDisplayContent(msg.TimelineContent, msg.Content);

            string bodyHtml;
            bool isStreaming = msg.IsStreaming;

            if (hasProcessPanel)
            {
                string processHtml = RenderTimelineHtml(timelineContent);
                string finalHtml = string.IsNullOrWhiteSpace(msg.Content)
                    ? string.Empty
                    : msg.IsHtml ? msg.Content : RenderMarkdownToHtml(msg.Content);

                // 过程内容平铺常显，与流式终态路径（BuildStreamEndJson）保持同一结构
                bodyHtml = RenderTurnProcessPanelHtml(processHtml, msg.TurnDurationSeconds, isRunning: isStreaming)
                    + finalHtml;
            }
            else
            {
                if (!string.IsNullOrEmpty(displayContent))
                {
                    if (msg.IsHtml && string.IsNullOrWhiteSpace(msg.TimelineContent))
                        bodyHtml = msg.Content;
                    else
                        bodyHtml = RenderMarkdownToHtml(displayContent);
                }
                else if (isStreaming)
                {
                    bodyHtml = $"<span style='color:{Palette.MutedText};font-style:italic'>Thinking…</span>";
                }
                else
                {
                    bodyHtml = string.Empty;
                }
            }

            string retryBtnHtml = !isStreaming && !msg.IsHtml
                ? $"<button id='retry-btn-{idx}' class='msg-action-btn retry-btn' onclick='window.__retryMessage({idx})' title='{L["chat.html.retryButtonTitle"]}'>{EscapeHtml(L["chat.html.retryButton"])}</button>"
                : "";

            string copyBtnHtml = !isStreaming && !string.IsNullOrEmpty(displayContent)
                ? $"<button id='copy-btn-{idx}' class='msg-action-btn copy-msg-btn' onclick='window.__copyMessage({idx})' title='{L["chat.html.copyButtonTitle"]}' data-copy-label='{EscapeHtml(L["chat.html.copyButton"])}' data-copied-label='{EscapeHtml(L["chat.html.copySuccessButton"])}'>{EscapeHtml(L["chat.html.copyButton"])}</button>"
                : "";

            // ── 分支导航随助手消息的操作行渲染（与复制/重试按钮同一行）──

            // Copilot Chat 风格：左对齐，AI 标签
            sb.Append($"<div id='msg-{idx}' class='msg-wrapper ai'>");
            sb.Append("<div class='msg-avatar ai'>D</div>");
            sb.Append("<div class='msg-bubble ai'>");
            sb.Append("<div class='msg-role-label ai'>DeepSeek</div>");
            // ── 内嵌原始 Markdown 内容（`data-raw-content`），供复制按钮读取 ──
            string encodedRawContent = System.Net.WebUtility.HtmlEncode(displayContent);
            // footer 拼在 .msg-content 内部，容器结构由 BuildFooterContainerHtml 统一提供。
            sb.Append($"<div class='msg-content' id='msg-body-{idx}' data-raw-content='{encodedRawContent}'>{bodyHtml}{BuildFooterContainerHtml(msg.CacheFooterHtml)}</div>");
            // ── 统一 action 行：flex 容器保证重来/复制按钮水平对齐、尺寸一致 ──
            if (retryBtnHtml.Length > 0 || copyBtnHtml.Length > 0 || branchNavHtml.Length > 0)
            {
                sb.Append("<div class='msg-actions-row'>");
                sb.Append(branchNavHtml);
                sb.Append(retryBtnHtml);
                sb.Append(copyBtnHtml);
                sb.Append("</div>");
            }
            sb.Append("</div>");  // closes msg-bubble
            sb.Append("</div>");  // closes msg-wrapper
        }

        /// <summary>
        /// 构建一轮 Agent 任务的「过程折叠块」HTML：默认收起，
        /// 摘要行由前端填充实时用时与最新一行内容，对话结束后改写为「已完成，用时 xxx」。
        /// 内层思考片段各自保留折叠，形成「外层过程折叠 + 内层思考折叠」两层结构。
        /// </summary>
        /// <param name="processHtml">已完成 Markdown 渲染的过程内容 HTML（工具调用、中间文本、工具返回）。</param>
        /// <param name="turnDurationSeconds">
        /// 本轮耗时（秒）。大于 0 时摘要行输出「已完成，用时 xx s」；为 0 时退化为
        /// 只有「已完成」——历史会话没有该字段，属于正常降级。
        /// </param>
        /// <param name="isRunning">
        /// 本轮是否仍在执行。为 true 时摘要行输出「进行中」而不是完成态：
        /// 切回正在执行的会话时静态重建也会走到这里，不区分就会提前显示「已完成」。
        /// </param>
        /// <returns>过程折叠块的 HTML 片段。</returns>
        private static string RenderTurnProcessPanelHtml(string processHtml, int turnDurationSeconds = 0,
            bool isRunning = false)
        {
            // 不输出 open 属性即默认收起，由浏览器按 details 语义维护折叠态。
            // 摘要行按执行状态取值：仍在执行时显示「进行中」（前端计时器随后会接管为「用时 xx s」），
            // 否则预填完成态——耗时已随消息持久化，重启后仍能显示「已完成，用时 xx s」；
            // 旧会话没有耗时字段时只显示「已完成」，避免出现「用时 0s」。
            // .turn-process-latest 仍留空，由前端按需填充滚动的最新一行内容。
            string stateText = isRunning
                ? L["chat.html.turnProcessRunningShort"]
                : turnDurationSeconds > 0
                    ? string.Format(L["chat.html.turnProcessCompleted"], turnDurationSeconds + "s")
                    : L["chat.html.turnProcessCompletedShort"];
            stateText = EscapeHtml(stateText);
            return "<details class='turn-process'>" +
                   "<summary><span class='turn-process-state'>" + stateText + "</span>" +
                   "<span class='turn-process-latest'></span></summary>" +
                   "<div class='turn-process-body'>" + processHtml + "</div>" +
                   "</details>";
        }

        /// <summary>
        /// 构建思考正文的 HTML（纯文本转义 + 换行转 &lt;br&gt;），供 think-line 折叠块使用。
        /// </summary>
        private static string RenderReasoningContentHtml(string reasoningContent)
        {
            if (string.IsNullOrWhiteSpace(reasoningContent)) return string.Empty;
            string escaped = System.Net.WebUtility.HtmlEncode(reasoningContent);
            return escaped.Replace("\n", "<br>");
        }

        /// <summary>思考片段起始标记。</summary>
        /// <remarks>
        /// 时间线以纯 Markdown 承载，而管道已调用 Markdig 的 DisableHtml()，
        /// 原始 &lt;details&gt; 会被转义成文本，因此思考片段改用不可能自然出现在正文里的
        /// 包裹符，由 <see cref="RenderTimelineHtml"/> 在渲染前切分。
        /// </remarks>
        internal const string ThinkSegmentOpen = "⟦think⟧";

        /// <summary>思考片段结束标记。</summary>
        internal const string ThinkSegmentClose = "⟦/think⟧";

        /// <summary>
        /// 渲染 Agent 执行时间线的 HTML：把思考片段转成默认折叠的单行折叠块，
        /// 其余内容照常走 Markdown 渲染，最终按原文出现顺序拼接。
        /// </summary>
        /// <param name="timelineMarkdown">
        /// 时间线文本；思考片段由 <see cref="ThinkSegmentOpen"/> 与 <see cref="ThinkSegmentClose"/> 包裹。
        /// </param>
        /// <returns>按发生顺序拼接的 HTML 片段；输入为空时返回空字符串。</returns>
        internal static string RenderTimelineHtml(string? timelineMarkdown)
        {
            if (string.IsNullOrWhiteSpace(timelineMarkdown)) return string.Empty;

            // 入口统一剥离零宽字符：不含思考标记的时间线会整段交给 Markdown 渲染，
            // 段内判断拦不住它，必须在源头清理，否则零宽字符会混进输出形成空块。
            string timeline = StripInvisibleChars(timelineMarkdown);
            var sb = new StringBuilder(timeline.Length + 128);
            int cursor = 0;

            while (cursor < timeline.Length)
            {
                int openIdx = timeline.IndexOf(ThinkSegmentOpen, cursor, StringComparison.Ordinal);
                if (openIdx < 0)
                {
                    // 剩余部分没有思考片段，整段按 Markdown 收尾
                    AppendRenderedHtml(sb, RenderMarkdownToHtml(timeline.Substring(cursor)));
                    break;
                }

                // 标记之前的普通内容照常渲染；标记本身不属于正文，必须切掉不能漏进输出
                string plain = timeline.Substring(cursor, openIdx - cursor);
                // 先剥离零宽字符再判空：否则不可见片段会被当成有内容，渲染成空块占位
                if (!string.IsNullOrWhiteSpace(StripInvisibleChars(plain))) AppendRenderedHtml(sb, RenderMarkdownToHtml(plain));

                int bodyStart = openIdx + ThinkSegmentOpen.Length;
                int closeIdx = timeline.IndexOf(ThinkSegmentClose, bodyStart, StringComparison.Ordinal);
                if (closeIdx < 0)
                {
                    // 结束标记缺失（流式中途截断）：余下内容整体当思考正文，
                    // 否则标记文本会原样显示在界面上
                    AppendRenderedHtml(sb, RenderThinkLineHtml(timeline.Substring(bodyStart)));
                    cursor = timeline.Length;
                    break;
                }

                AppendRenderedHtml(sb, RenderThinkLineHtml(timeline.Substring(bodyStart, closeIdx - bodyStart)));
                cursor = closeIdx + ThinkSegmentClose.Length;
            }

            return sb.ToString();
        }

        /// <summary>
        /// 构建单条思考片段的 HTML：折叠态由 details 原生维护，摘要行显示该片段的第一行内容，
        /// 不输出「思考」等任何标签文字，不用框线，仅靠灰色斜体与正文区分。
        /// </summary>
        /// <param name="thinkContent">思考片段正文，可为多行。</param>
        /// <returns>折叠块 HTML；内容为空白时返回空字符串。</returns>
        private static string RenderThinkLineHtml(string? thinkContent)
        {
            string text = StripInvisibleChars(thinkContent).Trim();
            if (text.Length == 0) return string.Empty;

            // 不输出 open 属性即默认折叠；摘要行取首行——片段已定稿，
            // 用开头一句概括这段在想什么，超长由 CSS 单行省略。
            return "<details class='think-line'>" +
                   "<summary><span class='think-latest'>" + EscapeHtml(GetFirstNonEmptyLine(text)) + "</span></summary>" +
                   "<div class='think-full'>" + RenderReasoningContentHtml(text) + "</div>" +
                   "</details>";
        }

        /// <summary>
        /// 取出文本中第一个非空行，供折叠态摘要行显示该段思考的开头内容。
        /// </summary>
        /// <remarks>
        /// 定稿后的思考片段用首行概括「这段在想什么」；思考进行中的滚动末行由
        /// Resources/Chat/Js/retry-edit.js 的 _applyThinkContent 单独维护，二者语义不同。
        /// </remarks>
        /// <param name="text">思考正文。</param>
        /// <returns>第一个非空行（已去除首尾空白）；全为空白行时返回空字符串。</returns>
        private static string GetFirstNonEmptyLine(string text)
        {
            string[] lines = text.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length > 0) return line;
            }
            return string.Empty;
        }

        /// <summary>
        /// 追加已渲染的 HTML 片段，跳过空串与纯空白结果。
        /// </summary>
        /// <param name="sb">目标缓冲区，不能为 null。</param>
        /// <param name="html">已渲染的 HTML，可为 null。</param>
        private static void AppendRenderedHtml(StringBuilder sb, string? html)
        {
            if (!string.IsNullOrWhiteSpace(html)) sb.Append(html);
        }

        /// <summary>
        /// 剥离文本中的零宽与不可见格式字符。
        /// <para>
        /// <c>string.IsNullOrWhiteSpace</c> 不识别 U+200B / U+FEFF 这类 Cf 类字符，
        /// 含它们的片段会被误判为「有内容」，最终渲染成无文字但占高度的空块。
        /// </para>
        /// </summary>
        /// <param name="text">待清理的文本，可为 null。</param>
        /// <returns>移除零宽字符后的文本；输入为 null 时返回空字符串。</returns>
        private static string StripInvisibleChars(string? text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return text
                .Replace("\u200B", string.Empty)  // 零宽空格
                .Replace("\u200C", string.Empty)  // 零宽非连接符
                .Replace("\u200D", string.Empty)  // 零宽连接符
                .Replace("\uFEFF", string.Empty); // BOM / 零宽非断行空格
        }

        /// <summary>
        /// 根据文件扩展名获取 Markdown 代码块语言标识。
        /// </summary>
        private static string GetLanguageFromExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension)) return string.Empty;

            return extension.ToLowerInvariant() switch
            {
                ".py" => "python",
                ".cs" => "csharp",
                ".cpp" or ".cc" or ".cxx" or ".c" or ".h" or ".hpp" => "cpp",
                ".java" => "java",
                ".js" or ".jsx" => "javascript",
                ".ts" or ".tsx" => "typescript",
                ".html" or ".htm" => "html",
                ".css" => "css",
                ".xml" or ".xaml" or ".axml" => "xml",
                ".json" => "json",
                ".yaml" or ".yml" => "yaml",
                ".md" => "markdown",
                ".sql" => "sql",
                ".php" => "php",
                ".rb" => "ruby",
                ".go" => "go",
                ".rs" => "rust",
                ".swift" => "swift",
                ".kt" => "kotlin",
                ".scala" => "scala",
                ".lua" => "lua",
                ".sh" or ".bash" => "bash",
                ".ps1" => "powershell",
                ".bat" => "batch",
                ".ini" or ".cfg" or ".conf" or ".editorconfig" => "ini",
                ".r" => "r",
                ".dockerfile" => "dockerfile",
                ".cmake" => "cmake",
                ".proto" => "protobuf",
                ".pdf" => "text",
                _ => string.Empty,
            };
        }

        /// <summary>
        /// 判断文件扩展名是否为图像格式（需要 OCR 处理）。
        /// </summary>
        private static bool IsImageExtension(string extension)
        {
            if (string.IsNullOrWhiteSpace(extension)) return false;

            return extension.ToLowerInvariant() switch
            {
                ".png" or ".jpg" or ".jpeg" or ".bmp" or ".gif" or ".tiff" or ".tif" or ".webp" => true,
                _ => false,
            };
        }

        /// <summary>
        /// 将 Markdown 文本渲染为 HTML（使用 Markdig）。公开方法，供外部调用。
        /// </summary>
        public static string RenderMarkdownToHtml(string markdown)
        {
            if (string.IsNullOrEmpty(markdown)) return string.Empty;

            try
            {
                string htmlContent;

                // ── 兼容 LaTeX 数学公式分隔符：\(...\) → $...$，\[...\] → $$...$$ ──
                // Markdig 的 UseMathematics() 仅识别 $ 分隔符，
                // 但 AI 模型通常输出 LaTeX 标准的 \(\) 和 \[\] 语法。
                string processedMarkdown = Regex.Replace(markdown ?? string.Empty,
                    @"\\\((.+?)\\\)", @"$$$1$$", RegexOptions.Singleline);
                processedMarkdown = Regex.Replace(processedMarkdown,
                    @"\\\[(.+?)\\\]", @"$$$$$1$$$$", RegexOptions.Singleline);

                htmlContent = RenderMarkdownCore(processedMarkdown);
                if (htmlContent == null)
                    return "<pre>" + System.Net.WebUtility.HtmlEncode(markdown) + "</pre>";

                // ── Mermaid 代码块后处理 ──
                htmlContent = Regex.Replace(htmlContent,
                    @"<pre\s+class=""mermaid[^""]*""[^>]*>(.*?)</pre>",
                    m => WrapMermaidCodeBlock(m.Groups[1].Value),
                    RegexOptions.Singleline);

                htmlContent = Regex.Replace(htmlContent,
                    @"<div class=""lang-mermaid[^""]*"">(.*?)</div>",
                    m => WrapMermaidCodeBlock(m.Groups[1].Value),
                    RegexOptions.Singleline);

                htmlContent = MermaidDiagramCodeBlockRegex.Replace(
                    htmlContent,
                    m => MermaidDiagramFenceLanguages.Contains(m.Groups["language"].Value)
                        ? WrapMermaidCodeBlock(m.Groups["content"].Value)
                        : m.Value);

                htmlContent = SvgCodeBlockRegex.Replace(htmlContent, match =>
                {
                    string svg = System.Net.WebUtility.HtmlDecode(match.Groups["content"].Value).Trim();
                    return TryBuildSvgDiagramPreview(svg, out string previewHtml)
                        ? previewHtml
                        : match.Value;
                });

                // ── 移除末尾多余的 <br /> ──
                if (htmlContent.EndsWith("<br />"))
                    htmlContent = htmlContent.Substring(0, htmlContent.Length - 6);

                // ── XSS 防护：不区分大小写过滤 <script>、</script> 标签及内联事件处理器 ──
                // Markdig 已设置 DisableHtml()，此处为纵深防御
                htmlContent = ScriptTagRegex.Replace(htmlContent, "&lt;script ");
                htmlContent = ScriptCloseRegex.Replace(htmlContent, "&lt;/script&gt;");
                htmlContent = EventHandlerRegex.Replace(htmlContent, "data-xss-removed=");

                // ── 文件名/符号名可点击导航处理 ──
                htmlContent = MakeFileAndSymbolLinks(htmlContent);

                // ── 宽表格单独横向滚动，避免撑破消息气泡边界 ──
                htmlContent = MarkdownTableRegex.Replace(
                    htmlContent,
                    match => "<div class=\"table-scroll\">" + match.Value + "</div>");

                return htmlContent;
            }
            catch (Exception ex)
            {
                //  记录异常详情，便于排查哪种 Markdown 语法导致渲染失败
                Logger.Error($"[Markdown] RenderMarkdownToHtml 失败 (内容长度: {markdown?.Length ?? 0}): {ex.Message}", ex);

                // ── 降级：保留原始 Markdown 原文，方便用户复制后重试 ──
                return "<pre>" + System.Net.WebUtility.HtmlEncode(markdown ?? string.Empty) + "</pre>";
            }
        }

        private static string? RenderMarkdownCore(string markdown)
        {
            var pipeline = MarkdownPipeline;
            if (pipeline == null)
                return null;

            Match thinkMatch = Regex.Match(markdown,
                @"^<think>(?<content>.*)</think>(?<answer>.*)$",
                RegexOptions.Singleline | RegexOptions.IgnoreCase);

            if (!thinkMatch.Success)
                return Markdown.ToHtml(markdown, pipeline);

            // 与时间线思考片段统一渲染为默认折叠的单行块，避免旧会话残留旧式敞开面板
            string thinkBlock = RenderThinkLineHtml(thinkMatch.Groups["content"].Value);
            string answerHtml = Markdown.ToHtml(thinkMatch.Groups["answer"].Value, pipeline);
            return $"{thinkBlock}\n{answerHtml}";
        }

        private static string WrapMermaidCodeBlock(string inner)
        {
            int svgIdx = inner.IndexOf("<svg", StringComparison.Ordinal);
            if (svgIdx > 0) inner = inner.Substring(0, svgIdx).Trim();
            inner = System.Net.WebUtility.HtmlDecode(inner);
            inner = NormalizeXychartAxisSyntax(inner);
            string escaped = System.Net.WebUtility.HtmlEncode(inner);
            return $"<pre><code class=\"language-mermaid\">{escaped}</code></pre>";
        }

        /// <summary>
        /// Mermaid xychart-beta 的 x-axis 分类标签必须是带引号的字符串。
        /// 自动为模型常见的 [周一, 周二, ...] 写法补引号，避免图表回退成源码。
        /// </summary>
        internal static string NormalizeXychartAxisSyntax(string source)
        {
            if (string.IsNullOrWhiteSpace(source))
                return source;

            string trimmed = source.TrimStart().TrimStart('\uFEFF');
            if (!trimmed.StartsWith("xychart-beta", StringComparison.OrdinalIgnoreCase))
                return source;

            return XychartXAxisLineRegex.Replace(source, match =>
            {
                string labels = NormalizeXychartAxisLabels(match.Groups["labels"].Value);
                return match.Groups["prefix"].Value + "[" + labels + "]";
            });
        }

        private static string NormalizeXychartAxisLabels(string labels)
        {
            if (string.IsNullOrWhiteSpace(labels))
                return labels;

            var parts = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            char quoteChar = '\0';

            for (int i = 0; i < labels.Length; i++)
            {
                char c = labels[i];
                if ((c == '"' || c == '\'') && (i == 0 || labels[i - 1] != '\\'))
                {
                    if (!inQuotes)
                    {
                        inQuotes = true;
                        quoteChar = c;
                    }
                    else if (c == quoteChar)
                    {
                        inQuotes = false;
                    }
                }

                if (c == ',' && !inQuotes)
                {
                    parts.Add(current.ToString().Trim());
                    current.Clear();
                    continue;
                }

                current.Append(c);
            }

            parts.Add(current.ToString().Trim());

            var normalized = new StringBuilder(labels.Length + parts.Count * 2);
            for (int i = 0; i < parts.Count; i++)
            {
                if (i > 0) normalized.Append(", ");

                string label = parts[i];
                if (label.Length >= 2
                    && ((label[0] == '"' && label[label.Length - 1] == '"')
                        || (label[0] == '\'' && label[label.Length - 1] == '\'')))
                {
                    normalized.Append(label);
                }
                else
                {
                    normalized.Append('"')
                        .Append(label.Replace("\\", "\\\\").Replace("\"", "\\\""))
                        .Append('"');
                }
            }

            return normalized.ToString();
        }

        /// <summary>
        /// 将完整的 SVG 源码转换为安全的 <c>&lt;img&gt;</c> 预览。
        /// 只接受单根 &lt;svg&gt; XML；脚本、事件、foreignObject 与外部资源引用会被移除。
        /// </summary>
        internal static bool TryBuildSvgDiagramPreview(string? svg, out string html)
        {
            html = string.Empty;
            if (string.IsNullOrWhiteSpace(svg))
                return false;

            if (Encoding.UTF8.GetByteCount(svg) > MaxInlineSvgBytes)
                return false;

            try
            {
                var settings = new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                };

                var document = new XmlDocument { XmlResolver = null };
                using (var reader = XmlReader.Create(new StringReader(svg), settings))
                {
                    document.Load(reader);
                }

                XmlElement? root = document.DocumentElement;
                if (root == null
                    || !string.Equals(root.LocalName, "svg", StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(root.NamespaceURI)
                        && !string.Equals(root.NamespaceURI, SvgNamespace, StringComparison.Ordinal)))
                {
                    return false;
                }

                if (string.IsNullOrEmpty(root.NamespaceURI))
                    root.SetAttribute("xmlns", SvgNamespace);

                SanitizeSvgElement(root);

                string sanitized = document.OuterXml;
                string dataUri = "data:image/svg+xml;base64,"
                    + Convert.ToBase64String(Encoding.UTF8.GetBytes(sanitized));
                var palette = Palette;
                string saveLabel = System.Net.WebUtility.HtmlEncode(L["chat.html.svgSaveButton"]);
                string saveTip = System.Net.WebUtility.HtmlEncode(L["chat.html.svgSaveButtonTitle"]);
                string previewTip = System.Net.WebUtility.HtmlEncode(L["chat.html.svgPreviewTitle"]);
                string closeLabel = System.Net.WebUtility.HtmlEncode(L["chat.html.svgPreviewClose"]);
                html = "<div class='svg-diagram-preview' "
                    + $"style='margin:8px 0;padding:12px;background:{palette.CardBg};"
                    + $"border:1px solid {palette.CardBorder};border-radius:6px;overflow:auto;text-align:center'>"
                    + $"<img class='svg-preview-target' src='{dataUri}' alt='SVG diagram' "
                    + $"title='{previewTip}' role='button' tabindex='0' data-preview-close-label='{closeLabel}' "
                    + "style='display:block;max-width:100%;height:auto;min-width:120px;margin:0 auto' />"
                    + $"<button type='button' class='svg-save-button' title='{saveTip}' "
                    + $"style='background:{palette.SecondaryBtnBg};color:{palette.SecondaryBtnText};"
                    + $"border:1px solid {palette.SecondaryBtnBorder}'>{saveLabel}</button>"
                    + "</div>";
                return true;
            }
            catch (XmlException ex)
            {
                Logger.Debug($"[Markdown] SVG 代码块不是合法 XML，保留源码显示: {ex.Message}");
                return false;
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Markdown] SVG 代码块安全处理失败，保留源码显示: {ex.Message}");
                return false;
            }
        }

        private static void SanitizeSvgElement(XmlElement element)
        {
            var attributes = new List<XmlAttribute>(element.Attributes.Count);
            foreach (XmlAttribute attribute in element.Attributes)
                attributes.Add(attribute);

            foreach (XmlAttribute attribute in attributes)
            {
                string name = attribute.LocalName;
                if (name.StartsWith("on", StringComparison.OrdinalIgnoreCase))
                {
                    element.RemoveAttributeNode(attribute);
                    continue;
                }

                if (string.Equals(name, "href", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "src", StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsSafeSvgResourceReference(attribute.Value))
                        element.RemoveAttributeNode(attribute);
                    continue;
                }

                if (!IsSafeSvgCssValue(attribute.Value))
                    element.RemoveAttributeNode(attribute);
            }

            var children = new List<XmlNode>(element.ChildNodes.Count);
            foreach (XmlNode child in element.ChildNodes)
                children.Add(child);

            foreach (XmlNode child in children)
            {
                if (child is not XmlElement childElement)
                    continue;

                if (UnsafeSvgElementNames.Contains(childElement.LocalName))
                {
                    element.RemoveChild(childElement);
                    continue;
                }

                if (string.Equals(childElement.LocalName, "style", StringComparison.OrdinalIgnoreCase))
                {
                    if (!IsSafeSvgCssValue(childElement.InnerText))
                        element.RemoveChild(childElement);
                    continue;
                }

                SanitizeSvgElement(childElement);
            }
        }

        private static bool IsSafeSvgResourceReference(string? value)
        {
            string reference = (value ?? string.Empty).Trim();
            if (reference.Length == 0 || reference.StartsWith("#", StringComparison.Ordinal))
                return true;

            return reference.StartsWith("data:image/png;base64,", StringComparison.OrdinalIgnoreCase)
                || reference.StartsWith("data:image/jpeg;base64,", StringComparison.OrdinalIgnoreCase)
                || reference.StartsWith("data:image/gif;base64,", StringComparison.OrdinalIgnoreCase)
                || reference.StartsWith("data:image/webp;base64,", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSafeSvgCssValue(string? value)
        {
            string css = value ?? string.Empty;
            if (css.IndexOf("javascript:", StringComparison.OrdinalIgnoreCase) >= 0
                || css.IndexOf("vbscript:", StringComparison.OrdinalIgnoreCase) >= 0
                || css.IndexOf("expression(", StringComparison.OrdinalIgnoreCase) >= 0
                || css.IndexOf("@import", StringComparison.OrdinalIgnoreCase) >= 0
                || css.IndexOf("behavior:", StringComparison.OrdinalIgnoreCase) >= 0
                || css.IndexOf("-moz-binding", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            foreach (Match match in SvgCssUrlRegex.Matches(css))
            {
                string url = match.Groups["url"].Value.Trim().Trim('\'', '"').Trim();
                if (url.StartsWith("#", StringComparison.Ordinal))
                    continue;
                if (IsSafeSvgResourceReference(url))
                    continue;
                return false;
            }

            return true;
        }

        // 可点击导航的文件扩展名（源代码 + 文档/解决方案文件）
        private static readonly HashSet<string> SourceFileExtensions;

        static ChatHtmlService()
        {
            SourceFileExtensions = new HashSet<string>(SharedConstants.SourceFileExtensions, StringComparer.OrdinalIgnoreCase);
            foreach (var ext in SharedConstants.DocFileExtensions)
                SourceFileExtensions.Add(ext);
        }

        // PascalCase 标识符模式（类名/方法名/属性名）
        private static readonly Regex PascalCasePattern = new(
            @"^[A-Z][A-Za-z0-9_]{2,}$", RegexOptions.Compiled);

        // 下划线前缀标识符模式（私有字段：_fieldName）
        private static readonly Regex UnderscorePrefixPattern = new(
            @"^_[A-Za-z][A-Za-z0-9_]{2,}$", RegexOptions.Compiled);

        // 带括号的方法调用模式（MethodName() → 提取 MethodName）
        private static readonly Regex MethodCallSuffix = new(
            @"^([A-Z][A-Za-z0-9_]{2,})\(\)$", RegexOptions.Compiled);

        // 文件路径 + 可选行号/行范围后缀: file.cpp:123 或 file.cpp:123-456
        private static readonly Regex FileLineSuffixPattern = new(
            @"^(?<filepath>.+?\.(?<ext>[a-zA-Z0-9]+)):(?<line>\d+)(?:-(?<endline>\d+))?$",
            RegexOptions.Compiled);

        /// <summary>
        /// 后处理 HTML：将 <code> 中的文件名和符号名转为可点击的导航链接。
        /// 使用自定义 URI scheme vs-navigate:// 供 WebView2 NavigationStarting 拦截。
        /// </summary>
        private static string MakeFileAndSymbolLinks(string html)
        {
            // ── 匹配 <code>...</code> 标签（非代码块内的行内代码）──
            return Regex.Replace(html,
                @"<code>(.*?)</code>",
                match =>
                {
                    string inner = match.Groups[1].Value;
                    // 跳过空内容、过长内容，以及 <pre> 内部的 <code>（无语言标记的围栏代码块）
                    if (string.IsNullOrWhiteSpace(inner) || inner.Length > 120
                        || IsInsidePreTag(html, match.Index))
                        return match.Value;

                    // ── 检测 file:行号 模式（如 src/db_engine.cpp:368-429）──
                    var fileLineMatch = FileLineSuffixPattern.Match(inner);
                    string filePathCore = inner;
                    string? lineParam = null;
                    if (fileLineMatch.Success)
                    {
                        filePathCore = fileLineMatch.Groups["filepath"].Value;
                        string lineStr = fileLineMatch.Groups["line"].Value;
                        string? endLineStr = fileLineMatch.Groups["endline"].Success
                            ? fileLineMatch.Groups["endline"].Value : null;
                        lineParam = endLineStr != null ? $"{lineStr}-{endLineStr}" : lineStr;
                    }

                    // ── 检测文件名（支持带路径前缀如 src/db_engine.cpp）──
                    //  用安全方法提取扩展名，避免 Path.GetExtension 对含非法字符的文本抛 ArgumentException
                    string ext = SafeGetExtension(filePathCore);
                    if (string.IsNullOrEmpty(ext) || !SourceFileExtensions.Contains(ext))
                    {
                        // 不是源码文件 → 跳过文件链接检测，继续尝试符号名匹配
                        goto checkSymbol;
                    }

                    // 提取基础名（不含扩展名部分），同样避免 Path.GetFileNameWithoutExtension 抛异常
                    string baseName = filePathCore.EndsWith(ext, StringComparison.OrdinalIgnoreCase)
                        ? filePathCore.Substring(0, filePathCore.Length - ext.Length).TrimEnd('.')
                        : string.Empty;

                    if (!string.IsNullOrWhiteSpace(baseName))
                    {
                        string encodedName = Uri.EscapeDataString(filePathCore);
                        string safeInner = EscapeHtmlAttributeSafe(inner);
                        string title = L.Format("chat.html.fileLinkTitle", safeInner);
                        string lineQuery = lineParam != null ? $"&line={Uri.EscapeDataString(lineParam)}" : "";
                        return $"<code><a class=\"file-link\" href=\"vs-navigate://file?name={encodedName}{lineQuery}\" title=\"{title}\">{safeInner}</a></code>";
                    }

                checkSymbol:

                    // ── 检测符号名（PascalCase / _underscorePrefix / MethodName()）──
                    string symbolName = inner;

                    // 去除方法调用后缀 MethodName() → MethodName
                    var callMatch = MethodCallSuffix.Match(symbolName);
                    if (callMatch.Success)
                        symbolName = callMatch.Groups[1].Value;

                    bool isSymbol = PascalCasePattern.IsMatch(symbolName)
                                 || UnderscorePrefixPattern.IsMatch(symbolName);

                    if (isSymbol && symbolName.Length >= 3)
                    {
                        string encodedName = Uri.EscapeDataString(symbolName);
                        string safeInner = EscapeHtmlAttributeSafe(inner);
                        string title = L.Format("chat.html.symbolLinkTitle", symbolName);
                        return $"<code><a class=\"symbol-link\" href=\"vs-navigate://symbol?name={encodedName}\" title=\"{title}\">{safeInner}</a></code>";
                    }

                    return match.Value;
                },
                RegexOptions.Singleline);
        }
        /// <summary>
        /// 检查指定位置是否在 &lt;pre&gt; 标签内部（用于跳过代码块内的 &lt;code&gt;）。
        /// </summary>
        private static bool IsInsidePreTag(string html, int index)
        {
            string before = html.Substring(0, index);
            int lastPreOpen = before.LastIndexOf("<pre>", StringComparison.Ordinal);
            int lastPreClose = before.LastIndexOf("</pre>", StringComparison.Ordinal);
            return lastPreOpen > lastPreClose;
        }

        /// <summary>
        /// 安全提取文件扩展名（含点号，如 ".cs"）。
        /// 不同于 Path.GetExtension，本方法不验证路径合法性，直接基于字符串操作，
        /// 避免 Markdown 中非路径文本含非法字符时抛出 ArgumentException。
        /// </summary>
        private static string SafeGetExtension(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return string.Empty;

            // 从右向左查找最后一个 '.'，跳过路径分隔符之后的部分
            int lastDot = -1;
            for (int i = path.Length - 1; i >= 0; i--)
            {
                char c = path[i];
                if (c == '\\' || c == '/')
                    break; // 遇到路径分隔符，停止（扩展名应在文件名部分）
                if (c == '.')
                {
                    lastDot = i;
                    break;
                }
            }
            if (lastDot < 0) return string.Empty;

            string ext = path.Substring(lastDot);
            // 仅当扩展名看起来合理时才返回（字母/数字组成，长度 2-10）
            if (ext.Length < 2 || ext.Length > 10) return string.Empty;
            foreach (char c in ext)
            {
                if (!char.IsLetterOrDigit(c) && c != '.')
                    return string.Empty;
            }
            return ext;
        }

        #endregion

        #region Full Page Builder

        private static string WrapFullPage(string messagesHtml, bool hasStreamingMessage)
        {
            string autoScrollJs = hasStreamingMessage ? BuildAutoScrollJs() : "";
            bool isLight = ThemeService.Instance.IsLight;

            string htmlLang = LocalizationService.Instance.CurrentLanguage switch
            {
                "zh-CN" => "zh-CN",
                _ => "en"
            };

return "<!DOCTYPE html><html lang='" + htmlLang + "' data-theme='" + (isLight ? "light" : "dark") + "'><head><meta charset='UTF-8'>" +
       "<meta name='viewport' content='width=device-width,initial-scale=1'>" +
       "<style id='deepseek-page-style'>" + PageCss + "</style>" +
       // ── KaTeX / Highlight.js CSS 均为非阻塞加载（media='none' + onload 翻转）──
       // 关键：Chromium 中 <link rel='stylesheet'> 会阻塞其后所有 <script> 的执行，
       // 而 __pageReady__ 信号正是在 body 末尾的内联脚本中发送的。
       // 若 KaTeX CSS 采用阻塞式加载，CDN（cdnjs.cloudflare.com）缓慢时
       // 页面就绪信号会被网络拖慢 10~30 秒。media='none' 不匹配任何环境，
       // 既不阻塞渲染也不阻塞脚本执行，加载完成后翻转为 'all' 生效。
       "<link rel='stylesheet' href='" + KaTeXCdnCss +
       "' media='none' onload=\"if(this.media!=='all')this.media='all'\" />" +
       "<link id='deepseek-highlight-style' rel='stylesheet' href='" + HighlightJsCdnStyle +
       "' media='none' onload=\"if(this.media!=='all')this.media='all'\" />" +
       "</head><body>" +
       "<div id='chat-container'>" + messagesHtml + "</div>" +
       "<script>" +
       "var hljsScript=document.createElement('script');" +
       "hljsScript.src='" + HighlightJsCdnScript + "';" +
       "hljsScript.onload=function(){" +
       "  window.decorateCodeBlocks(document.getElementById('chat-container'));" +
       "};" +
       "document.head.appendChild(hljsScript);" +
       // ── KaTeX 加载：katex.js 加载完成后执行初始数学渲染 ──
       "var katexScript=document.createElement('script');" +
       "katexScript.src='" + KaTeXCdnScript + "';" +
       "katexScript.onload=function(){" +
       "  window.__renderMath(document.getElementById('chat-container'));" +
       "};" +
       "document.head.appendChild(katexScript);" +
       // ── Mermaid 加载：初始化并渲染初始图表 ──
       "var mermaidScript=document.createElement('script');" +
       "mermaidScript.src='" + MermaidCdnScript + "';" +
       "mermaidScript.onload=function(){" +
       "  mermaid.initialize({startOnLoad:false,theme:'" + (ThemeService.Instance.IsLight ? "default" : "dark") + "',securityLevel:'loose',suppressErrorRendering:true});" +
       "  window.__renderMermaid(document.getElementById('chat-container'));" +
       "};" +
       "document.head.appendChild(mermaidScript);" +
       BuildContextDebugLabelsJs() +
       BuildTurnProcessLabelsJs() +
       BuildDecorateCodeBlocksJsFunction() +
       BuildShiftScrollJs() +
       BuildVsShortcutForwardingJs() +
       autoScrollJs +
       BuildAppendMessageJsFunction() +
       BuildRetryEditJsFunctions() +
       BuildUserMessageRailJs() +
       BuildRenderMathJsFunction() +
       BuildRenderMermaidJsFunction() +
       "window.__wireSvgDiagramPreviews(document.getElementById('chat-container'));" +
       // ── 页面就绪信号 ──
       BuildDetoxEmojisJs() +
       "window.__pageReady=true;" +
       "if(window.chrome?.webview)window.chrome.webview.postMessage('__pageReady__');" +
       "setTimeout(function(){window.__scrollToBottom('auto');},100);" +
       "</script></body></html>";
        }

        #endregion

        #region Theme Update

        /// <summary>
        /// 页面只包含普通消息时，原地替换主题 CSS，避免整页 NavigateToString。
        /// 动态卡片和 Mermaid 含 C# 预生成的内联颜色/SVG，检测到时返回 false 由宿主整页重载。
        /// </summary>
        internal static string BuildApplyThemeInPlaceJs(string pageCss, bool isLight)
        {
            if (pageCss == null)
                throw new ArgumentNullException(nameof(pageCss));

            string cssJson = JsonSerializer.Serialize(pageCss);
            string theme = isLight ? "light" : "dark";
            string mermaidTheme = isLight ? "default" : "dark";
            string highlightCssJson = JsonSerializer.Serialize(
                ThemeService.GetHighlightJsCdnStyle(isLight));
            return "(function(){"
                + "var s=document.getElementById('deepseek-page-style');"
                + "if(!s||window.__pageReady!==true)return false;"
                + "var sensitive=document.querySelector("
                + "'[id^=\"agent-task-panel-\"],[id^=\"agent-permission-\"],"
                + "[id^=\"terminal-approval-\"],[id^=\"file-delete-confirm-\"],"
                + "#agent-questions,.handoff-btn,.mermaid');"
                + "if(sensitive)return false;"
                + "s.textContent=" + cssJson + ";"
                + "var hl=document.getElementById('deepseek-highlight-style');"
                + "if(hl)hl.href=" + highlightCssJson + ";"
                + "document.documentElement.setAttribute('data-theme','" + theme + "');"
                + "if(window.__applyCtxDebugTheme)window.__applyCtxDebugTheme();"
                + "try{if(window.mermaid&&mermaid.initialize){"
                + "mermaid.initialize({startOnLoad:false,theme:'" + mermaidTheme + "',"
                + "securityLevel:'loose',suppressErrorRendering:true});"
                + "}}catch(e){}"
                + "return true;"
                + "})();";
        }

        #endregion

        #region Agent UI Builders

        /// <summary>
        /// 构建 Agent 步骤流程管线 HTML（垂直管线布局）。
        /// 每个步骤是一个节点（编号圆圈 + 连接线），实时展示执行进度。
        /// </summary>
        public static string BuildAgentPlanHtml(AgentTaskPlan plan)
        {
            string pid = plan.PlanId;

            var sb = new StringBuilder();
            sb.Append($"<div class='agent-plan' id='agent-plan-{pid}'>");

            // ── 步骤管线节点（仅保留圆点 + 标题，最简风格）──
            for (int i = 0; i < plan.Steps.Count; i++)
            {
                var step = plan.Steps[i];
                bool isLast = i == plan.Steps.Count - 1;

                string statusClass = step.Status switch
                {
                    AgentStepStatus.Completed => "completed",
                    AgentStepStatus.InProgress => "in-progress",
                    AgentStepStatus.Failed => "failed",
                    AgentStepStatus.Skipped => "skipped",
                    AgentStepStatus.WaitingApproval => "waiting",
                    _ => "pending",
                };

                string bulletText = step.Status switch
                {
                    AgentStepStatus.Completed => "✓",
                    AgentStepStatus.InProgress => "",
                    AgentStepStatus.Failed => "✕",
                    AgentStepStatus.Skipped => "—",
                    AgentStepStatus.WaitingApproval => "?",
                    _ => step.Index.ToString(),
                };

                string lineClass = step.Status == AgentStepStatus.Completed ? "done"
                    : step.Status == AgentStepStatus.InProgress ? "active"
                    : "";

                sb.Append($"<div class='agent-step-node' id='agent-step-node-{pid}-{step.Index}'>");

                sb.Append("<div class='agent-step-bullet-wrap'>");
                sb.Append($"<div class='agent-step-bullet {statusClass}' id='agent-bullet-{pid}-{step.Index}'>{bulletText}</div>");
                if (!isLast)
                    sb.Append($"<div class='agent-step-line {lineClass}' id='agent-line-{pid}-{step.Index}'></div>");
                sb.Append("</div>");

                sb.Append("<div class='agent-step-content'>");
                sb.Append($"<span class='agent-step-title' id='agent-title-{pid}-{step.Index}'>{EscapeHtml(step.Title)}</span>");
                sb.Append("</div></div>");
            }

            sb.Append("</div>");
            return sb.ToString();
        }



        /// <summary>
        /// 构建移除指定审批 UI 元素的 JS 脚本。
        /// </summary>
        public static string BuildRemoveElementJs(string elementId)
        {
            return $"var p=document.getElementById({EscapeJsString(elementId)});if(p)p.remove();";
        }

        /// <summary>通用权限请求审批卡片的 DOM id 前缀。</summary>
        public const string PermissionCardIdPrefix = "agent-permission-";

        /// <summary>文件删除确认卡片的 DOM id 前缀。</summary>
        public const string FileDeleteCardIdPrefix = "file-delete-confirm-";

        /// <summary>终端命令审批卡片的 DOM id 前缀。</summary>
        public const string TerminalApprovalCardIdPrefix = "terminal-approval-";

        /// <summary>
        /// 按操作类型计算审批卡片的 DOM 元素 id（注入与移除两侧共用的唯一事实源）。
        /// </summary>
        /// <param name="request">审批请求。</param>
        /// <returns>卡片元素 id。</returns>
        public static string GetApprovalCardId(AgentPermissionRequest request)
        {
            return GetApprovalCardId(request?.ActionType, request?.RequestId ?? string.Empty);
        }

        /// <summary>
        /// 按操作类型与请求 ID 计算审批卡片的 DOM 元素 id。
        /// 操作类型分支必须与 <c>DeepSeekChatControl.OnAgentPermissionRequested</c> 的注入分支保持一致。
        /// </summary>
        /// <param name="actionType">操作类型（"file_delete" / "terminal_command" / 其他）。</param>
        /// <param name="requestId">请求 ID。</param>
        /// <returns>卡片元素 id。</returns>
        public static string GetApprovalCardId(string? actionType, string requestId)
        {
            string id = requestId ?? string.Empty;

            if (string.Equals(actionType, "file_delete", StringComparison.Ordinal))
                return FileDeleteCardIdPrefix + id;
            if (string.Equals(actionType, "terminal_command", StringComparison.Ordinal))
                return TerminalApprovalCardIdPrefix + id;

            return PermissionCardIdPrefix + id;
        }

        /// <summary>
        /// 构建权限请求 UI 的 JS 脚本（在聊天底部注入确认/拒绝按钮）。
        /// 显示：标题 → 目的（为什么）→ 操作描述（做什么）→ 内容预览 → 按钮
        /// </summary>
        public static string BuildPermissionRequestJs(AgentPermissionRequest request)
        {
            string cardId = PermissionCardIdPrefix + request.RequestId;
            string escapedCardId = EscapeJsString(cardId);
            string safeRequestId = EscapeHtmlAttribute(request.RequestId);
            var p = Palette;

            var cardHtml = new StringBuilder();
            cardHtml.Append($"<div style=\"color:{p.ApprovalTitleText};font-size:12px;font-weight:600;margin-bottom:6px\">")
                .Append(EscapeHtml(L["chat.html.permissionTitle"]))
                .Append("</div>");

            if (!string.IsNullOrWhiteSpace(request.Purpose))
            {
                cardHtml.Append($"<div style=\"color:{p.ApprovalHintText};font-size:11px;margin-bottom:4px;padding:6px 8px;background:{p.ApprovalHintBg};border-left:3px solid {p.ApprovalHintBorder};border-radius:4px\">")
                    .Append("<span style=\"font-weight:600\">")
                    .Append(EscapeHtml(L["chat.html.purposeLabel"]))
                    .Append("</span>")
                    .Append(EscapeHtml(request.Purpose))
                    .Append("</div>");
            }

            cardHtml.Append($"<div style=\"color:{p.Text};font-size:12px;margin-bottom:4px\">")
                .Append(EscapeHtml(request.Title))
                .Append("</div>");
            cardHtml.Append($"<pre style=\"background:{p.ApprovalCodeBg};color:{p.ApprovalCodeText};padding:8px;border-radius:4px;font-size:11px;margin:4px 0;max-height:60px;overflow-y:auto\">")
                .Append(EscapeHtml(request.Command))
                .Append("</pre>");

            if (!string.IsNullOrWhiteSpace(request.Detail))
            {
                cardHtml.Append("<details style=\"margin-top:8px\">")
                    .Append($"<summary style=\"color:{p.ApprovalTitleText};font-size:11px;cursor:pointer\">")
                    .Append(EscapeHtml(L["chat.html.changePreview"]))
                    .Append("</summary>")
                    .Append($"<pre style=\"background:{p.ApprovalCodeBg};color:{p.ApprovalCodeText};padding:8px;border-radius:4px;font-size:10px;margin-top:4px;max-height:200px;overflow-y:auto;white-space:pre-wrap;word-break:break-all\">")
                    .Append(EscapeHtml(request.Detail))
                    .Append("</pre></details>");
            }

            cardHtml.Append("<div style=\"display:flex;gap:8px;margin-top:8px\">")
                .Append("<button onclick=\"window.__agentApprove('")
                .Append(safeRequestId)
                .Append($"')\" style=\"background:{p.ApproveBtnBg};color:{p.ApproveBtnText};border:1px solid {p.ApproveBtnBorder};border-radius:4px;padding:4px 16px;cursor:pointer;font-size:12px\">")
                .Append(EscapeHtml(L["chat.html.approveButton"]))
                .Append("</button>")
                .Append("<button onclick=\"window.__agentDeny('")
                .Append(safeRequestId)
                .Append($"')\" style=\"background:{p.DenyBtnBg};color:{p.DenyBtnText};border:1px solid {p.DenyBtnBorder};border-radius:4px;padding:4px 16px;cursor:pointer;font-size:12px\">")
                .Append(EscapeHtml(L["chat.html.denyButton"]))
                .Append("</button></div>");

            string escapedInnerHtml = EscapeJsString(cardHtml.ToString());

            return $@"
(function(){{
    // 移除同一 RequestId 的旧权限请求 UI
    var existing=document.getElementById({escapedCardId});
    if(existing)existing.remove();

    var div=document.createElement('div');
    div.id={escapedCardId};
    div.style.cssText='border:1px solid {p.ApprovalBorder};border-radius:8px;background:{p.ApprovalBg};padding:12px;margin:8px 0;animation:fadeIn .3s';
    div.innerHTML={escapedInnerHtml};

    var container=document.getElementById('chat-container');
    if(container)window.__insertBeforeTaskPanel(div);
    window.__scrollToBottom('smooth');
}})();";
        }

        /// <summary>
        /// 构建向用户提问的 UI（VisualStudio_askQuestions 工具）。
        /// 多个问题合并为一个卡片，并按「一页一题」分页显示：用箭头在题目间切换，
        /// 提交按钮只在最后一题出现（回答在提交时统一收集）。
        /// 左上角关闭按钮放弃整组提问；页脚「跳过本题」只跳过当前问题。
        /// 单选按钮支持再次点击取消勾选：取消后该项不计入 selectedOptions，
        /// 该题仍以剩余勾选项或自由文本作答，便于用户误选后只用文本框回答。
        /// </summary>
        public static string BuildAskQuestionsJs(AgentQuestionRequest request)
        {
            string safeRequestId = EscapeHtmlAttribute(request.RequestId);
            int totalQuestions = request.Questions.Count;
            bool hasMultipleQuestions = totalQuestions > 1;
            var p = Palette;

            // ── 构建题目分页 HTML（每页一道题；所有页都保留在 DOM 中，切换只是显隐，
            //    因此用户来回翻页时已填写的选项/文本不会丢失）──
            var pagesHtml = new StringBuilder();
            for (int qi = 0; qi < totalQuestions; qi++)
            {
                var q = request.Questions[qi];
                string qId = $"aq-{qi}";
                // 使用 EscapeHtml 而非 EscapeJsString：这些文本直接嵌入 HTML innerHTML，
                // 不需要 JSON 转义。同时将 \n 转换为 <br> 以在 HTML 中正确显示换行。
                string escapedHeader = EscapeHtmlWithBreaks(q.Header);
                string escapedQuestion = EscapeHtmlWithBreaks(q.Question ?? string.Empty);

                pagesHtml.Append($"<div class='aq-page' data-index='{qi}' style='display:{(qi == 0 ? "block" : "none")}'>");
                pagesHtml.Append($"<div style='color:{p.Accent};font-size:12px;font-weight:600;margin-bottom:4px'>{escapedHeader}</div>");
                pagesHtml.Append($"<div style='color:{p.Text};font-size:12px;margin-bottom:6px'>{escapedQuestion}</div>");

                if (q.Options != null && q.Options.Count > 0)
                {
                    // 有选项：渲染选项按钮/复选框
                    string inputType = q.MultiSelect ? "checkbox" : "radio";
                    foreach (var opt in q.Options)
                    {
                        string escapedLabel = EscapeHtml(opt.Label);
                        // 描述与选项标签同级可读性：正常字号 + 正常文本色，用「: 」分隔主次。
                        string escapedDesc = EscapeHtmlWithBreaks(opt.Description);
                        string descHtml = !string.IsNullOrEmpty(escapedDesc)
                            ? $" <span style='color:{p.Text}'>{escapedDesc}</span>"
                            : "";
                        // align-items:flex-start 让多行描述与选项首行对齐，而不是整体垂直居中。
                        pagesHtml.Append($"<label style='display:flex;align-items:flex-start;gap:6px;margin:2px 0;cursor:pointer;font-size:11px;color:{p.Text}'>");
                        pagesHtml.Append($"<input type='{inputType}' name='{qId}' value='{EscapeHtmlAttribute(opt.Label)}' style='accent-color:{p.Accent}'>");
                        // 标签 + 「: 描述」同处一个排版容器，长描述才能自然换行而不是各自成为 flex 项。
                        string optText = descHtml.Length > 0
                            ? $"{escapedLabel}<span style='color:{p.Text}'>:</span>{descHtml}"
                            : escapedLabel;
                        pagesHtml.Append($"<span style='min-width:0;color:{p.Text}'>{optText}</span></label>");
                    }
                }

                // 自由文本输入（始终提供，作为补充或替代选项）
                if (q.AllowFreeformInput)
                {
                    pagesHtml.Append($"<textarea id='{qId}-free' placeholder='{L["chat.html.answerPlaceholder"]}' style='width:100%;min-height:40px;background:{p.InputBg};color:{p.InputText};border:1px solid {p.InputBorder};border-radius:4px;padding:6px 8px;font-size:11px;margin-top:4px;resize:vertical'></textarea>");
                }

                pagesHtml.Append("</div>");
            }

            // ── 页头：关闭 + 标题 + 进度（第 N / M 题；单题时不需要）──
            string progressTemplate = L["chat.html.questionProgress"];
            string closeQuestionsLabel = EscapeHtmlAttribute(L["chat.html.closeQuestions"]);
            string headerHtml =
                "<div style='display:flex;align-items:center;gap:8px;margin-bottom:8px'>" +
                $"<button id='agent-questions-close' type='button' onclick=\"window.__closeQuestions('{safeRequestId}')\" " +
                $"title='{closeQuestionsLabel}' aria-label='{closeQuestionsLabel}' " +
                $"style='width:22px;height:22px;padding:0;display:inline-flex;align-items:center;justify-content:center;" +
                $"background:{p.SecondaryBtnBg};color:{p.SecondaryBtnText};border:1px solid {p.SecondaryBtnBorder};" +
                $"border-radius:4px;cursor:pointer;font-size:14px;line-height:1'>&times;</button>" +
                $"<div style='color:{p.Accent};font-size:12px;font-weight:600'>{EscapeHtml(L["chat.html.questionsTitle"])}</div>" +
                "<div style='flex:1'></div>" +
                (hasMultipleQuestions
                    ? $"<div id='agent-questions-progress' data-template='{EscapeHtmlAttribute(progressTemplate)}' style='color:{p.MutedText};font-size:11px'>" +
                      $"{EscapeHtml(LocalizationService.Instance.Format("chat.html.questionProgress", 1, totalQuestions))}</div>"
                    : "") +
                "</div>";

            // ── 页脚：上一题 / 下一题（切换箭头）+ 跳过本题 + 提交（仅最后一题）──
            string navHtml = hasMultipleQuestions
                ? "<button id='agent-questions-prev' type='button' " +
                  $"onclick=\"window.__askQuestionsNav('{safeRequestId}',-1)\" " +
                  $"style='background:{p.SecondaryBtnBg};color:{p.SecondaryBtnText};border:1px solid {p.SecondaryBtnBorder};border-radius:4px;padding:6px 14px;cursor:pointer;font-size:12px;visibility:hidden'>" +
                  $"&#8592; {EscapeHtml(L["chat.html.questionPrev"])}</button>" +
                  "<button id='agent-questions-next' type='button' " +
                  $"onclick=\"window.__askQuestionsNav('{safeRequestId}',1)\" " +
                  $"style='background:{p.SecondaryBtnBg};color:{p.SecondaryBtnText};border:1px solid {p.SecondaryBtnBorder};border-radius:4px;padding:6px 14px;cursor:pointer;font-size:12px'>" +
                  $"{EscapeHtml(L["chat.html.questionNext"])} &#8594;</button>"
                : "";

            string submitStyle = hasMultipleQuestions ? "display:none;" : "display:inline-block;";

            string cardInnerHtml =
                headerHtml +
                "<div id='agent-questions-pages'>" + pagesHtml + "</div>" +
                "<div style='display:flex;align-items:center;gap:8px;margin-top:10px'>" +
                navHtml +
                "<div style='flex:1'></div>" +
                $"<button id='agent-questions-submit' type='button' onclick=\"window.__answerQuestions('{safeRequestId}')\" " +
                $"style='{submitStyle}background:{p.PrimaryBtnBg};color:{p.PrimaryBtnText};border:none;border-radius:4px;padding:6px 20px;cursor:pointer;font-size:12px;font-weight:600'>" +
                $"{EscapeHtml(L["chat.html.submitAnswer"])}</button>" +
                $"<button id='agent-questions-skip' type='button' onclick=\"window.__skipCurrentQuestion('{safeRequestId}')\" " +
                $"style='background:{p.SecondaryBtnBg};color:{p.SecondaryBtnText};border:1px solid {p.SecondaryBtnBorder};border-radius:4px;padding:6px 16px;cursor:pointer;font-size:12px'>" +
                $"{EscapeHtml(L["chat.html.skip"])}</button>" +
                "</div>";

            string escapedInnerHtml = EscapeJsString(cardInnerHtml);

            return $@"
(function(){{
    try{{
        var existing=document.getElementById('agent-questions');
        if(existing)existing.remove();

        var div=document.createElement('div');
        div.id='agent-questions';
        div.style.cssText='border:1px solid {p.CardBorder};border-radius:8px;background:{p.CardBg};padding:12px;margin:8px 0;animation:fadeIn .3s';
        div.innerHTML={escapedInnerHtml};
        div.addEventListener('input',function(e){{
            var page=e.target&&e.target.closest?e.target.closest('.aq-page'):null;
            if(page)page.removeAttribute('data-skipped');
        }});
        div.addEventListener('change',function(e){{
            var page=e.target&&e.target.closest?e.target.closest('.aq-page'):null;
            if(page)page.removeAttribute('data-skipped');
        }});
        // 「可取消的单选」：HTML 原生 radio 选中后无法点掉，误选只能跳过整题（并清空文本）。
        // 这里在 mousedown 阶段记录点击前的选中态——因为点击 label 时浏览器会在默认动作里
        // 先把内部 radio 置为 selected 再派发 click 到 input，届时 checked 已变成 true，
        // 只能在 click 之前把「原本是否已选中」记下来。
        div.addEventListener('mousedown',function(e){{
            var t=e.target;
            if(!t||!t.closest)return;
            var page=t.closest('.aq-page');
            if(!page)return;
            var input=(t.tagName==='INPUT'&&t.type==='radio')?t:null;
            if(!input){{var lb=t.closest('label');if(lb)input=lb.querySelector('input[type=radio]');}}
            if(!input)return;
            // 同组内只标记被点的那个元素，避免上一次点击的残留标记误触发取消。
            var checked=page.querySelectorAll('input[type=radio]:checked');
            for(var i=0;i<checked.length;i++)checked[i].__aqWasChecked=(checked[i]===input);
        }},true);
        div.addEventListener('click',function(e){{
            var t=e.target;
            // 只处理 target 就是 radio 的 click：点 label 时浏览器最终会把 click 转发给 input，
            // 那一刻才是真正的「选中动作」终点，在这里取消才不会被默认行为再选回去。
            if(!t||t.tagName!=='INPUT'||t.type!=='radio')return;
            if(!t.__aqWasChecked)return;
            t.__aqWasChecked=false;
            if(!t.checked)return;
            t.checked=false;
            // checked 由脚本改动不会触发 change，需手动清掉「已跳过」标记。
            var page=t.closest('.aq-page');
            if(page)page.removeAttribute('data-skipped');
        }},true);

        var container=document.getElementById('chat-container');
        if(!container){{window.__sendToHost({{type:'diagnostic',msg:'questions:chat-container not found'}});return;}}
        window.__insertBeforeTaskPanel(div);
        // 初始化分页状态：进度文本 / 箭头可见性 / 提交按钮仅在最后一题显示
        window.__askQuestionsShowPage(div,0);
        window.__scrollToBottom('smooth');
        window.__sendToHost({{type:'diagnostic',msg:'questions:injected OK'}});
    }}catch(e){{
        window.__sendToHost({{type:'diagnostic',msg:'questions:JS error: '+e.message}});
    }}
}})();";
        }

        /// <summary>
        /// 构建文件删除确认 UI 的 JS 脚本（在聊天底部注入文件列表 + 确认/取消按钮）。
        /// </summary>
        /// <param name="request">权限请求，其 ActionType 应为 "file_delete"，FilePaths 包含待删除文件路径列表</param>
        public static string BuildFileDeleteConfirmationJs(AgentPermissionRequest request)
        {
            string cardId = FileDeleteCardIdPrefix + request.RequestId;
            string escapedCardId = EscapeJsString(cardId);
            var p = Palette;

            // 构建文件列表 HTML（在 C# 侧完成，避免 JS 字符串嵌套转义）
            var fileItemsHtml = new StringBuilder();
            if (request.FilePaths != null && request.FilePaths.Count > 0)
            {
                foreach (string filePath in request.FilePaths)
                {
                    string fileName = System.IO.Path.GetFileName(filePath);
                    fileItemsHtml.Append("<div class=\"file-item\">");
                    fileItemsHtml.Append("<span class=\"file-icon\"></span>");
                    fileItemsHtml.Append("<span class=\"file-path\" title=\"");
                    fileItemsHtml.Append(EscapeHtml(filePath));
                    fileItemsHtml.Append("\">");
                    fileItemsHtml.Append(EscapeHtml(fileName));
                    fileItemsHtml.Append("</span></div>");
                }
            }

            // 构建完整的卡片 innerHTML
            // ── 目的说明 ──
            string purposeHtml = "";
            if (!string.IsNullOrWhiteSpace(request.Purpose))
            {
                purposeHtml = "<div class=\"file-delete-purpose\">" + L["chat.html.purposeLabel"] + EscapeHtml(request.Purpose) + "</div>";
            }

            string cardInnerHtml =
                "<div class=\"file-delete-card-header\">" +
 "<span class=\"icon\"></span>" +
                "<span class=\"title\">" + L["chat.html.deleteConfirmTitle"] + "</span>" +
                "</div>" +
                "<div class=\"file-delete-card-body\">" +
                purposeHtml +
                "<div class=\"warning-text\">" + L["chat.html.deleteWarning"] + "</div>" +
                "<div class=\"file-list\">" +
                fileItemsHtml.ToString() +
                "</div>" +
                $"<div class=\"warning-text\" style=\"color:{p.DangerTitleText};font-weight:600\">" + L["chat.html.deleteIrreversible"] + "</div>" +
                "</div>" +
                "<div class=\"file-delete-card-footer\">" +
                $"<button class=\"file-delete-btn-confirm\" onclick=\"window.__fileDeleteConfirm('{EscapeHtmlAttribute(request.RequestId)}')\">" + L["chat.html.confirmDeleteButton"] + "</button>" +
                $"<button class=\"file-delete-btn-cancel\" onclick=\"window.__fileDeleteCancel('{EscapeHtmlAttribute(request.RequestId)}')\">" + L["chat.html.cancelButton"] + "</button>" +
                "</div>";

            string escapedInnerHtml = EscapeJsString(cardInnerHtml);

            return $@"
(function(){{
    var existing=document.getElementById({escapedCardId});
    if(existing)existing.remove();

    var div=document.createElement('div');
    div.id={escapedCardId};
    div.className='file-delete-card';
    div.innerHTML={escapedInnerHtml};

    var container=document.getElementById('chat-container');
    if(container)window.__insertBeforeTaskPanel(div);
    window.__scrollToBottom('smooth');
}})();";
        }

        /// <summary>
        /// 构建终端命令审批 UI 的 JS 脚本（在聊天底部注入命令详情 + 目的 + 允许/跳过按钮）。
        /// </summary>
        /// <param name="request">权限请求，其 ActionType 应为 "terminal_command"，
        /// Title 为操作标题，Command 为实际命令，FilePaths[0] 为命令说明，Purpose 为操作目的。</param>
        public static string BuildTerminalApprovalJs(AgentPermissionRequest request)
        {
            string cardId = TerminalApprovalCardIdPrefix + request.RequestId;
            string escapedCardId = EscapeJsString(cardId);
            string explanation = (request.FilePaths != null && request.FilePaths.Count > 0)
                ? request.FilePaths[0] : string.Empty;
            var p = Palette;

            // ── 目的说明 ──
            // Purpose 优先；如果为空则用 explanation（FilePaths[0]）作为 fallback
            string displayPurpose = !string.IsNullOrWhiteSpace(request.Purpose)
                ? request.Purpose
                : (!string.IsNullOrWhiteSpace(explanation) ? explanation : string.Empty);
            string purposeHtml = "";
            if (!string.IsNullOrWhiteSpace(displayPurpose))
            {
                purposeHtml = "<div class=\"terminal-purpose\">" + L["chat.html.purposeLabel"] + EscapeHtml(displayPurpose) + "</div>";
            }

            string cardInnerHtml =
                "<div class=\"terminal-approval-card-header\">" +
 "<span class=\"icon\"></span>" +
                "<span class=\"title\">" + EscapeHtml(request.Title) + "</span>" +
                "</div>" +
                "<div class=\"terminal-approval-card-body\">" +
                purposeHtml +
                "<div class=\"warning-text\">" + L["chat.html.terminalWarning"] + "</div>" +
                "<div class=\"cmd-block\">" + EscapeHtml(request.Command) + "</div>" +
                (!string.IsNullOrEmpty(explanation)
                    ? "<div class=\"cmd-explanation\"> " + EscapeHtml(explanation) + "</div>"
                    : "") +
                $"<div class=\"warning-text\" style=\"color:{p.ApprovalHintText};font-weight:600\">" + L["chat.html.terminalConfirm"] + "</div>" +
                "</div>" +
                "<div class=\"terminal-approval-card-footer\">" +
                $"<button class=\"terminal-approval-btn-allow\" onclick=\"window.__terminalApprove('{EscapeHtmlAttribute(request.RequestId)}')\">" + L["chat.html.approveButton"] + "</button>" +
                $"<button class=\"terminal-approval-btn-skip\" onclick=\"window.__terminalSkip('{EscapeHtmlAttribute(request.RequestId)}')\">" + L["chat.html.skipButton"] + "</button>" +
                "</div>";

            string escapedInnerHtml = EscapeJsString(cardInnerHtml);

            return $@"
(function(){{
    var existing=document.getElementById({escapedCardId});
    if(existing)existing.remove();

    var div=document.createElement('div');
    div.id={escapedCardId};
    div.className='terminal-approval-card';
    div.innerHTML={escapedInnerHtml};

    var container=document.getElementById('chat-container');
    if(container)window.__insertBeforeTaskPanel(div);
    window.__scrollToBottom('smooth');
}})();";
        }

        #endregion

        #region HTML/JS String Helpers

        /// <summary>
        /// Agent 交互卡片（提问 / 审批 / 任务面板等）的主题调色板。
        /// 这些卡片由 C# 侧拼接 HTML 后注入 WebView，无法走 PageCss 的级联，
        /// 因此统一通过这里取色，保证深色/浅色主题下都可读。
        /// </summary>
        internal readonly struct AgentUiPalette
        {
            /// <summary>卡片正文文本色。</summary>
            public string Text { get; init; }
            /// <summary>次要说明文本色（进度、提示等）。</summary>
            public string MutedText { get; init; }
            /// <summary>强调色：卡片边框、标题、选中态。</summary>
            public string Accent { get; init; }

            public string CardBorder { get; init; }
            public string CardBg { get; init; }

            public string InputBg { get; init; }
            public string InputText { get; init; }
            public string InputBorder { get; init; }

            /// <summary>次级按钮（跳过 / 取消）。</summary>
            public string SecondaryBtnBg { get; init; }
            public string SecondaryBtnText { get; init; }
            public string SecondaryBtnBorder { get; init; }

            /// <summary>主按钮（提交回答）。</summary>
            public string PrimaryBtnBg { get; init; }
            public string PrimaryBtnText { get; init; }

            /// <summary>审批类卡片（终端审批、权限请求）的暖色系。</summary>
            public string ApprovalBg { get; init; }
            public string ApprovalBorder { get; init; }
            public string ApprovalTitleText { get; init; }
            public string ApprovalHintBg { get; init; }
            public string ApprovalHintText { get; init; }
            public string ApprovalHintBorder { get; init; }
            public string ApprovalCodeBg { get; init; }
            public string ApprovalCodeText { get; init; }

            /// <summary>危险类卡片（文件删除）的红色系。</summary>
            public string DangerBg { get; init; }
            public string DangerBorder { get; init; }
            public string DangerTitleText { get; init; }
            public string DangerItemBg { get; init; }
            public string DangerItemBorder { get; init; }
            public string DangerItemText { get; init; }

            public string ApproveBtnBg { get; init; }
            public string ApproveBtnText { get; init; }
            public string ApproveBtnBorder { get; init; }
            public string DenyBtnBg { get; init; }
            public string DenyBtnText { get; init; }
            public string DenyBtnBorder { get; init; }

            /// <summary>任务面板完成态状态色。</summary>
            public string StatusSuccess { get; init; }
            /// <summary>任务面板部分失败 / 取消状态色。</summary>
            public string StatusWarning { get; init; }
            /// <summary>任务面板失败状态色。</summary>
            public string StatusError { get; init; }
        }

        /// <summary>
        /// 返回当前主题对应的 Agent 卡片调色板。
        /// </summary>
        private static AgentUiPalette Palette => ThemeService.Instance.IsLight
            ? new AgentUiPalette
            {
                Text = "#333333",
                MutedText = "#666666",
                Accent = "#0078d4",
                CardBorder = "#0078d4",
                CardBg = "#f0f7ff",
                InputBg = "#ffffff",
                InputText = "#333333",
                InputBorder = "#c8c8c8",
                SecondaryBtnBg = "#e8e8e8",
                SecondaryBtnText = "#555555",
                SecondaryBtnBorder = "#cccccc",
                PrimaryBtnBg = "#0078d4",
                PrimaryBtnText = "#ffffff",
                ApprovalBg = "#fffdf5",
                ApprovalBorder = "#e0cfa0",
                ApprovalTitleText = "#8a7030",
                ApprovalHintBg = "#faf5e8",
                ApprovalHintText = "#8a7030",
                ApprovalHintBorder = "#c8a84e",
                ApprovalCodeBg = "#f6f8fa",
                ApprovalCodeText = "#333333",
                DangerBg = "#fff8f8",
                DangerBorder = "#e0b0b0",
                DangerTitleText = "#c04040",
                DangerItemBg = "#f6f8fa",
                DangerItemBorder = "#e0d0d0",
                DangerItemText = "#333333",
                ApproveBtnBg = "#e8f5e9",
                ApproveBtnText = "#2a7a2a",
                ApproveBtnBorder = "#a0d0a0",
                DenyBtnBg = "#fae0e0",
                DenyBtnText = "#c04040",
                DenyBtnBorder = "#e0a0a0",
                StatusSuccess = "#2ea87a",
                StatusWarning = "#c8a030",
                StatusError = "#c04040",
            }
            : new AgentUiPalette
            {
                Text = "#D4D4D4",
                MutedText = "#999999",
                Accent = "#4fc1ff",
                CardBorder = "#4fc1ff",
                CardBg = "#1a2a3a",
                InputBg = "#1e1e1e",
                InputText = "#d4d4d4",
                InputBorder = "#3c3c3c",
                SecondaryBtnBg = "#3c3c3c",
                SecondaryBtnText = "#aaaaaa",
                SecondaryBtnBorder = "#555555",
                PrimaryBtnBg = "#0e639c",
                PrimaryBtnText = "#ffffff",
                ApprovalBg = "#2E2A1A",
                ApprovalBorder = "#C8A84E",
                ApprovalTitleText = "#C8A84E",
                ApprovalHintBg = "#2A2218",
                ApprovalHintText = "#CEA85C",
                ApprovalHintBorder = "#C8A84E",
                ApprovalCodeBg = "#1A1A0E",
                ApprovalCodeText = "#C8C84E",
                DangerBg = "#1e1a1a",
                DangerBorder = "#6a3a3a",
                DangerTitleText = "#e07878",
                DangerItemBg = "#1a1a1a",
                DangerItemBorder = "#3a2a2a",
                DangerItemText = "#d4d4d4",
                ApproveBtnBg = "#1A3A1A",
                ApproveBtnText = "#4EC9B0",
                ApproveBtnBorder = "#3A6A3A",
                DenyBtnBg = "#3A1A1A",
                DenyBtnText = "#E07878",
                DenyBtnBorder = "#6A3A3A",
                StatusSuccess = "#4EC9B0",
                StatusWarning = "#C8A84E",
                StatusError = "#E07878",
            };

        /// <summary>
        /// 转义 HTML 属性值中的引号字符。
        /// </summary>
        private static string EscapeHtmlAttribute(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&#39;")
                        .Replace("<", "&lt;").Replace(">", "&gt;");
        }
        /// <summary>
        /// 转义 HTML 属性值中的引号字符（不重复转义 &amp;，用于已 HTML 安全的 inner 内容）。
        /// </summary>
        private static string EscapeHtmlAttributeSafe(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            return value.Replace("\"", "&quot;").Replace("'", "&#39;")
                        .Replace("<", "&lt;").Replace(">", "&gt;");
        }

        /// <summary>
        /// HTML 转义辅助方法。
        /// </summary>
        private static string EscapeHtml(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            return System.Net.WebUtility.HtmlEncode(text);
        }

        /// <summary>
        /// HTML 转义 + 换行转 &lt;br&gt;（用于问题文本等需要保留换行的场景）。
        /// </summary>
        private static string EscapeHtmlWithBreaks(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            string escaped = System.Net.WebUtility.HtmlEncode(text);

            // 将 \n 转换为 <br> 以在 HTML 中正确显示换行
            return escaped.Replace("\n", "<br>");
        }

        #endregion

        #region Task Panel Helpers

        /// <summary>
        /// 根据计划状态计算任务面板标题文本。
        /// 规则：全待执行→"0/x步待执行"，执行中→"y/x步执行中"，全部完成→"x/x步全部完成"
        /// </summary>
        private static string GetTaskPanelTitleStatus(AgentTaskPlan plan)
        {
            int total = plan.Steps.Count;
            int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed || s.Status == AgentStepStatus.Skipped);
            int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
            bool anyStarted = plan.Steps.Any(s => s.Status != AgentStepStatus.Pending);

            if (!anyStarted)
                return string.Format(L["chat.html.taskPending"], total);
            if (completed + failed >= total)
                return string.Format(L["chat.html.taskComplete"], completed, total);
            return string.Format(L["chat.html.taskInProgress"], completed, total);
        }

        /// <summary>
        /// 构建 Agent 任务流程底部面板的创建/更新 JS。
        /// 如果面板不存在则创建，存在则更新内容。
        /// 面板固定在聊天底部，包含步骤管线、文件变更、日志摘要。
        /// </summary>
        public static string BuildAgentTaskPanelCreateJs(AgentTaskPlan plan)
        {
            string pid = plan.PlanId;
            string escapedTitle = EscapeJsString(plan.Title);
            string planHtml = BuildAgentPlanHtml(plan);
            string escapedPlanHtml = EscapeJsString(planHtml);
            int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed || s.Status == AgentStepStatus.Skipped);
            int total = plan.Steps.Count;
            string titleStatus = GetTaskPanelTitleStatus(plan);
            string escapedTitleStatus = EscapeJsString(titleStatus);
            string progressText = string.Format(L["chat.html.taskProgress"], completed, total);
            string closeTitle = L["chat.html.closePanelTitle"];
            string collapseTitle = L["chat.html.collapsePanelTitle"];
            string expandTitle = L["chat.html.expandPanelTitle"];

            return $@"
(function(){{
    // ── 清除同一 PlanId 的旧面板（若存在则更新），同时移除其他旧任务面板避免堆积 ──
    var existing=document.getElementById('agent-task-panel-{pid}');
    if(existing){{
        // 更新面板内容
        var body=document.getElementById('agent-task-body-{pid}');
        if(body)body.innerHTML={escapedPlanHtml};
        var titleEl=document.getElementById('agent-task-title-status-{pid}');
        if(titleEl)titleEl.textContent={escapedTitleStatus};
        var prog=document.getElementById('agent-task-progress-{pid}');
        if(prog)prog.textContent={EscapeJsString(progressText)};
        return;
    }}

    // 移除所有旧的 agent-task-panel（不同 PlanId 的残留面板）
    var oldPanels=document.querySelectorAll('[id^=""agent-task-panel-""]');
    for(var i=0;i<oldPanels.length;i++){{var op=oldPanels[i];if(op&&op.parentNode)op.parentNode.removeChild(op);}}

    // 创建新面板
    var panel=document.createElement('div');
    panel.id='agent-task-panel-{pid}';
    panel.className='agent-task-panel';
    panel.setAttribute('data-plan-source',{EscapeJsString(plan.Source.ToString())});
    panel.innerHTML=
        '<div class=""agent-task-panel-header"" onclick=""window.__toggleTaskPanel(\'{pid}\')"">'+
 '<span class=""task-icon""></span>'+
        '<span class=""task-title"" id=""agent-task-title-status-{pid}"">{escapedTitleStatus}</span>'+
        '<span class=""task-progress"" id=""agent-task-progress-{pid}"">{progressText}</span>'+
        // 向下箭头：点击收起面板（与点击头部同一套折叠逻辑，需阻止冒泡避免二次切换）
        '<span class=""task-collapse-arrow"" id=""agent-task-arrow-{pid}"" role=""button"" tabindex=""0""'+
        ' data-title-expanded=""{collapseTitle}"" data-title-collapsed=""{expandTitle}"" title=""{collapseTitle}""'+
        ' onclick=""event.stopPropagation();window.__toggleTaskPanel(\'{pid}\');return false;""'+
        ' onkeydown=""if(event.key===\'Enter\'||event.key===\' \'){{event.preventDefault();event.stopPropagation();window.__toggleTaskPanel(\'{pid}\');}}"">&#9662;</span>'+
 '<button class=""task-close"" id=""agent-task-close-{pid}"" onclick=""(function(e){{e.stopPropagation();window.__sendToHost({{type:\'dismissTaskPanel\',planId:\'{pid}\'}});var p=document.getElementById(\'agent-task-panel-{pid}\');if(p&&p.parentNode)p.parentNode.removeChild(p);}})(event);return false;"" title=""{closeTitle}"">&times;</button>'+
        '</div>'+
        '<div class=""agent-task-panel-body"" id=""agent-task-body-{pid}"">'+{escapedPlanHtml}+'</div>';

    var container=document.getElementById('chat-container');
    if(container)container.appendChild(panel);
    window.__syncTaskPanelArrow(panel);
    window.__scrollToBottom('smooth');
}})();";
        }

        /// <summary>
        /// 构建更新任务面板步骤进度的 JS（仅更新步骤状态，不重建整个面板）。
        /// </summary>
        public static string BuildAgentTaskPanelUpdateJs(AgentTaskPlan plan)
        {
            string pid = plan.PlanId;
            int completed = plan.Steps.Count(s => s.Status == AgentStepStatus.Completed || s.Status == AgentStepStatus.Skipped);
            int total = plan.Steps.Count;
            string titleStatus = GetTaskPanelTitleStatus(plan);

            string progressText = string.Format(L["chat.html.taskProgress"], completed, total);

            var sb = new StringBuilder();
            sb.Append("(function(){");

            // 更新面板标题状态（0/x步待执行 → y/x步执行中 → x/x步全部完成）
            sb.Append($"var titleEl=document.getElementById('agent-task-title-status-{pid}');");
            sb.Append($"if(titleEl)titleEl.textContent={EscapeJsString(titleStatus)};");

            // 更新进度文本
            sb.Append($"var prog=document.getElementById('agent-task-progress-{pid}');");
            sb.Append($"if(prog)prog.textContent={EscapeJsString(progressText)};");

            // 复用现有的步骤进度更新逻辑
            foreach (var step in plan.Steps)
            {
                string statusClass = step.Status switch
                {
                    AgentStepStatus.Completed => "completed",
                    AgentStepStatus.InProgress => "in-progress",
                    AgentStepStatus.Failed => "failed",
                    AgentStepStatus.Skipped => "skipped",
                    AgentStepStatus.WaitingApproval => "waiting",
                    _ => "pending",
                };

                string bulletText = step.Status switch
                {
                    AgentStepStatus.Completed => "✓",
                    AgentStepStatus.InProgress => "...",
                    AgentStepStatus.Failed => "✕",
                    AgentStepStatus.Skipped => "-",
                    AgentStepStatus.WaitingApproval => "?",
                    _ => step.Index.ToString(),
                };

                sb.Append($"var b=document.getElementById('agent-bullet-{pid}-{step.Index}');");
                sb.Append($"if(b){{b.className='agent-step-bullet {statusClass}';b.textContent='{bulletText}';}}");

                sb.Append($"var t=document.getElementById('agent-title-{pid}-{step.Index}');");
                sb.Append($"if(t){{t.className='agent-step-title {statusClass}';}}");

                string lineClass = step.Status == AgentStepStatus.Completed ? "done"
                    : step.Status == AgentStepStatus.InProgress ? "active"
                    : "";
                sb.Append($"var l=document.getElementById('agent-line-{pid}-{step.Index}');");
                sb.Append($"if(l){{l.className='agent-step-line {lineClass}';}}");
            }

            sb.Append("})();");
            return sb.ToString();
        }

        /// <summary>
        /// 构建任务完成后更新面板为完成状态的 JS（显示完成标记和关闭按钮高亮）。
        /// </summary>
        public static string BuildAgentTaskPanelCompleteJs(AgentTaskPlan plan)
        {
            string pid = plan.PlanId;
            // 与 BuildAgentTaskPanelUpdateJs 的口径保持一致：跳过也算已处理，
            // 否则动态删减步骤后两处进度数字会互相矛盾。
            int completed = plan.Steps.Count(s => s.Status is AgentStepStatus.Completed or AgentStepStatus.Skipped);
            int failed = plan.Steps.Count(s => s.Status == AgentStepStatus.Failed);
            int total = plan.Steps.Count;
            string statusIcon = plan.IsCancelled ? "⚠️" : (failed > 0 ? "⚠️" : "✅");
            var p = Palette;
            string statusColor = plan.IsCancelled ? p.StatusError : (failed > 0 ? p.StatusWarning : p.StatusSuccess);
            string statusText = plan.IsCancelled ? L["chat.html.taskCancelled"] : (failed > 0 ? string.Format(L["chat.html.taskPartialSuccess"], completed, total, failed) : string.Format(L["chat.html.taskAllSuccess"], completed, total));
            string escapedStatusIcon = EscapeJsString(statusIcon);
            string escapedStatusText = EscapeJsString(statusText);
            string titleStatus = GetTaskPanelTitleStatus(plan);
            string escapedTitleStatus = EscapeJsString(titleStatus);
            string progressText = string.Format(L["chat.html.taskProgress"], completed, total);

            return $@"
(function(){{
    var panel=document.getElementById('agent-task-panel-{pid}');
    if(!panel)return;

    // 更新面板标题状态
    var titleEl=document.getElementById('agent-task-title-status-{pid}');
    if(titleEl){{titleEl.textContent={escapedTitleStatus};titleEl.style.color='{statusColor}';}}

    // 更新标题为完成状态
    var title=panel.querySelector('.task-title');
    if(title){{title.textContent={escapedStatusIcon}+' '+{escapedStatusText};title.style.color='{statusColor}';}}

    // 更新进度
    var prog=document.getElementById('agent-task-progress-{pid}');
    if(prog)prog.textContent={EscapeJsString(progressText)};

    // 高亮关闭按钮
    var closeBtn=document.getElementById('agent-task-close-{pid}');
    if(closeBtn){{closeBtn.classList.add('finished');closeBtn.title={EscapeJsString(L["chat.html.closeCompletedPanelTitle"])};}}

    // 滚动到底部
    window.__scrollToBottom('smooth');
}})();";
        }

        #endregion
    }
}
