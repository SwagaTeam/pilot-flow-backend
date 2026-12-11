using System.Net;
using PilotFlow.Api.Tests.Infrastructure;
using PilotFlow.Application.Rules;
using PilotFlow.Domain.Evaluation;

namespace PilotFlow.Api.Tests;

public sealed class ScoringAdminTests
{
    [Fact]
    public async Task AdminCatalog_RejectsUserWithoutScoringRole()
    {
        using var factory = new PilotFlowWebApplicationFactory();
        using var client = factory.CreateClient();
        using var anonymous = await client.GetAsync("/api/v1/admin/scoring-rules", CancellationToken.None);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        client.DefaultRequestHeaders.Add(TestAuthenticationHandler.SubjectHeader, "operator");
        using var user = await client.GetAsync("/api/v1/admin/scoring-rules", CancellationToken.None);
        Assert.Equal(HttpStatusCode.Forbidden, user.StatusCode);
    }

    [Fact]
    public void Formula_UsesExactInputsAndSelectsOnlyTheMatchingBranch()
    {
        var formula = ScoreFormula.Parse("if(value > 50, (7 - 1) / 2, 1 / 0)", ["value"]);
        var justOver = ExactRatio.Divide(50_000_000.1m, 1_000_000m);
        Assert.Equal(3m, formula.Evaluate([justOver]));
        Assert.Null(formula.Evaluate([ExactRatio.From(50m)]));
    }

    [Theory]
    [InlineData("other + 1")]
    [InlineData("if(value > 50, 2)")]
    [InlineData("value; 3")]
    [InlineData("exec(value)")]
    public void Formula_RejectsInvalidExpressions(string expression) =>
        Assert.Throws<FormatException>(() => ScoreFormula.Parse(expression, ["value"]));
}
