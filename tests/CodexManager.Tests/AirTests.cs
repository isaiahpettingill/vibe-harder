using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.LogicalTree;

namespace CodexManager.Tests;

public class AirTests
{
    private static string Fixture => Path.Combine(AppContext.BaseDirectory, "fake-acp.mjs");
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("gh issue create --title bug", "completed", "https://github.com/org/repo/issues/12", null, null, 1)]
    [InlineData("gh issue edit 12 --repo org/repo --title fix", "completed", "", "12", "org/repo", 0)]
    [InlineData("gh -R org/repo issue comment 12 --body done", "completed", "", "12", "org/repo", 0)]
    [InlineData("N=$(gh issue create --title bug)", "completed", "https://github.com/org/repo/issues/12", null, null, 1)]
    [InlineData("gh -R $R issue comment 12 --body done", "completed", "", "12", null, 0)]
    [InlineData("gh issue close https://github.com/org/repo/issues/12", "completed", "", null, null, 1)]
    [InlineData("gh issue edit 12 --body 'https://github.com/org/repo/issues/99'", "completed", "", "12", null, 0)]
    [InlineData("gh issue view 12", "completed", "", null, null, -1)]
    [InlineData("echo gh issue create", "completed", "", null, null, -1)]
    [InlineData("gh issue edit 12", "failed", "", null, null, -1)]
    public void IssueChangesRequireSuccessfulMutationCommands(string command, string status, string output, string? number, string? repository, int urls)
    {
        var call = new AcpToolCall();
        call.Merge(Json(new JsonObject { ["rawInput"] = new JsonObject { ["command"] = command }, ["status"] = status, ["rawOutput"] = output }.ToJsonString()));
        var result = call.UpdatedGitHubIssues();
        if (urls < 0) { Assert.Null(result); return; }
        Assert.NotNull(result);
        Assert.Equal(number, result.Number); Assert.Equal(repository, result.Repository); Assert.Equal(urls, result.Urls.Length);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("gh pr merge 95 --squash --delete-branch", "completed", 0, "", "#95")]
    [InlineData("gh pr merge https://github.com/org/repo/pull/95 --merge", "completed", 0, "", "https://github.com/org/repo/pull/95")]
    [InlineData("gh -R org/repo pr merge 95 --merge", "completed", null, "", "https://github.com/org/repo/pull/95")]
    [InlineData("R=org/repo; gh -R $R pr merge 95 --squash", "completed", 0, "", "#95")]
    [InlineData("out=$(gh pr merge 95 --merge)", "completed", 0, "", "#95")]
    [InlineData("gh pr merge --merge", "completed", 0, "✓ Merged pull request org/repo#95", "https://github.com/org/repo/pull/95")]
    [InlineData("cd repo && gh pr merge --squash 95", "completed", 0, "https://github.com/org/repo/pull/95", "https://github.com/org/repo/pull/95")]
    [InlineData("gh pr view 95", "completed", 0, "", "")]
    [InlineData("echo gh pr merge 95", "completed", 0, "", "")]
    [InlineData("gh pr merge 95", "failed", 1, "", "")]
    [InlineData("gh pr merge 95", "completed", 1, "", "")]
    [InlineData("gh pr merge 95", "in_progress", null, "", "")]
    public void MergesRequireASuccessfulMergeCommand(string command, string status, int? exitCode, string output, string expected)
    {
        var call = new AcpToolCall();
        call.Merge(Json(new JsonObject { ["rawInput"] = new JsonObject { ["command"] = command } }.ToJsonString()));
        var completion = new JsonObject { ["status"] = status, ["rawOutput"] = output };
        if (exitCode is { } code) completion["_meta"] = new JsonObject { ["terminal_exit"] = new JsonObject { ["exit_code"] = code } };
        call.Merge(Json(completion.ToJsonString()));
        Assert.Equal(expected, string.Join("|", call.MergedGitHubPullRequests()));
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("https://github.com/org/repo/pull/12\nhttps://github.com/org/repo/pull/13", 2)]
    [InlineData("https://github.com/org/repo/pull/12\nhttps://github.com/org/repo/pull/12", 1)]
    public void CommandsCreatingMultiplePullRequestsKeepEveryDistinctResult(string output, int expected)
    {
        var call = new AcpToolCall();
        call.Merge(Json(new JsonObject { ["rawInput"] = new JsonObject { ["command"] = "gh pr create --fill && gh pr create --fill" }, ["status"] = "completed", ["rawOutput"] = output }.ToJsonString()));
        Assert.Equal(expected, call.CreatedGitHubPullRequests().Length);
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("gh pr create --fill", "completed", 0, "https://github.com/org/repo/pull/12", true)]
    [InlineData("cd repo && gh pr create --draft", "completed", null, "https://github.com/org/repo/pull/12", true)]
    [InlineData("gh -R org/repo pr create --fill", "completed", 0, "https://github.com/org/repo/pull/12", true)]
    [InlineData("cat > b.md <<'E'\n## Summary\nE\nU=$(gh pr create -R $R --base main --body-file b.md)\necho $U", "completed", 0, "https://github.com/org/repo/pull/12", true)]
    [InlineData("cd repo && url=`gh pr create --fill`", "completed", 0, "https://github.com/org/repo/pull/12", true)]
    [InlineData("echo $(echo gh pr create)", "completed", 0, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr create --fill", "failed", 1, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr create --fill", "completed", 1, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr create --fill", "in_progress", null, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr create --fill", "completed", 0, "authentication failed", false)]
    [InlineData("python3 - <<'PY'\n    subprocess.run([\"gh\", \"pr\", \"create\", \"--fill\"], check=True)\nPY", "completed", 0, "https://github.com/org/repo/pull/12", true)]
    [InlineData("python3 - <<'PY'\n    print(['gh', 'pr', 'create'])\nPY", "completed", 0, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr view", "completed", 0, "https://github.com/org/repo/pull/12", false)]
    [InlineData("echo gh pr create", "completed", 0, "https://github.com/org/repo/pull/12", false)]
    [InlineData("gh pr create", "completed", 0, "https://example.com/org/repo/pull/12", false)]
    public void SuccessfulPullRequestCreationRequiresCommandAndResult(string command, string status, int? exitCode, string output, bool expected)
    {
        var call = new AcpToolCall();
        call.Merge(Json(new JsonObject { ["rawInput"] = new JsonObject { ["command"] = command } }.ToJsonString()));
        Assert.Null(call.CreatedGitHubPullRequest());
        var completion = new JsonObject { ["status"] = status, ["rawOutput"] = output };
        if (exitCode is { } code) completion["_meta"] = new JsonObject { ["terminal_exit"] = new JsonObject { ["exit_code"] = code } };
        call.Merge(Json(completion.ToJsonString()));
        Assert.Equal(expected ? "https://github.com/org/repo/pull/12" : null, call.CreatedGitHubPullRequest());
        if (expected) Assert.Equal("https://github.com/org/repo/pull/12", AcpToolCall.FromText(call.Render()).CreatedGitHubPullRequest());
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("github: create_pull_request", "create_pull_request", false, true)]
    [InlineData("mcp__github__create_pull_request", null, false, true)]
    [InlineData("github: create_pull_request", "create_pull_request", true, false)]
    [InlineData("github: pull_request_read", "pull_request_read", false, false)]
    public void PullRequestToolsTrackSuccessfulStructuredResults(string title, string? tool, bool error, bool expected)
    {
        var call = new AcpToolCall();
        call.Merge(Json(new JsonObject { ["title"] = title, ["rawInput"] = new JsonObject { ["tool"] = tool } }.ToJsonString()));
        var output = new JsonObject { ["result"] = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Result" }),
            ["structuredContent"] = new JsonObject { ["html_url"] = "https://github.com/org/repo/pull/42" }, ["isError"] = error
        } };
        call.Merge(Json(new JsonObject { ["status"] = "completed", ["rawOutput"] = output }.ToJsonString()));
        Assert.Equal(expected ? "https://github.com/org/repo/pull/42" : null, call.CreatedGitHubPullRequest());
    }

    [Trait("Category", "CI")]
    [Theory]
    [InlineData("{\"_meta\":{\"terminal_output_delta\":null}}")]
    [InlineData("{\"_meta\":{\"terminal_output\":null}}")]
    [InlineData("{\"_meta\":{\"terminal_exit\":null}}")]
    [InlineData("{\"_meta\":{\"jetbrains\":{\"air\":{\"asyncTasks\":null}}}}")]
    [InlineData("{\"rawOutput\":{\"result\":null,\"error\":null}}")]
    [InlineData("{\"rawOutput\":{\"result\":{\"content\":[null]}}}")]
    [InlineData("{\"content\":[null,{\"type\":\"content\",\"content\":null}]}")]
    [InlineData("{\"content\":[{\"type\":\"diff\",\"_meta\":{\"jetbrains\":{\"air\":{\"diffPatch\":null}}}}]}")]
    public void NullableToolFieldsDoNotInterruptSubsequentOutput(string update)
    {
        var call = new AcpToolCall();
        call.Merge(Json("""{"title":"command","status":"in_progress","rawInput":{"command":"run"}}"""));
        call.Merge(Json(update));
        call.Merge(Json("""{"status":"completed","_meta":{"terminal_output_delta":{"data":"finished"},"terminal_exit":{"exit_code":0}}}"""));
        Assert.Equal("completed", call.Status);
        Assert.Equal(0, call.ExitCode);
        Assert.Contains("finished", call.Render());
        Assert.Contains("run", call.Input);
    }

    [Trait("Category", "CI")]
    [Fact]
    public async Task ClientDeclaresAirAndATerminalOutputChannel()
    {
        await using var client = new AcpClient(Hosts.Info("node", Fixture));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await client.Initialize(timeout.Token);
        var capabilities = await client.Request("fixture/capabilities", new JsonObject(), timeout.Token);
        var air = capabilities.GetProperty("_meta").GetProperty("jetbrains").GetProperty("air");
        Assert.Equal(1, air.GetProperty("version").GetInt32());
        Assert.Equal(Air.Capabilities, air.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()));
        Assert.True(capabilities.GetProperty("_meta").GetProperty("terminal_output_delta").GetBoolean());
    }

    [Trait("Category", "CI")]
    [Fact]
    public void PartialToolCallUpdatesMergeAndStreamedOutputAppends()
    {
        var call = new AcpToolCall();
        call.Merge(Json("""{"toolCallId":"c","title":"npm test","kind":"execute","status":"in_progress","rawInput":{"command":"npm test","description":"Run the tests"},"_meta":{"jetbrains":{"air":{"version":1,"commandTitle":"Run the tests"}}}}"""));
        // AIR sends only what changed: output chunks without a status keep the call running.
        call.Merge(Json("""{"toolCallId":"c","_meta":{"terminal_output_delta":{"terminal_id":"c","data":"PASS a\n"}}}"""));
        call.Merge(Json("""{"toolCallId":"c","_meta":{"terminal_output_delta":{"terminal_id":"c","data":"PASS b\n"}}}"""));
        Assert.Equal("in_progress", call.Status);
        var running = call.Render();
        Assert.StartsWith("Run the tests\n\n*in_progress*\n\n```\nnpm test\n```", running);
        Assert.Contains("```console\nPASS a\nPASS b\n```", running);
        call.Merge(Json("""{"toolCallId":"c","status":"completed","_meta":{"terminal_exit":{"terminal_id":"c","exit_code":0}}}"""));
        Assert.StartsWith("Run the tests\n\n*completed*", call.Render());
        Assert.Contains("PASS b", call.Render());

        // A backgrounded command keeps showing as running after its tool call completes.
        var background = new AcpToolCall();
        background.Merge(Json("""{"title":"npm run dev","status":"completed","_meta":{"jetbrains":{"air":{"version":1,"asyncTasks":{"backgrounded":true}}}}}"""));
        Assert.True(background.Backgrounded); Assert.StartsWith("npm run dev\n\n*running in background*", background.Render());

        // Saved calls resume merging after a restart.
        var restored = AcpToolCall.FromText(call.Render());
        restored.Merge(Json("""{"status":"failed"}"""));
        Assert.StartsWith("Run the tests\n\n*failed*\n\n```\nnpm test\n```", restored.Render());
    }

    [Trait("Category", "CI")]
    [Fact]
    public void DiffsRenderAsPatchesOrLineDiffs()
    {
        var patch = new AcpToolCall();
        patch.Merge(Json("""{"title":"Edit /w/App.ts","status":"completed","content":[{"type":"diff","path":"/w/App.ts","oldText":null,"newText":"","_meta":{"jetbrains":{"air":{"version":1,"diffPatch":{"version":1,"format":"git_patch","text":"diff --git a/w/App.ts b/w/App.ts\n--- a/w/App.ts\n+++ b/w/App.ts\n@@ -1 +1 @@\n-old\n+new\n"}}}}}]}"""));
        Assert.Contains("```diff\ndiff --git a/w/App.ts b/w/App.ts\n--- a/w/App.ts\n+++ b/w/App.ts\n@@ -1 +1 @@\n-old\n+new\n```", patch.Content);
        Assert.DoesNotContain("+\n", patch.Content);
        var standard = new AcpToolCall();
        standard.Merge(Json("""{"content":[{"type":"diff","path":"/w/a.txt","oldText":"one\ntwo\nthree\n","newText":"one\n2\nthree\n"}]}"""));
        Assert.Contains("--- a/w/a.txt\n+++ b/w/a.txt\n one\n-two\n+2\n three", standard.Content);
        // MCP results show their text, not the JSON envelope.
        var mcp = new AcpToolCall();
        mcp.Merge(Json("""{"rawOutput":{"result":{"content":[{"type":"text","text":"42 rows"}]},"error":null}}"""));
        Assert.Contains("42 rows", mcp.Render());
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void PlanReviewShowsThePlanAndDefaultToNoFocusesTheDecline()
    {
        var request = JsonNode.Parse("""
            {"sessionId":"s","toolCall":{"toolCallId":"plan-review:p1","kind":"switch_mode","title":"Implement this plan?","rawInput":{"plan":"# Plan\n1. Add tests\n2. Ship"}},
             "options":[{"optionId":"revise_plan","name":"No, keep planning","kind":"reject_once"},{"optionId":"implement_plan","name":"Yes, implement","kind":"allow_once"}],
             "_meta":{"jetbrains":{"air":{"version":1,"permission":{"version":1,"title":"Ready to code?","description":"Reason: plan complete","defaultToNo":true}}}}}
            """)!.AsObject();
        string? chosen = null;
        var card = new PermissionCard(request, option => { chosen = option; return Task.CompletedTask; });
        var window = new Window { Content = card, Width = 600, Height = 600 }; window.Show(); Avalonia.Threading.Dispatcher.UIThread.RunJobs();
        try
        {
            var texts = card.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
            Assert.Contains("Ready to code?", texts); Assert.Contains("Reason: plan complete", texts);
            Assert.Equal("# Plan\n1. Add tests\n2. Ship", Assert.Single(card.GetLogicalDescendants().OfType<ChatMarkdown>()).Text);
            Assert.DoesNotContain(texts, t => t?.Contains("\"plan\"") == true);
            var decline = card.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "No, keep planning"));
            Assert.True(decline.IsFocused);
            card.GetLogicalDescendants().OfType<Button>().Single(b => Equals(b.Content, "Yes, implement")).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.Equal("implement_plan", chosen);
        }
        finally { window.Close(); }
    }

    [Trait("Category", "CI")]
    [AvaloniaFact]
    public void CommandApprovalShowsTheCommandNotJson()
    {
        var request = JsonNode.Parse("""{"toolCall":{"toolCallId":"t","title":"Run command","rawInput":{"command":"npm test","cwd":"/w"}},"options":[{"optionId":"allow_once","name":"Yes, proceed","kind":"allow_once"},{"optionId":"cancel","name":"No","kind":"reject_once"}],"_meta":{"jetbrains":{"air":{"version":1,"permission":{"version":1,"title":"Run command?"}}}}}""")!.AsObject();
        var card = new PermissionCard(request, _ => Task.CompletedTask);
        var texts = card.GetLogicalDescendants().OfType<TextBlock>().Select(t => t.Text).ToArray();
        Assert.Contains("Run command?", texts); Assert.Contains("npm test", texts);
        Assert.DoesNotContain(texts, t => t?.Contains("\"command\"") == true);
    }
}
