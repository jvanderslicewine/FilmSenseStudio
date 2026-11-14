using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Media.SpeechSynthesis;

namespace FilmSenseStudio.Tutorial;

/// <summary>What the narrator should say for a step, and how (see <see cref="TutorialNarrator.SpeakStepAsync"/>).</summary>
public sealed record NarrationRequest(
    string? TutorialId,
    string? StepId,
    string? Narration,
    string? NarrationShort,
    string? Title,
    string? Body,
    /// <summary>Use the condensed variant — the user is moving faster than the full script.</summary>
    bool PreferShort,
    /// <summary>Optional interjection (see <see cref="TutorialAdlibs"/>) played before the step line.</summary>
    string? AdlibId);

/// <summary>
/// Voice narration for tutorial steps: speaks each coach card aloud (Windows speech synthesis)
/// so the walkthrough can be followed without reading. The text stays on screen; audio is an
/// additional channel. A persisted mute toggle lives on the coach card.
/// </summary>
public sealed class TutorialNarrator : IDisposable
{
    private const string SettingsKey = "Tutorial.NarrationEnabled";

    private readonly SpeechSynthesizer _synth = CreateSynthesizer();
    private readonly MediaPlayer _player;

    /// <summary>
    /// How many narrations in a row the user cut off by advancing mid-speech. Two or more means
    /// the voice is slower than the user — hosts switch to the short variants. Reset whenever a
    /// narration is allowed to finish.
    /// </summary>
    public int ConsecutiveInterruptions { get; private set; }

    /// <summary>Total playbacks ever started. Hosts snapshot this at step entry to detect a step
    /// that never produced audio (any silent failure/race) and re-narrate it.</summary>
    public int PlaybacksStarted { get; private set; }

    /// <summary>True while narration audio is actively playing.</summary>
    public bool IsSpeaking
    {
        get
        {
            try { return _player.PlaybackSession?.PlaybackState == MediaPlaybackState.Playing; }
            catch { return false; }
        }
    }

    private void PlayNow()
    {
        _player.Play();
        PlaybacksStarted++;
    }

    // ---- Lead-in silence -------------------------------------------------
    // Audio endpoints take ~200-400 ms to wake from silence; a player that starts rendering
    // immediately gets its first words swallowed. Every playback therefore starts with a short
    // generated silence clip: the device opens on silence, and speech begins intact.

    private const int LeadInMs = 600;
    private static byte[]? _silenceWav;

    private static MediaSource CreateSilenceSource()
    {
        const int rate = 24000;
        if (_silenceWav is null)
        {
            int samples = rate * LeadInMs / 1000;
            var wav = new byte[44 + samples * 2];
            void W(int off, string s) { for (int i = 0; i < s.Length; i++) wav[off + i] = (byte)s[i]; }
            void U32(int off, uint v) { wav[off] = (byte)v; wav[off + 1] = (byte)(v >> 8); wav[off + 2] = (byte)(v >> 16); wav[off + 3] = (byte)(v >> 24); }
            void U16(int off, ushort v) { wav[off] = (byte)v; wav[off + 1] = (byte)(v >> 8); }
            W(0, "RIFF"); U32(4, (uint)(36 + samples * 2)); W(8, "WAVE");
            W(12, "fmt "); U32(16, 16); U16(20, 1); U16(22, 1); U32(24, rate); U32(28, rate * 2); U16(32, 2); U16(34, 16);
            W(36, "data"); U32(40, (uint)(samples * 2));
            _silenceWav = wav;
        }

        var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        using (var stream = System.IO.WindowsRuntimeStreamExtensions.AsStreamForWrite(ras.GetOutputStreamAt(0)))
        {
            stream.Write(_silenceWav, 0, _silenceWav.Length);
            stream.Flush();
        }
        ras.Seek(0);
        return MediaSource.CreateFromStream(ras, "audio/wav");
    }

    /// <summary>Plays one source whose lead-in silence is already spliced INTO the stream.</summary>
    private void PlaySingle(MediaSource source)
    {
        _player.Source = source;
        PlayNow();
    }

