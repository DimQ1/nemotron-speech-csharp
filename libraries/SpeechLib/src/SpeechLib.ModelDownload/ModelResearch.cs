namespace SpeechLib.ModelDownload;

/// <summary>
/// Word error rate measured on a test set. <paramref name="TotalPercent"/> is what the Models page compares, ranks and gives stars for, so it always
/// covers the same clips: all errors of the 250 Russian and 250 English ones together. Results on more languages go to
/// <see cref="ModelResearch.ErrorsByLanguage"/>.
/// </summary>
public sealed record WerMetrics(double TotalPercent, double? RuPercent = null, double? EnPercent = null);

/// <summary>
/// Processing speed relative to real time. <see cref="SpeedMultiplier"/> is derived
/// from the measured real-time factor (1 / RTF).
/// </summary>
public sealed record SpeedMetrics(double RealTimeFactor)
{
    public double SpeedMultiplier => RealTimeFactor > 0 ? 1.0 / RealTimeFactor : 0;

    public bool IsRealtimeCapable => RealTimeFactor < 1.0;
}

/// <summary>
/// Structured evaluation results for a model. A null metric means "not measured"
/// and must be rendered as "no tests" rather than an invented number.
/// </summary>
/// <param name="ErrorsByLanguage">
/// WER in percent per language code, for the choice between models: the same clips for every model that has it, Russian with "ё" counted as "е"
/// (a model that writes "ё" and one that does not are equally right). Null = only what <see cref="Wer"/> says.
/// </param>
/// <param name="LongSpeechPercent">
/// WER in percent on continuous English speech: 26 recordings of 77 to 90 s (LibriSpeech test-clean, 5,988 words). The short clips of the other sets do
/// not show the words a model misses or invents while somebody speaks on. Null = not measured.
/// </param>
/// <param name="BackgroundVoicesPercent">
/// WER in percent with other people talking in the background: 6 recordings with pauses, Russian and English, babble 15 dB below the speech (816 words).
/// Decides between models that are equal on clean speech: some write down the people in the background. Null = not measured.
/// </param>
public sealed record ModelResearch(
    WerMetrics? Wer = null,
    SpeedMetrics? Speed = null,
    string? Dataset = null,
    string? Source = null,
    IReadOnlyDictionary<string, double>? ErrorsByLanguage = null,
    double? LongSpeechPercent = null,
    double? BackgroundVoicesPercent = null)
{
    /// <summary>The errors in percent per measured language: <see cref="ErrorsByLanguage"/>, else the Russian and English ones of <see cref="Wer"/>.</summary>
    public IReadOnlyDictionary<string, double> MeasuredErrors
    {
        get
        {
            if (ErrorsByLanguage is { Count: > 0 })
                return ErrorsByLanguage;
            var measured = new Dictionary<string, double>();
            if (Wer?.RuPercent is { } ru)
                measured["ru"] = ru;
            if (Wer?.EnPercent is { } en)
                measured["en"] = en;
            return measured;
        }
    }

    public bool HasWer => Wer is not null;

    public bool HasSpeed => Speed is not null;

    public bool HasAnyData => HasWer || HasSpeed;
}
