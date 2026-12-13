using System.Collections.Generic;
using System.Reflection;
using DeepSeek_v4_for_VisualStudio.Models;

namespace DeepSeek_v4_for_VisualStudio.Tests.Unit.Services;

public class ChatHtmlServiceTests
{
    [Theory]
    [InlineData("requirementDiagram", "requirementDiagram\nrequirement R-01 {\n id: 1\n}")]
    [InlineData("sankey-beta", "sankey-beta\nClient,Queue,10")]
    [InlineData("packet-beta", "packet-beta\n0-15: \"Source Port\"")]
    [InlineData("architecture-beta", "architecture-beta\ngroup api(cloud)[API]")]
    [InlineData("C4Context", "C4Context\nPerson(user, \"User\")")]
    [InlineData("radar-beta", "radar-beta\naxis a[\"Axis\"]")]
    [InlineData("treemap-beta", "treemap-beta\n\"Root\"")]
    public void RenderMarkdownToHtml_MermaidDiagramFenceAlias_RendersDiagramBlock(
        string language,
        string diagram)
    {
        string markdown = "```" + language + "\n" + diagram + "\n```";

        string html = ChatHtmlService.RenderMarkdownToHtml(markdown);

        html.Should().Contain("class=\"language-mermaid\"");
        html.Should().NotContain($"language-{language}");
    }