    /// <summary>Plays the given sources as one sequence, preceded by the wake-up silence.
    /// Used only for shipped MP3 clips (whose bytes we cannot splice); runtime WAV audio uses
    /// <see cref="PlaySingle"/> with in-stream silence instead.</summary>
    private void PlayWithLeadIn(params MediaSource[] sources)
    {
        var list = new MediaPlaybackList();
        list.Items.Add(new MediaPlaybackItem(CreateSilenceSource()));
        foreach (var src in sources)
            if (src is not null)
                list.Items.Add(new MediaPlaybackItem(src));
        _player.Source = list;
        PlayNow();
    }

    /// <summary>Narration tempo: a touch above natural (time-stretched, pitch preserved). The
    /// brisk delivery itself comes from the TTS instructions; 1.5x here read as rushed.</summary>
    private const double PlaybackRate = 1.1;

    public TutorialNarrator()
    {
        _player = new MediaPlayer { AudioCategory = MediaPlayerAudioCategory.Speech };
        _player.MediaEnded += (_, _) =>
        {
            Func<Task>? queued;
            lock (_queueLock)
            {
                queued = _queuedSpeak;
                _queuedSpeak = null;
            }
            if (queued is null)
            {
                ConsecutiveInterruptions = 0;   // a full thought landed - voice is keeping up
                return;
            }
            _ = queued();   // finish-the-thought hand-off: play what waited
        };
        _player.MediaOpened += (_, _) =>
        {
            try { _player.PlaybackSession.PlaybackRate = PlaybackRate; } catch { }
        };
    }

    /// <summary>Fallback synthesizer prefers a female voice (Windows otherwise defaults to the
    /// dated "Microsoft David"); the shipped clips are the primary voice, this is backup only.</summary>
    private static SpeechSynthesizer CreateSynthesizer()
    {
        var synth = new SpeechSynthesizer();
        try
        {
            foreach (var voice in SpeechSynthesizer.AllVoices)
            {
                if (voice.Gender == VoiceGender.Female
                    && voice.Language.StartsWith("en", StringComparison.OrdinalIgnoreCase))
                {
                    synth.Voice = voice;
                    break;
                }
            }
        }
        catch
        {
            // Keep the default voice.
        }
        return synth;
    }
    private CancellationTokenSource? _speakCts;
    private bool _enabled = LoadEnabled();

