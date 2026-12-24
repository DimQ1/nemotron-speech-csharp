using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>
/// The voice names of ONE running recording: the live embedding probe (CPU, one thread, vectors of each channel's exclusive speech once per
/// second) feeding a <see cref="LiveVoiceNamer"/> that the live view reads through <see cref="LiveSpeakerNames"/>. All of it exists only
/// when the voice library is on, "live names" is on, the library has people for the model in use, and live labels run. The app creates it
/// next to the live speaker session and hands <see cref="Probe"/> to that session (which disposes it).
/// </summary>
public sealed class LiveVoiceSession
{
    private LiveVoiceSession(LiveChannelEmbeddingProbe probe, LiveVoiceNamer namer, VoiceService service)
    {
        Probe = probe;
        Namer = namer;
        Service = service;
    }

    public LiveChannelEmbeddingProbe Probe { get; }
    public LiveVoiceNamer Namer { get; }
    public VoiceService Service { get; }

    /// <summary>
    /// Null when voices, live names, a model or a library with people are missing: the live screen then keeps "Speaker N".
    /// <paramref name="language"/> is the recognition language setting (ru, en, auto): it picks the accept line of the model's threshold rule.
    /// </summary>
    public static LiveVoiceSession? TryStart(VoiceService? service, IVoiceEmbedderFactory factory, VoiceLibrarySettings settings, string? language = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(settings);
        if (service is null || !settings.Enabled || !settings.LiveNames)
            return null;
        try
        {
            if (factory.ActiveProfile is not { } profile || service.Library.CountUsable(profile.Space) == 0)
                return null;
            if (factory.CreateLive() is not { } embedder)
                return null;
            var namer = new LiveVoiceNamer(service.Library.People, profile, language);
            var probe = new LiveChannelEmbeddingProbe(embedder) { FreshSecondsNeeded = namer.FreshSecondsNeeded };
            probe.Embedded += (channel, embedding, fresh) => namer.OnWindow(channel, embedding.Vector, fresh);
            LiveSpeakerNames.Current = namer;
            return new LiveVoiceSession(probe, namer, service);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or SpeechLib.Diarization.DiarizationModelException)
        {
            Console.WriteLine($"[VoiceType.Uno] Live voice names did not start: {ex.Message}");
            return null;
        }
    }

    /// <summary>After Stop: the names the screen showed go into the saved live run.</summary>
    public void SaveInto(string recordingId, string runId) =>
        Service.ApplyLiveNames(recordingId, runId, Namer.Results());
}
