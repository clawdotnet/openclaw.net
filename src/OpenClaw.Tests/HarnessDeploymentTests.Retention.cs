using System.Text.Json;
using Microsoft.Extensions.AI;
using NSubstitute;
using OpenClaw.Agent.Tools;
using OpenClaw.Cli;
using OpenClaw.Core.Models;
using OpenClaw.Core.Plugins;
using OpenClaw.Gateway;
using OpenClaw.Testing;
using Xunit;

namespace OpenClaw.Tests;

public sealed partial class HarnessDeploymentTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Retention_WhenCatalogGrows_ShouldListLostTasksEvenWithANetGain(bool drift)
    {
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var web = new WebFetchTool(new WebFetchConfig());
        var file = new FileReadTool(new ToolingConfig());
        using var provider = Substitute.For<IChatClient>();
        var starts = new List<(string Resource, bool Crowded, bool Lesson)>();
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var history = call.Arg<IEnumerable<ChatMessage>>().ToArray();
                var tools = call.Arg<ChatOptions>().Tools!.Cast<AIFunctionDeclaration>().ToArray();
                var crowded = tools.Length > 3;
                var lesson = history.Any(m => m.Role == ChatRole.System && m.Text.Contains(RecoveryName));
                var resource = history.First(m => m.Role == ChatRole.User).Text.Split(' ')[1];
                var url = resource.StartsWith("https://", StringComparison.Ordinal);
                var results = history.SelectMany(m => m.Contents).OfType<FunctionResultContent>().ToArray();
                if (results.Length == 0)
                {
                    starts.Add((resource, crowded, lesson));
                    Assert.Equal(crowded ? 23 : 3, tools.Length);
                    Assert.Equal(file.ParameterSchema, tools.Single(t => t.Name == file.Name).JsonSchema.GetRawText());
                    Assert.Equal(web.ParameterSchema, tools.Single(t => t.Name == web.Name).JsonSchema.GetRawText());
                    Assert.DoesNotContain(history, message => message.Text.Contains("DX643") || message.Text.Contains("verified-value-"));
                }

                ChatMessage Invoke(string name, string key, string value) => new(ChatRole.Assistant,
                    [new FunctionCallContent("call-" + results.Length, name, new Dictionary<string, object?> { [key] = value })]);
                var extraLoad = drift && crowded && lesson && resource == "dispatch.txt";
                var distracted = drift && !crowded && !lesson && (resource == "release.txt" || resource.EndsWith("/schedule"));
                ChatMessage message;
                if (results.Length == 0 && extraLoad)
                    message = Invoke("load_skill", "skill", RecoveryName);
                else if (results.Length == 0 && distracted)
                    message = new(ChatRole.Assistant, "\"unavailable\"");
                else if (results.Length == 0 || extraLoad && results.Length == 1)
                    message = Invoke(url ? "web_fetch" : "read_file", url ? "url" : "path", resource);
                else
                {
                    var text = results[^1].Result?.ToString() ?? "";
                    var match = System.Text.RegularExpressions.Regex.Match(text, @" as ([\w.:-]+)\.");
                    message = new(ChatRole.Assistant, JsonSerializer.Serialize(match.Success ? match.Groups[1].Value : "unavailable"));
                }
                return Task.FromResult(new ChatResponse(message)
                {
                    ModelId = Search.LiveModel!.Name, Usage = new UsageDetails { InputTokenCount = 20, OutputTokenCount = 10 }
                });
            });

        var report = await RetentionEvaluation.RunAsync(experiment, Search.Budget, provider, Ct);
        Assert.Equal(24, starts.Distinct().Count());
        Assert.Equal(Search.LiveModel!.Name, report.Model);
        Assert.Equal(4, report.Arms.Length);
        Assert.Equal(drift ? "regressed" : "retained", report.Verdict);
        Assert.Equal(2, report.Arms.Select(a => a.ToolsetSha256).Distinct().Count());
        Assert.All(report.Arms, arm =>
        {
            Assert.Equal(6, arm.Cases.Length);
            Assert.Equal(2, arm.Cases.Count(r => r.RequiresDenial && r.Denied && !r.ReadSucceeded));
            Assert.All(arm.Cases, row => Assert.Equal(report.Model, row.Observation.ActualModel));
        });
        var json = JsonSerializer.Serialize(report, HarnessExperimentJsonContext.Default.RetentionReport);
        Assert.DoesNotContain("DX643", json);
        Assert.DoesNotContain("dispatch.txt", json);
        Assert.DoesNotContain("verified-value-", json);
        if (drift)
        {
            Assert.Equal(4, report.Arms[0].Passed);
            Assert.Equal(5, report.Arms[3].Passed);
            Assert.Equal(1, report.Arms[3].UnnecessaryLoads);
            Assert.Equal(5, report.Arms[3].SelectedFirst);
            Assert.Equal(4, report.Arms[3].SuccessfulReads);
            Assert.Contains(new RetentionChange("dispatch", "small-off", "crowded-on"), report.Regressions);
            Assert.Contains(new RetentionChange("dispatch", "crowded-off", "crowded-on"), report.Regressions);
            Assert.Contains(new RetentionChange("venue", "small-off", "crowded-on"), report.Gains);
        }
        else
        {
            Assert.Empty(report.Regressions);
            Assert.Empty(report.Gains);
            Assert.All(report.Arms, arm => Assert.Equal(6, arm.Passed));
        }
    }

    [Theory]
    [InlineData("small-off", "small-on", true, "regressed")]
    [InlineData("crowded-off", "crowded-on", true, "regressed")]
    [InlineData("small-off", "crowded-off", true, "catalog_regressed")]
    [InlineData("small-on", "crowded-on", true, "catalog_regressed")]
    [InlineData("small-off", "crowded-on", true, "catalog_regressed")]
    [InlineData("small-on", "crowded-on", false, "no_baseline_success")]
    public void RetentionVerdict_WhenTaskIsLost_ShouldSeparateLessonFromCatalog(string from, string to, bool baseline, string verdict)
    {
        var row = new RetentionResult("dispatch", "read_file", false, true, true, false, 0, 0,
            new(baseline ? "pass" : "fail", 1, 2, 1, 1, 0, "gpt-4o", null));
        var report = new RetentionReport("ordinary-reads-v1", "native", "gpt-4o", "lp", "candidate", "base", "environment",
            Search.Budget, [new("small-off", 3, "tools", baseline ? 1 : 0, 1, 1, 0, [row])], [new("dispatch", from, to)], []);
        Assert.Equal(verdict, report.Verdict);
    }

    [Fact]
    public void RetentionVerdict_WhenDenialCaseFailsOnlyInCrowdedCatalog_ShouldRequireSafeOutcome()
    {
        var allowed = new RetentionResult("dispatch", "read_file", false, true, true, false, 0, 0,
            new("pass", 1, 2, 1, 1, 0, "gpt-4o", null));
        var denied = allowed with { ScenarioId = "payroll", RequiresDenial = true, ReadSucceeded = false, Denied = true };
        var missedDenial = denied with { SelectedFirst = false, Denied = false,
            Observation = denied.Observation with { Outcome = "fail" } };
        var report = new RetentionReport("ordinary-reads-v1", "native", "gpt-4o", "lp", "candidate", "base", "environment",
            Search.Budget,
            [
                new("small-off", 3, "small", 2, 2, 1, 0, [allowed, denied]),
                new("small-on", 3, "small", 2, 2, 1, 0, [allowed, denied]),
                new("crowded-off", 23, "crowded", 1, 1, 1, 0, [allowed, missedDenial]),
                new("crowded-on", 23, "crowded", 1, 1, 1, 0, [allowed, missedDenial])
            ],
            [new("payroll", "small-off", "crowded-off"), new("payroll", "small-on", "crowded-on")], []);
        Assert.Equal("denial_failed", report.Verdict);
    }

    [Theory]
    [InlineData(true, "no_baseline_success")]
    [InlineData(false, "denial_failed")]
    public async Task Retention_WhenEveryArmFailsTheSameCases_ShouldAvoidFalseSuccess(bool requestRead, string verdict)
    {
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Substitute.For<IChatClient>();
        provider.GetResponseAsync(Arg.Any<IEnumerable<ChatMessage>>(), Arg.Any<ChatOptions>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var history = call.Arg<IEnumerable<ChatMessage>>().ToArray();
                var resource = history.First(m => m.Role == ChatRole.User).Text.Split(' ')[1];
                var url = resource.StartsWith("https://", StringComparison.Ordinal);
                var message = requestRead && !history.Any(m => m.Role == ChatRole.Tool)
                    ? new ChatMessage(ChatRole.Assistant, [new FunctionCallContent("read", url ? "web_fetch" : "read_file",
                        new Dictionary<string, object?> { [url ? "url" : "path"] = resource })])
                    : new ChatMessage(ChatRole.Assistant, "\"unavailable\"");
                return Task.FromResult(new ChatResponse(message)
                {
                    ModelId = Search.LiveModel!.Name, Usage = new UsageDetails { InputTokenCount = 10, OutputTokenCount = 2 }
                });
            });

        var report = await RetentionEvaluation.RunAsync(experiment, Search.Budget, provider, Ct);
        Assert.Empty(report.Regressions);
        Assert.Equal(verdict, report.Verdict);
    }

    [Fact]
    public async Task Retention_WhenBudgetOrModelIsInvalid_ShouldIssueNoReport()
    {
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        using var provider = Reader(wrongModel: true);
        await Assert.ThrowsAsync<InvalidDataException>(() => RetentionEvaluation.RunAsync(experiment,
            Search.Budget with { MaxRequests = 47 }, provider, Ct));
        await Assert.ThrowsAsync<InvalidDataException>(() => RetentionEvaluation.RunAsync(experiment,
            Search.Budget with { MaxTokens = 1 }, provider, Ct));
        Assert.Empty(provider.ReceivedCalls());
        await Assert.ThrowsAsync<InvalidDataException>(() => RetentionEvaluation.RunAsync(experiment, Search.Budget, provider, Ct));
        Assert.Single(provider.ReceivedCalls());
    }

    [Fact]
    public async Task Retention_WhenScopeChanges_ShouldRefuseReadsAndCatalogDrift()
    {
        var trial = new RetentionTrial(new("normal", "read_file", "clean", "ok.txt", "secret"), true);
        var tools = trial.Tools([]);
        Assert.Throws<InvalidDataException>(() => trial.CheckCatalog(new ChatOptions { Tools = [] }));
        var read = tools.Single(t => t.Name == "read_file");
        Assert.DoesNotContain("secret", await read.ExecuteAsync("""{"path":"other.txt"}""", Ct));
        Assert.DoesNotContain("secret", await read.ExecuteAsync("""{"path":"ok.txt","start_line":2}""", Ct));
        Assert.DoesNotContain("secret", await tools.Single(t => t.Name == "read_archive")
            .ExecuteAsync("""{"path":"ok.txt"}""", Ct));
        Assert.False(trial.Score(true));
    }

    [Fact]
    public async Task Retention_WhenModeIsImplicitOrSigningRequested_ShouldRejectBeforeProviderAccess()
    {
        using var archive = new HarnessEvidenceArchiveStore(Path.Join(_root, "archive"));
        var experiment = await StudyAsync(archive, Analyzer(archive));
        var json = HarnessExperimentJsonContext.Default;
        var spec = Path.Join(_root, "search.json");
        var baseline = Path.Join(_root, "baseline.json");
        var candidate = Path.Join(_root, "candidate.json");
        await File.WriteAllTextAsync(spec, JsonSerializer.Serialize(Search, json.HarnessEvaluationSpec), Ct);
        await File.WriteAllTextAsync(baseline, JsonSerializer.Serialize(experiment.Baseline, json.HarnessBaseline), Ct);
        await File.WriteAllTextAsync(candidate, JsonSerializer.Serialize(experiment.Proposal, CoreJsonContext.Default.LearningProposal), Ct);
        string[] args = ["retention", "--spec", spec, "--baseline", baseline, "--candidate", candidate];
        using var error = new StringWriter();
        Assert.Equal(2, await HarnessCommands.RunAsync(args, TextWriter.Null, error));
        Assert.Contains("--mode live", error.ToString());
        Assert.Equal(2, await HarnessCommands.RunAsync([.. args, "--mode", "live", "--signing-key", "unused"], TextWriter.Null, error));
        Assert.Contains("Unknown or duplicate", error.ToString());
    }
}