    /// <summary>Narration on/off; persisted across sessions. Toggling off stops the current utterance.</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (_enabled == value) return;
            _enabled = value;
            SaveEnabled(value);
            if (!value) Stop();
        }
    }

    // ---- Finish-the-thought queue ---------------------------------------
    // Completing a step's action never cuts the voice: the current line ALWAYS plays out, and
    // the newest requested utterance waits its turn (replacing any older waiting one — if the
    // user blasts through several steps during one line, only the latest step is narrated, and
    // each replacement counts as the voice falling behind, which triggers compressed lines).

    private Func<Task>? _queuedSpeak;
    private readonly object _queueLock = new();

    /// <summary>True when an utterance is waiting for the current line to finish.</summary>
    public bool HasQueuedSpeech
    {
        get { lock (_queueLock) return _queuedSpeak is not null; }
    }

    private async Task EnqueueOrPlayAsync(Func<Task> playAction)
    {
        lock (_queueLock)
        {
            if (IsSpeaking)
            {
                if (_queuedSpeak is not null) ConsecutiveInterruptions++;   // voice is falling behind
                _queuedSpeak = playAction;
                return;
            }

            _queuedSpeak = null;
        }

        ClearForImmediatePlay();
        await playAction();
    }

    private void ClearForImmediatePlay()
    {
        _speakCts?.Cancel();
        _speakCts = null;
        try
        {
            _player.Pause();
            _player.Source = null;
            _player.Volume = 1.0;
        }
        catch
        {
            // Ignore teardown races.
        }
    }

    /// <summary>
    /// Speaks a tutorial step, adapting to the user in real time. Prefers pre-generated studio
    /// clips (Assets/TutorialAudio/&lt;tutorialId&gt;/&lt;stepId&gt;[.short].mp3); falls back to
    /// runtime neural TTS and finally local synthesis. A line already playing is never cut —
    /// this request queues behind it (finish the thought, then move on).
    /// </summary>
    public async Task SpeakStepAsync(NarrationRequest request)
    {
        if (!Enabled) return;
        await EnqueueOrPlayAsync(() => PlayStepCoreAsync(request));
    }

    private async Task PlayStepCoreAsync(NarrationRequest request)
    {
        string? adlibClip = ClipPath(TutorialAdlibs.FolderId, request.AdlibId);
        string? stepClip = null;
        if (!string.IsNullOrEmpty(request.TutorialId) && !string.IsNullOrEmpty(request.StepId))
        {
            if (request.PreferShort)
                stepClip = ClipPath(request.TutorialId, request.StepId + ".short");
            stepClip ??= ClipPath(request.TutorialId, request.StepId);
        }

        // Clip route: play adlib + step as a short playlist.
        if (stepClip is not null)
        {
            try
            {
                PlayWithLeadIn(
                    adlibClip is not null ? MediaSource.CreateFromUri(new Uri(adlibClip)) : null,
                    MediaSource.CreateFromUri(new Uri(stepClip)));
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Tutorial clip playback failed: {ex.Message}");
            }
        }

        // No clip on disk: speak the same adaptive text — neural runtime voice first, the local
        // synthesizer strictly last (never mix the robot voice in while the key works).
        string main = request.PreferShort && !string.IsNullOrWhiteSpace(request.NarrationShort)
            ? request.NarrationShort
            : !string.IsNullOrWhiteSpace(request.Narration)
                ? request.Narration
                : ToSpeech(request.Title, request.Body);
        string? adlibText = request.AdlibId is null ? null : TutorialAdlibs.TextFor(request.AdlibId);
        string text = string.IsNullOrWhiteSpace(adlibText) ? main : $"{adlibText} {main}";
        if (await TrySpeakRuntimeTtsAsync(text, CancellationToken.None)) return;
        await SynthesizeAsync(text);
    }

    /// <summary>
    /// Speaks a live-composed line (see <see cref="LiveNarrationComposer"/>) in the neural
    /// voice, queueing behind any line still playing rather than cutting it off.
    /// </summary>
    public async Task SpeakDynamicAsync(string text, CancellationToken ct = default)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(text)) return;
        await EnqueueOrPlayAsync(async () =>
        {
            if (await TrySpeakRuntimeTtsAsync(text, CancellationToken.None)) return;
            await SynthesizeAsync(text);
        });
    }

    private static readonly System.Net.Http.HttpClient TtsHttp = new() { Timeout = TimeSpan.FromSeconds(20) };

    // Small in-memory audio cache: adlib interjections and repeated lines replay instantly with
    // no network call (also removes any chance of a fallback-voice flicker on repeats).
    private static readonly System.Collections.Generic.Dictionary<string, byte[]> TtsCache = new();
    private const int TtsCacheMax = 48;

    /// <summary>
    /// Speaks <paramref name="text"/> in the neural "nova" voice via runtime OpenAI TTS.
    /// Returns false (without speaking) when no key is configured or the request fails —
    /// callers then fall back to the local synthesizer.
    /// </summary>
    private async Task<bool> TrySpeakRuntimeTtsAsync(string text, CancellationToken ct)
    {
        try
        {
            byte[] audio = await FetchTtsBytesAsync(text, ct);
            if (audio is null) return false;
            if (ct.IsCancellationRequested) return true;   // spoken-nothing, but do not fall back

            var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await ras.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(audio));
            ras.Seek(0);
            PlaySingle(MediaSource.CreateFromStream(ras, "audio/wav"));
            return true;
        }
        catch (OperationCanceledException)
        {
            return true;   // user moved on — stay silent rather than switching voices
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Runtime TTS failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Fetches (and caches) the audio for <paramref name="text"/> WITHOUT playing it — used to
    /// pre-warm upcoming lines so speech starts the instant a step begins.
    /// </summary>
    public async Task PrewarmAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        try { await FetchTtsBytesAsync(text, CancellationToken.None); }
        catch { /* best effort */ }
    }

    // One fetch per text even when prewarm and speak race — the second caller awaits the same
    // request instead of double-billing (and double-tripping rate limits).
    private static readonly System.Collections.Generic.Dictionary<string, Task<byte[]>> TtsInFlight = new();

    /// <summary>Cache-through, request-deduplicated TTS fetch; null when no key is configured or
    /// the request fails. A caller's cancellation abandons the wait, not the shared fetch.</summary>
    private static async Task<byte[]> FetchTtsBytesAsync(string text, CancellationToken ct)
    {
        string apiKey = Services.AiSettings.Current.OpenAiApiKey;
        if (string.IsNullOrWhiteSpace(apiKey)) return null;

        Task<byte[]> fetch;
        lock (TtsCache)
        {
            if (TtsCache.TryGetValue(text, out byte[] cached)) return cached;
            if (!TtsInFlight.TryGetValue(text, out fetch))
            {
                fetch = FetchTtsCoreAsync(text, apiKey);
                TtsInFlight[text] = fetch;
                _ = fetch.ContinueWith(
                    _ => { lock (TtsCache) TtsInFlight.Remove(text); },
                    TaskScheduler.Default);
            }
        }

        return await fetch.WaitAsync(ct);
    }

    /// <summary>Phonetic respellings for the voice only (on-screen text keeps real spelling):
    /// "Cauchy" is French - koh-SHEE - and TTS engines otherwise mangle it.</summary>
    private static string ForSpeech(string text)
        => text.Replace("Cauchy", "Koh-shee", StringComparison.OrdinalIgnoreCase);

    private static async Task<byte[]> FetchTtsCoreAsync(string text, string apiKey)
    {
        var payload = System.Text.Json.JsonSerializer.Serialize(new
        {
            model = "gpt-4o-mini-tts",
            voice = "nova",
            input = ForSpeech(text),
            instructions = "Warm, light, friendly app voice assistant. Effortless and encouraging. Clear enunciation, brisk flowing pace, only very brief pauses between sentences.",
            // WAV so lead-in silence can be spliced INTO the stream (see WavUtil): a separate
            // silence playlist item re-negotiates the pipeline at the item boundary and the
            // first words still got swallowed there.
            response_format = "wav",
        });
        using var req = new System.Net.Http.HttpRequestMessage(
            System.Net.Http.HttpMethod.Post, "https://api.openai.com/v1/audio/speech")
        {
            Content = new System.Net.Http.StringContent(payload, Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);

        // The shared fetch never uses a caller's token: a canceled caller abandons the wait
        // while the audio still lands in the cache for the next request.
        using var resp = await TtsHttp.SendAsync(req, CancellationToken.None);
        if (!resp.IsSuccessStatusCode)
        {
            System.Diagnostics.Debug.WriteLine($"Runtime TTS: HTTP {(int)resp.StatusCode}");
            return null;
        }

        byte[] audio = await resp.Content.ReadAsByteArrayAsync(CancellationToken.None);
        audio = WavUtil.PrependSilence(audio, LeadInMs) ?? audio;   // wake the endpoint on silence
        lock (TtsCache)
        {
            if (TtsCache.Count >= TtsCacheMax) TtsCache.Clear();
            TtsCache[text] = audio;
        }
        return audio;
    }

    /// <summary>Speaks a lone interjection (e.g. encouragement when a step stalls).</summary>
    public async Task SpeakAdlibAsync(string adlibId)
    {
        if (!Enabled) return;
        if (IsSpeaking) return;   // never talk over an active narration for a side remark

        string? clip = ClipPath(TutorialAdlibs.FolderId, adlibId);
        if (clip is not null)
        {
            try
            {
                PlayWithLeadIn(MediaSource.CreateFromUri(new Uri(clip)));
                return;
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"Tutorial adlib playback failed: {ex.Message}");
            }
        }

        string? text = TutorialAdlibs.TextFor(adlibId);
        if (string.IsNullOrWhiteSpace(text)) return;
        if (await TrySpeakRuntimeTtsAsync(text, CancellationToken.None)) return;
        await SynthesizeAsync(text);
    }

    private static string? ClipPath(string? folder, string? name)
    {
        if (string.IsNullOrEmpty(folder) || string.IsNullOrEmpty(name)) return null;
        try
        {
            string path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "TutorialAudio", folder, name + ".mp3");
            return System.IO.File.Exists(path) ? path : null;
        }
        catch
        {
            return null;
        }
    }

    private async Task SynthesizeAsync(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        var cts = new CancellationTokenSource();
        _speakCts = cts;
        try
        {
            var stream = await _synth.SynthesizeTextToStreamAsync(ForSpeech(text));
            if (cts.IsCancellationRequested) return;

            // The synthesizer emits WAV: splice the lead-in silence into that stream too.
            var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0));
            await reader.LoadAsync((uint)stream.Size);
            byte[] bytes = new byte[stream.Size];
            reader.ReadBytes(bytes);
            byte[] padded = WavUtil.PrependSilence(bytes, LeadInMs);
            if (padded is not null)
            {
                var ras = new Windows.Storage.Streams.InMemoryRandomAccessStream();
                await ras.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(padded));
                ras.Seek(0);
                PlaySingle(MediaSource.CreateFromStream(ras, "audio/wav"));
            }
            else
            {
                PlayWithLeadIn(MediaSource.CreateFromStream(stream, stream.ContentType));
            }
        }
        catch (Exception ex)
        {
            // Narration is best-effort: no voices installed / audio device issues must never break the tutorial.
            System.Diagnostics.Debug.WriteLine($"Tutorial narration failed: {ex.Message}");
        }
    }

    public void Stop() => Stop(countInterruption: false);

    private void Stop(bool countInterruption)
    {
        lock (_queueLock) _queuedSpeak = null;
        _speakCts?.Cancel();
        _speakCts = null;
        try
        {
            if (countInterruption && IsSpeaking)
                ConsecutiveInterruptions++;
            _player.Pause();
            _player.Source = null;
        }
        catch
        {
            // Ignore teardown races.
        }
    }

    /// <summary>
    /// Rewrites on-screen text for the ear: Greek letters and symbols are spelled out, list glyphs
    /// and line breaks become sentence pauses, and shorthand ("FYI", "Ctrl") is expanded.
    /// </summary>
    private static string ToSpeech(string? title, string? body)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(title)) sb.Append(title.Trim()).Append(". ");
        if (!string.IsNullOrWhiteSpace(body)) sb.Append(body.Trim());

        string t = sb.ToString();
        t = t.Replace("FYI:", "For reference:", StringComparison.OrdinalIgnoreCase);
        t = t.Replace("n(λ)", " n of lambda ").Replace("k(λ)", " k of lambda ");
        t = t.Replace("Ψ", " psi ").Replace("Δ", " delta ").Replace("λ", " lambda ");
        t = t.Replace("SiNₓ", "silicon nitride").Replace("SiNx", "silicon nitride");
        t = t.Replace("→", ", then ").Replace("·", ", ").Replace("↑↓", " the up and down arrow keys ");
        t = t.Replace("≈", " approximately ").Replace("×", " times ").Replace("−", " minus ");
        t = t.Replace("Ctrl+Shift", "Control plus Shift").Replace("Ctrl", "Control");
        t = t.Replace("+scroll", " plus scroll");
        t = t.Replace("↓", " down ").Replace("↑", " up ");
        t = t.Replace("%", " percent").Replace("°", " degrees");
        t = t.Replace("\r\n", ". ").Replace("\n", ". ");
        t = t.Replace("…", "...");
        while (t.Contains("  ", StringComparison.Ordinal)) t = t.Replace("  ", " ");
        t = t.Replace(" .", ".").Replace("..", ".").Replace(".,", ".");
        return t.Trim();
    }

    private static bool LoadEnabled()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            if (values.TryGetValue(SettingsKey, out object? v) && v is bool b) return b;
        }
        catch
        {
            // Unpackaged / storage unavailable: default on.
        }
        return true;
    }

    private static void SaveEnabled(bool value)
    {
        try
        {
            Windows.Storage.ApplicationData.Current.LocalSettings.Values[SettingsKey] = value;
        }
        catch
        {
            // Best effort.
        }
    }

    public void Dispose()
    {
        Stop();
        try { _player.Dispose(); } catch { }
        try { _synth.Dispose(); } catch { }
    }
}
