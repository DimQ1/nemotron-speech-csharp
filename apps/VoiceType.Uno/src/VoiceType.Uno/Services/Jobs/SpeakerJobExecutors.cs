using SpeechLib.Llm;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Services.Jobs;

/// <summary>
/// <c>diarize</c> jobs: speaker detection over a stored recording (<see cref="DiarizeJobWorker"/>, design §10). The model
/// (<see cref="IDiarizerFactory"/>) is loaded per job and unloaded when the job ends.
/// </summary>
public sealed class DiarizeJob(
    RecordingStore store, IDiarizerFactory factory, Func<HistorySettings> settings, VoiceType.Uno.Voices.IVoiceEmbedderFactory embedders,
    Func<VoiceType.Uno.Voices.VoiceService?>? voices = null) : IJobExecutor
{
    public HistoryJobKind Kind => HistoryJobKind.Diarize;

    public async Task<string?> RunAsync(HistoryJob job, JobExecutionContext context, CancellationToken cancellationToken)
    {
        var result = await new DiarizeJobWorker(store, factory, settings, isPhone: OperatingSystem.IsAndroid(), voices: embedders)
            .RunAsync(job, new ContextProgressSink(context), cancellationToken).ConfigureAwait(false);

        // Voice library (opt-in, off by default): name the speakers of the new run from the library. Never fails the job.
        if (voices?.Invoke() is { IsEnabled: true } service && store.Get(job.RecordingId)?.Manifest.DiarizationRuns.LastOrDefault() is { } run)
        {
            try
            {
                await Task.Run(() => service.IdentifyRun(job.RecordingId, run.Id, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.WriteLine($"[VoiceType.Uno] Voice recognition after detection failed: {ex.Message}");
            }
        }
        return result;
    }
}

/// <summary><c>analyze</c> jobs: talk statistics, then the Gemma summary and title of the version (<see cref="AnalyzeJobWorker"/>).</summary>
public sealed class AnalyzeJob(RecordingStore store, Func<ILlmHost?> host) : IJobExecutor
{
    public HistoryJobKind Kind => HistoryJobKind.Analyze;

    public Task<string?> RunAsync(HistoryJob job, JobExecutionContext context, CancellationToken cancellationToken) =>
        new AnalyzeJobWorker(store, host).RunAsync(job, new ContextProgressSink(context), cancellationToken);
}
