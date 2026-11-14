#nullable disable
using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FilmSenseStudio.Services;

namespace FilmSenseStudio.Tutorial;

/// <summary>Real-time situation handed to the composer for one step.</summary>
public sealed record LiveNarrationContext(
    string TutorialTitle,
    int StepNumber,
    int StepCount,
    string StepTitle,
    string OnScreenText,
    string ReferenceNarration,
    double PreviousStepSeconds,
    bool PreviousStepStalled,
    bool UserIsFast,
    bool VoiceWasInterrupted,
    /// <summary>The line the voice was speaking when the user advanced mid-sentence, for a
    /// smooth train-of-thought hand-off. Null when the previous line finished normally.</summary>
    string CutOffLine = null,
    /// <summary>Background/teaching step: the concept must be delivered before the action.</summary>
    bool ConceptualStep = false,
    /// <summary>Compact live app state (current Fit Diff, parameter values, peak misalignment)
    /// so the line can reference the user's actual situation.</summary>
    string LiveState = null,
    /// <summary>Mid-step check-in: the user has been working a while — one concrete situational
    /// pointer from the live state, not a re-introduction.</summary>
    bool CheckIn = false,
    /// <summary>The user completed the previous step's action while the voice was still talking
    /// (that line finishes playing first — never cut). Acknowledge the progress, then teach.</summary>
    bool CompletedEarly = false);

