using SpeechLib.Diarization;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Voices;

/// <summary>
/// Finds the speaker-embedding models under <c>&lt;models root&gt;/diarization</c> (<see cref="SpeakerEmbeddingModelLocator"/>: CAM++, and TitaNet
/// when its folder is there) and loads the one the settings select. CAM++ is the default; an unknown or missing choice falls back to it,
/// then to any installed model.
/// </summary>
public sealed class VoiceEmbedderFactory(Func<IReadOnlyList<string>> modelRoots, Func<VoiceLibrarySettings> settings) : IVoiceEmbedderFactory
{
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
        return found.FirstOrDefault(d => wanted is not null && d.Profile.Id == wanted.Id)
            ?? found.FirstOrDefault(d => d.Profile.Id == SpeakerModelProfiles.Default.Id)
            ?? found[0];
    }

    public IVoiceEmbedder? Create()
    {
        if (Descriptor() is not { } descriptor)
            return null;
        // The model's own recommendation (SpeakerModelProfile.RecommendedProvider): CPU for CAM++ and TitaNet-small, WebGPU through the
        // guarded path (discrete adapter, process gate, crash marker, CPU fallback) for TitaNet-large.
        var embedder = SpeakerEmbedder.Load(new SpeakerEmbedderOptions
        {
            ModelFolder = descriptor.Folder,
            Threads = JobThreads,
            ExecutionProvider = descriptor.Profile.RecommendedProvider,
        });
        return new SpeakerVoiceEmbedder(embedder);
    }

    public IChannelEmbedder? CreateLive()
    {
        if (Descriptor() is not { } descriptor)
            return null;
        return new SpeakerEmbedderAdapter(SpeakerEmbedder.Load(new SpeakerEmbedderOptions
        {
            ModelFolder = descriptor.Folder,
            Threads = 1,
            ExecutionProvider = "cpu",
        }));
    }
}
