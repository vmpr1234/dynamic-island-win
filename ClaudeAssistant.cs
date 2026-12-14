using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;

namespace app_one;

/// <summary>Minimal Claude Messages API client that remembers the recent conversation.</summary>
public sealed class ClaudeAssistant
{
    private const string SystemPrompt =
        "You are Claude, a voice assistant in a small overlay at the top of the user's screen. " +
        "Your replies are spoken aloud: answer in one to three short sentences of plain text, " +
        "with no markdown, lists or emoji.";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(40) };
    private readonly List<(string Role, string Text)> _history = new();

    public async Task<string> AskAsync(string userText)
    {
        var settings = AppSettings.Current;
        var key = settings.ApiKey;
        if (string.IsNullOrWhiteSpace(key))
            throw new InvalidOperationException("No API key set. Click the gear icon to add one.");

        _history.Add(("user", userText));
        if (_history.Count > 12) _history.RemoveRange(0, _history.Count - 12);

        var messages = new JsonArray();
        foreach (var (role, text) in _history)
            messages.Add(new JsonObject { ["role"] = role, ["content"] = text });

        var body = new JsonObject
        {
            ["model"] = settings.Model,
            ["max_tokens"] = 400,
            ["system"] = SystemPrompt,
            ["messages"] = messages,
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-api-key", key);
        req.Headers.Add("anthropic-version", "2023-06-01");

        try
        {
            using var resp = await Http.SendAsync(req);
            var json = await resp.Content.ReadAsStringAsync();
            var root = JsonNode.Parse(json);

            if (!resp.IsSuccessStatusCode)
            {
                var msg = root?["error"]?["message"]?.GetValue<string>() ?? resp.ReasonPhrase;
                throw new InvalidOperationException($"{(int)resp.StatusCode}: {msg}");
            }

            var sb = new StringBuilder();
            if (root?["content"] is JsonArray blocks)
                foreach (var block in blocks)
                    if (block?["type"]?.GetValue<string>() == "text")
                        sb.Append(block["text"]?.GetValue<string>());

            var reply = sb.ToString().Trim();
            _history.Add(("assistant", reply));
            return reply.Length > 0 ? reply : "(empty reply)";
        }
        catch
        {
            _history.RemoveAt(_history.Count - 1);   // don't keep a question that got no answer
            throw;
        }
    }
}
