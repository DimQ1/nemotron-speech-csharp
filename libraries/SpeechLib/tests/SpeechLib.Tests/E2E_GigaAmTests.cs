using System.Buffers.Binary;
using SpeechLib.GigaAm;
using SpeechLib.Providers;
using Xunit;

namespace SpeechLib.Tests;

/// <summary>
/// Model-backed checks of the GigaAM recognizer. They run when a GigaAM-Multilingual ONNX folder is found
/// (<c>GIGAAM_MODEL_DIR</c>, or <c>models/asr/gigaam-*</c> in the repository or its main checkout) and a Common Voice clip is found
/// (<c>SPEECHLIB_TEST_AUDIO</c> or <c>Test-Audio</c> in the same places); otherwise each test skips itself with the reason.
/// </summary>
public sealed class E2E_GigaAmTests
{
    [GigaAmFact]
    public void Factory_BuildsARecognizerForTheFolderWithTheDefaultChunk()
    {
        using var recognizer = Create();

        Assert.Equal(16000, recognizer.SampleRate);
        Assert.Equal(10240, recognizer.ChunkSamples);   // 640 ms, the manifest's default
    }

    [GigaAmFact]
    public void Stream_GivesTheSameTextWhateverTheInputChunking()
    {
        var audio = GigaAmEnv.Clip("en", 2);
        using var recognizer = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en");

        var big = Transcribe(recognizer, audio, recognizer.ChunkSamples);
        recognizer.ResetStreamingState();
        var small = Transcribe(recognizer, audio, 1000);
        recognizer.ResetStreamingState();
        var odd = Transcribe(recognizer, audio, 4097);

        Assert.False(string.IsNullOrWhiteSpace(big));
        Assert.Equal(big, small);
        Assert.Equal(big, odd);
    }

    [GigaAmFact]
    public void BatchedJoint_GivesTheSameTextAsTheFrameByFrameLoop()
    {
        var audio = GigaAmEnv.Clip("en", 3);
        using var batched = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en", options: new GigaAmOptions { BatchedJoint = true });
        using var frames = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en", options: new GigaAmOptions { BatchedJoint = false });

        Assert.Equal(Transcribe(batched, audio, batched.ChunkSamples), Transcribe(frames, audio, frames.ChunkSamples));
    }

    [GigaAmFact]
    public void WarmUp_LeavesNoTraceInTheNextStream()
    {
        var audio = GigaAmEnv.Clip("en", 4);
        using var fresh = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en");
        using var warmed = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en");
        warmed.WarmUp();

        Assert.Equal(Transcribe(fresh, audio, fresh.ChunkSamples), Transcribe(warmed, audio, warmed.ChunkSamples));
    }

    [GigaAmFact]
    public void ResetStreamingState_MakesTheNextStreamIndependent()
    {
        var a = GigaAmEnv.Clip("en", 5);
        var b = GigaAmEnv.Clip("en", 6);
        using var recognizer = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en");
        var alone = Transcribe(recognizer, b, recognizer.ChunkSamples);

        recognizer.ResetStreamingState();
        Transcribe(recognizer, a, recognizer.ChunkSamples);
        recognizer.ResetStreamingState();

        Assert.Equal(alone, Transcribe(recognizer, b, recognizer.ChunkSamples));
    }

    [GigaAmFact]
    public void AnyFutureContext_Recognises()
    {
        var audio = GigaAmEnv.Clip("en", 2);
        foreach (var ms in new[] { 160, 320, 640 })
        {
            using var recognizer = new GigaAmRecognizer(GigaAmEnv.Model!, language: "en", options: new GigaAmOptions { FutureContextMs = ms });
            Assert.Equal(ms, recognizer.FutureContextMs);
            Assert.False(string.IsNullOrWhiteSpace(Transcribe(recognizer, audio, recognizer.ChunkSamples)), $"future {ms} ms");
        }
    }

