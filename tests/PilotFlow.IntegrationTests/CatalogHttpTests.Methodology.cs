using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PilotFlow.IntegrationTests;

public sealed partial class CatalogHttpTests
{
    [Fact]
    public async Task Evaluation_LargerLaborReceivesMorePointsAsRequiredByMethodology()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var ready = await CreateReadyControlExampleAsync(client);
        var evaluation = await GetAsync(client, ready.VersionPath + "/evaluation");
        var families = evaluation.Body.GetProperty("families").EnumerateArray()
            .Where(family => family.GetProperty("admission").GetString() == "admitted")
            .Select(family => new
            {
                Total = family.GetProperty("totalScore").GetString(),
                Labor = family.GetProperty("scores").EnumerateArray()
                    .Single(score => score.GetProperty("criterion").GetString() == "labor"),
            }).ToArray();

        Assert.Equal("3", families.Single(family => family.Labor.GetProperty("value").GetString() == "5")
            .Labor.GetProperty("score").GetString());
        Assert.Equal("0.5", families.Single(family => family.Labor.GetProperty("value").GetString() == "2.5")
            .Labor.GetProperty("score").GetString());
        Assert.Equal("12,13,7.5", string.Join(',', families.Select(family => family.Total).Order()));
    }

    [Theory]
    [InlineData("salesGrowthPercent", "salesGrowthEvidence", "salesGrowth", "11.5")]
    [InlineData("loadPercent", "loadEvidence", "load", "11")]
    [InlineData("productionType", "productionTypeEvidence", "productionType", "10")]
    [InlineData("laborHoursPerUnit", "laborEvidence", "labor", "11")]
    public async Task Finalize_JustifiedUnavailableCriterionKeepsEmptyScoreAndSumsAvailablePoints(
        string field, string evidence, string criterion, string expectedTotal)
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var ready = await CreateReadyControlExampleAsync(client);
        var selection = (await GetAsync(client, ready.VersionPath + "/selection")).Body.Deserialize<JsonObject>()!;
        var metricsPath = $"{ready.VersionPath}/families/{ready.FamilyId:D}/metrics";
        var metrics = (await GetAsync(client, metricsPath)).Body.Deserialize<JsonObject>()!;
        metrics[field] = null;
        metrics[evidence] = JsonNode.Parse(Unknown);
        metrics[evidence]!["missingReason"] = "Предприятие не ведёт учёт этого показателя в разрезе потоков.";
        var changed = await SendAsync(client, HttpMethod.Put, metricsPath, metrics, ready.Etag, HttpStatusCode.OK);

        var evaluation = await GetAsync(client, ready.VersionPath + "/evaluation");
        Assert.True(evaluation.Body.GetProperty("canRecommend").GetBoolean());
        var family = evaluation.Body.GetProperty("families").EnumerateArray()
            .Single(item => item.GetProperty("familyId").GetGuid() == ready.FamilyId);
        var omitted = family.GetProperty("scores").EnumerateArray()
            .Single(score => score.GetProperty("criterion").GetString() == criterion);
        Assert.Equal("notApplicable", omitted.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, omitted.GetProperty("value").ValueKind);
        Assert.Equal(JsonValueKind.Null, omitted.GetProperty("score").ValueKind);
        Assert.Contains(omitted.GetProperty("issues").EnumerateArray(),
            issue => issue.GetProperty("code").GetString() == "CRITERION_OMITTED");
        Assert.Equal(5, family.GetProperty("calculatedCriterionCount").GetInt32());
        Assert.Equal(expectedTotal, family.GetProperty("totalScore").GetString());
        Assert.False(family.GetProperty("isProvisional").GetBoolean());
        selection["justification"] = "Выбор второго места обоснован готовностью команды к проекту.";
        var selected = await SendAsync(client, HttpMethod.Put, ready.VersionPath + "/selection", selection,
            changed.Etag, HttpStatusCode.OK);
        var validation = await GetAsync(client, ready.VersionPath + "/validation");
        Assert.True(validation.Body.GetProperty("canFinalize").GetBoolean(), validation.Body.GetRawText());
        var finalized = await SendAsync(client, HttpMethod.Post, ready.VersionPath + "/finalize", null,
            selected.Etag, HttpStatusCode.Created);
        var savedScore = finalized.Body.GetProperty("snapshot").GetProperty("evaluation").GetProperty("families")
            .EnumerateArray().Single(item => item.GetProperty("familyId").GetGuid() == ready.FamilyId)
            .GetProperty("scores").EnumerateArray().Single(score => score.GetProperty("criterion").GetString() == criterion);
        Assert.Equal(JsonValueKind.Null, savedScore.GetProperty("score").ValueKind);
    }

    [Fact]
    public async Task Evaluation_UnexplainedMissingValueAndNegativeValueRemainUnresolved()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var ready = await CreateReadyControlExampleAsync(client);
        var path = $"{ready.VersionPath}/families/{ready.FamilyId:D}/metrics";
        var metrics = (await GetAsync(client, path)).Body.Deserialize<JsonObject>()!;
        metrics["loadPercent"] = null;
        metrics["loadEvidence"] = JsonNode.Parse(Unknown);
        metrics["salesGrowthPercent"] = "-1";
        metrics["salesGrowthEvidence"]!["missingReason"] = "Отрицательное значение не является пропуском.";
        await SendAsync(client, HttpMethod.Put, path, metrics, ready.Etag, HttpStatusCode.OK);
        var evaluation = await GetAsync(client, ready.VersionPath + "/evaluation");
        Assert.False(evaluation.Body.GetProperty("canRecommend").GetBoolean());
        var scores = evaluation.Body.GetProperty("families").EnumerateArray()
            .Single(item => item.GetProperty("familyId").GetGuid() == ready.FamilyId)
            .GetProperty("scores").EnumerateArray().ToDictionary(score => score.GetProperty("criterion").GetString()!);
        Assert.Equal("missing", scores["load"].GetProperty("status").GetString());
        Assert.Equal("unresolved", scores["salesGrowth"].GetProperty("status").GetString());
    }

    [Fact]
    public async Task Finalize_JustifiedMissingRawCostDoesNotInventMarginOrZero()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var ready = await CreateReadyControlExampleAsync(client);
        var selection = (await GetAsync(client, ready.VersionPath + "/selection")).Body.Deserialize<JsonObject>()!;
        var family = await GetAsync(client, $"{ready.VersionPath}/families/{ready.FamilyId:D}");
        var productId = family.Body.GetProperty("productIds")[0].GetGuid();
        var productPath = $"{ready.VersionPath}/products/{productId:D}";
        var product = (await GetAsync(client, productPath)).Body.GetProperty("data").Deserialize<JsonObject>()!;
        product["rawMaterialCost"] = null;
        product["financialEvidence"]!["missingReason"] = "Сырьевые затраты не выделяются по продукции.";
        var updated = await SendAsync(client, HttpMethod.Put, productPath, product, ready.Etag, HttpStatusCode.OK);
        var evaluation = await GetAsync(client, ready.VersionPath + "/evaluation");
        var result = evaluation.Body.GetProperty("families").EnumerateArray()
            .Single(item => item.GetProperty("familyId").GetGuid() == ready.FamilyId);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("marginIncome").ValueKind);
        Assert.Equal("11.5", result.GetProperty("totalScore").GetString());
        selection["justification"] = "Готовность команды к пилотному проекту.";
        var selected = await SendAsync(client, HttpMethod.Put, ready.VersionPath + "/selection", selection,
            updated.Etag, HttpStatusCode.OK);
        var validation = await GetAsync(client, ready.VersionPath + "/validation");
        Assert.True(validation.Body.GetProperty("canFinalize").GetBoolean(), validation.Body.GetRawText());
        await SendAsync(client, HttpMethod.Post, ready.VersionPath + "/finalize", null, selected.Etag, HttpStatusCode.Created);
    }

    [Fact]
    public async Task Finalize_AllLaborOmittedDoesNotRequireAFictitiousLaborPeriod()
    {
        using var factory = CreateFactory();
        using var client = Client(factory);
        var ready = await CreateReadyControlExampleAsync(client);
        var selection = (await GetAsync(client, ready.VersionPath + "/selection")).Body.Deserialize<JsonObject>()!;
        var version = (await GetAsync(client, ready.VersionPath)).Body.GetProperty("data").Deserialize<JsonObject>()!;
        var families = (await GetAsync(client, ready.VersionPath + "/families")).Body.GetProperty("items");
        var etag = ready.Etag;
        foreach (var family in families.EnumerateArray())
        {
            var path = $"{ready.VersionPath}/families/{family.GetProperty("id").GetGuid():D}/metrics";
            var metrics = (await GetAsync(client, path)).Body.Deserialize<JsonObject>()!;
            metrics["laborHoursPerUnit"] = null;
            metrics["directLaborHours"] = null;
            metrics["outputQuantity"] = null;
            metrics["laborEvidence"] = JsonNode.Parse(Unknown);
            metrics["laborEvidence"]!["missingReason"] = "Пооперационный учёт трудозатрат отсутствует.";
            etag = (await SendAsync(client, HttpMethod.Put, path, metrics, etag, HttpStatusCode.OK)).Etag!;
        }
        version["laborPeriod"] = null;
        etag = (await SendAsync(client, HttpMethod.Put, ready.VersionPath, version, etag, HttpStatusCode.OK)).Etag!;
        etag = (await SendAsync(client, HttpMethod.Put, ready.VersionPath + "/selection", selection, etag, HttpStatusCode.OK)).Etag!;
        var validation = await GetAsync(client, ready.VersionPath + "/validation");
        Assert.True(validation.Body.GetProperty("canFinalize").GetBoolean(), validation.Body.GetRawText());
        await SendAsync(client, HttpMethod.Post, ready.VersionPath + "/finalize", null, etag, HttpStatusCode.Created);
    }
}
