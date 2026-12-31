using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexManager;

public sealed partial class ChatRuntime
{
    internal DecisionClassifier? Classifier { get; set; }
    internal Func<bool>? IsWaitingForWorkflowRun { get; set; }

    private async Task<JsonElement> ReviewCompletion(Message user, JsonElement result,
        Func<JsonArray?, Task<JsonElement>> prompt, CancellationToken token)
    {
        if (Classifier is not { Enabled: true } classifier) return result;
        var sequence = user.Sequence;
        Message LatestPrompt() => chat.Messages.LastOrDefault(m => m.Role == "user" && m.Sequence > user.Sequence) ?? user;
        bool CanReview() => !token.IsCancellationRequested && turnFailure is null && !HasBackgroundWork &&
            chat.QueuedInputs.Count == 0 && !IsSteering && !detachedTurn && !PullRequestWaits.IsWaiting(store, chat) &&
            !HookWaits.IsWaiting(store, chat) && !BackgroundCommands.IsWaiting(store, chat) && IsWaitingForWorkflowRun?.Invoke() != true;
        string? previousResponse = null;
        for (var i = 0; i < classifier.Attempts && CanReview() &&
            result.TryGetProperty("stopReason", out var reason) && reason.GetString() == "end_turn"; i++)
        {
            var latest = LatestPrompt();
            if (latest.Role != "user" || latest.Automated || string.IsNullOrWhiteSpace(latest.Text)) break;
            var after = Math.Max(sequence, latest.Sequence);
            var response = string.Join("\n", chat.Messages.Where(message => message.Sequence > after && message.Role == "assistant").Select(message => message.Text));
            if (response == previousResponse || string.IsNullOrWhiteSpace(response)) break;
            chat.Status = "Checking the response…"; Changed?.Invoke();
            if (!await classifier.NeedsContinuation(latest.Text, response, token) || !CanReview() || !ReferenceEquals(latest, LatestPrompt())) break;
            token.ThrowIfCancellationRequested();
            previousResponse = response;
            sequence = chat.Messages.LastOrDefault()?.Sequence ?? sequence;
            Add("system", "The classifier found unfinished work. The agent will check and continue where authorized.");
            chat.Status = "Working…"; Changed?.Invoke();
            result = await prompt(new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = classifier.ResumePrompt + "\n\nUse only the latest user message below to determine what is requested and authorized. Earlier requests do not override it.\n\nLatest user message:\n" + latest.Text
            }));
        }
        return result;
    }
}
