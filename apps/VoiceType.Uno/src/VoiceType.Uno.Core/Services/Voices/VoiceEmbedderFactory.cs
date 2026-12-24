using SpeechLib.Diarization;
using VoiceType.Uno.History;
using VoiceType.Uno.Services;

namespace VoiceType.Uno.Voices;

/// <summary>
/// Finds the speaker-embedding models under <c>&lt;models root&gt;/diarization</c> (<see cref="SpeakerEmbeddingModelLocator"/>) and loads the one the
/// settings select. Without a choice, or while the chosen one is not installed, it is the first installed one in the order of
/// <see cref="SpeakerModelProfiles.All"/>: ReDimNet2+, ReDimNet2 b3, CAM++, the hybrid, a TitaNet folder.
/// </summary>
public sealed class VoiceEmbedderFactory(
    Func<IReadOnlyList<string>> modelRoots, Func<VoiceLibrarySettings> settings, Func<string>? compute = null) : IVoiceEmbedderFactory
{
    /// <summary>
    /// The provider asked for: the speaker compute setting (<c>cpu</c>; <c>auto</c> = the model's own recommendation: the processor for CAM++ and
    /// TitaNet-small, the graphics card for TitaNet-large; <c>webgpu</c> = always try). The library refuses what cannot run (no discrete card,
    /// crash marker, failed run) and says why in <c>SpeakerEmbedder.Provider</c>.
    /// </summary>
    private string ProviderFor() => compute?.Invoke() is { Length: > 0 } c ? c : "cpu";

    private static void Report(SpeakerEmbedder embedder, bool asked)
    {
        var p = embedder.Provider;
        SpeakerComputeReport.Report(asked || p.Effective == "webgpu"
            ? SpeakerComputeReport.FromProvider(SpeakerComputeReport.VoiceModel, p.Effective == "webgpu", p.Reason, p.Adapter)
            : new SpeakerComputeOutcome(SpeakerComputeReport.VoiceModel, false, SpeakerComputeReason.None));
    }

    /// <summary>Threads of an offline job (enrolment, recognition after Stop): one window batch at a time, nothing else is waiting for it.</summary>
    public const int JobThreads = 2;

    public IReadOnlyList<SpeakerModelProfile> Installed =>
        SpeakerEmbeddingModelLocator.FindAll(modelRoots()).Select(d => d.Profile).ToList();

    public SpeakerModelProfile? ActiveProfile => Descriptor()?.Profile;

    private SpeakerEmbeddingModelDescriptor? Descriptor()
    {
        var found = SpeakerEmbeddingModelLocator.FindAll(modelRoots());
        if (found.Count == 0)
            return null;
        var wanted = SpeakerModelProfiles.ById(settings().ModelId);
        return found.FirstOrDefault(d => wanted is not null && d.Profile.Id == wanted.Id) ?? found[0];
    }

    public IVoiceEmbedder? Create() => Create(Descriptor());

    public IVoiceEmbedder? Create(string space) =>
        Create(SpeakerEmbeddingModelLocator.FindAll(modelRoots()).FirstOrDefault(d => d.Space == space));

    private IVoiceEmbedder? Create(SpeakerEmbeddingModelDescriptor? descriptor)
    {
        if (descriptor is null)
            return null;
        var provider = ProviderFor();
        var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions
        {
            ModelFolder = descriptor.Folder,
            Threads = JobThreads,
            ExecutionProvider = provider,
        });
        Report(embedder, provider != "cpu");
        return new SpeakerVoiceEmbedder(embedder);
    }

    public IChannelEmbedder? CreateLive()
    {
        if (Descriptor() is not { } descriptor)
            return null;
        var provider = ProviderFor();
        var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions
        {
            ModelFolder = descriptor.Folder,
            Threads = 1,
            ExecutionProvider = provider,
        });
        Report(embedder, provider != "cpu");
        return new SpeakerEmbedderAdapter(embedder);
    }
}
