using System.ClientModel;
using DocMind.Application.Abstractions;
using DocMind.Domain.Models;
using OpenAI;
using OpenAI.Audio;

namespace DocMind.Infrastructure.AI;

public sealed class OpenAiAudioSynthesizer(Func<CancellationToken, ValueTask<OpenAIClient?>> resolveClient) : IAudioSpeechSynthesizer
{
    public OpenAiAudioSynthesizer()
        : this((OpenAIClient?)null)
    {
    }

    public OpenAiAudioSynthesizer(OpenAIClient? staticClient)
        : this(_ => ValueTask.FromResult(staticClient))
    {
    }

    public async Task<IReadOnlyList<byte[]>?> SynthesizeDialogueAsync(
        IReadOnlyList<AudioDialogueTurn> script,
        CancellationToken ct = default)
    {
        if (script.Count == 0) return null;
        var client = await resolveClient(ct);
        if (client is null) return null;

        var audioClient = client.GetAudioClient("tts-1");
        var clips = new List<byte[]>(script.Count);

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

            clips.Add(audioData.ToArray());
        }

        return clips;
    }
}