/// <summary>
/// Composes tutorial narration live (user's own API key, see <see cref="AiSettings"/>): each
/// step's spoken line is written on the spot from what the user actually just did — pace,
/// stalls, fit numbers — instead of a pre-recorded script. Uses the OpenAI key when present
/// (one key then covers both the words and the "nova" voice); an Anthropic key works as the
/// text backend too. Falls back to the canned narration when no key is set or the request
/// fails; the caller enforces a timeout so a slow network can never hold up the tutorial.
/// </summary>
public sealed class LiveNarrationComposer
{
    private const string AnthropicUrl = "https://api.anthropic.com/v1/messages";
    private const string AnthropicModel = "claude-haiku-4-5-20251001";
    private const string OpenAiUrl = "https://api.openai.com/v1/chat/completions";
    // Full gpt-4o (not mini): the narrator is a TUTOR, not a paraphraser — the larger model
    // reliably adds a correct, well-chosen teaching insight per step (~$0.002/line).
    private const string OpenAiModel = "gpt-4o";

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(15) };

    private readonly List<string> _spokenLines = new();

    /// <summary>Most recently spoken line (for cut-off continuity), or null.</summary>
    public string LastSpokenLine => _spokenLines.Count > 0 ? _spokenLines[^1] : null;

    private const string SystemPrompt =
        "You are the voice TUTOR inside FS Studio, an ellipsometry analysis app, guiding a user " +
        "through a hands-on fitting tutorial. Write the SPOKEN line for the current step.\n" +
        "STRICT GROUNDING - this is the most important rule: teach ONLY what the step script " +
        "(and, when supplied, the live app-state numbers) contains. Never introduce settings, " +
        "controls, parameters, ranges, or advice the script does not mention - no wavelength " +
        "ranges, no extra buttons, nothing from general knowledge. If the script is thin, say " +
        "less rather than inventing. Your freedom is DELIVERY, not content: natural phrasing, " +
        "flow, compression, and reacting to the user's pace and progress.\n" +
        "Style: warm, light, effortless phone-assistant tone; matter-of-fact and forward-moving. " +
        "No encouragement padding, consolation, or hype. Plain speakable words only - no " +
        "markdown, no symbols, no Greek letters (say psi, delta, lambda).\n" +
        "Length follows the script's weight: background steps may run to about 100 words to " +
        "deliver the script's teaching fully; action steps one to two short sentences; when told " +
        "the user is fast, one compressed sentence. Vary your phrasing; never reuse the openings " +
        "of your recent lines. Output ONLY the spoken line.\n" +
        "Terminology guard (for accuracy only - never content to add on your own): psi is the " +
        "amplitude ratio and delta the phase difference of the reflected polarizations; Fit Diff " +
        "is the residual between measured and modeled spectra, lower is better.";

    /// <summary>Remembers a line that was actually spoken (for phrasing variety).</summary>
    public void AddSpoken(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        _spokenLines.Add(line.Trim());
        if (_spokenLines.Count > 4) _spokenLines.RemoveAt(0);
    }

    public void Reset() => _spokenLines.Clear();

    /// <summary>Writes the spoken line for a step, or null when composition is unavailable/fails.</summary>
    public async Task<string> ComposeAsync(LiveNarrationContext ctx, CancellationToken ct)
    {
        string prompt = BuildPrompt(ctx);

        // OpenAI first: one key covers both the words and the voice.
        if (AiSettings.Current.HasOpenAiKey)
        {
            string line = await ComposeOpenAiAsync(prompt, ct);
            if (line is not null) return line;
        }

        if (AiSettings.Current.HasAnthropicKey)
            return await ComposeAnthropicAsync(prompt, ct);

        return null;
    }

    private string BuildPrompt(LiveNarrationContext ctx)
    {
        var user = new StringBuilder();
        user.AppendLine($"Tutorial: {ctx.TutorialTitle} — step {ctx.StepNumber} of {ctx.StepCount}: {ctx.StepTitle}");
        user.AppendLine($"On-screen instructions:\n{ctx.OnScreenText}");
        user.AppendLine($"Step script — the ONLY content you may teach from:\n{ctx.ReferenceNarration}");

        if (ctx.ConceptualStep)
            user.AppendLine("This is a BACKGROUND step: deliver the script's teaching fully before the action. Do not skip or compress the concept unless explicitly told the user is fast.");

        if (!string.IsNullOrWhiteSpace(ctx.LiveState))
            user.AppendLine($"Live app state right now: {ctx.LiveState}");

        if (ctx.CheckIn)
            user.AppendLine("This is a MID-STEP CHECK-IN: the user has been working on this step for a while. Give ONE short, concrete, situational pointer drawn from the live state (for example which direction to nudge, or which control still needs attention) — never a repeat of your introduction. One sentence, at most 22 words.");

        if (ctx.StepNumber == 1)
            user.AppendLine("Situation: this is the very first step — give a one-clause welcome first.");
        else
        {
            user.AppendLine($"Situation: the user finished the previous step in {ctx.PreviousStepSeconds:0} seconds.");
            if (ctx.CompletedEarly)
                user.AppendLine("They completed that step's action while you were still talking (your previous line plays out fully before this one). Open with a brief acknowledgment of their good progress, then still deliver this step's content — do not drop the teaching just because they are quick.");
            else if (!string.IsNullOrWhiteSpace(ctx.CutOffLine))
                user.AppendLine($"You were cut off mid-line while saying: \"{ctx.CutOffLine}\". Flow smoothly into this step with a brief connective — do not restart or re-explain the interrupted thought.");
            else if (ctx.VoiceWasInterrupted)
                user.AppendLine("They advanced while you were still talking — keep this one short.");
            if (ctx.UserIsFast) user.AppendLine("They are moving fast — one compressed sentence only.");
        }

        if (ctx.StepNumber == ctx.StepCount)
            user.AppendLine("This is the final step — wrap up warmly.");

        if (_spokenLines.Count > 0)
            user.AppendLine("Your recent lines (do not reuse their phrasing):\n- " + string.Join("\n- ", _spokenLines));

        return user.ToString();
    }

    private static async Task<string> ComposeOpenAiAsync(string prompt, CancellationToken ct)
    {
        var payload = new
        {
            model = OpenAiModel,
            max_tokens = 120,
            messages = new object[]
            {
                new { role = "system", content = SystemPrompt },
                new { role = "user", content = prompt },
            },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, OpenAiUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
            "Bearer", AiSettings.Current.OpenAiApiKey);

        try
        {
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"Live narration (OpenAI): HTTP {(int)resp.StatusCode}");
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            string text = doc.RootElement.GetProperty("choices")[0]
                .GetProperty("message").GetProperty("content").GetString();
            return Clean(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Live narration (OpenAI) failed: {ex.Message}");
            return null;
        }
    }

    private static async Task<string> ComposeAnthropicAsync(string prompt, CancellationToken ct)
    {
        var payload = new
        {
            model = AnthropicModel,
            max_tokens = 120,
            system = SystemPrompt,
            messages = new[] { new { role = "user", content = prompt } },
        };

        using var req = new HttpRequestMessage(HttpMethod.Post, AnthropicUrl)
        {
            Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-api-key", AiSettings.Current.AnthropicApiKey);
        req.Headers.Add("anthropic-version", "2023-06-01");

        try
        {
            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                System.Diagnostics.Debug.WriteLine($"Live narration (Anthropic): HTTP {(int)resp.StatusCode}");
                return null;
            }

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            string text = doc.RootElement.GetProperty("content")[0].GetProperty("text").GetString();
            return Clean(text);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            System.Diagnostics.Debug.WriteLine($"Live narration (Anthropic) failed: {ex.Message}");
            return null;
        }
    }

    private static string Clean(string text)
    {
        text = text?.Trim().Trim('"');
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }
}
