using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using PilotFlow.Api.Authentication;
using PilotFlow.Api.Errors;
using PilotFlow.Application.Rules;

namespace PilotFlow.Api.Controllers;

[ApiController]
[Authorize(Policy = AuthenticationExtensions.ScoringAdminPolicy)]
[Route("/api/v1/admin/scoring-rules")]
public sealed class ScoringAdminController(IScoringRuleStore store) : ControllerBase
{
    [HttpGet(Name = "getActiveScoringRules")]
    public async Task<IResult> GetAsync(CancellationToken cancellationToken) =>
        Results.Ok(await store.GetActiveAsync(cancellationToken));

    [HttpPut(Name = "publishScoringRules")]
    [RequestSizeLimit(16_384)]
    public async Task<IResult> PublishAsync(PublishRequest request, CancellationToken cancellationToken)
    {
        var errors = CompiledScoringRules.Validate(request.Formulas);
        if (errors.Count != 0)
        {
            return ProblemResults.ValidationFailed(HttpContext, errors.Select(error => new ApiIssue(
                "INVALID_SCORING_FORMULA", "error", error.Key.Length == 0 ? "/formulas" : $"/formulas/{error.Key}",
                error.Value, "Проверьте формулу и список доступных переменных.", null)).ToArray());
        }

        var result = await store.PublishAsync(new(request.Version, request.Formulas), User.FindFirst("sub")!.Value,
            cancellationToken);
        return result is null
            ? ProblemResults.ScoringRulesConflict(HttpContext)
            : Results.Ok(result);
    }

    public sealed record PublishRequest(
        [Required, StringLength(100)] string Version,
        [Required] Dictionary<string, string> Formulas);
}
