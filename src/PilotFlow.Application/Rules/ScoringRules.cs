using PilotFlow.Domain.Evaluation;

namespace PilotFlow.Application.Rules;

public sealed record ScoringRuleVersion(string Version, IReadOnlyDictionary<string, string> Formulas);

public interface IScoringRuleStore
{
    Task<ScoringRuleVersion> GetActiveAsync(CancellationToken cancellationToken);
    Task<CompiledScoringRules?> GetScoringAsync(string version, CancellationToken cancellationToken);
    Task<ScoringRuleVersion?> PublishAsync(ScoringRuleVersion rules, string author, CancellationToken cancellationToken);
}

public sealed class CompiledScoringRules
{
    private static readonly string[] Criteria = ["revenueShare", "margin", "salesGrowth", "load", "productionType", "labor"];
    private static readonly Dictionary<string, string[]> Variables = new(StringComparer.Ordinal)
    {
        ["revenueShare"] = ["rank", "value"],
        ["margin"] = ["value", "best"],
        ["salesGrowth"] = ["value"],
        ["load"] = ["value"],
        ["productionType"] = ["type"],
        ["labor"] = ["rank", "value"],
        ["total"] = Criteria,
    };

    public static IReadOnlyDictionary<string, string> Defaults { get; } =
        new System.Collections.ObjectModel.ReadOnlyDictionary<string, string>(new Dictionary<string, string>
        {
            ["revenueShare"] = "if(rank == 1, 3, if(rank == 2, 2, 1))",
            ["margin"] = "if(best < 0, empty, if(value == best, 3, if(value >= 0, 1.5, 1)))",
            ["salesGrowth"] = "if(value < 0, empty, if(value > 30, 1.5, if(value >= 10, 1, 0.5)))",
            ["load"] = "if(value > 80, 1, if(value >= 50, 2, 3))",
            ["productionType"] = "if(type == 3, 3, if(type == 2, 2, if(type == 1, 1, 0)))",
            ["labor"] = "if(rank == 1, 3, if(rank == 2, 2, 0.5))",
            ["total"] = "revenueShare + margin + salesGrowth + load + productionType + labor",
        });

    private readonly Dictionary<string, ScoreFormula> formulas;

    private CompiledScoringRules(Dictionary<string, ScoreFormula> formulas) => this.formulas = formulas;

    public decimal? Score(string criterion, params ExactRatio?[] inputs) => formulas[criterion].Evaluate(inputs);

    public decimal? Total(IEnumerable<decimal?> scores) =>
        Score("total", scores.Select(score => (ExactRatio?)ExactRatio.From(score ?? 0m)).ToArray());

    public static IReadOnlyDictionary<string, string> Validate(IReadOnlyDictionary<string, string> formulas) =>
        Compile(formulas).Errors;

    public static CompiledScoringRules From(IReadOnlyDictionary<string, string> formulas)
    {
        var result = Compile(formulas);
        return result.Rules ?? throw new InvalidOperationException("Published scoring rules are invalid.");
    }

    private static (CompiledScoringRules? Rules, Dictionary<string, string> Errors) Compile(IReadOnlyDictionary<string, string> formulas)
    {
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        var parsed = new Dictionary<string, ScoreFormula>(StringComparer.Ordinal);
        if (formulas.Keys.Any(key => !Variables.ContainsKey(key)))
        {
            errors[""] = "В наборе есть неизвестные критерии.";
        }
        foreach (var (criterion, variables) in Variables)
        {
            if (!formulas.TryGetValue(criterion, out var expression) || string.IsNullOrWhiteSpace(expression))
            {
                errors[criterion] = "Введите формулу.";
                continue;
            }
            try
            {
                parsed.Add(criterion, ScoreFormula.Parse(expression, variables));
            }
            catch (FormatException error)
            {
                errors[criterion] = error.Message;
            }
        }
        return (errors.Count == 0 ? new CompiledScoringRules(parsed) : null, errors);
    }
}