    [Fact]
    public void BuildInitialPage_UsesMermaidVersionWithNewDiagramSupport()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("mermaid/11.17.2/mermaid.min.js");
        html.Should().Contain("window.__saveSvgImage=function");
        html.Should().Contain("window.__wireSvgDiagramPreviews(");
        html.Should().Contain("window.__openSvgPreview=function");
        html.Should().Contain("window.__closeSvgPreview=function");
        html.Should().Contain("window.__applySvgPreviewTransform=function");
        html.Should().Contain("overlay.addEventListener('wheel'");
        html.Should().Contain("_svgOverlayPointerDown");
        html.Should().Contain("type:'saveDiagramAs'");
        html.Should().Contain(".svg-save-button{");
        html.Should().Contain(".svg-preview-overlay{");
        html.Should().Contain(".svg-preview-zoom{");
        html.Should().Contain(".svg-preview-overlay.is-zoomed");
        html.Should().Contain(".svg-diagram-preview:hover .svg-save-button");
        html.LastIndexOf("window.__wireSvgDiagramPreviews(", StringComparison.Ordinal)
            .Should().BeGreaterThan(
                html.IndexOf("window.__wireSvgDiagramPreviews=function", StringComparison.Ordinal),
                "初始化调用必须位于函数定义之后");
    }

    [Fact]
    public void NormalizeXychartAxisSyntax_QuotesUnquotedCategoricalLabels()
    {
        const string source = "xychart-beta\n"
            + "  title \"每日提交量与平均判题耗时\"\n"
            + "  x-axis [周一, 周二, 周三, 周四, 周五, 周六, 周日]\n"
            + "  y-axis \"提交量（次）\" 0 --> 200\n"
            + "  bar [88, 132, 156, 121, 178, 96, 64]";

        string normalized = ChatHtmlService.NormalizeXychartAxisSyntax(source);

        normalized.Should().Contain(
            "x-axis [\"周一\", \"周二\", \"周三\", \"周四\", \"周五\", \"周六\", \"周日\"]");
        normalized.Should().Contain("bar [88, 132, 156, 121, 178, 96, 64]");
    }

    [Fact]
    public void NormalizeXychartAxisSyntax_AlreadyQuotedLabels_RemainUnchanged()
    {
        const string source = "xychart-beta\n"
            + "x-axis [\"A, one\", \"B\", 'C']\n"
            + "bar [1, 2, 3]";

        ChatHtmlService.NormalizeXychartAxisSyntax(source).Should().Be(source);
    }

    [Theory]
    [InlineData("svg")]
    [InlineData("xml")]
    [InlineData("html")]
    public void RenderMarkdownToHtml_CompleteSvgFence_RendersInlineImagePreview(string language)
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 120 60\">"
            + "<rect width=\"120\" height=\"60\" fill=\"#2563eb\" />"
            + "<text x=\"60\" y=\"35\" fill=\"white\" text-anchor=\"middle\">SVG</text></svg>";
        string markdown = "```" + language + "\n" + svg + "\n```";

        string html = ChatHtmlService.RenderMarkdownToHtml(markdown);

        html.Should().Contain("class='svg-diagram-preview'");
        html.Should().Contain("data:image/svg+xml;base64,");
        html.Should().Contain("class='svg-preview-target'");
        html.Should().Contain("data-preview-close-label=");
        html.Should().Contain("class='svg-save-button'");
        html.Should().Contain("<button type='button'");
        html.Should().NotContain("onclick=", "内联事件会被 XSS 过滤器移除，必须由页面脚本绑定");
        html.Should().NotContain($"language-{language}");
    }

    [Fact]
    public void TryBuildSvgDiagramPreview_RemovesActiveContentAndExternalReferences()
    {
        const string svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" onload=\"alert(1)\">"
            + "<script>alert(2)</script>"
            + "<foreignObject><div>unsafe html</div></foreignObject>"
            + "<image href=\"https://example.com/remote.png\" />"
            + "<a href=\"javascript:alert(3)\"><text>safe text</text></a>"
            + "</svg>";

        ChatHtmlService.TryBuildSvgDiagramPreview(svg, out string html).Should().BeTrue();

        var match = System.Text.RegularExpressions.Regex.Match(
            html, @"base64,(?<data>[^']+)");
        match.Success.Should().BeTrue();
        string sanitized = System.Text.Encoding.UTF8.GetString(
            System.Convert.FromBase64String(match.Groups["data"].Value));

        sanitized.Should().Contain("safe text");
        sanitized.Should().NotContain("<script");
        sanitized.Should().NotContain("foreignObject");
        sanitized.Should().NotContain("onload");
        sanitized.Should().NotContain("javascript:");
        sanitized.Should().NotContain("https://example.com");
    }

    [Fact]
    public void TryBuildSvgDiagramPreview_MalformedSvg_ReturnsFalse()
    {
        ChatHtmlService.TryBuildSvgDiagramPreview(
            "<svg xmlns=\"http://www.w3.org/2000/svg\"><g></svg>",
            out string html).Should().BeFalse();

        html.Should().BeEmpty();
    }

    [Fact]
    public void RenderMarkdownToHtml_MarkdownContent_ReturnsHtml()
    {
        var result = ChatHtmlService.RenderMarkdownToHtml("# DeepSeek\n\nHello **world**");

        result.Should().Contain("<h1");
        result.Should().Contain("DeepSeek</h1>");
        result.Should().Contain("<strong>world</strong>");
    }

    [Fact]
    public void RenderMarkdownToHtml_ThinkBlock_RendersReasoningAndAnswer()
    {
        var result = ChatHtmlService.RenderMarkdownToHtml("<think>reason here</think>answer here");

        // 独立思考面板已移除：<think> 兼容路径统一渲染为平铺常显的 think-line
        result.Should().Contain("<details class='think-line'");
        result.Should().Contain("think-full");
        result.Should().NotContain("reasoning-panel");
        result.Should().Contain("think-latest", "折叠摘要行应显示首行内容");
        result.Should().Contain("<span class='think-latest'>reason here</span>",
            "摘要行取思考片段首行（单行片段即整段内容）");
        result.Should().Contain("reason here");
        result.Should().Contain("answer here");
    }

    [Fact]
    public void RenderTimelineHtml_ThinkSegment_RendersCollapsedBlock()
    {
        // 时间线里的思考片段必须转成可折叠的块，且不能把标记文本漏到界面上
        string timeline =
            "**工具调用**：read_file\n"
            + ChatHtmlService.ThinkSegmentOpen + "第一行思考\n第二行思考" + ChatHtmlService.ThinkSegmentClose
            + "\n**工具调用**：build";

        string html = ChatHtmlService.RenderTimelineHtml(timeline);

        int start = html.IndexOf("<details class='think-line'", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, "思考块应为可折叠容器");

        // 摘要行显示该段思考的首行内容，但不输出「思考」等标签文字
        html.Should().Contain("think-latest", "折叠摘要行应显示首行");
        html.Should().Contain("<span class='think-latest'>第一行思考</span>",
            "折叠摘要行取片段首行，而不是末行——片段定稿后用开头一句概括");
        html.Should().NotContain("思考过程", "摘要行不得输出标签文案");

        // 默认折叠：details 起始标签不输出 open 属性
        int tagEnd = html.IndexOf('>', start);
        html.Substring(start, tagEnd - start + 1).Should().NotContain("open", "思考块默认收起");

        // 思考正文完整呈现（不再只留最后一行）
        html.Should().Contain("第一行思考");
        html.Should().Contain("第二行思考");

        // 顺序保持：思考之前的工具调用在块前，之后的在块后
        html.IndexOf("read_file", StringComparison.Ordinal).Should().BeLessThan(start);
        html.IndexOf("build", StringComparison.Ordinal).Should().BeGreaterThan(start);

        // 标记本身不得泄漏到渲染结果
        html.Should().NotContain("⟦");
    }

    [Fact]
    public void BuildAssistantMessageHtml_Streaming_DoesNotRenderHeaderDots()
    {
        string html = ChatHtmlService.BuildAssistantMessageHtml(
            new ChatMessage
            {
                Role = "assistant",
                IsStreaming = true,
                Content = string.Empty,
            },
            index: 0);

        html.Should().Contain(">DeepSeek</div>");
        html.Should().NotContain("streaming-cursor", "流式光标本已移除，静态渲染不再输出该元素");
        html.Should().NotContain("&#8226;");
        html.Should().NotContain("streaming-dots");
    }

    [Fact]
    public void RenderMarkdownToHtml_SoftLineBreak_RendersLineBreak()
    {
        var result = ChatHtmlService.RenderMarkdownToHtml("first line\nsecond line");

        result.Should().Contain("<br />");
    }

    [Fact]
    public void RenderMarkdownToHtml_Table_WrapsInHorizontalScrollContainer()
    {
        string markdown = "| 项 | 性质 | 影响 | 建议 |\n|---|---|---|---|\n| 失败 | 功能缺陷 | 多索引场景 | fix(index) |";

        string result = ChatHtmlService.RenderMarkdownToHtml(markdown);

        result.Should().Contain("<div class=\"table-scroll\"><table>");
        result.Should().Contain("</table></div>");
    }

    [Fact]
    public void BuildInitialPage_IncludesResponsiveTableStyles()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain(".table-scroll{");
        html.Should().Contain("overflow-x:auto");
        html.Should().Contain(".table-scroll table{width:100%");
        html.Should().Contain("white-space:normal");
        html.Should().Contain("overflow-wrap:anywhere");
        html.Should().NotContain("width:max-content");
    }

    [Fact]
    public void BuildAssistantDisplayContent_CombinesTimelineAndFinalAnswer()
    {
        string result = ChatHtmlService.BuildAssistantDisplayContent(
            "正在读取文件\n**工具调用**：read_file",
            "最终答复");

        result.Should().Be("正在读取文件\n**工具调用**：read_file\n最终答复");
    }

    [Fact]
    public void BuildAssistantMessageHtml_RendersTimelineAndFinalAnswerInOneBubble()
    {
        var message = new ChatMessage
        {
            Role = "assistant",
            TimelineContent = "**工具调用**：read_file",
            Content = "最终答复",
        };

        string result = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        result.Should().Contain("read_file");
        result.Should().Contain("最终答复");
    }

    [Fact]
    public void BuildStreamEndJson_IncludesTimelineAndFinalAnswer()
    {
        string json = ChatHtmlService.BuildStreamEndJson(
            1,
            "最终答复",
            string.Empty,
            extraFooterHtml: null,
            timelineContent: "**工具调用**：read_file");

        json.Should().Contain("read_file");
        json.Should().Contain("最终答复");
    }

    [Fact]
    public void EscapeJsString_SpecialCharacters_ReturnsJsonStringLiteral()
    {
        var method = typeof(ChatHtmlService).GetMethod(
            "EscapeJsString",
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull();

        var result = (string?)method!.Invoke(null, new object[] { "a\"b\nc中文" });

        result.Should().Be("\"a\\\"b\\nc中文\"");
    }

    [Fact]
    public void BuildStreamEndJson_ProcessTurn_RendersCollapsedBlock()
    {
        // 回归：过程块恢复为 details 折叠，默认收起，
        // 摘要行留两个空 span，由前端填充实时用时与滚动的最新内容。
        string json = ChatHtmlService.BuildStreamEndJson(
            1,
            "最终总结",
            string.Empty,
            extraFooterHtml: null,
            timelineContent: "移交 Edit\n创建文件 leetcode.cpp\n构建解决方案",
            turnId: "4e9831ea",
            isProcessMessage: true,
            toolCallCount: 2);

        json.Should().Contain("<details class='turn-process'", "过程块应为可折叠容器");
        json.Should().Contain("turn-process-state", "摘要行需要承载用时文案的 span");
        json.Should().Contain("turn-process-latest", "摘要行需要承载滚动内容的 span");
        json.Should().Contain("turn-process-body");
        json.Should().NotContain("data-turn-id", "轮次定位属性已随自动收起链路移除");
        json.Should().Contain("最终总结");
    }

    [Fact]
    public void BuildStreamEndJson_ZeroToolCalls_RendersCollapsedBlock()
    {
        // 边界：过程块存在（有中间文本）但一次工具都没调用时，同样渲染为折叠块。
        string json = ChatHtmlService.BuildStreamEndJson(
            1,
            "总结",
            string.Empty,
            timelineContent: "只是中间文本，没有工具调用",
            turnId: "00112233",
            isProcessMessage: true,
            toolCallCount: 0);

        json.Should().Contain("<details class='turn-process'");
        json.Should().Contain("turn-process-latest");
    }

    /// <summary>
    /// 迁移基线目录：从测试输出目录向上回溯到仓库根。
    /// 基线是「脚本正文逐字等价」的唯一客观证据，缺失即视为验收失败。
    /// </summary>
    private static string MigrationBaselineDir
    {
        get
        {
            DirectoryInfo? dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null)
            {
                string candidate = Path.Combine(dir.FullName, "tools", "webasset-baseline");
                if (Directory.Exists(candidate))
                    return candidate;
                dir = dir.Parent;
            }

            throw new DirectoryNotFoundException(
                $"未找到 tools\\webasset-baseline 目录（起点: {AppContext.BaseDirectory}）");
        }
    }

    /// <summary>计算文本的 SHA256，用于等价性断言失败时快速判断漂移规模。</summary>
    private static string Sha256(string text)
    {
        using var sha = System.Security.Cryptography.SHA256.Create();
        byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(text));
        return BitConverter.ToString(hash).Replace("-", string.Empty);
    }

    [Theory]
    [InlineData("detox-emojis", "BuildDetoxEmojisJs")]
    [InlineData("shift-scroll", "BuildShiftScrollJs")]
    [InlineData("vs-shortcut-forwarding", "BuildVsShortcutForwardingJs")]
    [InlineData("render-math", "BuildRenderMathJsFunction")]
    [InlineData("auto-scroll", "BuildAutoScrollJs")]
    [InlineData("append-message", "BuildAppendMessageJsFunction")]
    public void StaticJsAsset_MatchesMigrationBaseline(string assetName, string methodName)
    {
        string baselinePath = Path.Combine(MigrationBaselineDir, assetName + ".baseline.js");
        File.Exists(baselinePath).Should().BeTrue($"迁移基线缺失: {baselinePath}");

        string expected = File.ReadAllText(baselinePath);

        MethodInfo? method = typeof(ChatHtmlService).GetMethod(
            methodName, BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull($"{nameof(ChatHtmlService)} 应保留 {methodName} 方法");

        string actual = (string?)method!.Invoke(null, null) ?? string.Empty;

        // 失败信息带 SHA256，便于快速判断是首尾空白、缩进还是转义漂移
        actual.Should().Be(expected,
            $"脚本正文必须与迁移基线逐字一致（{assetName}）。actual={Sha256(actual)} expected={Sha256(expected)}");
    }

    [Fact]
    public void StaticJsAssets_HaveNoCStyleEscapesLeftover()
    {
        // 直接读取资源原文而非经 loader 替换：含占位符的资源在无取值时会按设计抛异常。
        string jsDir = Path.Combine(
            Directory.GetParent(MigrationBaselineDir)!.Parent!.FullName, "Resources", "Chat", "Js");

        foreach (string file in Directory.GetFiles(jsDir, "*.js"))
        {
            string js = File.ReadAllText(file);

            // C# 原始字符串里的 "" 表示单个双引号，外移后必须还原；
            // 残留会让属性选择器永不匹配且不报错，属静默失效。
            js.Should().NotContain("\"\"agent-task-panel",
                $"{Path.GetFileName(file)} 的双引号应为单个，而不是原始字符串的双写形式");
        }
    }

    [Fact]
    public void BuildContextDebugLabelsJs_ProducesParsableJsonWithAllKeys()
    {
        // 该方法为 private static，与其他外移方法一致，通过反射调用以保持封装。
        MethodInfo? labelsMethod = typeof(ChatHtmlService).GetMethod(
            "BuildContextDebugLabelsJs", BindingFlags.NonPublic | BindingFlags.Static);
        labelsMethod.Should().NotBeNull();

        string js = (string?)labelsMethod!.Invoke(null, null) ?? string.Empty;

        js.Should().Contain("window.__ctxDebugLabels");
        js.Should().Contain("JSON.parse");

        // 资源把标签 JSON 放在独立变量里再交给 JSON.parse（这样脚本文件本身才是合法 JS），
        // 因此这里取出该变量字符串字面量的内容，先按 JSON 字符串还原，再解析成对象。
        // 任一步失败或某个键缺失，都会让上下文面板显示空白标签。
        System.Text.RegularExpressions.Match labelMatch = System.Text.RegularExpressions.Regex.Match(
            js, "__ctxLabelsJson\\s*=\\s*\"(?<json>(?:[^\"\\\\]|\\\\.)*)\";");
        labelMatch.Success.Should().BeTrue("输出应包含 __ctxLabelsJson 的赋值");

        string json = System.Text.Json.JsonDocument
            .Parse("\"" + labelMatch.Groups["json"].Value + "\"")
            .RootElement.GetString()!;

        using var doc = System.Text.Json.JsonDocument.Parse(json);
        foreach (string key in new[]
        {
            "title", "tokens", "injected", "characters", "file", "selection", "cursor", "symbol",
            "diagnostics", "errors", "warnings", "off", "turns", "messages", "toolCalls",
            "forwarded", "requestEstimate", "tokensPerSecond",
        })
        {
            doc.RootElement.TryGetProperty(key, out _).Should().BeTrue($"标签键 {key} 缺失");
        }
    }

    [Fact]
    public void BuildRetryEditJsFunctions_LoadsCompleteScriptFromResource()
    {
        MethodInfo? method = typeof(ChatHtmlService).GetMethod(
            "BuildRetryEditJsFunctions", BindingFlags.NonPublic | BindingFlags.Static);
        method.Should().NotBeNull();

        string js = (string?)method!.Invoke(null, null) ?? string.Empty;

        // 关键入口必须齐全：任一段缺失都会让消息操作 / SVG 预览 / 问题卡片整体失效。
        foreach (string marker in new[]
        {
            "window.__sendToHost",
            "window.__openSvgPreview",
            "window.__wireSvgDiagramPreviews",
            "window.__answerQuestions",
            "window.__copyMessage",
            "window.__applyCtxDebugTheme",
            "_flushStreamBuf",
            // 双通道渲染的关键函数：过程行与答复分别落到折叠块内、外，
            // 任一缺失都会导致二者互斥丢内容
            "_ensureTurnProcess",
            "_ensureFinalBody",
            // 过程区时间线：思考片段必须就地渲染成滚动一行，而不是整段剥离留下空行
            "_renderProcessTimeline",
            "_rebuildProcessTimeline",
            "_appendProcessText",
        })
        {
            js.Should().Contain(marker, $"外移后的脚本应包含 {marker}");
        }

        // 占位符必须全部替换；C# 原始字符串的 "" 转义必须已还原（否则选择器静默失效）
        js.Should().NotContain("{{");
        js.Should().NotContain("\"\"agent-task-panel", "双引号应为单个，而不是原始字符串的双写形式");

        // 本地化前缀应以合法 JS 字面量形式注入
        js.Should().Contain("var __markdownFailText=");
        js.Should().Contain("var __actLabels={retry:");
    }

    [Fact]
    public void AppendAssistantMessageHtml_HandoffChainTurn_WithProcess_RendersCollapsibleBlock()
    {
        // 回归：Handoff 链（Ask→Edit→Ask）全程共用一个气泡，末尾由 Ask 收尾，
        // 因此 msg.AgentType 可能是 Ask。若用「AgentType != Ask」判定是否可折叠，
        // 这种「Ask 收尾但确实跑过工具」的轮次就会被整轮漏掉（实测时间线长达 5790 字符仍不折叠）。
        // 判定必须依据轮次是否产生过过程输出（IsProcessMessage），而非收尾 Agent 类型。
        var message = new ChatMessage
        {
            Role = "assistant",
            AgentType = AgentType.Ask,          // 末尾 Ask 收尾（Handoff 链第 2 棒）
            TurnId = "81361469",
            IsProcessMessage = true,            // 本轮确实产生过过程
            TimelineContent = "移交 Edit\n创建文件 leetcode.cpp\n构建解决方案",  // 过程
            Content = "LeetCode 22「括号生成」已完成",                        // 最终总结
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        html.Should().Contain("<details class='turn-process'",
            "Ask 收尾但有过程的轮次同样应渲染过程折叠块");
        // 过程折叠块在前、最终总结必须留在折叠块之外，收起时即只显示结论
        int processIdx = html.IndexOf("<details class='turn-process'", StringComparison.Ordinal);
        processIdx.Should().BeGreaterThanOrEqualTo(0);
        int detailsEndIdx = html.IndexOf("</details>", processIdx, StringComparison.Ordinal);
        detailsEndIdx.Should().BeGreaterThan(processIdx, "过程折叠块必须有结束标签");
        int summaryIdx = html.IndexOf("LeetCode 22", detailsEndIdx, StringComparison.Ordinal);
        summaryIdx.Should().BeGreaterThan(detailsEndIdx, "最终总结必须排在折叠块之外");
    }

    [Fact]
    public void AppendAssistantMessageHtml_AskPureQa_NoProcess_RendersNoCollapsibleBlock()
    {
        // Ask 纯问答（从未调用工具）不得出现折叠块，界面与折叠功能上线前一致。
        var message = new ChatMessage
        {
            Role = "assistant",
            AgentType = AgentType.Ask,
            IsProcessMessage = false,           // 从未产生过程
            TimelineContent = string.Empty,
            Content = "这是纯问答回答",
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        html.Should().NotContain("turn-process", "Ask 纯问答不应产生过程内容块");
        html.Should().Contain("这是纯问答回答");
    }

    [Fact]
    public void RenderTimelineHtml_ZeroWidthOnlySegment_ProducesNoEmptyBlock()
    {
        // 回归：含零宽字符的片段曾被 IsNullOrWhiteSpace 判为「有内容」，
        // 渲染成无文字但占高度的空块，视觉上是一条纯空白带。
        string html = ChatHtmlService.RenderTimelineHtml(
            "工具调用一\n\u200B\n工具调用二");

        html.Should().Contain("工具调用一");
        html.Should().Contain("工具调用二");
        html.Should().NotContain("\u200B", "零宽字符不应进入输出");
    }

    [Fact]
    public void RenderTimelineHtml_MultipleThinkSegments_AllRenderCollapsedDetails()
    {
        // 回归：多段思考必须各自渲染成独立的折叠块，不能只保留第一段。
        string open = ChatHtmlService.ThinkSegmentOpen;
        string close = ChatHtmlService.ThinkSegmentClose;
        string html = ChatHtmlService.RenderTimelineHtml(
            open + "第一段思考" + close + "\n工具调用\n"
            + open + "第二段思考" + close + "\n工具调用二\n"
            + open + "第三段思考" + close);

        int count = 0;
        int idx = 0;
        while ((idx = html.IndexOf("<details class='think-line'", idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx++;
        }

        count.Should().Be(3, "三段思考应各自成为独立折叠块");
        html.Should().Contain("第一段思考");
        html.Should().Contain("第二段思考");
        html.Should().Contain("第三段思考");
    }

    [Fact]
    public void AppendAssistantMessageHtml_ProcessBlock_RendersCollapsedDetails()
    {
        var message = new ChatMessage
        {
            Role = "assistant",
            AgentType = AgentType.Ask,
            TurnId = "abc12345",
            IsProcessMessage = true,
            TimelineContent = "步骤 1: 写入文件",
            Content = "最终总结",
            IsStreaming = false,
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        // 过程块为 details 折叠：默认收起（不输出 open），内容位于 body 内
        html.Should().Contain("<details class='turn-process'");
        html.Should().Contain("步骤 1: 写入文件");
        html.Should().Contain("turn-process-state");
        html.Should().Contain("turn-process-latest");
        html.Should().Contain("已完成", "静态渲染时摘要行应预填完成文案，历史会话重载后才不会只剩一个三角");
        html.Should().NotContain("data-turn-id", "轮次定位属性已随自动收起链路移除");

        int detailsStart = html.IndexOf("<details class='turn-process'", StringComparison.Ordinal);
        int detailsTagEnd = html.IndexOf('>', detailsStart);
        string openTag = html.Substring(detailsStart, detailsTagEnd - detailsStart + 1);
        openTag.Should().NotContain("open", "过程块应以收起态渲染");
    }

    [Fact]
    public void AppendAssistantMessageHtml_StreamingProcessTurn_ShowsRunningState()
    {
        // 回归：切回正在执行的会话时也会走静态重建，摘要行必须按 IsStreaming 区分状态，
        // 否则任务还在跑就提前显示「已完成」，与下方的流式光标互相矛盾。
        var message = new ChatMessage
        {
            Role = "assistant",
            TurnId = "run00001",
            IsProcessMessage = true,
            TimelineContent = "调用 git status",
            Content = string.Empty,
            IsStreaming = true,
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        html.Should().Contain("turn-process-state");
        html.Should().Contain("进行中", "本轮仍在执行时摘要行应显示进行中");
        html.Should().NotContain("已完成", "任务未结束前不得提前显示已完成");
    }

    [Fact]
    public void AppendAssistantMessageHtml_CompletedProcessTurn_ShowsCompletedState()
    {
        var message = new ChatMessage
        {
            Role = "assistant",
            TurnId = "run00002",
            IsProcessMessage = true,
            TimelineContent = "调用 git status",
            Content = "最终总结",
            IsStreaming = false,
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        html.Should().Contain("已完成", "已结束的轮次仍显示完成态");
        html.Should().NotContain("进行中", "已结束的轮次不应显示进行中");
    }

    [Fact]
    public void BuildAssistantMessageHtml_WithTurnDuration_ShowsElapsedSeconds()
    {
        // 回归：重启后静态重渲染曾把「已完成，用时 49s」退化成只剩「已完成」，
        // 因为耗时只存在于前端计时器里，没有随消息持久化。
        var message = new ChatMessage
        {
            Role = "assistant",
            TurnId = "turn-49",
            IsProcessMessage = true,
            TimelineContent = "· 读取文件 A",
            Content = "最终总结",
            TurnDurationSeconds = 49,
            IsStreaming = false,
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        html.Should().Contain("已完成，用时 49s");
    }

    [Fact]
    public void BuildStreamEndJson_WithTurnDuration_ShowsElapsedSeconds()
    {
        string json = ChatHtmlService.BuildStreamEndJson(
            messageIndex: 1,
            fullContent: "最终总结",
            reasoningContent: string.Empty,
            extraFooterHtml: null,
            timelineContent: "· 读取文件 A",
            turnId: "turn-49",
            isProcessMessage: true,
            toolCallCount: 1,
            turnDurationSeconds: 49);

        json.Should().Contain("已完成，用时 49s");
    }

    private static string InvokePrivateStaticString(string methodName)
    {
        var method = typeof(ChatHtmlService).GetMethod(
            methodName,
            BindingFlags.NonPublic | BindingFlags.Static);

        method.Should().NotBeNull($"{methodName} 应存在");
        return (string)method!.Invoke(null, null)!;
    }

    [Fact]
    public void BuildInitialPage_EditFork_RendersBranchNavInsideAssistantActionsRow()
    {
        var messages = new List<ChatMessage>
        {
            new ChatMessage
            {
                Role = "user",
                Content = "帮我修改代码",
                NodeId = "user-1",
                SiblingCount = 2,
                SiblingIndex = 1,
                ForkReason = "edit",
            },
            new ChatMessage
            {
                Role = "assistant",
                Content = "已修改完成",
                NodeId = "assistant-1",
            },
        };

        string html = ChatHtmlService.BuildInitialPage(messages);

        CountOccurrences(html, "<div class='branch-nav'>").Should().Be(1);
        int actionsRowIdx = html.IndexOf("<div class='msg-actions-row'>", StringComparison.Ordinal);
        int branchNavIdx = html.IndexOf("<div class='branch-nav'>", StringComparison.Ordinal);
        actionsRowIdx.Should().BeGreaterThanOrEqualTo(0);
        branchNavIdx.Should().BeGreaterThan(actionsRowIdx);
    }

    [Fact]
    public void BuildInitialPage_RetryFork_RendersBranchNavInsideAssistantActionsRow()
    {
        var messages = new List<ChatMessage>
        {
            new ChatMessage { Role = "user", Content = "请重新回答", NodeId = "user-1" },
            new ChatMessage
            {
                Role = "assistant",
                Content = "第一版回答",
                NodeId = "assistant-1",
                SiblingCount = 2,
                SiblingIndex = 1,
                ForkReason = "retry",
            },
        };

        string html = ChatHtmlService.BuildInitialPage(messages);

        CountOccurrences(html, "<div class='branch-nav'>").Should().Be(1);
        int actionsRowIdx = html.IndexOf("<div class='msg-actions-row'>", StringComparison.Ordinal);
        int branchNavIdx = html.IndexOf("<div class='branch-nav'>", StringComparison.Ordinal);
        actionsRowIdx.Should().BeGreaterThanOrEqualTo(0);
        branchNavIdx.Should().BeGreaterThan(actionsRowIdx);
    }

    [Fact]
    public void BuildInitialPage_RegistersF5RefreshGuardAndDebugForwarding()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("e.key==='F5'||e.code==='F5'");
        html.Should().Contain("e.preventDefault();");
        html.Should().Contain("e.stopPropagation();");
        html.Should().Contain("type:'debugShortcut'");
        html.Should().Contain("if(e.repeat)return;");
        html.Should().Contain("if(!plain)return;");
    }

    [Fact]
    public void BuildInitialPage_StreamFlush_SkipsRedundantTextWriteAndUsesInstantScroll()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        // 内容未变化时不重写 textNode：避免整块文本重排版（C# 侧已按 dirty 裁剪，JS 再兜一层）。
        // 答复走 fc 通道，纯追加时用 appendData 增量续写而不是整块 textContent 覆盖。
        html.Should().Contain("if(textNode.data!==msg.fc)");
        html.Should().Contain("textNode.appendData(msg.fc.substring(textNode.data.length))");
        // 流式期间使用 auto 滚动：高频 smooth 会互相打断并在合成器里堆积动画。
        html.Should().Contain("window.__scrollToBottom('auto');");
    }

    [Fact]
    public void BuildInitialPage_StreamFlush_RendersThinkSegmentsInPlace()
    {
        // 回归：过程区曾把 timeline 里的 ⟦think⟧ 片段整段剥离，标记位只剩换行，
        // 于是过程区中间出现与思考片段等量的空行、思考内容整段看不到。
        // 现在必须就地渲染成 .think-line（与静态渲染同构），并由消息容器记录已消费前缀。
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("_renderProcessTimeline(container,msg.c)");
        html.Should().NotContain("processText.textContent=procShown");
        // 思考增量帧（rd）此前被前端整体丢弃：纯思考阶段思考行不会滚动
        html.Should().Contain("container._thinkLive=(container._thinkLive||'')+msg.rd");
        // 尾部「正在思考」行与已并入时间线的正式行需要可区分的标记
        html.Should().Contain("think-live");
        // 已消费前缀用于增量续写，前缀不匹配时退回整块重建
        html.Should().Contain("container._procConsumed");
    }

    [Fact]
    public void BuildInitialPage_ProcessSummary_FollowsThinkingWhileThinking()
    {
        // 折叠块收起时的摘要行要跟着「最新活动」滚动：只从过程时间线取最后一行的
        // 旧实现在纯思考阶段恒为空，用户只能等工具行出现才看到滚动内容。
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("_updateProcessSummary");
        html.Should().Contain("container._summarySource='think'");
        html.Should().Contain("_lastThinkText");
    }

    [Fact]
    public void BuildStreamUpdateJson_ReasoningOnlyFrame_OmitsBodyAndReasoningSnapshots()
    {
        // 与 StreamFlushPolicy 的契约：纯思考帧只带 rd，不重发整段正文 c / 思考快照 r。
        string json = ChatHtmlService.BuildStreamUpdateJson(
            messageIndex: 3,
            streamingContent: null,
            reasoningContent: null,
            isComplete: false,
            reasoningDelta: "思考增量",
            contentDelta: null);

        json.Should().Contain("\"type\":\"stream\"");
        json.Should().Contain("\"rd\":\"思考增量\"");
        json.Should().NotContain("\"c\":");
        json.Should().NotContain("\"r\":");
    }

    [Fact]
    public void BuildStreamUpdateJson_CompletedFrame_CarriesFullSnapshots()
    {
        string json = ChatHtmlService.BuildStreamUpdateJson(
            messageIndex: 3,
            streamingContent: "时间线\n最终回答",
            reasoningContent: "完整思考",
            isComplete: true);

        json.Should().Contain("\"c\":\"时间线\\n最终回答\"");
        json.Should().Contain("\"r\":\"完整思考\"");
        json.Should().Contain("\"f\":true");
    }

    [Fact]
    public void BuildStreamUpdateJson_WithFinalContent_EmitsSeparateField()
    {
        // 纯答复必须与「时间线 + 正文」的 c 字段分离，
        // 否则折叠块之外会混入工具调用等过程行。
        string json = ChatHtmlService.BuildStreamUpdateJson(
            messageIndex: 3,
            streamingContent: "过程行\n最终答复",
            reasoningContent: null,
            isComplete: false,
            finalContent: "最终答复");

        json.Should().Contain("\"c\":\"过程行\\n最终答复\"");
        json.Should().Contain("\"fc\":\"最终答复\"");
    }

    [Fact]
    public void BuildStreamUpdateJson_WithoutFinalContent_OmitsField()
    {
        // 未传纯答复时不得输出 fc，前端据此回退到 c，保证纯问答模式不出现空白。
        string json = ChatHtmlService.BuildStreamUpdateJson(
            messageIndex: 3,
            streamingContent: "只有正文",
            reasoningContent: null,
            isComplete: false);

        json.Should().NotContain("\"fc\":");
        json.Should().Contain("\"c\":\"只有正文\"");
    }

    [Fact]
    public void BuildInitialPage_RegistersF7ViewCodeForwarding()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("e.key==='F7'||e.code==='F7'");
        html.Should().Contain("type:'viewCodeShortcut'");
        html.Should().Contain("designer:e.shiftKey");
    }

    [Fact]
    public void BuildInitialPageFromMessagesHtml_UsesProvidedWindow()
    {
        const string windowHtml = "<div id='render-window'>only recent messages</div>";

        string html = ChatHtmlService.BuildInitialPageFromMessagesHtml(windowHtml);

        html.Should().Contain(windowHtml);
        html.Should().Contain("window.__appendMessageHtml");
        html.Should().Contain("msg.type==='htmlChunk'");
        html.Should().Contain("__pageReady__");
    }

    [Theory]
    [InlineData("terminal_command", "terminal-approval-")]
    [InlineData("file_delete", "file-delete-confirm-")]
    [InlineData("file_write", "agent-permission-")]
    [InlineData("command", "agent-permission-")]
    public void GetApprovalCardId_MapsActionTypeToCardIdPrefix(string actionType, string expectedPrefix)
    {
        string cardId = ChatHtmlService.GetApprovalCardId(actionType, "req-1");

        cardId.Should().Be(expectedPrefix + "req-1");
    }

    [Fact]
    public void GetApprovalCardId_MatchesCardIdUsedByInjectionBuilders()
    {
        // 注入（Builder）与移除（审批队列推进 / 看门狗）必须落在同一个 DOM id 上，
        // 否则卡片会在聊天区残留或永远无法移除。
        var terminal = new AgentPermissionRequest { ActionType = "terminal_command", Command = "dotnet build" };
        var delete = new AgentPermissionRequest { ActionType = "file_delete", Title = "确认删除" };
        var permission = new AgentPermissionRequest { ActionType = "file_write", Title = "确认修改" };

        ChatHtmlService.BuildTerminalApprovalJs(terminal)
            .Should().Contain($"div.id=\"{ChatHtmlService.GetApprovalCardId(terminal)}\"");
        ChatHtmlService.BuildFileDeleteConfirmationJs(delete)
            .Should().Contain($"div.id=\"{ChatHtmlService.GetApprovalCardId(delete)}\"");
        ChatHtmlService.BuildPermissionRequestJs(permission)
            .Should().Contain($"div.id=\"{ChatHtmlService.GetApprovalCardId(permission)}\"");

        // 移除脚本使用同一 id
        foreach (var request in new[] { terminal, delete, permission })
        {
            string cardId = ChatHtmlService.GetApprovalCardId(request);
            ChatHtmlService.BuildRemoveElementJs(cardId)
                .Should().Contain(cardId);
        }
    }

    [Fact]
    public void BuildAskQuestionsJs_MultipleQuestions_MergesIntoPaginatedCardWithSubmitOnLastPage()
    {
        using var _ = UseThemeMode(ThemeMode.Dark);

        var request = new AgentQuestionRequest
        {
            RequestId = "q-1",
            Questions = new List<AgentQuestion>
            {
                new AgentQuestion
                {
                    Header = "范围",
                    Question = "要改哪些文件？",
                    Options = new List<QuestionOption>
                    {
                        new QuestionOption { Label = "全部" },
                        new QuestionOption { Label = "仅当前" },
                    },
                },
                new AgentQuestion { Header = "风格", Question = "注释用什么语言？", AllowFreeformInput = true },
                new AgentQuestion
                {
                    Header = "确认",
                    Question = "可以开始吗？",
                    Options = new List<QuestionOption> { new QuestionOption { Label = "可以" } },
                },
            },
        };

        string js = ChatHtmlService.BuildAskQuestionsJs(request);

        // 三道题合并进同一个卡片，并渲染为三个分页（每页一题）
        CountOccurrences(js, "class='aq-page'").Should().Be(3);
        js.Should().Contain("id='agent-questions-pages'");
        js.Should().Contain("data-index='0'");
        js.Should().Contain("data-index='2'");
        js.Should().Contain("要改哪些文件？");
        js.Should().Contain("注释用什么语言？");
        js.Should().Contain("可以开始吗？");

        // 进度提示 + 切题箭头
        js.Should().Contain("id='agent-questions-progress'");
        CountOccurrences(js, "window.__askQuestionsNav('q-1',").Should().Be(2);
        js.Should().Contain("window.__askQuestionsNav('q-1',-1)");
        js.Should().Contain("window.__askQuestionsNav('q-1',1)");

        // 提交按钮只在最后一题显示：初始 display:none，由 __askQuestionsShowPage 在末页切为可见
        js.Should().Contain("id='agent-questions-submit'");
        js.Should().Contain("display:none;background:#0e639c");
        js.Should().Contain("window.__askQuestionsShowPage(div,0)");
        js.Should().Contain("id='agent-questions-close'");
        js.Should().Contain("window.__closeQuestions('q-1')");
        js.Should().Contain("id='agent-questions-skip'");
        js.Should().Contain("window.__skipCurrentQuestion('q-1')");
    }

    [Fact]
    public void BuildAskQuestionsJs_SingleQuestion_HidesPagingAndShowsSubmitImmediately()
    {
        using var _ = UseThemeMode(ThemeMode.Dark);

        var request = new AgentQuestionRequest
        {
            RequestId = "q-2",
            Questions = new List<AgentQuestion>
            {
                new AgentQuestion { Header = "继续？", Question = "是否继续？", AllowFreeformInput = true },
            },
        };

        string js = ChatHtmlService.BuildAskQuestionsJs(request);

        CountOccurrences(js, "class='aq-page'").Should().Be(1);
        js.Should().NotContain("agent-questions-prev", "单题不需要切题箭头");
        js.Should().NotContain("agent-questions-progress", "单题不需要进度提示");
        js.Should().Contain("display:inline-block;background:#0e639c");
    }

    [Fact]
    public void AgentCards_FollowTheme_NoHardcodedDarkOnlyColors()
    {
        // ── 浅色主题下的提问 / 审批 / 任务面板必须使用浅色配色，而不是深色硬编码 ──
        using var _ = UseThemeMode(ThemeMode.Light);

        var questionRequest = new AgentQuestionRequest
        {
            RequestId = "q-theme",
            Questions = new List<AgentQuestion>
            {
                new AgentQuestion
                {
                    Header = "范围",
                    Question = "要改哪些文件？",
                    Options = new List<QuestionOption> { new QuestionOption { Label = "全部" } },
                    AllowFreeformInput = true,
                },
            },
        };
        string questionsJs = ChatHtmlService.BuildAskQuestionsJs(questionRequest);

        questionsJs.Should().Contain("#f0f7ff", "浅色主题的提问卡片应使用浅色背景");
        questionsJs.Should().NotContain("#1a2a3a", "浅色主题不应出现深色卡片背景");
        questionsJs.Should().NotContain("#1e1e1e", "浅色主题的输入框不应是深色背景");

        var panelJs = ChatHtmlService.BuildAgentTaskPanelCompleteJs(
            new AgentTaskPlan { PlanId = "p-theme", Title = "任务" });
        panelJs.Should().NotContain("#4EC9B0", "浅色主题的状态色不应使用深色主题的亮青绿");
        panelJs.Should().Contain("#2ea87a", "浅色主题应使用浅色主题的成功色");
    }

    [Fact]
    public void BuildAskQuestionsJs_OptionDescription_UsesReadableBodyTextStyle()
    {
        using var _ = UseThemeMode(ThemeMode.Dark);

        var request = new AgentQuestionRequest
        {
            RequestId = "q-3",
            Questions = new List<AgentQuestion>
            {
                new AgentQuestion
                {
                    Header = "范围",
                    Question = "要改哪些文件？",
                    Options = new List<QuestionOption>
                    {
                        new QuestionOption { Label = "全部", Description = "包含 <b>测试</b> 与文档\n第二行" },
                        new QuestionOption { Label = "仅当前" },
                    },
                },
            },
        };

        string js = ChatHtmlService.BuildAskQuestionsJs(request);

        // 选项描述不再降级为更暗的 #888 / 10px
        js.Should().NotContain("#888;font-size:10px");
        js.Should().NotContain("font-size:10px");

        // 标签与描述同处一个排版容器，用「: 」分隔（视觉分隔，不进入选项值）
        js.Should().Contain("全部<span style='color:#D4D4D4'>:</span>");

        // 描述保留换行且仍做 HTML 转义
        js.Should().Contain("包含 &lt;b&gt;测试&lt;/b&gt; 与文档<br>第二行");

        // 没有描述的选项不追加多余分隔符
        js.Should().NotContain("仅当前<span");

        // 单选按钮须支持再次点击取消：mousedown 记录点击前选中态、click 捕获阶段取消勾选，
        // 否则用户误选后无法取消，只能跳过整题（会连文本框一起清空）
        js.Should().Contain("div.addEventListener('mousedown'");
        js.Should().Contain("__aqWasChecked");
        js.Should().Contain("t.checked=false");
        js.Should().Contain("},true);", "取消逻辑需注册在捕获阶段，避免被外层委托拦掉");
    }

    [Fact]
    public void BuildInitialPage_DefinesAskQuestionsPagingFunctionsAndCollectsAnswersPerPage()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        // 卡片注入脚本会调用这些函数，必须存在于初始页面脚本中
        html.Should().Contain("window.__askQuestionsNav=function");
        html.Should().Contain("window.__askQuestionsShowPage=function");
        html.Should().Contain("window.__answerQuestions=function");
        html.Should().Contain("window.__skipCurrentQuestion=function");
        html.Should().Contain("window.__closeQuestions=function");
        html.Should().Contain("skipped:skipped");
        html.Should().Contain("page.setAttribute('data-skipped','true')");
        html.Should().Contain("if(current<pages.length-1)");
        html.Should().Contain("answers:'[]'");

        // 提交时按分页顺序统一收集答案（未显示的页也要计入，避免答案与题目错位）
        html.Should().Contain("card.querySelectorAll('.aq-page')");
    }

    [Fact]
    public void BuildAgentTaskPanelCreateJs_RendersCollapseArrowSharingHeaderToggleLogic()
    {
        var plan = new AgentTaskPlan { PlanId = "p1", Title = "任务面板" };
        plan.Steps.Add(new AgentStep { Title = "步骤一", Status = AgentStepStatus.Completed });

        string js = ChatHtmlService.BuildAgentTaskPanelCreateJs(plan);

        // 头部点击与向下箭头必须走同一个折叠函数，保证「点箭头」与「点面板」行为完全一致
        js.Should().Contain(@"onclick=""window.__toggleTaskPanel(\'p1\')""");
        js.Should().Contain("class=\"task-collapse-arrow\"");
        js.Should().Contain(@"event.stopPropagation();window.__toggleTaskPanel(\'p1\');return false;",
            "箭头点击需阻止冒泡，否则会与头部点击叠加成两次切换（等于没切换）");
        js.Should().Contain("data-title-expanded=");
        js.Should().Contain("data-title-collapsed=");
        js.Should().Contain("&#9662;", "展开状态显示向下箭头");
        js.Should().Contain("window.__syncTaskPanelArrow(panel)", "创建后需初始化箭头方向与提示");
    }

    [Fact]
    public void BuildInitialPage_DefinesTaskPanelToggleFunctions()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        // 面板注入脚本会调用这两个函数，必须存在于初始页面脚本中
        html.Should().Contain("window.__toggleTaskPanel=function");
        html.Should().Contain("window.__syncTaskPanelArrow=function");
    }

    [Fact]
    public void BuildTerminalApprovalJs_GeneratesCardInjectionScript()
    {
        var request = new AgentPermissionRequest
        {
            Title = "Run command?",
            Command = "dotnet --version",
            ActionType = "terminal_command",
            Purpose = "Check the installed SDK version.",
            FilePaths = new List<string> { "Read the local .NET SDK version." },
        };

        string js = ChatHtmlService.BuildTerminalApprovalJs(request);
        string cardId = "terminal-approval-" + request.RequestId;

        js.Should().Contain($"document.getElementById(\"{cardId}\")");
        js.Should().Contain($"div.id=\"{cardId}\"");
        js.Should().Contain("window.__scrollToBottom('smooth');");
        js.Should().Contain("window.__terminalApprove('" + request.RequestId + "')");
        js.Should().Contain("window.__terminalSkip('" + request.RequestId + "')");
        js.Should().NotContain("#region");
        js.Should().NotContain("#endregion");
        js.Should().NotContain("wind#");
    }

    [Fact]
    public void BuildPermissionRequestJs_GeneratesRequestScopedCardInjectionScript()
    {
        var request = new AgentPermissionRequest
        {
            RequestId = "request-1",
            Title = "<Modify project>",
            Command = "Update <ProjectReference>",
            ActionType = "file_write",
            Purpose = "Keep the project file valid.",
            Detail = "<Project><PropertyGroup /></Project>",
        };

        string js = ChatHtmlService.BuildPermissionRequestJs(request);
        string cardId = "agent-permission-" + request.RequestId;

        js.Should().Contain($"document.getElementById(\"{cardId}\")");
        js.Should().Contain($"div.id=\"{cardId}\"");
        js.Should().Contain("window.__agentApprove('request-1')");
        js.Should().Contain("window.__agentDeny('request-1')");
        js.Should().Contain("&lt;Modify project&gt;");
        js.Should().Contain("&lt;ProjectReference&gt;");
        js.Should().NotContain("#region");
    }

    [Fact]
    public void BuildFileDeleteConfirmationJs_GeneratesRequestScopedCardInjectionScript()
    {
        var request = new AgentPermissionRequest
        {
            RequestId = "delete-1",
            Title = "Delete file",
            ActionType = "file_delete",
            Purpose = "Remove obsolete source.",
            FilePaths = new List<string> { @"C:\repo\obsolete & legacy.cs" },
        };

        string js = ChatHtmlService.BuildFileDeleteConfirmationJs(request);
        string cardId = "file-delete-confirm-" + request.RequestId;

        js.Should().Contain($"document.getElementById(\"{cardId}\")");
        js.Should().Contain($"div.id=\"{cardId}\"");
        js.Should().Contain("window.__fileDeleteConfirm('delete-1')");
        js.Should().Contain("window.__fileDeleteCancel('delete-1')");
        js.Should().Contain("obsolete &amp; legacy.cs");
        js.Should().NotContain("#region");
    }

    [Fact]
    public void BuildRemoveElementJs_UsesEscapedElementId()
    {
        string js = ChatHtmlService.BuildRemoveElementJs("terminal-approval-abc");

        js.Should().Be("var p=document.getElementById(\"terminal-approval-abc\");if(p)p.remove();");
    }

    #region 用户消息 @ / 蓝色渲染

    [Fact]
    public void BuildUserMessageHtml_ImageOnly_RendersOneThumbnailInsideUserBubbleWithoutFileReference()
    {
        var image = new FileParseResult
        {
            FileName = "clipboard_20261021_004426_416.png",
            FileExtension = ".png",
            FilePath = @"C:\Temp\clipboard_20261021_004426_416.png",
            Success = true,
        };

        string html = ChatHtmlService.BuildUserMessageHtml(
            string.Empty,
            new List<FileParseResult> { image },
            messageIndex: 7,
            attachedImageDataUris: new List<string> { "data:image/png;base64,AAAA" },
            attachedImageFileNames: new List<string> { image.FileName },
            attachedImagePaths: new List<string> { image.FilePath });

        html.Should().Contain("class='msg-bubble user'");
        html.Should().Contain("class='user-message-bubble'");
        html.Should().Contain("class='attached-image-thumb'");
        html.Should().NotContain("file-attachment-reference",
            "已有缩略图时不应再渲染重复的“按需读取”图片文件标签");
        System.Text.RegularExpressions.Regex.Matches(html, "class='attached-image-thumb'")
            .Count.Should().Be(1);
        html.IndexOf("class='user-message-bubble'", StringComparison.Ordinal)
            .Should().BeLessThan(html.IndexOf("class='attached-image-thumb'", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildUserMessageHtml_AgentToken_WrapsInBlueMentionSpan()
    {
        string html = ChatHtmlService.BuildUserMessageHtml("@ask");

        html.Should().Contain("class=\"mention mention-agent\"");
        html.Should().Contain(">@ask</span>");
        html.Should().NotContain("mention-skill");
    }

    [Fact]
    public void BuildUserMessageHtml_SkillToken_WrapsInBlueMentionSpan()
    {
        string html = ChatHtmlService.BuildUserMessageHtml("看下 /review 这个改动");

        html.Should().Contain("class=\"mention mention-skill\"");
        html.Should().Contain(">/review</span>");
        html.Should().NotContain("mention-agent");
    }

    [Fact]
    public void BuildUserMessageHtml_LeadingAgentPrefix_RendersBadgeInsteadOfMention()
    {
        // 行首 "@agent 内容" 会被抽成路由徽章，正文不再含 @ 前缀，因此不应再被着色
        string html = ChatHtmlService.BuildUserMessageHtml("@ask 帮我看看");

        html.Should().Contain("agent-route-badge");
        html.Should().NotContain("mention-agent");
    }

    [Fact]
    public void BuildUserMessageHtml_EscapesHtml_AndStillWrapsEscapedToken()
    {
        string html = ChatHtmlService.BuildUserMessageHtml("<script> @x </script>");

        // 原始标签必须被转义，不能以可执行形式进入 DOM
        html.Should().NotContain("<script>");
        html.Should().Contain("&lt;script&gt;");

        // token 内容走同一条转义路径，且仍被包在 span 内
        html.Should().Contain("class=\"mention mention-agent\"");
        html.Should().Contain(">@x</span>");
    }

    [Fact]
    public void BuildUserMessageHtml_FencedCodeBlock_DoesNotHighlight()
    {
        string html = ChatHtmlService.BuildUserMessageHtml("```\n@ask\n```");

        html.Should().NotContain("mention-agent");
        html.Should().Contain("@ask");
    }

    [Fact]
    public void BuildUserMessageHtml_WithoutTokens_KeepsLegacyEscaping()
    {
        string html = ChatHtmlService.BuildUserMessageHtml("第一行\n第二行 <b>x</b> & y");

        // 回归：无 token 时输出必须与改动前逐字符一致（转义 + \n 换成 <br>）
        html.Should().Contain("第一行<br>第二行 &lt;b&gt;x&lt;/b&gt; &amp; y");
        html.Should().NotContain("mention");
    }

    [Fact]
    public void BuildAssistantMessageHtml_WithMentionText_DoesNotHighlight()
    {
        var message = new ChatMessage
        {
            Role = "assistant",
            Content = "已按 @ask 路由处理 /review 请求",
        };

        string html = ChatHtmlService.BuildAssistantMessageHtml(message, 1);

        // 着色只作用于用户消息，助手回复（含代码块）不受影响
        html.Should().NotContain("mention-agent");
        html.Should().NotContain("mention-skill");
    }

    [Fact]
    public void BuildRestoreMessageJs_WithMentionText_KeepsHighlightSpans()
    {
        string js = ChatHtmlService.BuildRestoreMessageJs(3, "看下 @ask 与 /review");

        // 正文 HTML 由宿主预生成，恢复后仍保留 @ / 着色 span
        js.Should().Contain("mention mention-agent");
        js.Should().Contain("mention mention-skill");

        // 旧的「JS 端转义 + 换行替换」重建逻辑必须已移除，
        // 否则取消编辑时会用不含 span 的纯文本覆盖宿主生成的 HTML
        js.Should().NotContain("var text=");
        js.Should().Contain("msgBody.innerHTML=");
    }

    [Fact]
    public void BuildRestoreMessageJs_WithHtmlText_KeepsEscaping()
    {
        string js = ChatHtmlService.BuildRestoreMessageJs(3, "<b>hi</b> & <i>x</i>");

        // 回归：恢复路径同样必须走 HTML 转义，不能让原始标签进入 innerHTML
        js.Should().NotContain("<b>hi</b>");
        js.Should().Contain("&lt;b&gt;");
        js.Should().Contain("&amp;");
    }

    [Fact]
    public void BuildInitialPage_TagsThemeStyleForInPlaceUpdate()
    {
        string html = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());

        html.Should().Contain("<style id='deepseek-page-style'>");
        html.Should().Contain("<link id='deepseek-highlight-style'");
    }

    [Fact]
    public void BuildApplyThemeInPlaceJs_EncodesCssAndRejectsThemeSensitiveDom()
    {
        string js = ChatHtmlService.BuildApplyThemeInPlaceJs(
            "body{background:#fff}\n.special::after{content:\"</style>\"}",
            isLight: true);

        js.Should().Contain("deepseek-page-style");
        js.Should().Contain("data-theme");
        js.Should().Contain("agent-task-panel");
        js.Should().Contain("mermaid");
        js.Should().Contain("deepseek-highlight-style");
        js.Should().Contain("github.min.css");
        js.Should().Contain("return false");
        js.Should().Contain("\\u003C/style\\u003E");
    }

    [Fact]
    public void BuildApplyThemeInPlaceJs_DarkTheme_ReinitializesMermaidForFutureDiagrams()
    {
        string js = ChatHtmlService.BuildApplyThemeInPlaceJs(
            "body{background:#1e1e1e}",
            isLight: false);

        js.Should().Contain("mermaid.initialize");
        js.Should().Contain("theme:'dark'");
        js.Should().Contain("data-theme','dark'");
        js.Should().Contain("github-dark.min.css");
        js.Should().Contain("suppressErrorRendering:true");
    }

    [Fact]
    public void BuildApplyThemeInPlaceJs_LightTheme_UsesLightMermaidTheme()
    {
        string js = ChatHtmlService.BuildApplyThemeInPlaceJs(
            "body{background:#fff}",
            isLight: true);

        js.Should().Contain("theme:'default'");
        js.Should().Contain("data-theme','light'");
        js.Should().Contain("github.min.css");
    }

    [Fact]
    public void BuildInitialPage_ShouldExposeThemeForRuntimePanels()
    {
        using (UseThemeMode(ThemeMode.Light))
        {
            string lightHtml = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());
            lightHtml.Should().Contain("data-theme='light'");
            lightHtml.Should().Contain("window.__applyCtxDebugTheme");
            lightHtml.Should().Contain("#ffffffee");
            lightHtml.Should().Contain("text:'#333333'");
        }

        using (UseThemeMode(ThemeMode.Dark))
        {
            string darkHtml = ChatHtmlService.BuildInitialPage(new List<ChatMessage>());
            darkHtml.Should().Contain("data-theme='dark'");
            darkHtml.Should().Contain("#252526ee");
            darkHtml.Should().Contain("text:'#d4d4d4'");
        }
    }

    [Fact]
    public void BuildApplyThemeInPlaceJs_ShouldRefreshExistingContextPanel()
    {
        string js = ChatHtmlService.BuildApplyThemeInPlaceJs(
            "body{background:#fff}",
            isLight: true);

        js.Should().Contain("__applyCtxDebugTheme");
        js.Should().Contain("data-theme','light'");
    }

    #endregion

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0;
        int idx = 0;
        while ((idx = haystack.IndexOf(needle, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += needle.Length;
        }
        return count;
    }

    /// <summary>
    /// 临时切换主题模式，释放时恢复原值。
    /// ThemeService 是进程级单例，测试内改主题必须恢复，避免影响其它用例。
    /// </summary>
    private static IDisposable UseThemeMode(ThemeMode mode) => new ThemeModeScope(mode);

    private sealed class ThemeModeScope : IDisposable
    {
        private readonly ThemeMode _previous;

        public ThemeModeScope(ThemeMode mode)
        {
            _previous = ThemeService.Instance.UserThemeMode;
            ThemeService.Instance.UserThemeMode = mode;
        }

        public void Dispose() => ThemeService.Instance.UserThemeMode = _previous;
    }
}
