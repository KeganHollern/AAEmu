using System.Text.Json;
using AAEmu.Game.Core.Managers;
using AAEmu.Game.Models;

namespace AAEmu.UnitTests.Game.Core.Managers;

public class AikaChatManagerTests
{
    [Test]
    [Arguments("aika", true)]
    [Arguments("Aika?", true)]
    [Arguments("hey AIKA!", true)]
    [Arguments("not much, how about you aika?", true)]
    [Arguments("aika: hi", true)]
    [Arguments("kaika", false)]
    [Arguments("aikaton is my friend", false)]
    [Arguments("no bots here", false)]
    [Arguments("", false)]
    public async Task TriggerMatchesWholeWordCaseInsensitively(string message, bool expected)
    {
        var trigger = AikaChatManager.BuildTriggerRegex("aika");
        await Assert.That(trigger.IsMatch(message)).IsEqualTo(expected);
    }

    [Test]
    public async Task SanitizeReplyFlattensAndStripsDecorations()
    {
        var raw = "<think>secret plans</think>\n\"Aika: I-it's not like I wanted\nto help you or anything!\"  ";
        var reply = AikaChatManager.SanitizeReply(raw, "Aika", 240);
        await Assert.That(reply).IsEqualTo("I-it's not like I wanted to help you or anything!");
    }

