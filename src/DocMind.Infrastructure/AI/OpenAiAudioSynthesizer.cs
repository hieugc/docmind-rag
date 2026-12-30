using System.ClientModel;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenAI;
using OpenAI.Audio;

namespace DocMind.Infrastructure.AI;

public sealed class OpenAiAudioSynthesizer(
    Func<CancellationToken, ValueTask<OpenAIClient?>> resolveClient,
    ILogger<OpenAiAudioSynthesizer>? logger = null,
    IServiceScopeFactory? scopes = null,
    IHttpContextAccessor? httpContextAccessor = null,
    TimeProvider? clock = null) : IAudioSpeechSynthesizer
{
    public OpenAiAudioSynthesizer()
        : this((OpenAIClient?)null, null)
    {
    }

    public OpenAiAudioSynthesizer(OpenAIClient? staticClient, ILogger<OpenAiAudioSynthesizer>? logger = null)
        : this(_ => ValueTask.FromResult(staticClient), logger)
    {
    }

    public async Task<IReadOnlyList<byte[]>?> SynthesizeDialogueAsync(
        IReadOnlyList<AudioDialogueTurn> script,
        CancellationToken ct = default)
        => (await SynthesizeWithFallbackAsync(script, ct)).Clips;

    public async Task<AudioSynthesisOutcome> SynthesizeWithFallbackAsync(
        IReadOnlyList<AudioDialogueTurn> script,
        CancellationToken ct = default)
    {
        if (script.Count == 0)
            return new AudioSynthesisOutcome(null, "Empty dialogue script; using browser Web Speech.");

        var client = await resolveClient(ct);
        if (client is null)
            return new AudioSynthesisOutcome(null, "OpenAI TTS requires an active native OpenAI key; using browser Web Speech.");

        try
        {
            var audioClient = client.GetAudioClient("tts-1");
            var clips = new List<byte[]>(script.Count);
            long totalCharacters = 0;

            foreach (var turn in script)
            {
                var voice = turn.Speaker.Contains("Maya", StringComparison.OrdinalIgnoreCase)
                    ? GeneratedSpeechVoice.Nova
                    : GeneratedSpeechVoice.Alloy;

                BinaryData audioData = await audioClient.GenerateSpeechAsync(
                    turn.Text,
                    voice,
                    new SpeechGenerationOptions { ResponseFormat = GeneratedSpeechFormat.Mp3 },
                    ct);

                totalCharacters += turn.Text.Length;
                clips.Add(audioData.ToArray());
            }

            if (scopes is not null && httpContextAccessor is not null)
            {
                await UsageTelemetryRecorder.RecordAsync(
                    scopes, httpContextAccessor, clock ?? TimeProvider.System,
                    AiUsageCategory.Tts, totalCharacters, 0, ct);
            }

            return new AudioSynthesisOutcome(clips);
        }
        catch (ClientResultException ex)
        {
            logger?.LogWarning(ex, "OpenAI TTS fallback activated due to HTTP {StatusCode}.", ex.Status);
            var message = ex.Status is 401 or 403
                ? $"OpenAI TTS access unavailable (HTTP {ex.Status}: model/key permissions) — switched cleanly to browser Web Speech."
                : $"OpenAI TTS temporarily unavailable (HTTP {ex.Status}) — switched cleanly to browser Web Speech.";
            return new AudioSynthesisOutcome(null, message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TimeoutException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            logger?.LogWarning(ex, "OpenAI TTS fallback activated ({FailureType}).", ex.GetType().Name);
            return new AudioSynthesisOutcome(null, "OpenAI TTS endpoint unreachable — switched cleanly to browser Web Speech.");
        }
    }
}