    [GigaAmFact]
    public void ForcedLanguageAndAuto_BothRun()
    {
        var audio = GigaAmEnv.Clip("en", 2);
        using var recognizer = new GigaAmRecognizer(GigaAmEnv.Model!);

        Assert.Equal("auto", recognizer.Language);
        Assert.NotNull(Transcribe(recognizer, audio, recognizer.ChunkSamples));
        recognizer.ResetStreamingState();
        Assert.True(recognizer.TrySetLanguage("ru"));
        Assert.NotNull(Transcribe(recognizer, audio, recognizer.ChunkSamples));
        Assert.False(recognizer.TrySetLanguage("ja"));
        Assert.Equal("ru", recognizer.Language);
    }

    private static IStreamingSpeechRecognizer Create() =>
        RecognizerFactory.Create(new RecognizerFactoryOptions { ModelPath = GigaAmEnv.Model!, ExecutionProvider = "cpu" });

    private static string Transcribe(GigaAmRecognizer recognizer, float[] audio, int piece)
    {
        var text = new System.Text.StringBuilder();
        for (var at = 0; at < audio.Length; at += piece)
            text.Append(recognizer.ProcessAudio(audio.AsSpan(at, Math.Min(piece, audio.Length - at)).ToArray()));
        text.Append(recognizer.Flush());
        return text.ToString().Trim();
    }
}

internal static class GigaAmEnv
{
    public static string? Model { get; } = FindModel();

    public static string? Audio { get; } = FindAudio();

    public static string? SkipReason =>
        Model is null ? "GigaAM-Multilingual ONNX folder not found (set GIGAAM_MODEL_DIR or put gigaam-* under models/asr)." :
        Audio is null ? "Test-Audio/cv17 not found (set SPEECHLIB_TEST_AUDIO)." : null;

    public static float[] Clip(string language, int number)
    {
        var path = Path.Combine(Audio!, "cv17", language, $"{number:D4}.wav");
        var bytes = File.ReadAllBytes(path);
        var data = 44;
        for (var i = 12; i + 8 < bytes.Length;)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(i + 4));
            if (bytes[i] == 'd' && bytes[i + 1] == 'a' && bytes[i + 2] == 't' && bytes[i + 3] == 'a') { data = i + 8; break; }
            i += 8 + size + (size & 1);
        }
        var samples = new float[(bytes.Length - data) / 2];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(data + 2 * i)) / 32768f;
        return samples;
    }

    private static IEnumerable<string> Roots()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "NemotronSpeech.slnx")))
            {
                yield return directory.FullName;
                var dotGit = Path.Combine(directory.FullName, ".git");
                if (File.Exists(dotGit))
                {
                    // a worktree: .git is "gitdir: <main>/.git/worktrees/<name>"
                    var line = File.ReadLines(dotGit).FirstOrDefault(l => l.StartsWith("gitdir:", StringComparison.Ordinal));
                    var marker = line?.IndexOf("/.git/worktrees/", StringComparison.Ordinal) ?? -1;
                    if (marker > 0)
                        yield return line![7..marker].Trim();
                }
                yield break;
            }
            directory = directory.Parent;
        }
    }

    private static string? FindModel()
    {
        var env = Environment.GetEnvironmentVariable("GIGAAM_MODEL_DIR");
        if (!string.IsNullOrEmpty(env) && GigaAmRecognizer.IsGigaAmModel(env))
            return env;
        foreach (var root in Roots())
        {
            var asr = Path.Combine(root, "models", "asr");
            if (!Directory.Exists(asr))
                continue;
            foreach (var dir in Directory.EnumerateDirectories(asr, "gigaam*").OrderBy(d => d, StringComparer.Ordinal))
                if (GigaAmRecognizer.IsGigaAmModel(dir))
                    return dir;
        }
        return null;
    }

    private static string? FindAudio()
    {
        var env = Environment.GetEnvironmentVariable("SPEECHLIB_TEST_AUDIO");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(Path.Combine(env, "cv17", "en")))
            return env;
        foreach (var root in Roots())
        {
            var dir = Path.Combine(root, "Test-Audio");
            if (Directory.Exists(Path.Combine(dir, "cv17", "en")))
                return dir;
        }
        return null;
    }
}

internal sealed class GigaAmFactAttribute : FactAttribute
{
    public GigaAmFactAttribute() => Skip = GigaAmEnv.SkipReason;
}
