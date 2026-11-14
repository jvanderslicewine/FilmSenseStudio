#nullable disable
using System;

namespace FilmSenseStudio.Services;

/// <summary>
/// AI feature settings. API keys are the USER'S OWN (bring-your-own-key) and are stored in the
/// Windows credential locker (PasswordVault), never in plain-text settings files. The live
/// narration toggle lives in ordinary local settings.
/// </summary>
public sealed class AiSettings
{
    public static AiSettings Current { get; } = new();

    private const string VaultResource = "FSStudio.AI";
    private const string AnthropicUser = "anthropic";
    private const string OpenAiUser = "openai";
    private const string KeyLiveNarration = "Ai.LiveNarrationEnabled";

    private string _anthropicKey;
    private string _openAiKey;
    private bool _loadedAnthropic;
    private bool _loadedOpenAi;
    private bool? _liveNarration;

    /// <summary>Anthropic (Claude) API key — powers live tutorial narration text.</summary>
    public string AnthropicApiKey
    {
        get
        {
            if (!_loadedAnthropic) { _anthropicKey = GetSecret(AnthropicUser); _loadedAnthropic = true; }
            return _anthropicKey ?? string.Empty;
        }
        set
        {
            _anthropicKey = value ?? string.Empty;
            _loadedAnthropic = true;
            SetSecret(AnthropicUser, _anthropicKey);
        }
    }

    /// <summary>OpenAI API key — optional; gives the live narration the neural "nova" voice.
    /// Without it, dynamic lines fall back to the local Windows voice.</summary>
    public string OpenAiApiKey
    {
        get
        {
            if (!_loadedOpenAi) { _openAiKey = GetSecret(OpenAiUser); _loadedOpenAi = true; }
            return _openAiKey ?? string.Empty;
        }
        set
        {
            _openAiKey = value ?? string.Empty;
            _loadedOpenAi = true;
            SetSecret(OpenAiUser, _openAiKey);
        }
    }

    public bool HasAnthropicKey => !string.IsNullOrWhiteSpace(AnthropicApiKey);
    public bool HasOpenAiKey => !string.IsNullOrWhiteSpace(OpenAiApiKey);

    /// <summary>Compose tutorial narration live with Claude instead of the pre-recorded clips.</summary>
    public bool LiveNarrationEnabled
    {
        get
        {
            if (_liveNarration is null)
            {
                _liveNarration = false;
                try
                {
                    var v = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
                    if (v.TryGetValue(KeyLiveNarration, out object o) && o is bool b) _liveNarration = b;
                }
                catch { }
            }
            return _liveNarration.Value;
        }
        set
        {
            _liveNarration = value;
            try { Windows.Storage.ApplicationData.Current.LocalSettings.Values[KeyLiveNarration] = value; }
            catch { }
        }
    }

    private static string GetSecret(string user)
    {
        try
        {
            var vault = new Windows.Security.Credentials.PasswordVault();
            var cred = vault.Retrieve(VaultResource, user);
            cred.RetrievePassword();
            return cred.Password;
        }
        catch
        {
            return string.Empty;   // not stored yet
        }
    }

    private static void SetSecret(string user, string value)
    {
        try
        {
            var vault = new Windows.Security.Credentials.PasswordVault();
            try { vault.Remove(vault.Retrieve(VaultResource, user)); } catch { }
            if (!string.IsNullOrWhiteSpace(value))
                vault.Add(new Windows.Security.Credentials.PasswordCredential(VaultResource, user, value));
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"AiSettings vault write failed: {ex.Message}");
        }
    }
}
