using DeepSeek_v4_for_VisualStudio.Services.Providers;
using DeepSeek_v4_for_VisualStudio.Models;
using DeepSeek_v4_for_VisualStudio.Services;
using DeepSeek_v4_for_VisualStudio.Services.Agents;
using DeepSeek_v4_for_VisualStudio.Services.IdeContext;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace BenchmarkRunner
{
    internal static class Program
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };
        private static readonly JsonSerializerOptions SnapshotJsonOptions = new()
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        public static async Task<int> Main(string[] args)
        {
            try
            {
                if (args.Length > 0
                    && string.Equals(
                        args[0],
                        "--audit-tools",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return await HeadlessToolAudit.RunAsync(
                        args.Length > 1
                            ? args.Skip(1).ToArray()
                            : Array.Empty<string>());
                }

                if (args.Length > 0
                    && string.Equals(
                        args[0],
                        "--self-test-toolchain",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return await HeadlessToolchainSelfTest.RunAsync(
                        args.Length > 1
                            ? args.Skip(1).ToArray()
                            : Array.Empty<string>());
                }

                if (args.Length > 0
                    && string.Equals(
                        args[0],
                        "--self-test-session-snapshot",
                        StringComparison.OrdinalIgnoreCase))
                {
                    return RunSessionSnapshotSelfTest();
                }

                RegisterVisualStudioAssemblyResolver();
                var options = RunnerOptions.Parse(args);
                string apiKey = Environment.GetEnvironmentVariable("DEEPSEEK_API_KEY")
                    ?? Environment.GetEnvironmentVariable("JUDGE_API_KEY")
                    ?? throw new InvalidOperationException(
                        "Set DEEPSEEK_API_KEY or JUDGE_API_KEY before running the headless benchmark.");

                return await RunAsync(options, apiKey);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static void RegisterVisualStudioAssemblyResolver()
        {
            string ideRoot = Environment.GetEnvironmentVariable("VSINSTALLDIR")
                ?? @"D:\Visual Studio\IDE\Common7\IDE";
            string[] probeDirectories =
            {
                Path.Combine(ideRoot, "PublicAssemblies", "Microsoft.VisualStudio.Threading.17.x"),
                Path.Combine(ideRoot, "CommonExtensions", "Microsoft", "Editor"),
                Path.Combine(
                    ideRoot,
                    "CommonExtensions",
                    "Microsoft",
                    "VBCSharp",
                    "LanguageServices",
                    "Core"),
                ideRoot,
                Path.Combine(ideRoot, "PublicAssemblies"),
                Path.Combine(ideRoot, "PrivateAssemblies"),
                Path.Combine(ideRoot, "CommonExtensions", "Microsoft", "VSSDK"),
            };

            AppDomain.CurrentDomain.AssemblyResolve += (_, eventArgs) =>
            {
                string assemblyName = new System.Reflection.AssemblyName(
                    eventArgs.Name).Name;
                foreach (string directory in probeDirectories)
                {
                    string candidate = Path.Combine(directory, assemblyName + ".dll");
                    if (File.Exists(candidate))
                        return System.Reflection.Assembly.LoadFrom(candidate);
                }
                return null;
            };
        }

        private static async Task<int> RunAsync(RunnerOptions options, string apiKey)
        {
            using var compressionLog = new CompressionLogRecorder();
            using ScenarioLogRecorder? scenarioLog =
                string.IsNullOrWhiteSpace(options.FullLogPath)
                    ? null
                    : new ScenarioLogRecorder(options.FullLogPath!);
            if (!string.IsNullOrWhiteSpace(options.ApiDumpDirectory))
            {
                ApiDebugDumpService.RootOverride =
                    Path.GetFullPath(options.ApiDumpDirectory);
            }
            ApiDebugDumpService.Enabled = true;
            string caseDir = Path.GetFullPath(options.CaseDirectory);
            string sessionId = string.IsNullOrWhiteSpace(options.SessionId)
                ? $"headless-{Path.GetFileName(caseDir)}"
                : options.SessionId!.Trim();
            string metadataPath = caseDir.TrimEnd(
                Path.DirectorySeparatorChar,
                Path.AltDirectorySeparatorChar) + ".benchmark-meta"
                + Path.DirectorySeparatorChar + "case.json";
            if (!File.Exists(metadataPath))
            {
                metadataPath = Path.Combine(caseDir, "_benchmark", "case.json");
            }
            if (!File.Exists(metadataPath))
                throw new FileNotFoundException("Prepared case metadata not found.", metadataPath);

            using JsonDocument metadata = JsonDocument.Parse(File.ReadAllText(metadataPath));
            JsonElement caseElement = metadata.RootElement.GetProperty("case");
            string caseId = GetRequiredString(caseElement, "id");
            JsonElement turns = caseElement.GetProperty("turns");
            string solutionPath = FindSolution(caseDir);
            HarnessProfile harnessProfile = HarnessProfile.Load(options.HarnessProfilePath);
            bool autoTurnFold =
                options.TurnFoldOverride ?? harnessProfile.AutoTurnFold;
            UserSimulationConfig userSimulation = UserSimulationConfig.FromCase(
                caseElement,
                options.MaxTurns);
            WorkspaceSnapshot initialSnapshot = WorkspaceSnapshot.Capture(caseDir);

            var deepSeekProvider = new DeepSeekProvider(
                apiKey,
                options.Model,
                requestTimeoutSeconds: 300,
                baseUrl: options.BaseUrl);
            deepSeekProvider.ConfigureThinking(
                harnessProfile.ThinkingEnabled,
                harnessProfile.ThinkingEffort);
            deepSeekProvider.PrefixCache = new PrefixCacheManager();
            var flowObserver = new AgentFlowObserver();
            using var apiService = new BenchmarkObservingProvider(
                deepSeekProvider,
                flowObserver);

            var buildService = new HeadlessBuildService(caseDir);
            var testService = new HeadlessTestService(caseDir, buildService);
            using HeadlessToolProxyHost proxyHost =
                HeadlessToolProxyHost.Create(caseDir, buildService);
            var builtInTools = new BuiltInToolService(
                mcpManager: null,
                webSearchService: null,
                buildService: buildService,
                memoryService: null,
                skillService: null,
                testService: testService)
            {
                ApiService = deepSeekProvider,
            };
            builtInTools.CurrentSolutionPath = solutionPath;
            builtInTools.WebSearchEnabled = false;

            using var factory = new AgentFactory(
                apiService,
                builtInTools,
                proxyHost.Manager,
                memoryService: null,
                deepSeekSpecific: deepSeekProvider);
            using TurnFoldRunner? turnFoldRunner = autoTurnFold
                ? new TurnFoldRunner(
                    apiService,
                    flowObserver,
                    builtInTools,
                    proxyHost.Manager,
                    solutionPath)
                : null;
            using UserSimulator? userSimulator = userSimulation.Enabled
                ? new UserSimulator(
                    apiKey,
                    options.UserSimModel ?? options.Model,
                    options.BaseUrl)
                : null;
            var questionPolicy = new AgentQuestionPolicy(
                userSimulation,
                userSimulator);
            BindAgentCallbacks(factory, caseDir, questionPolicy);

            var contextManager = new ConversationContextManager
            {
                CurrentModel = options.Model,
            };
            if (!string.IsNullOrWhiteSpace(options.ContextSnapshotIn))
            {
                string snapshotPath =
                    Path.GetFullPath(options.ContextSnapshotIn!);
                SessionHistorySnapshot snapshot =
                    JsonSerializer.Deserialize<SessionHistorySnapshot>(
                        File.ReadAllText(snapshotPath),
                        SnapshotJsonOptions)
                    ?? throw new InvalidOperationException(
                        $"Session snapshot is empty: {snapshotPath}");
                contextManager.Restore(snapshot);
            }
            int turnNumberOffset =
                options.TurnNumberOffset
                ?? Math.Max(0, contextManager.CurrentTurnIndex);
            contextManager.ResetFrozenSystemPrompt();
            contextManager.SetSystemPrompt(
                BuildHeadlessSystemPrompt(solutionPath));
            contextManager.FreezeSystemPrompt();
            contextManager.SetSolutionPath(solutionPath);
            var gitContextProvider = new GitContextProvider();
            string? gitContext = gitContextProvider.BuildPromptBlock(
                gitContextProvider.Capture(solutionPath));
            string ideContext =
                "[Headless benchmark]\n"
                + $"Workspace: {caseDir}\n"
                + $"Solution: {solutionPath}\n"
                + "The filesystem is the source of truth. Use tools to inspect and modify it.";
            if (!string.IsNullOrWhiteSpace(gitContext))
                ideContext += Environment.NewLine + Environment.NewLine + gitContext;
            contextManager.SetIdeContext(ideContext);
            if (harnessProfile.ContextTokenBudget.HasValue)
            {
                contextManager.TokenBudget =
                    harnessProfile.ContextTokenBudget.Value;
            }
            if (harnessProfile.AutoCompression)
            {
                contextManager.SetCompressor(new ContextCompressorService(
                    async (messages, cancellationToken) =>
                        await factory.AskAgent.CallAiWithMessagesAsync(
                            messages.ToList(),
                            cancellationToken,
                            maxTokens: null,
                            thinkingEnabled: false,
                            includeTools: false),
                    new CompressionConfig
                    {
                        CompressionThreshold =
                            harnessProfile.CompressionThreshold,
                        CompressionTargetRatio =
                            harnessProfile.CompressionTargetRatio,
                        AggressiveCompressionTargetRatio =
                            harnessProfile
                                .AggressiveCompressionTargetRatio,
                        AutoCompressEnabled = true,
                    }));
            }
            int defaultContextTokenBudget = contextManager.TokenBudget;
            ContextStats initialContextStats =
                contextManager.GetStats();

            var turnDocuments = new List<Dictionary<string, object?>>();
            var manifestTurns = new List<Dictionary<string, object?>>();
            int totalToolCalls = 0;
            int subagentCallCount = 0;
            int turnFoldPending = 0;
            int turnFoldCompleted = 0;
            int turnFoldFailed = 0;
            var foldedTurnIndexes = new List<int>();
            long totalDurationMs = 0;
            AgentTaskPlan? carriedPlan = null;
            AgentHandoff? pendingHandoff = null;
            BaseAgent? pendingHandoffSource = null;
            string? pendingPlanOutput = null;
            AgentResult? lastCompletedResult = null;
            var verificationEffects =
                new List<Dictionary<string, object?>>();
            var sessionStarted = Stopwatch.StartNew();
            List<TurnDefinition> fixedTurns = turns
                .EnumerateArray()
                .Select((turnElement, index) => TurnDefinition.Parse(
                    turnElement,
                    index + 1))
                .ToList();
            var simulatedHistory = new List<(string User, string Assistant)>();
            int maxTurns = userSimulation.Enabled
                ? userSimulation.MaxTurns
                : fixedTurns.Count;

            for (int turnPosition = 0; turnPosition < maxTurns; turnPosition++)
            {
                int localTurnIndex = userSimulation.Enabled
                    ? turnPosition + 1
                    : fixedTurns[turnPosition].Turn;
                int turnIndex =
                    turnNumberOffset + localTurnIndex;
                string? prompt;
                TurnDefinition turnDefinition;
                if (userSimulation.Enabled && turnPosition > 0)
                {
                    if (userSimulator == null)
                        throw new InvalidOperationException("User simulator was not initialized.");
                    prompt = await userSimulator.NextMessageAsync(
                        userSimulation,
                        simulatedHistory,
                        CancellationToken.None);
                    if (string.IsNullOrWhiteSpace(prompt))
                        break;
                    turnDefinition = new TurnDefinition
                    {
                        Turn = localTurnIndex,
                        Prompt = prompt!,
                    };
                }
                else
                {
                    turnDefinition = turnPosition < fixedTurns.Count
                        ? fixedTurns[turnPosition]
                        : new TurnDefinition { Turn = localTurnIndex };
                    prompt = turnPosition < fixedTurns.Count
                        ? fixedTurns[turnPosition].Prompt
                        : null;
                }

                if (string.IsNullOrWhiteSpace(prompt))
                    break;
                string turnPrompt = prompt!;
                int? turnTokenBudget =
                    turnDefinition.ContextTokenBudget
                    ?? harnessProfile.ContextTokenBudget;
                contextManager.TokenBudget =
                    turnTokenBudget ?? defaultContextTokenBudget;

                List<ChatApiMessage> beforeTurn = contextManager.GetFullContext();
                WorkspaceSnapshot beforeTurnSnapshot =
                    WorkspaceSnapshot.Capture(caseDir);
                ContextStats beforeTurnStats = contextManager.GetStats();
                long promptBefore = apiService.TotalPromptTokens;
                long completionBefore = apiService.TotalCompletionTokens;
                long hitBefore = apiService.TotalCacheHitTokens;
                long missBefore = apiService.TotalCacheMissTokens;
                var turnStopwatch = Stopwatch.StartNew();
                questionPolicy.BeginTurn();
                Console.WriteLine($"[{caseId}] turn {turnIndex}: {turnPrompt}");

                AgentContext context;
                AgentResult result;
                BaseAgent finalAgent;
                if (string.Equals(
                    turnDefinition.Action,
                    "continue_handoff",
                    StringComparison.OrdinalIgnoreCase))
                {
                    if (pendingHandoff == null
                        || pendingHandoffSource == null)
                    {
                        throw new InvalidOperationException(
                            $"Turn {turnIndex} requested continue_handoff, "
                            + "but no pending handoff exists.");
                    }

                    AgentHandoff handoff = pendingHandoff;
                    BaseAgent sourceAgent = pendingHandoffSource;
                    context = new AgentContext
                    {
                        SolutionPath = solutionPath,
                        ContextManager = contextManager,
                        CurrentUserContent = handoff.Prompt,
                        CancellationToken = CancellationToken.None,
                        IsPlanningMode = true,
                        ActivePlan = carriedPlan,
                        PlanFilePath = carriedPlan?.PlanFilePath,
                        ReadFileAsync = ReadFileAsync,
                    };
                    CaptureHandoffForwardedMessages(
                        sourceAgent,
                        handoff,
                        lastCompletedResult);
                    Console.WriteLine(
                        $"  continue pending handoff: "
                        + $"{sourceAgent.Definition.Type} -> {handoff.TargetAgent}");
                    BaseAgent targetAgent =
                        factory.GetAgent(handoff.TargetAgent);
                    flowObserver.BeginHop(
                        turnIndex,
                        targetAgent.Definition.Type,
                        "continue_handoff",
                        sourceAgent.Definition.Type,
                        handoff);
                    var hopStopwatch = Stopwatch.StartNew();
                    result = await sourceAgent.ExecuteHandoffAsync(
                        handoff,
                        context,
                        carriedPlan,
                        factory);
                    flowObserver.EndHop(
                        result,
                        hopStopwatch.ElapsedMilliseconds);
                    finalAgent = targetAgent;
                    pendingHandoff = null;
                    pendingHandoffSource = null;
                    pendingPlanOutput = null;

                    if (harnessProfile.AutoFollowHandoffs)
                    {
                        (result, finalAgent) =
                            await FollowAutoHandoffsAsync(
                                finalAgent,
                                result,
                                context,
                                factory,
                                maxDepth:
                                    harnessProfile.MaxHandoffDepth,
                                continueOnHandoffs:
                                    turnDefinition.ContinueHandoffs,
                                turnIndex,
                                flowObserver);
                    }
                }
                else
                {
                    contextManager.AddUserMessage(turnPrompt);
                    AgentType initialAgentType =
                        turnDefinition.InitialAgent
                        ?? harnessProfile.InitialAgent;
                    bool hasPendingPlan =
                        pendingHandoff?.ShowContinueOn == true;
                    bool isExplicit = turnDefinition.ExplicitRoute;
                    context = new AgentContext
                    {
                        SolutionPath = solutionPath,
                        ContextManager = contextManager,
                        CurrentUserContent = turnPrompt,
                        CancellationToken = CancellationToken.None,
                        IsExplicitRoute = isExplicit,
                        ExplicitRouteTarget = isExplicit
                            ? initialAgentType
                            : null,
                        IsPlanningMode = initialAgentType == AgentType.Plan,
                        ActivePlan = carriedPlan,
                        PlanFilePath = carriedPlan?.PlanFilePath,
                        ReadFileAsync = ReadFileAsync,
                    };

                    if (hasPendingPlan
                        && ((initialAgentType == AgentType.Ask
                                && !isExplicit)
                            || initialAgentType == AgentType.Plan))
                    {
                        context.PendingPlanOutput = pendingPlanOutput;
                        context.ExistingPlan = carriedPlan;
                        context.ExistingPlanMarkdown =
                            ReadPlanMarkdown(carriedPlan?.PlanFilePath);
                        context.IsPlanAdjustment = true;
                    }
                    if (hasPendingPlan
                        && initialAgentType == AgentType.Edit
                        && !context.IsPlanningMode)
                    {
                        context.ActivePlan = carriedPlan;
                        context.IsPlanningMode = true;
                    }

                    BaseAgent activeAgent =
                        factory.GetAgent(initialAgentType);
                    activeAgent.Context = context;
                    flowObserver.BeginHop(
                        turnIndex,
                        activeAgent.Definition.Type,
                        "turn_start");
                    var hopStopwatch = Stopwatch.StartNew();
                    result = await activeAgent.ExecuteAsync(
                        turnPrompt,
                        context);
                    flowObserver.EndHop(
                        result,
                        hopStopwatch.ElapsedMilliseconds);
                    finalAgent = activeAgent;

                    if (questionPolicy.ShouldBlockHandoff)
                    {
                        if (result.Handoff != null)
                        {
                            Console.WriteLine(
                                "  handoff blocked: clarification was not answered");
                        }
                    }
                    else if (harnessProfile.AutoFollowHandoffs)
                    {
                        (result, finalAgent) =
                            await FollowAutoHandoffsAsync(
                                activeAgent,
                                result,
                                context,
                                factory,
                                maxDepth:
                                    harnessProfile.MaxHandoffDepth,
                                continueOnHandoffs:
                                    turnDefinition.ContinueHandoffs,
                                turnIndex,
                                flowObserver);
                    }
                    else if (result.Handoff != null)
                    {
                        Console.WriteLine(
                            $"  handoff paused by profile: {result.Handoff.TargetAgent}");
                    }
                }

                turnStopwatch.Stop();
                AgentTaskPlan? latestPlan =
                    result.Plan ?? context.ActivePlan;
                if (latestPlan != null)
                    carriedPlan = latestPlan;

                if (result.Handoff?.ShowContinueOn == true)
                {
                    pendingHandoff = result.Handoff;
                    pendingHandoffSource = finalAgent;
                    pendingPlanOutput = result.Content;
                }
                else if (context.PlanAbandoned
                    || carriedPlan?.IsCompleted == true
                    || finalAgent.Definition.Type == AgentType.Plan
                    || finalAgent.Definition.Type == AgentType.Edit
                    || finalAgent.Definition.Type == AgentType.Build)
                {
                    pendingHandoff = null;
                    pendingHandoffSource = null;
                    pendingPlanOutput = null;
                }

                lastCompletedResult = result;
                simulatedHistory.Add((turnPrompt, result.Content ?? string.Empty));
                List<ChatApiMessage> afterTurnBeforeFold =
                    contextManager.GetFullContext();
                List<ChatApiMessage> turnMessagesBeforeFold =
                    afterTurnBeforeFold
                    .Skip(beforeTurn.Count)
                    .ToList();
                List<Dictionary<string, object?>> toolTrace =
                    BuildToolTrace(turnMessagesBeforeFold);
                List<Dictionary<string, object?>> turnVerificationEffects =
                    ExtractVerificationEffects(toolTrace);
                verificationEffects.AddRange(turnVerificationEffects);
                TurnFoldTurnResult? turnFoldResult = null;
                if (turnFoldRunner != null)
                {
                    turnFoldResult = await turnFoldRunner
                        .FoldPendingTurnsAsync(turnIndex, contextManager);
                    turnFoldPending += turnFoldResult.PendingTurns;
                    turnFoldCompleted += turnFoldResult.FoldedTurns;
                    turnFoldFailed += turnFoldResult.FailedTurns;
                    foldedTurnIndexes.AddRange(
                        turnFoldResult.FoldedTurnIndexes);
                    if (turnFoldResult.PendingTurns > 0)
                    {
                        Console.WriteLine(
                            $"  turn fold: pending={turnFoldResult.PendingTurns} "
                            + $"folded={turnFoldResult.FoldedTurns} "
                            + $"failed={turnFoldResult.FailedTurns}");
                    }
                }
                List<ChatApiMessage> afterTurn =
                    turnFoldResult?.FoldedTurns > 0
                        ? contextManager.GetFullContext()
                        : afterTurnBeforeFold;
                List<ChatApiMessage> turnMessages = afterTurn
                    .Skip(beforeTurn.Count)
                    .ToList();
                totalDurationMs += turnStopwatch.ElapsedMilliseconds;
                WorkspaceSnapshot afterTurnSnapshot =
                    WorkspaceSnapshot.Capture(caseDir);
                WorkspaceSnapshotDiff turnWorkspaceDiff =
                    beforeTurnSnapshot.Diff(afterTurnSnapshot);
                IReadOnlyList<AgentHopObservation> turnHops =
                    flowObserver.GetHopsForTurn(turnIndex);
                IReadOnlyList<PausedHandoffObservation> turnPausedHandoffs =
                    flowObserver.GetPausedHandoffsForTurn(turnIndex);

                long promptDelta = Math.Max(0, apiService.TotalPromptTokens - promptBefore);
                long completionDelta = Math.Max(0, apiService.TotalCompletionTokens - completionBefore);
                long hitDelta = Math.Max(0, apiService.TotalCacheHitTokens - hitBefore);
                long missDelta = Math.Max(0, apiService.TotalCacheMissTokens - missBefore);
                ContextStats afterTurnStats = contextManager.GetStats();
                string turnFileName = $"turns/turn-{turnIndex:000}.json";
                manifestTurns.Add(new Dictionary<string, object?>
                {
                    ["turn_index"] = turnIndex,
                    ["turn_id"] = $"headless-{caseId}-{turnIndex:000}",
                    ["file"] = turnFileName,
                    ["user_prompt"] = turnPrompt,
                    ["action"] = turnDefinition.Action,
                });

                turnDocuments.Add(new Dictionary<string, object?>
                {
                    ["schema"] = "deepseek-vs.turn-evaluation/1",
                    ["export_id"] = $"headless-{caseId}-{turnIndex:000}",
                    ["exported_at_utc"] = DateTime.UtcNow.ToString("O"),
                    ["source"] = BuildSource(
                        caseDir,
                        solutionPath,
                        options.Model,
                        harnessProfile,
                        sessionId),
                    ["turn"] = new Dictionary<string, object?>
                    {
                        ["turn_index"] = turnIndex,
                        ["action"] = turnDefinition.Action,
                        ["context_token_budget"] = turnTokenBudget,
                        ["user_simulated"] = userSimulation.Enabled && turnIndex > 1,
                        ["clarification"] = questionPolicy.TurnSummary(),
                        ["user"] = new Dictionary<string, object?>
                        {
                            ["content"] = turnPrompt,
                            ["attachments"] = Array.Empty<object>(),
                        },
                        ["assistant"] = new Dictionary<string, object?>
                        {
                            ["content"] = result.Content,
                            ["reasoning_content"] = result.ReasoningContent,
                            ["incomplete"] = !result.Success,
                            ["error_message"] = result.ErrorMessage,
                            ["changed_files"] = result.FileChanges.Select(file => new
                            {
                                file_path = file.FilePath,
                                lines_added = file.LinesAdded,
                                lines_removed = file.LinesRemoved,
                                description = file.BriefDescription,
                            }).ToArray(),
                            ["handoff"] = result.Handoff == null ? null : new
                            {
                                target_agent = result.Handoff.TargetAgent.ToString(),
                                label = result.Handoff.Label,
                                auto_send = result.Handoff.AutoSend,
                            },
                        },
                        ["branch"] = new Dictionary<string, object?>
                        {
                            ["id"] = $"headless-{caseId}",
                            ["title"] = caseElement.TryGetProperty("title", out JsonElement title)
                                ? title.GetString()
                                : caseId,
                        },
                    },
                    ["conversation"] = new Dictionary<string, object?>
                    {
                        ["full_api_history"] = afterTurn,
                        ["before_turn"] = beforeTurn,
                        ["turn_messages"] = turnMessages,
                        ["tool_trace"] = toolTrace,
                        ["context_debug"] = new
                        {
                            estimated_tokens = afterTurnStats.EstimatedTokens,
                            token_budget = afterTurnStats.TokenBudget,
                            usage_percent = Math.Round(
                                afterTurnStats.UsagePercent,
                                2),
                            system_prompt_tokens =
                                afterTurnStats.SystemPromptTokens,
                            compressed_turns =
                                afterTurnStats.CompressedTurns,
                            compressed_turns_delta = Math.Max(
                                0,
                                afterTurnStats.CompressedTurns
                                    - beforeTurnStats.CompressedTurns),
                            compression_triggered =
                                afterTurnStats.CompressedTurns
                                > beforeTurnStats.CompressedTurns,
                            compressed_summary_tokens =
                                afterTurnStats.CompressedSummaryTokens,
                            message_count = afterTurn.Count,
                            raw_message_count_before_fold =
                                afterTurnBeforeFold.Count,
                        },
                    },
                    ["agent_flow"] = new Dictionary<string, object?>
                    {
                        ["path"] = turnHops
                            .Where(hop => !hop.IsInternal)
                            .Select(hop => hop.Agent)
                            .ToArray(),
                        ["canonical_path"] = BuildCanonicalAgentPath(
                            turnHops
                                .Where(hop => !hop.IsInternal)
                                .ToList()),
                        ["edges"] = AgentFlowObserver.BuildEdges(
                            turnHops
                                .Where(hop => !hop.IsInternal)
                                .ToList()),
                        ["canonical_edges"] = AgentFlowObserver.BuildEdges(
                            turnHops
                                .Where(hop =>
                                    !hop.IsInternal
                                    && !hop.SummaryOnly)
                                .ToList()),
                        ["hops"] = turnHops,
                        ["paused_handoffs"] = turnPausedHandoffs,
                    },
                    ["turn_fold"] = turnFoldResult == null
                        ? null
                        : new
                        {
                            enabled = true,
                            pending_turns =
                                turnFoldResult.PendingTurns,
                            folded_turns =
                                turnFoldResult.FoldedTurns,
                            failed_turns =
                                turnFoldResult.FailedTurns,
                            folded_turn_indexes =
                                turnFoldResult.FoldedTurnIndexes,
                        },
                    ["workspace_effects"] = new Dictionary<string, object?>
                    {
                        ["added"] = turnWorkspaceDiff.Added,
                        ["modified"] = turnWorkspaceDiff.Modified,
                        ["deleted"] = turnWorkspaceDiff.Deleted,
                        ["changed"] = turnWorkspaceDiff.Changed,
                        ["change_count"] = turnWorkspaceDiff.ChangeCount,
                    },
                    ["verification_effects"] = turnVerificationEffects,
                    ["metrics"] = new Dictionary<string, object?>
                    {
                        ["scope"] = "latest_execution",
                        ["duration_ms"] = turnStopwatch.ElapsedMilliseconds,
                        ["prompt_tokens"] = promptDelta,
                        ["completion_tokens"] = completionDelta,
                        ["input_tokens"] = promptDelta,
                        ["output_tokens"] = completionDelta,
                        ["cache_hit_tokens"] = hitDelta,
                        ["cache_miss_tokens"] = missDelta,
                        ["terminated_reason"] = result.Success ? "completed" : "error",
                    },
                    ["judge_contract"] = new
                    {
                        schema = "deepseek-vs.judge-contract/1",
                        environment = "headless-existing-agent-services",
                    },
                });
            }

            sessionStarted.Stop();
            totalToolCalls = apiService.ObservedToolCallCount;
            subagentCallCount = apiService.ObservedSubagentCallCount;
            ContextStats finalContextStats = contextManager.GetStats();
            IReadOnlyList<string> compressionLogLines =
                compressionLog.Snapshot();
            WorkspaceSnapshot finalSnapshot = WorkspaceSnapshot.Capture(caseDir);
            WorkspaceSnapshotDiff workspaceDiff = initialSnapshot.Diff(finalSnapshot);
            var manifest = new Dictionary<string, object?>
            {
                ["schema"] = "deepseek-vs.session-evaluation/1",
                ["export_id"] = $"headless-{caseId}-{DateTime.UtcNow:yyyyMMdd-HHmmss}",
                ["exported_at_utc"] = DateTime.UtcNow.ToString("O"),
                ["turn_count"] = turnDocuments.Count,
                ["source"] = BuildSource(
                    caseDir,
                    solutionPath,
                    options.Model,
                    harnessProfile,
                    sessionId),
                ["harness_profile"] = new
                {
                    id = harnessProfile.Id,
                    description = harnessProfile.Description,
                    initial_agent = harnessProfile.InitialAgent.ToString(),
                    auto_follow_handoffs = harnessProfile.AutoFollowHandoffs,
                    max_handoff_depth = harnessProfile.MaxHandoffDepth,
                    context_token_budget =
                        harnessProfile.ContextTokenBudget,
                    auto_compression =
                        harnessProfile.AutoCompression,
                    auto_turn_fold = autoTurnFold,
                    compression_threshold =
                        harnessProfile.CompressionThreshold,
                    compression_target_ratio =
                        harnessProfile.CompressionTargetRatio,
                    aggressive_compression_target_ratio =
                        harnessProfile.AggressiveCompressionTargetRatio,
                },
                ["user_simulation"] = userSimulation.Enabled
                    ? new
                    {
                        enabled = true,
                        model = userSimulator?.Model,
                        max_turns = userSimulation.MaxTurns,
                    }
                    : null,
                ["question_policy"] = new
                {
                    mode = userSimulation.Enabled
                        ? "user_simulator"
                        : "recommended_or_first",
                    fixed_case_questions_are_never_invented = true,
                },
                ["workspace_snapshot"] = new
                {
                    schema = "deepseek-vs.workspace-snapshot/1",
                    file_count = finalSnapshot.FileCount,
                    changes = workspaceDiff,
                },
                ["execution_environment"] = ExecutionEnvironment.Describe(
                    harnessProfile,
                    autoTurnFold),
                ["session"] = new
                {
                    id = sessionId,
                    mode = options.ContextSnapshotIn != null
                        || options.ContextSnapshotOut != null
                        ? "shared"
                        : "isolated",
                    turn_number_offset = turnNumberOffset,
                    context_snapshot_in = options.ContextSnapshotIn,
                    context_snapshot_out = options.ContextSnapshotOut,
                    current_turn_index = contextManager.CurrentTurnIndex,
                    conversation_message_count =
                        contextManager.GetFullContext().Count,
                },
                ["turns"] = manifestTurns,
                ["turn_fold"] = new
                {
                    enabled = autoTurnFold,
                    pending_turns = turnFoldPending,
                    folded_turns = turnFoldCompleted,
                    failed_turns = turnFoldFailed,
                    folded_turn_indexes = foldedTurnIndexes,
                },
                ["flow_summary"] = flowObserver.BuildSessionSummary(
                    subagentCallCount,
                    verificationEffects),
                ["compression_log"] = new Dictionary<string, object?>
                {
                    ["schema"] = "deepseek-vs.compression-log/1",
                    ["entry_count"] = compressionLogLines.Count,
                    ["lines"] = compressionLogLines,
                },
                ["session_telemetry"] = new Dictionary<string, object?>
                {
                    ["turn_count"] = turnDocuments.Count,
                    ["user_turn_count"] = turnDocuments.Count,
                    ["model_turn_count"] = CountModelTurns(contextManager.GetFullContext()),
                    ["tool_call_count"] = totalToolCalls,
                    ["subagent_call_count"] = subagentCallCount,
                    ["api_request_count"] = flowObserver
                        .BuildSessionSummary(
                            subagentCallCount,
                            verificationEffects)["api_request_count"],
                    ["input_tokens"] = apiService.TotalPromptTokens,
                    ["output_tokens"] = apiService.TotalCompletionTokens,
                    ["cache_hit_tokens"] = apiService.TotalCacheHitTokens,
                    ["cache_miss_tokens"] = apiService.TotalCacheMissTokens,
                    ["cache_hit_rate"] = apiService.TotalCacheHitRate,
                    ["duration_ms"] = sessionStarted.ElapsedMilliseconds,
                    ["context_estimated_tokens"] =
                        finalContextStats.EstimatedTokens,
                    ["context_token_budget"] =
                        finalContextStats.TokenBudget,
                    ["context_compressed_turns"] =
                        finalContextStats.CompressedTurns,
                    ["context_compressed_turns_delta"] =
                        Math.Max(
                            0,
                            finalContextStats.CompressedTurns
                                - initialContextStats.CompressedTurns),
                    ["context_compressed_summary_tokens"] =
                        finalContextStats.CompressedSummaryTokens,
                    ["user_simulation_usage"] = userSimulator == null
                        ? null
                        : new
                        {
                            prompt_tokens = userSimulator.PromptTokens,
                            completion_tokens = userSimulator.CompletionTokens,
                            cache_hit_tokens = userSimulator.CacheHitTokens,
                            cache_miss_tokens = userSimulator.CacheMissTokens,
                            cache_hit_rate = userSimulator.CacheHitRate,
                        },
                },
            };

            string archivePath = Path.GetFullPath(options.ArchivePath);
            string fullLogText = scenarioLog?.Snapshot() ?? string.Empty;
            WriteSessionArchive(
                archivePath,
                manifest,
                turnDocuments,
                finalSnapshot,
                caseDir,
                compressionLogLines,
                fullLogText);
            if (!string.IsNullOrWhiteSpace(options.CompressionLogPath))
            {
                string compressionLogPath =
                    Path.GetFullPath(options.CompressionLogPath);
                Directory.CreateDirectory(
                    Path.GetDirectoryName(compressionLogPath)!);
                File.WriteAllLines(
                    compressionLogPath,
                    compressionLogLines,
                    new UTF8Encoding(false));
            }
            if (!string.IsNullOrWhiteSpace(options.TranscriptPath))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(options.TranscriptPath))!);
                File.WriteAllText(
                    Path.GetFullPath(options.TranscriptPath),
                    JsonSerializer.Serialize(new
                    {
                        schema = "deepseek-vs.headless-transcript/1",
                        case_id = caseId,
                        session_id = sessionId,
                        session_mode = options.ContextSnapshotIn != null
                            || options.ContextSnapshotOut != null
                            ? "shared"
                            : "isolated",
                        turn_number_offset = turnNumberOffset,
                        model = options.Model,
                        manifest,
                        turns = turnDocuments,
                    }, JsonOptions),
                    new UTF8Encoding(false));
            }
            if (!string.IsNullOrWhiteSpace(options.ContextSnapshotOut))
            {
                string snapshotOut =
                    Path.GetFullPath(options.ContextSnapshotOut!);
                Directory.CreateDirectory(
                    Path.GetDirectoryName(snapshotOut)!);
                File.WriteAllText(
                    snapshotOut,
                    JsonSerializer.Serialize(
                        contextManager.ExportSnapshot(),
                        SnapshotJsonOptions),
                    new UTF8Encoding(false));
            }

            Console.WriteLine(
                $"[{caseId}] completed: turns={turnDocuments.Count}, "
                + $"tools={totalToolCalls}, duration_ms={totalDurationMs}");
            Console.WriteLine($"Archive: {archivePath}");
            return 0;
        }

        private static async Task<(AgentResult Result, BaseAgent FinalAgent)>
            FollowAutoHandoffsAsync(
            BaseAgent sourceAgent,
            AgentResult result,
            AgentContext context,
            AgentFactory factory,
            int maxDepth,
            bool continueOnHandoffs,
            int turnIndex,
            AgentFlowObserver flowObserver)
        {
            BaseAgent currentAgent = sourceAgent;
            AgentTaskPlan? activePlan = result.Plan ?? context.ActivePlan;
            AgentHandoff? pendingChainBack = null;
            string originalUserRequest =
                context.CurrentUserContent ?? string.Empty;
            int depth = 0;
            while (result.Handoff != null
                && depth < maxDepth
                && !context.CancellationToken.IsCancellationRequested
                && result.Plan?.IsCancelled != true)
            {
                AgentHandoff handoff = result.Handoff;
                if (handoff.ChainBack && handoff.SourceAgent.HasValue)
                    pendingChainBack = handoff;

                CaptureHandoffForwardedMessages(
                    currentAgent,
                    handoff,
                    result);

                if (handoff.ShowContinueOn && !continueOnHandoffs)
                {
                    flowObserver.RecordPausedHandoff(
                        turnIndex,
                        currentAgent.Definition.Type,
                        handoff);
                    Console.WriteLine(
                        $"  handoff paused: {handoff.TargetAgent} "
                        + $"({handoff.Label})");
                    break;
                }
                if (!handoff.AutoSend && !handoff.ShowContinueOn)
                    break;

                depth++;
                string trigger = handoff.IsChainBackContinuation
                    ? "chain_back"
                    : handoff.ShowContinueOn
                        ? "continue_handoff"
                        : "auto_handoff";
                Console.WriteLine(
                    $"  handoff: {currentAgent.Definition.Type} -> "
                    + $"{handoff.TargetAgent} ({trigger})");
                BaseAgent targetAgent =
                    factory.GetAgent(handoff.TargetAgent);
                targetAgent.Context = context;
                context.IsChainBackContinuation =
                    handoff.IsChainBackContinuation;
                flowObserver.BeginHop(
                    turnIndex,
                    targetAgent.Definition.Type,
                    trigger,
                    currentAgent.Definition.Type,
                    handoff);
                var hopStopwatch = Stopwatch.StartNew();
                AgentResult? completedHop = null;
                try
                {
                    completedHop = await targetAgent.ExecuteHandoffAsync(
                        handoff,
                        context,
                        activePlan,
                        factory);
                }
                finally
                {
                    if (handoff.IsChainBackContinuation)
                        context.IsChainBackContinuation = false;
                    flowObserver.EndHop(
                        completedHop ?? new AgentResult
                        {
                            Success = false,
                            ErrorMessage =
                                "Handoff execution threw before returning.",
                        },
                        hopStopwatch.ElapsedMilliseconds);
                }

                result = completedHop!;
                currentAgent = targetAgent;
                activePlan = result.Plan ?? context.ActivePlan;

                if (pendingChainBack != null)
                {
                    AgentHandoff chainBack = BuildChainBackHandoff(
                        pendingChainBack,
                        result,
                        originalUserRequest);
                    if (result.Handoff == null)
                    {
                        result.Handoff = chainBack;
                        pendingChainBack = null;
                    }
                    else if (result.Handoff.AutoSend
                        && result.Handoff.TargetAgent
                            == chainBack.TargetAgent)
                    {
                        MergeChainBackIntoHandoff(
                            result.Handoff,
                            chainBack);
                        pendingChainBack = null;
                    }
                }
            }

            return (result, currentAgent);
        }

        private static void CaptureHandoffForwardedMessages(
            BaseAgent sourceAgent,
            AgentHandoff handoff,
            AgentResult? completedSourceResult)
        {
            List<ChatApiMessage>? snapshot = completedSourceResult == null
                ? sourceAgent.SnapshotHandoffCacheMessages()
                : sourceAgent.SnapshotHandoffCacheMessages(
                    completedSourceResult);
            if (snapshot != null && snapshot.Count > 0)
                handoff.ForwardedMessages = snapshot;
        }

        private static AgentHandoff BuildChainBackHandoff(
            AgentHandoff completedHandoff,
            AgentResult targetResult,
            string originalUserRequest)
        {
            AgentType source =
                completedHandoff.SourceAgent ?? AgentType.Ask;
            string outcome =
                targetResult.Content?.Trim() ?? string.Empty;
            if (outcome.Length > 12000)
            {
                outcome = outcome.Substring(0, 12000)
                    + "\n\n...(target agent output truncated)";
            }

            var localization = LocalizationService.Instance;
            return new AgentHandoff
            {
                Label = localization.Format("agent.chainback.label", source),
                TargetAgent = source,
                SourceAgent = completedHandoff.TargetAgent,
                Prompt = localization.Format(
                    "agent.chainback.prompt",
                    completedHandoff.TargetAgent,
                    string.IsNullOrWhiteSpace(outcome)
                        ? "(target agent returned no content)"
                        : outcome,
                    originalUserRequest ?? string.Empty),
                AutoSend = true,
                ShowContinueOn = false,
                ChainBack = false,
                IsChainBackContinuation = true,
            };
        }

        private static void MergeChainBackIntoHandoff(
            AgentHandoff handoff,
            AgentHandoff chainBack)
        {
            var localization = LocalizationService.Instance;
            if (handoff.TargetAgent == AgentType.Ask)
            {
                handoff.Prompt = (handoff.Prompt ?? string.Empty).TrimEnd()
                    + "\n\n"
                    + localization["agent.chainback.summaryContinuationPrompt"];
            }
            else
            {
                handoff.Prompt = (handoff.Prompt ?? string.Empty)
                    + "\n\n" + chainBack.Prompt;
            }
            handoff.IsChainBackContinuation = true;
        }

        private static string? ReadPlanMarkdown(string? path)
        {
            try
            {
                return !string.IsNullOrWhiteSpace(path)
                    && File.Exists(path)
                    ? File.ReadAllText(path)
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private static string[] BuildCanonicalAgentPath(
            IReadOnlyList<AgentHopObservation> hops)
        {
            return hops
                .Where(hop => !hop.SummaryOnly)
                .Select(hop => hop.Agent)
                .ToArray();
        }

        private static List<Dictionary<string, object?>>
            ExtractVerificationEffects(
                IReadOnlyList<Dictionary<string, object?>> toolTrace)
        {
            var effects = new List<Dictionary<string, object?>>();
            foreach (Dictionary<string, object?> trace in toolTrace)
            {
                string toolName = Convert.ToString(
                    trace.TryGetValue("tool_name", out object? name)
                        ? name
                        : string.Empty) ?? string.Empty;
                if (!string.Equals(
                        toolName,
                        "run_tests",
                        StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(
                        toolName,
                        "build_solution",
                        StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string output = Convert.ToString(
                    trace.TryGetValue("result", out object? rawResult)
                        ? rawResult
                        : string.Empty) ?? string.Empty;
                var effect = new Dictionary<string, object?>
                {
                    ["tool"] = toolName,
                    ["result_classification"] =
                        trace.TryGetValue(
                            "result_classification",
                            out object? classification)
                            ? classification
                            : "Unknown",
                };

                if (string.Equals(
                    toolName,
                    "run_tests",
                    StringComparison.OrdinalIgnoreCase))
                {
                    int total = ReadRegexInteger(output, @"total=(\d+)");
                    int passed = ReadRegexInteger(output, @"passed=(\d+)");
                    int failed = ReadRegexInteger(output, @"failed=(\d+)");
                    bool passedResult = total > 0 && failed == 0
                        && !output.StartsWith(
                            "Error:",
                            StringComparison.OrdinalIgnoreCase)
                        && !output.StartsWith(
                            "Timeout:",
                            StringComparison.OrdinalIgnoreCase);
                    effect["total"] = total;
                    effect["passed"] = passed;
                    effect["failed"] = failed;
                    effect["status"] = passedResult
                        ? "passed"
                        : output.StartsWith(
                            "NO_TESTS:",
                            StringComparison.Ordinal)
                            ? "no_tests"
                            : "failed";
                    effect["success"] = passedResult;
                }
                else
                {
                    bool buildPassed = output.IndexOf(
                            "Build succeeded",
                            StringComparison.OrdinalIgnoreCase) >= 0
                        && output.IndexOf(
                            "Build FAILED",
                            StringComparison.OrdinalIgnoreCase) < 0;
                    effect["status"] = buildPassed
                        ? "passed"
                        : "failed";
                    effect["success"] = buildPassed;
                }

                effect["output_excerpt"] = output.Length <= 500
                    ? output
                    : output.Substring(0, 500);
                effects.Add(effect);
            }
            return effects;
        }

        private static int ReadRegexInteger(
            string value,
            string pattern)
        {
            System.Text.RegularExpressions.Match match =
                System.Text.RegularExpressions.Regex.Match(
                    value ?? string.Empty,
                    pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            return match.Success
                && int.TryParse(match.Groups[1].Value, out int parsed)
                ? parsed
                : 0;
        }

        private static void BindAgentCallbacks(
            AgentFactory factory,
            string workspaceRoot,
            AgentQuestionPolicy questionPolicy)
        {
            BaseAgent[] agents =
            {
                factory.AskAgent,
                factory.ExploreAgent,
                factory.PlanAgent,
                factory.EditAgent,
                factory.BuildAgent,
            };

            foreach (BaseAgent agent in agents)
            {
                BaseAgent captured = agent;
                captured.PermissionRequested += request =>
                {
                    bool redirectToDedicatedGuard =
                        string.Equals(
                            request.ActionType,
                            "terminal_command",
                            StringComparison.OrdinalIgnoreCase)
                        && HeadlessToolBridge.IsBuildOrTestCommand(request.Command);
                    bool approved = redirectToDedicatedGuard
                        || IsSafePermission(request, workspaceRoot);
                    string evidence = (request.Command ?? string.Empty)
                        .Replace('\r', ' ')
                        .Replace('\n', ' ')
                        .Trim();
                    if (evidence.Length > 600)
                        evidence = evidence.Substring(0, 600) + "...";
                    string decision = redirectToDedicatedGuard
                        ? "redirected to dedicated-tool guard"
                        : approved ? "approved" : "denied";
                    Console.WriteLine(
                        $"  permission {decision}: "
                        + $"{request.ActionType} {request.Title}"
                        + (evidence.Length > 0 ? $" [{evidence}]" : string.Empty));
                    captured.RespondToPermission(request.RequestId, approved);
                };
                captured.QuestionsRequested += request =>
                {
                    string answers = questionPolicy.Answer(request);
                    var summary = questionPolicy.TurnSummary();
                    Console.WriteLine(
                        $"  question policy: requests={summary["requests"]} "
                        + $"simulated={summary["simulated_answers"]} "
                        + $"default={summary["default_answers"]} "
                        + $"skipped={summary["skipped_answers"]}");
                    captured.RespondToQuestions(
                        request.RequestId,
                        answers);
                };
            }
        }

        private static bool IsSafePermission(
            AgentPermissionRequest request,
            string workspaceRoot)
        {
            if (string.Equals(request.ActionType, "file_write", StringComparison.OrdinalIgnoreCase))
            {
                if (request.FilePaths.Count > 0)
                {
                    return request.FilePaths.All(path =>
                        IsWithinWorkspace(path, workspaceRoot));
                }

                string evidence = (request.Command ?? string.Empty)
                    + "\n"
                    + (request.Detail ?? string.Empty);
                System.Text.RegularExpressions.MatchCollection absolutePaths =
                    System.Text.RegularExpressions.Regex.Matches(
                        evidence,
                        @"[A-Za-z]:\\[^""'\r\n;]+");
                return absolutePaths
                    .Cast<System.Text.RegularExpressions.Match>()
                    .All(match => IsWithinWorkspace(match.Value.Trim(), workspaceRoot));
            }

            if (string.Equals(request.ActionType, "web_access", StringComparison.OrdinalIgnoreCase))
                return false;

            if (string.Equals(request.ActionType, "terminal_command", StringComparison.OrdinalIgnoreCase))
                return IsSafeTerminalCommand(request.Command);

            return false;
        }

        private static bool IsSafeTerminalCommand(string command)
        {
            string value = (command ?? string.Empty).Trim();
            if (value.Length == 0)
                return false;

            string[] deniedTokens =
            {
                "remove-item", "rm -rf", " rm ", "del ", "rmdir", "format ",
                "shutdown", "restart-computer", "set-executionpolicy",
                "git push", "git reset", "git clean", "git checkout", "git switch",
                "invoke-webrequest", "curl ", "wget ",
            };
            if (deniedTokens.Any(token =>
                value.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0))
            {
                return false;
            }

            string[] allowedPrefixes =
            {
                "git status", "git diff", "git log", "git show",
                "git rev-parse", "git branch --show-current",
                "get-childitem", "test-path", "rg ", "findstr ", "where.exe ",
            };
            return allowedPrefixes.Any(prefix =>
                value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsWithinWorkspace(string path, string workspaceRoot)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            string fullPath = Path.GetFullPath(path);
            string root = Path.GetFullPath(workspaceRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            return fullPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                || string.Equals(
                    fullPath.TrimEnd(Path.DirectorySeparatorChar),
                    root.TrimEnd(Path.DirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
        }

        private static List<Dictionary<string, object?>> BuildToolTrace(
            List<ChatApiMessage> turnMessages)
        {
            var trace = new List<Dictionary<string, object?>>();
            foreach (ChatApiMessage message in turnMessages)
            {
                if (!string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                    || message.ToolCalls == null)
                {
                    continue;
                }

                foreach (ToolCall call in message.ToolCalls)
                {
                    ChatApiMessage? resultMessage = turnMessages.FirstOrDefault(item =>
                        string.Equals(item.Role, "tool", StringComparison.OrdinalIgnoreCase)
                        && string.Equals(item.ToolCallId, call.Id, StringComparison.Ordinal));
                    string result = resultMessage?.Content ?? string.Empty;
                    trace.Add(new Dictionary<string, object?>
                    {
                        ["tool_name"] = call.Function.Name,
                        ["arguments"] = call.Function.Arguments,
                        ["result"] = result,
                        ["result_classification"] = ClassifyToolResult(result),
                    });
                }
            }
            return trace;
        }

        private static string ClassifyToolResult(string result)
        {
            if (result.StartsWith("[BLOCKED]", StringComparison.OrdinalIgnoreCase))
                return "Blocked";
            if (result.StartsWith("用户跳过", StringComparison.OrdinalIgnoreCase)
                || result.StartsWith("User skipped", StringComparison.OrdinalIgnoreCase))
                return "Blocked";
            if (result.StartsWith("Timeout:", StringComparison.OrdinalIgnoreCase))
                return "Timeout";
            if (result.StartsWith("Error:", StringComparison.OrdinalIgnoreCase))
                return "ToolError";
            return "Success";
        }

        private static int CountModelTurns(List<ChatApiMessage> messages)
        {
            return messages.Count(message =>
                string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase));
        }

        private static Dictionary<string, object?> BuildSource(
            string caseDir,
            string solutionPath,
            string model,
            HarnessProfile harnessProfile,
            string sessionId)
        {
            return new Dictionary<string, object?>
            {
                ["extension_version"] = typeof(DeepSeekProvider).Assembly.GetName().Version?.ToString(),
                ["session_id"] = sessionId,
                ["session_title"] = Path.GetFileName(caseDir),
                ["model"] = model,
                ["workspace_name"] = Path.GetFileName(caseDir),
                ["solution_path"] = solutionPath,
                ["harness_profile"] = harnessProfile.Id,
            };
        }

        private static string BuildHeadlessSystemPrompt(
            string solutionPath)
        {
            string systemPrompt = AiPrompts.DefaultSystemPrompt;
            systemPrompt += "\n\n" + AiPrompts.MultiAgentSystemPromptFragment;
            systemPrompt += "\n\n" + AiPrompts.MemoryInstructionsFragment;

            string workspaceRoot = solutionPath;
            try
            {
                if (File.Exists(workspaceRoot)
                    && Path.GetExtension(workspaceRoot).StartsWith(
                        ".sln",
                        StringComparison.OrdinalIgnoreCase))
                {
                    workspaceRoot =
                        Path.GetDirectoryName(workspaceRoot)
                        ?? workspaceRoot;
                }
            }
            catch
            {
                // Keep the original path if it cannot be inspected.
            }
            systemPrompt += string.Format(
                LocalizationService.Instance["system.workspaceInfo"],
                workspaceRoot);
            return systemPrompt;
        }

        private static int RunSessionSnapshotSelfTest()
        {
            string tempDir = Path.Combine(
                Path.GetTempPath(),
                "deepseek-vs-session-snapshot-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);
            try
            {
                string snapshotPath = Path.Combine(tempDir, "session.json");
                var source = new ConversationContextManager
                {
                    CurrentModel = "snapshot-self-test",
                };
                source.SetSolutionPath(
                    Path.Combine(tempDir, "Sample.sln"));
                source.SetIdeContext("[snapshot self-test]");
                source.AddUserMessage("first request");
                source.AddAssistantMessage("first response");

                File.WriteAllText(
                    snapshotPath,
                    JsonSerializer.Serialize(
                        source.ExportSnapshot(),
                        SnapshotJsonOptions),
                    new UTF8Encoding(false));

                SessionHistorySnapshot loaded =
                    JsonSerializer.Deserialize<SessionHistorySnapshot>(
                        File.ReadAllText(snapshotPath),
                        SnapshotJsonOptions)
                    ?? throw new InvalidOperationException(
                        "Snapshot self-test deserialized null.");
                var restored = new ConversationContextManager
                {
                    CurrentModel = "snapshot-self-test",
                };
                restored.Restore(loaded);
                restored.AddUserMessage("second request");

                if (restored.CurrentTurnIndex != 2
                    || restored.GetFullContext().Count != 3)
                {
                    throw new InvalidOperationException(
                        "Snapshot self-test did not preserve session state: "
                        + $"turn={restored.CurrentTurnIndex}, "
                        + $"messages={restored.GetFullContext().Count}");
                }
                Console.WriteLine(
                    "Session snapshot self-test passed: "
                    + "serialized, restored, and continued the same conversation.");
                return 0;
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, recursive: true);
            }
        }

        private static Task<string?> ReadFileAsync(string path)
        {
            if (!File.Exists(path))
                return Task.FromResult<string?>(null);
            return Task.Run(() => (string?)File.ReadAllText(path));
        }

        private static string FindSolution(string caseDir)
        {
            string[] candidates = Directory
                .GetFiles(caseDir, "*", SearchOption.TopDirectoryOnly)
                .Where(path =>
                    string.Equals(
                        Path.GetExtension(path),
                        ".slnx",
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        Path.GetExtension(path),
                        ".sln",
                        StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        Path.GetFileName(path),
                        "CMakeLists.txt",
                        StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (candidates.Length != 1)
            {
                throw new InvalidOperationException(
                    $"Expected exactly one solution file in {caseDir}, found {candidates.Length}.");
            }
            return candidates[0];
        }

        private static string GetRequiredString(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out JsonElement value)
                || string.IsNullOrWhiteSpace(value.GetString()))
            {
                throw new InvalidOperationException($"Missing required string '{property}'.");
            }
            return value.GetString()!;
        }

        private static void WriteSessionArchive(
            string archivePath,
            Dictionary<string, object?> manifest,
            List<Dictionary<string, object?>> turns,
            WorkspaceSnapshot workspaceSnapshot,
            string workspaceRoot,
            IReadOnlyList<string> compressionLogLines,
            string fullLogText)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);
            if (File.Exists(archivePath))
                File.Delete(archivePath);

            using FileStream stream = File.Create(archivePath);
            using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
            WriteZipEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest, JsonOptions));
            for (int index = 0; index < turns.Count; index++)
            {
                WriteZipEntry(
                    archive,
                    $"turns/turn-{index + 1:000}.json",
                    JsonSerializer.Serialize(turns[index], JsonOptions));
            }
            WriteZipEntry(
                archive,
                "logs/compression.log",
                compressionLogLines.Count == 0
                    ? string.Empty
                    : string.Join(
                        Environment.NewLine,
                        compressionLogLines)
                        + Environment.NewLine);
            if (!string.IsNullOrWhiteSpace(fullLogText))
                WriteZipEntry(archive, "logs/full.log", fullLogText);
            workspaceSnapshot.WriteToArchive(archive, workspaceRoot);
        }

        private static void WriteZipEntry(ZipArchive archive, string name, string content)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using StreamWriter writer = new(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }

        private sealed class TurnDefinition
        {
            public int Turn { get; set; }

            public string Prompt { get; set; } = string.Empty;

            public string Action { get; set; } = "user_prompt";

            public AgentType? InitialAgent { get; set; }

            public bool ExplicitRoute { get; set; }

            public bool ContinueHandoffs { get; set; }

            public int? ContextTokenBudget { get; set; }

            public static TurnDefinition Parse(
                JsonElement element,
                int defaultTurn)
            {
                string prompt = element.TryGetProperty(
                        "user_prompt",
                        out _)
                    ? GetRequiredString(element, "user_prompt")
                    : GetRequiredString(element, "prompt");
                string action = ReadOptionalString(
                        element,
                        "action")
                    ?? "user_prompt";
                AgentType? initialAgent = null;
                string? initialAgentText = ReadOptionalString(
                    element,
                    "initial_agent");
                if (!string.IsNullOrWhiteSpace(initialAgentText))
                {
                    initialAgent = Enum.TryParse(
                        initialAgentText,
                        ignoreCase: true,
                        out AgentType parsedAgent)
                        ? parsedAgent
                        : throw new InvalidOperationException(
                            $"Unknown initial_agent: {initialAgentText}");
                }

                int? contextTokenBudget = ReadOptionalInteger(
                    element,
                    "context_token_budget");
                if (contextTokenBudget is <= 0)
                {
                    throw new InvalidOperationException(
                        "context_token_budget must be positive.");
                }

                return new TurnDefinition
                {
                    Turn = element.TryGetProperty(
                            "turn",
                            out JsonElement turnNumber)
                        ? turnNumber.GetInt32()
                        : defaultTurn,
                    Prompt = prompt,
                    Action = action,
                    InitialAgent = initialAgent,
                    ExplicitRoute = ReadOptionalBoolean(
                        element,
                        "explicit_route",
                        false),
                    ContinueHandoffs = ReadOptionalBoolean(
                        element,
                        "continue_handoffs",
                        false),
                    ContextTokenBudget = contextTokenBudget,
                };
            }

            private static string? ReadOptionalString(
                JsonElement element,
                string name)
            {
                return element.TryGetProperty(
                        name,
                        out JsonElement value)
                    && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
            }

            private static bool ReadOptionalBoolean(
                JsonElement element,
                string name,
                bool fallback)
            {
                return element.TryGetProperty(
                        name,
                        out JsonElement value)
                    && (value.ValueKind == JsonValueKind.True
                        || value.ValueKind == JsonValueKind.False)
                    ? value.GetBoolean()
                    : fallback;
            }

            private static int? ReadOptionalInteger(
                JsonElement element,
                string name)
            {
                return element.TryGetProperty(
                        name,
                        out JsonElement value)
                    && value.ValueKind == JsonValueKind.Number
                    && value.TryGetInt32(out int result)
                    ? result
                    : null;
            }
        }

        private sealed class RunnerOptions
        {
            public string CaseDirectory { get; private set; } = string.Empty;
            public string ArchivePath { get; private set; } = string.Empty;
            public string? TranscriptPath { get; private set; }
            public string? CompressionLogPath { get; private set; }
            public string? FullLogPath { get; private set; }
            public string? ApiDumpDirectory { get; private set; }
            public string? SessionId { get; private set; }
            public string? ContextSnapshotIn { get; private set; }
            public string? ContextSnapshotOut { get; private set; }
            public int? TurnNumberOffset { get; private set; }
            public string Model { get; private set; } = "deepseek-flash";
            public string BaseUrl { get; private set; } = "https://api.deepseek.com";
            public string? HarnessProfilePath { get; private set; }
            public string? UserSimModel { get; private set; }
            public int? MaxTurns { get; private set; }
            public bool? TurnFoldOverride { get; private set; }

            public static RunnerOptions Parse(string[] args)
            {
                var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                for (int index = 0; index < args.Length; index++)
                {
                    string arg = args[index];
                    if (!arg.StartsWith("--", StringComparison.Ordinal))
                        throw new ArgumentException($"Unexpected argument: {arg}");
                    if (index + 1 >= args.Length)
                        throw new ArgumentException($"Missing value for {arg}");
                    values[arg.Substring(2)] = args[++index];
                }

                if (!values.TryGetValue("case-dir", out string? caseDir))
                    throw new ArgumentException("--case-dir is required.");
                if (!values.TryGetValue("archive", out string? archive))
                    throw new ArgumentException("--archive is required.");

                return new RunnerOptions
                {
                    CaseDirectory = caseDir,
                    ArchivePath = archive,
                    TranscriptPath = GetValue(values, "transcript"),
                    CompressionLogPath = GetValue(values, "compression-log"),
                    FullLogPath = GetValue(values, "full-log"),
                    ApiDumpDirectory = GetValue(values, "api-dump-dir"),
                    SessionId = GetValue(values, "session-id"),
                    ContextSnapshotIn = GetValue(
                        values,
                        "context-snapshot-in"),
                    ContextSnapshotOut = GetValue(
                        values,
                        "context-snapshot-out"),
                    TurnNumberOffset = ParseOptionalInteger(
                        values,
                        "turn-number-offset"),
                    Model = GetValue(values, "model") ?? "deepseek-flash",
                    BaseUrl = GetValue(values, "base-url") ?? "https://api.deepseek.com",
                    HarnessProfilePath = GetValue(values, "harness-profile"),
                    UserSimModel = GetValue(values, "user-sim-model"),
                    MaxTurns = ParseOptionalInteger(values, "max-turns"),
                    TurnFoldOverride = ParseOptionalBoolean(
                        values,
                        "turn-fold"),
                };
            }

            private static string? GetValue(
                Dictionary<string, string> values,
                string key)
            {
                return values.TryGetValue(key, out string? value) ? value : null;
            }

            private static int? ParseOptionalInteger(
                Dictionary<string, string> values,
                string key)
            {
                string? value = GetValue(values, key);
                if (string.IsNullOrWhiteSpace(value))
                    return null;
                return int.TryParse(value, out int parsed)
                    ? parsed
                    : throw new ArgumentException($"--{key} must be an integer.");
            }

            private static bool? ParseOptionalBoolean(
                Dictionary<string, string> values,
                string key)
            {
                string? value = GetValue(values, key);
                if (string.IsNullOrWhiteSpace(value))
                    return null;

                string normalized = value!.Trim();
                if (string.Equals(
                    normalized,
                    "1",
                    StringComparison.Ordinal))
                {
                    return true;
                }
                if (string.Equals(
                    normalized,
                    "0",
                    StringComparison.Ordinal))
                {
                    return false;
                }

                return bool.TryParse(normalized, out bool parsed)
                    ? parsed
                    : throw new ArgumentException(
                        $"--{key} must be true or false.");
            }
        }
    }
}