    [Test]
    public async Task SanitizeReplyTruncatesAtWordBoundaryWithEllipsis()
    {
        var raw = string.Join(' ', Enumerable.Repeat("word", 100));
        var reply = AikaChatManager.SanitizeReply(raw, "Aika", 40);
        await Assert.That(reply.Length <= 40).IsTrue();
        await Assert.That(reply.EndsWith('\u2026')).IsTrue();
        await Assert.That(reply.Contains("word ")).IsTrue();
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("   ")]
    [Arguments("<think>only thoughts</think>")]
    public async Task SanitizeReplyReturnsEmptyForUnusableOutput(string raw)
    {
        await Assert.That(AikaChatManager.SanitizeReply(raw, "Aika", 240)).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task StripRepeatedPrefixDropsFullEcho()
    {
        const string prev = "Ew, no. He talks too much. It's not jealousy or anything.";
        await Assert.That(AikaChatManager.StripRepeatedPrefix(prev, prev)).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task StripRepeatedPrefixKeepsOnlyTheNewTail()
    {
        const string prev = "Ew, no. He talks too much. It's not jealousy or anything. Just common sense.";
        const string echoed = prev + " And it's four!";
        await Assert.That(AikaChatManager.StripRepeatedPrefix(echoed, prev)).IsEqualTo("And it's four!");
    }

    [Test]
    [Arguments("Hmph. Fine, I'll help you this once.", "Something entirely different was said before.")]
    [Arguments("Ew, no way that works.", "Ew, no. He talks too much, seriously.")]
    [Arguments("short echo", "short")]
    public async Task StripRepeatedPrefixKeepsRepliesWithoutSubstantialEcho(string reply, string previous)
    {
        await Assert.That(AikaChatManager.StripRepeatedPrefix(reply, previous)).IsEqualTo(reply);
    }

    [Test]
    public async Task StripRepeatedPrefixIgnoresEmptyPrevious()
    {
        await Assert.That(AikaChatManager.StripRepeatedPrefix("Hmph.", "")).IsEqualTo("Hmph.");
    }

    [Test]
    public async Task RequestPayloadBuildsResponsesApiHistoryAndDisablesReasoning()
    {
        var config = new AiChatConfig();
        var history = new List<AikaChatManager.ChatLine>
        {
            new("Lystic", "yo whats good?", false),
            new("Aika", "N-nothing! Go away.", true),
            new("Mike", "how about you aika?", false),
        };

        var payload = AikaChatManager.BuildRequestPayload(config, "Nuia", history);
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;

        await Assert.That(root.GetProperty("model").GetString()).IsEqualTo("gemma-4-26b-a4b-q8");
        await Assert.That(root.GetProperty("instructions").GetString()!.Contains("Nuia")).IsTrue();
        await Assert.That(root.GetProperty("max_output_tokens").GetInt32()).IsEqualTo(config.MaxTokens);
        await Assert.That(root.GetProperty("reasoning").GetProperty("effort").GetString()).IsEqualTo("none");
        await Assert.That(root.GetProperty("store").GetBoolean()).IsFalse();
        await Assert.That(root.TryGetProperty("messages", out _)).IsFalse();
        await Assert.That(root.TryGetProperty("max_tokens", out _)).IsFalse();
        await Assert.That(root.TryGetProperty("chat_template_kwargs", out _)).IsFalse();

        var input = root.GetProperty("input");
        await Assert.That(input.GetArrayLength()).IsEqualTo(3);
        await Assert.That(input[0].GetProperty("type").GetString()).IsEqualTo("message");
        await Assert.That(input[0].GetProperty("role").GetString()).IsEqualTo("user");
        await Assert.That(input[0].GetProperty("content").GetString()).IsEqualTo("Lystic: yo whats good?");
        await Assert.That(input[1].GetProperty("type").GetString()).IsEqualTo("message");
        await Assert.That(input[1].GetProperty("role").GetString()).IsEqualTo("assistant");
        await Assert.That(input[1].GetProperty("content").GetString()).IsEqualTo("N-nothing! Go away.");
        await Assert.That(input[2].GetProperty("type").GetString()).IsEqualTo("message");
        await Assert.That(input[2].GetProperty("role").GetString()).IsEqualTo("user");
        await Assert.That(input[2].GetProperty("content").GetString()).IsEqualTo("Mike: how about you aika?");
    }

    [Test]
    public async Task CustomSystemPromptOverridesBuiltIn()
    {
        var config = new AiChatConfig { SystemPrompt = "You are a pirate." };
        await Assert.That(AikaChatManager.BuildSystemPrompt(config, "Pirate")).IsEqualTo("You are a pirate.");
    }

    [Test]
    public async Task ExtractContentReadsResponsesMessageOutputText()
    {
        const string body = """
            {"id":"resp_1","object":"response","output":[{"id":"msg_1","type":"message","role":"assistant","status":"completed","content":[{"type":"output_text","text":"Hmph. Fine."}]}]}
            """;
        await Assert.That(AikaChatManager.ExtractContent(body)).IsEqualTo("Hmph. Fine.");
    }

    [Test]
    public async Task ExtractContentIgnoresReasoningItemsAndJoinsOutputTextParts()
    {
        const string body = """
            {"output":[{"id":"rs_1","type":"reasoning","content":[{"type":"reasoning_text","text":"secret thoughts"}]},{"id":"msg_1","type":"message","role":"assistant","content":[{"type":"output_text","text":"Hmph. "},{"type":"output_text","text":"Fine!"}]}]}
            """;
        await Assert.That(AikaChatManager.ExtractContent(body)).IsEqualTo("Hmph. Fine!");
    }

    [Test]
    public async Task ExtractContentFallsBackToTopLevelOutputText()
    {
        const string body = """{"output_text":"Not like I care!"}""";
        await Assert.That(AikaChatManager.ExtractContent(body)).IsEqualTo("Not like I care!");
    }

    [Test]
    [Arguments("{}")]
    [Arguments("{\"output\":[]}")]
    [Arguments("{\"output\":[{\"type\":\"reasoning\",\"content\":[{\"type\":\"reasoning_text\",\"text\":\"only thinking\"}]}]}")]
    [Arguments("not json at all")]
    [Arguments("{\"output\":[{\"type\":\"message\",\"content\":[{\"type\":\"output_text\",\"text\":null}]}]}")]
    public async Task ExtractContentIsSafeOnMalformedOrReasoningOnlyResponses(string body)
    {
        await Assert.That(AikaChatManager.ExtractContent(body)).IsEqualTo(string.Empty);
    }

    [Test]
    public async Task CreateHttpClientSetsBearerAuthOnlyWhenApiKeyConfigured()
    {
        using var anonymous = AikaChatManager.CreateHttpClient(new AiChatConfig());
        await Assert.That(anonymous.DefaultRequestHeaders.Authorization).IsNull();

        using var authenticated = AikaChatManager.CreateHttpClient(new AiChatConfig { ApiKey = "  local-token  " });
        await Assert.That(authenticated.DefaultRequestHeaders.Authorization?.Scheme).IsEqualTo("Bearer");
        await Assert.That(authenticated.DefaultRequestHeaders.Authorization?.Parameter).IsEqualTo("local-token");
    }
}
