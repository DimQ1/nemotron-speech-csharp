using SpeechLib.Audio;

namespace SpeechLib.GigaAm;

/// <summary>
/// The segmentation GigaAM-Multilingual needs. The model is trained on utterances: one stream that crosses a pause of a few seconds
/// stops emitting text for what follows (measured: five Common Voice clips joined with 3 s of silence gave 69 % WER in English,
/// 40 % in Russian, against 16 % and 7 % for the same clips streamed one by one; the upstream PyTorch stream does the same).
/// So every pause ends the stream: the shared Silero gate (<see cref="VadSpeechRecognizer"/>) flushes the recognizer after 0.6 s of
/// silence and starts the next utterance from a fresh state, with 1 s of audio before the first speech window.
/// The gated recognizer is a <see cref="GatedUtteranceRecognizer"/>: the pause that ends the stream is also the end of an utterance, which
/// the apps join with <see cref="UtteranceText"/> (a fresh stream writes no leading blank, so plain concatenation glued the sentences).
/// </summary>
public static class GigaAmPauseGate
{
    /// <summary>Audio kept before the first speech window, in milliseconds (the chunk that holds a soft onset is still silence to the detector).</summary>
    public const int PreSpeechMs = 1000;

    /// <summary>Silence after speech that ends an utterance, in milliseconds.</summary>
    public const int HangoverMs = 600;

    /// <summary>Silero speech probability threshold (0.3: soft onsets and quiet clips are kept; 0.5 dropped a few more words on the DEV clips).</summary>
    public const float Threshold = 0.3f;

    /// <summary>File name of the Silero VAD model, shipped inside the model folder.</summary>
    public const string SileroFileName = "silero_vad.onnx";

    /// <summary>The Silero model to use: <paramref name="explicitPath"/>, else the model folder, else its parent folder; null when none exists.</summary>
    public static string? FindSilero(string modelPath, string? explicitPath = null)
    {
        if (!string.IsNullOrEmpty(explicitPath) && File.Exists(explicitPath))
            return explicitPath;
        var folder = Path.GetFullPath(modelPath.TrimEnd('/', '\\'));
        var inFolder = Path.Combine(folder, SileroFileName);
        if (File.Exists(inFolder))
            return inFolder;
        var parent = Path.GetDirectoryName(folder);
        var inParent = parent is null ? null : Path.Combine(parent, SileroFileName);
        return inParent is not null && File.Exists(inParent) ? inParent : null;
    }

    /// <summary>
    /// Puts the always-on pause gate around <paramref name="inner"/>. Without a Silero model the recognizer is returned as it is (and
    /// text after a pause may be lost); a warning says so.
    /// </summary>
    public static IStreamingSpeechRecognizer Wrap(IStreamingSpeechRecognizer inner, string modelPath, string? sileroPath = null,
        int preSpeechMs = PreSpeechMs, int hangoverMs = HangoverMs, float threshold = Threshold, bool autoGain = true)
    {
        var path = FindSilero(modelPath, sileroPath);
        if (path is null)
        {
            Console.WriteLine($"  Warning: {SileroFileName} not found next to {modelPath}; GigaAM runs without pause segmentation and may drop text after a pause.");
            return inner;
        }
        return new GatedUtteranceRecognizer(new VadSpeechRecognizer(inner, new SileroVadFilter(path, threshold), preSpeechMs, hangoverMs, allowDisable: false,
            gain: autoGain ? new AutomaticGainControl(inner.SampleRate) : null));
    }
}
