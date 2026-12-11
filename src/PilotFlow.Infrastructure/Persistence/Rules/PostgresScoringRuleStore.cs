using Microsoft.EntityFrameworkCore;
using PilotFlow.Application.Rules;
using PilotFlow.Infrastructure.Persistence.Analyses;

namespace PilotFlow.Infrastructure.Persistence.Rules;

internal sealed class PostgresScoringRuleStore(AnalysisDbContext db) : IScoringRuleStore
{
    public async Task<ScoringRuleVersion> GetActiveAsync(CancellationToken cancellationToken)
    {
        var version = await GetActiveVersionAsync(db, cancellationToken);
        var formulas = version == InitialRuleSetPolicies.Version ? CompiledScoringRules.Defaults
            : await RequireFormulasAsync(version, cancellationToken);
        return new(version, formulas);
    }

    public async Task<CompiledScoringRules?> GetScoringAsync(string version, CancellationToken cancellationToken)
    {
        if (version is InitialRuleSetPolicies.Version or InitialRuleSetPolicies.LegacyVersion) return null;
        var formulas = await RequireFormulasAsync(version, cancellationToken);
        return CompiledScoringRules.From(formulas);
    }

    public async Task<ScoringRuleVersion?> PublishAsync(ScoringRuleVersion rules, string author, CancellationToken cancellationToken)
    {
        db.EnsureConfigured();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var active = await db.Database.SqlQuery<string>($"""
            SELECT rules_version AS "Value" FROM pilot.active_scoring_rules WHERE singleton FOR UPDATE
            """).SingleAsync(cancellationToken);
        if (active != rules.Version) return null;
        var version = $"custom-{Guid.NewGuid():N}";
        var specification = StoredJson.Write(new
        {
            Source = "Пользовательские формулы оценки",
            Author = author,
            PublishedAt = DateTimeOffset.UtcNow,
            rules.Formulas,
        });
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO pilot.rule_set (version, status, specification)
            VALUES ({version}, 'approved', {specification}::jsonb)
            """, cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE pilot.active_scoring_rules SET rules_version = {version} WHERE singleton
            """, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new(version, rules.Formulas);
    }

    internal static Task<string> GetActiveVersionAsync(AnalysisDbContext db, CancellationToken cancellationToken)
    {
        db.EnsureConfigured();
        return db.Database.SqlQuery<string>($"""
            SELECT rules_version AS "Value" FROM pilot.active_scoring_rules WHERE singleton
            """).SingleAsync(cancellationToken);
    }

    private async Task<Dictionary<string, string>> RequireFormulasAsync(string version, CancellationToken cancellationToken)
    {
        db.EnsureConfigured();
        var json = await db.Database.SqlQuery<string?>($"""
            SELECT (specification->'formulas')::text AS "Value" FROM pilot.rule_set WHERE version = {version}
            """).SingleOrDefaultAsync(cancellationToken);
        return json is null ? throw new InvalidOperationException("The configured scoring rule version has no formulas.")
            : StoredJson.Read<Dictionary<string, string>>(json);
    }
}
