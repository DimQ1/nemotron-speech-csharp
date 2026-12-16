using SpeechLib;
using SpeechLib.Audio;
using SpeechLib.AudioStorage;
using SpeechLib.Providers;
using VoiceType.Uno.History;
using VoiceType.Uno.Presentation;
using VoiceType.Uno.Presentation.History;
using VoiceType.Uno.Services;
using VoiceType.Uno.Services.Jobs;

namespace VoiceType.Uno.Mcp;

/// <summary>Runs work on the UI thread and hands the result back to the caller's thread (the view models and the History delete coordinator live there).</summary>
internal sealed class UiInvoker(IUiScheduler scheduler)
{
    public Task<T> InvokeAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Post(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Post(async () =>
        {
            try
            {
                done.SetResult(await work());
            }
            catch (Exception ex)
            {
                done.SetException(ex);
            }
        });
        return done.Task;
    }
}

/// <summary><see cref="IMcpRecordingControl"/> over the main screen's view model: the same actions as the Record button, on the UI thread.</summary>
internal sealed class MainViewModelRecordingControl(MainViewModel viewModel, UiInvoker ui) : IMcpRecordingControl
{
    private static readonly TimeSpan ModelWait = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan StopWait = TimeSpan.FromSeconds(20);

    public Task<McpRecordingSnapshot> GetSnapshotAsync(CancellationToken cancellationToken) => ui.InvokeAsync(Snapshot);

    public async Task<McpRecordingSnapshot> StartAsync(CancellationToken cancellationToken)
    {
        // The model of the main screen may still be loading right after the app started.
        await WaitUntilAsync(() => !viewModel.IsModelLoading, ModelWait, cancellationToken).ConfigureAwait(false);
        return await ui.InvokeAsync(async () =>
        {
            if (!viewModel.IsRecording)
                await viewModel.ToggleCommand.ExecuteAsync(null);
            return Snapshot();
        }).ConfigureAwait(false);
    }

    public async Task<McpRecordingSnapshot> StopAsync(CancellationToken cancellationToken)
    {
        var before = await ui.InvokeAsync(() =>
        {
            var snapshot = Snapshot();
            if (viewModel.IsRecording)
                viewModel.StopRecordingFromRemote();
            return snapshot;
        }).ConfigureAwait(false);
        await WaitUntilAsync(() => !viewModel.IsRecording, StopWait, cancellationToken).ConfigureAwait(false);
        return before;
    }

    // Called on the UI thread.
    private McpRecordingSnapshot Snapshot() => new(
        viewModel.IsRecording, viewModel.IsCaptureMuted, viewModel.IsModelLoading, viewModel.IsModelDownloading, viewModel.IsModelReady,
        viewModel.SessionElapsed, viewModel.AudioSource, viewModel.ModelDisplayName, viewModel.ActiveRecordingId,
        viewModel.FloatingText ?? "", viewModel.StatusText ?? "");

    /// <summary>Polls <paramref name="condition"/> (a read of a view-model flag; cheap and tolerant of a stale value) until it holds or the time is up.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var until = DateTime.UtcNow + timeout;
        while (!condition() && DateTime.UtcNow < until)
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// <see cref="IMcpRecordingRemover"/> over the History delete: the recording leaves the list at once and is removed when the Undo
/// window closes (the same soft delete the History screens use when they do not ask first), so a user who sees the snackbar can still undo.
/// </summary>
internal sealed class HistoryRecordingRemover(UiInvoker ui) : IMcpRecordingRemover
{
    public async Task<McpRemoval> RemoveAsync(string recordingId, CancellationToken cancellationToken)
    {
        await ui.InvokeAsync(() =>
        {
            HistoryServices.Deletes.Schedule(HistoryUiDeleteText.Snackbar(1), [recordingId], null,
                () => HistoryServices.DeleteRecordingsNow([recordingId]));
            return true;
        }).ConfigureAwait(false);
        return new McpRemoval((int)HistoryUiPendingDeletes.UndoWindow.TotalSeconds);
    }
}

/// <summary>Reads any audio file the platform can decode: Ogg Opus (History's own audio), WAV, and on Windows MP3, M4A, FLAC and the rest.</summary>
internal sealed class NAudioFileReader : IMcpAudioFileReader
{
    public float[] ReadMono(string path, int sampleRate)
    {
        Span<byte> magic = stackalloc byte[4];
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (stream.ReadAtLeast(magic, 4, throwOnEndOfStream: false) < 4)
                throw new InvalidDataException("The file is too short to be audio.");
        }
        return magic.SequenceEqual("OggS"u8)
            ? RecordingAudioReader.ReadMono(path, sampleRate)
            : AudioUtils.LoadFile(path, sampleRate);
    }
}

/// <summary>The recognizer of the speech model the app has selected (the one the main screen uses), built for one file with its own instance.</summary>
internal sealed class SelectedModelRecognizerSource(SettingsStore settings) : IMcpRecognizerSource
{
    public string ModelTitle => Resolve().Title;

    public IStreamingSpeechRecognizer Create(string language)
    {
        var model = Resolve();
        try
        {
            return RecognizerFactory.Create(OfflineRecognitionJob.BuildOptions(model, language, settings: null, settings.Snapshot()));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or NotSupportedException or FileNotFoundException)
        {
            throw new McpToolException($"The speech model {model.Title} could not be loaded: {ex.Message}");
        }
    }

    private InstalledAsrModel Resolve()
    {
        var app = settings.Snapshot();
        var path = ModelPathResolver.FindExistingModelPath(app) ?? app.ModelPath;
        return (string.IsNullOrWhiteSpace(path) ? null : InstalledAsrModels.TryDescribe(path))
            ?? throw new McpToolException("No speech model is installed. Download one in VoiceType (Models) first.");
    }
}
