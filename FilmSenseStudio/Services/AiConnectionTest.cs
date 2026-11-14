#nullable disable
using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace FilmSenseStudio.Services;

/// <summary>
/// One-click API key verification for the Options page. The OpenAI test exercises BOTH halves of
/// live narration - a text completion and a speech synthesis - and audibly plays the voice
/// sample, so "is my key working" and "is this the voice I'll hear" are answered together.
/// </summary>
public static class AiConnectionTest
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly MediaPlayer Player = CreatePlayer();

    /// <summary>Sample playback matches the narrator's 1.1x tempo so the test previews reality.</summary>
    private static MediaPlayer CreatePlayer()
    {
        var p = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Speech };
        p.MediaOpened += (_, _) =>
        {
            try { p.PlaybackSession.PlaybackRate = 1.1; } catch { }
        };
        return p;
    }

    public static async Task<(bool Ok, string Message)> TestOpenAiAsync()
    {
        string key = AiSettings.Current.OpenAiApiKey;
        if (string.IsNullOrWhiteSpace(key))
            return (false, "No key entered.");

        // 1) Text: the model that writes live narration lines.
        try
        {
            var payload = new
            {
                model = "gpt-4o-mini",
                max_tokens = 5,
                messages = new object[] { new { role = "user", content = "Reply with the single word OK." } },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/chat/completions")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return (false, Describe("Text request", (int)resp.StatusCode));
        }
        catch (Exception ex)
        {
            return (false, $"Network error: {ex.Message}");
        }

        // 2) Voice: synthesize and PLAY a sample so the target voice is audible.
        try
        {
            var payload = new
            {
                model = "gpt-4o-mini-tts",
                voice = "nova",
                input = "Hi! This is your tutorial voice. Everything is working.",
                instructions = "Warm, light, friendly app voice assistant.",
                response_format = "mp3",
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/speech")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", key);
            using var resp = await Http.SendAsync(req);
            if (!resp.IsSuccessStatusCode)
                return (false, Describe("Voice request", (int)resp.StatusCode) + " (text worked)");

            byte[] audio = await resp.Content.ReadAsByteArrayAsync();
            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await ras.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(audio));
            ras.Seek(0);
            Player.Source = MediaSource.CreateFromStream(ras, "audio/mpeg");
            Player.Play();
        }
        catch (Exception ex)
        {
            return (false, $"Voice synthesis failed: {ex.Message} (text worked)");
        }

        return (true, "Key verified — text and voice both responded. You should hear the tutorial voice now.");
    }

    public static async Task<(bool Ok, string Message)> TestAnthropicAsync()
    {
        string key = AiSettings.Current.AnthropicApiKey;
        if (string.IsNullOrWhiteSpace(key))
            return (false, "No key entered.");

        try
        {
            var payload = new
            {
                model = "claude-haiku-4-5-20251001",
                max_tokens = 5,
                messages = new[] { new { role = "user", content = "Reply with the single word OK." } },
            };
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
            {
                Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("x-api-key", key);
            req.Headers.Add("anthropic-version", "2023-06-01");
            using var resp = await Http.SendAsync(req);
            return resp.IsSuccessStatusCode
                ? (true, "Key verified — Claude responded.")
                : (false, Describe("Request", (int)resp.StatusCode));
        }
        catch (Exception ex)
        {
            return (false, $"Network error: {ex.Message}");
        }
    }

    private static string Describe(string what, int status) => status switch
    {
        401 => $"{what} rejected (401): the key is invalid or was revoked.",
        403 => $"{what} rejected (403): the key lacks access to this model.",
        429 => $"{what} throttled (429): out of quota or no billing/credits on the account.",
        _ => $"{what} failed (HTTP {status}).",
    };
}
