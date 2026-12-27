using DeepSeek_v4_for_VisualStudio.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace BenchmarkRunner
{
    /// <summary>
    /// Handles Agent clarification requests. Simulated-user cases ask the
    /// simulator; fixed-script cases choose the recommended option when one is
    /// marked, otherwise the first option.
    /// </summary>
    internal sealed class AgentQuestionPolicy
    {
        private readonly UserSimulationConfig _simulation;
        private readonly UserSimulator? _simulator;
        private int _turnQuestionRequests;
        private int _turnSimulatedAnswers;
        private int _turnDefaultAnswers;

        public AgentQuestionPolicy(
            UserSimulationConfig simulation,
            UserSimulator? simulator)
        {
            _simulation = simulation;
            _simulator = simulator;
        }

        public bool ShouldBlockHandoff => false;

        public void BeginTurn()
        {
            _turnQuestionRequests = 0;
            _turnSimulatedAnswers = 0;
            _turnDefaultAnswers = 0;
        }

        public string Answer(AgentQuestionRequest request)
        {
            _turnQuestionRequests++;
            if (_simulation.Enabled && _simulator != null)
            {
                try
                {
                    string? simulated = _simulator
                        .AnswerQuestionsAsync(
                            _simulation,
                            request.Questions,
                            System.Threading.CancellationToken.None)
                        .GetAwaiter()
                        .GetResult();
                    if (IsValidAnswerArray(simulated, request.Questions.Count))
                    {
                        _turnSimulatedAnswers++;
                        return simulated!;
                    }
                }
                catch (Exception ex)
                {
                    Console.WriteLine(
                        $"  simulated question failed: {ex.Message}");
                }
            }

            _turnDefaultAnswers++;
            return BuildDefaultAnswers(request.Questions);
        }

        public Dictionary<string, object?> TurnSummary()
        {
            return new Dictionary<string, object?>
            {
                ["mode"] = _simulation.Enabled
                    ? "user_simulator"
                    : "recommended_or_first",
                ["requests"] = _turnQuestionRequests,
                ["simulated_answers"] = _turnSimulatedAnswers,
                ["default_answers"] = _turnDefaultAnswers,
                ["skipped_answers"] = 0,
                ["handoff_blocked"] = ShouldBlockHandoff,
            };
        }

        private static string BuildDefaultAnswers(
            IReadOnlyList<AgentQuestion>? questions)
        {
            var answers = (questions ?? Array.Empty<AgentQuestion>())
                .Select(question =>
                {
                    List<QuestionOption> options =
                        (question.Options ?? new List<QuestionOption>())
                        .Where(option =>
                            !string.IsNullOrWhiteSpace(option.Label))
                        .ToList();
                    List<QuestionOption> recommended = options
                        .Where(IsRecommended)
                        .ToList();
                    List<string> selected = new();

                    if (question.MultiSelect)
                    {
                        if (recommended.Count > 0)
                        {
                            selected.AddRange(
                                recommended.Select(option => option.Label.Trim()));
                        }
                        else if (options.Count > 0)
                        {
                            selected.Add(options[0].Label.Trim());
                        }
                    }
                    else if (recommended.Count > 0)
                    {
                        selected.Add(recommended[0].Label.Trim());
                    }
                    else if (options.Count > 0)
                    {
                        selected.Add(options[0].Label.Trim());
                    }

                    string freeText = selected.Count == 0
                        && question.AllowFreeformInput
                        ? "请按你的推荐方案处理。"
                        : string.Empty;
                    return new Dictionary<string, object?>
                    {
                        ["selectedOptions"] = selected
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray(),
                        ["freeText"] = freeText,
                        ["skipped"] = false,
                    };
                })
                .ToArray();
            return JsonSerializer.Serialize(answers);
        }

        private static bool IsRecommended(QuestionOption option)
        {
            return ContainsRecommendation(option.Label)
                || ContainsRecommendation(option.Description);
        }

        private static bool ContainsRecommendation(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;

            string value = text!.Trim();
            if (value.Contains("不推荐", StringComparison.Ordinal)
                || value.Contains("非推荐", StringComparison.Ordinal)
                || value.Contains("未推荐", StringComparison.Ordinal)
                || value.IndexOf(
                    "not recommended",
                    StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf(
                    "not recommend",
                    StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return value.Contains("推荐", StringComparison.Ordinal)
                || value.IndexOf(
                    "recommended",
                    StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf(
                    "recommend",
                    StringComparison.OrdinalIgnoreCase) >= 0
                || value.IndexOf(
                    "preferred",
                    StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static bool IsValidAnswerArray(string? json, int expectedCount)
        {
            if (string.IsNullOrWhiteSpace(json))
                return false;
            try
            {
                using JsonDocument document = JsonDocument.Parse(json!);
                return document.RootElement.ValueKind == JsonValueKind.Array
                    && document.RootElement.GetArrayLength() == expectedCount;
            }
            catch (JsonException)
            {
                return false;
            }
        }
    }
}
