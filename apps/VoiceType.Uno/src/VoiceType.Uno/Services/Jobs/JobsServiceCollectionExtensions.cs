using Microsoft.Extensions.DependencyInjection.Extensions;
using VoiceType.Uno.History;

namespace VoiceType.Uno.Services.Jobs;

public static class JobsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the history job runner and its parts: power state, recording activity,
    /// keep-alive (Android foreground service), the re-recognition executor and
    /// <see cref="JobRunner"/>. Needs <see cref="JobQueue"/>, <see cref="RecordingStore"/> and
    /// <see cref="SettingsStore"/> registered. Start the runner after the host is built:
    /// <c>App.Services.GetRequiredService&lt;JobRunner&gt;().Start();</c>
    /// </summary>
    public static IServiceCollection AddHistoryJobs(this IServiceCollection services)
    {
        services.AddSingleton<IDeviceConditions>(_ => DeviceConditions.Create());
        // MainViewModel / RecognitionService call RecordingActivity.Report(true/false).
        services.AddSingleton<RecordingActivity>();
        services.AddSingleton<IRecordingActivity>(sp => sp.GetRequiredService<RecordingActivity>());
#if __ANDROID__
        services.AddSingleton<IJobsKeepAlive, VoiceType.Uno.Droid.AndroidJobsKeepAlive>();
#else
        services.AddSingleton<IJobsKeepAlive, NullJobsKeepAlive>();
#endif
        services.AddSingleton<IJobExecutor>(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new OfflineRecognitionJob(sp.GetRequiredService<RecordingStore>(), () => settings.Snapshot());
        });
        // Gemma jobs (Background priority on the shared ILlmHost, resolved per job).
        services.AddSingleton<IJobExecutor>(sp =>
            new TranslateJob(sp.GetRequiredService<RecordingStore>(), () => sp.GetService<SpeechLib.Llm.ILlmHost>()));
        services.AddSingleton<IJobExecutor>(sp =>
            new AutoTitleJob(sp.GetRequiredService<RecordingStore>(), () => sp.GetService<SpeechLib.Llm.ILlmHost>()));
        services.AddSingleton<IJobExecutor>(sp =>
            new SummarizeJob(sp.GetRequiredService<RecordingStore>(), () => sp.GetService<SpeechLib.Llm.ILlmHost>()));
        // Speaker detection (design section 10-11): the Diarize and Analyze executors, the people/layers service,
        // and the Reprocess chain API (rerecognize -> diarize -> analyze). The ONNX model is found under the model roots.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            // <models root>/diarization first, then the flat root of older versions.
            // The speaker compute setting (cpu / auto / webgpu; phones always cpu) decides the diarizer's provider; the library refuses what cannot run.
            return new OnnxDiarizerFactory(() => DiarizationModels.Roots(settings.Current),
                () => settings.Current.History.Speakers.EffectiveCompute(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()));
        });
        // One instance for the offline jobs (IDiarizerFactory) and the live speaker labels (ILiveDiarizerFactory).
        services.AddSingleton<IDiarizerFactory>(sp => sp.GetRequiredService<OnnxDiarizerFactory>());
        services.AddSingleton<ILiveDiarizerFactory>(sp => sp.GetRequiredService<OnnxDiarizerFactory>());
        services.AddSingleton<IJobExecutor>(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new DiarizeJob(sp.GetRequiredService<RecordingStore>(), sp.GetRequiredService<IDiarizerFactory>(), () => settings.Current.History,
                sp.GetRequiredService<VoiceType.Uno.Voices.IVoiceEmbedderFactory>(), () => sp.GetService<VoiceType.Uno.Voices.VoiceService>());
        });
        // Voice library (opt-in): one library file in the data root, the embedder factory over the same model roots, the service.
        services.AddSingleton(_ => new VoiceType.Uno.Voices.VoiceLibrary(VoiceType.Uno.Voices.VoiceLibrary.FileIn(AppPaths.DataRoot)));
        services.AddSingleton<VoiceType.Uno.Voices.IVoiceEmbedderFactory>(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new VoiceType.Uno.Voices.VoiceEmbedderFactory(
                () => DiarizationModels.Roots(settings.Current), () => settings.Current.History.Speakers.Voices,
                () => settings.Current.History.Speakers.EffectiveCompute(OperatingSystem.IsAndroid() || OperatingSystem.IsIOS()));
        });
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new VoiceType.Uno.Voices.VoiceService(
                sp.GetRequiredService<VoiceType.Uno.Voices.VoiceLibrary>(), sp.GetRequiredService<RecordingStore>(),
                sp.GetRequiredService<VoiceType.Uno.Voices.IVoiceEmbedderFactory>(), () => settings.Current.History.Speakers.Voices);
        });
        // Voices of another model are computed again and old numbers are forgotten in the background, never while a recording runs. Started in App.OnLaunched.
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            var activity = sp.GetRequiredService<IRecordingActivity>();
            var upkeep = new VoiceType.Uno.Voices.VoiceUpkeep(() => sp.GetService<VoiceType.Uno.Voices.VoiceService>(), () => activity.IsLiveRecording);
            activity.Changed += upkeep.Poke;                              // a start interrupts the work, Stop goes on with it
            settings.Changed += () => _ = Task.Run(upkeep.PokeIfChanged); // the library was switched on, another model was chosen
            if (sp.GetService<VoiceType.Uno.Voices.IVoiceModelService>() is { } models)
                models.Changed += upkeep.PokeIfChanged;                   // the chosen model has arrived, or was deleted
            return upkeep;
        });
        services.AddSingleton<IJobExecutor>(sp =>
            new AnalyzeJob(sp.GetRequiredService<RecordingStore>(), () => sp.GetService<SpeechLib.Llm.ILlmHost>()));
        // One instance behind both types: ISpeakerService for the contract, SpeakerService for ChangeSegmentSpeaker / GetLayerInfo.
        services.AddSingleton<ISpeakerService>(sp => sp.GetRequiredService<SpeakerService>());
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            return new SpeakerService(
                sp.GetRequiredService<RecordingStore>(), sp.GetRequiredService<JobQueue>(),
                sp.GetRequiredService<IDiarizerFactory>(), () => settings.Current.History,
                poke: () => sp.GetRequiredService<JobRunner>().Poke(),
                voices: () => sp.GetService<VoiceType.Uno.Voices.VoiceService>()); // a name typed for "Voice 12" goes to every recording of the voice
        });
        services.AddSingleton(sp => new ReprocessChain(sp.GetRequiredService<JobQueue>(), sp.GetRequiredService<RecordingStore>()));
        services.AddSingleton<IReprocessChainEnqueuer>(sp => new ReprocessChainEnqueuer(sp.GetRequiredService<ReprocessChain>(), sp.GetRequiredService<JobQueue>()));
#if DEBUG
        // Scripted host for UI checks without the 2.4 GB model: VOICETYPE_FAKE_LLM=1. Any real ILlmHost registration wins.
        if (Environment.GetEnvironmentVariable("VOICETYPE_FAKE_LLM") == "1")
            services.TryAddSingleton<SpeechLib.Llm.ILlmHost, DebugFakeLlmHost>();
#endif
        services.AddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<SettingsStore>();
            // A finished chain switches its recording to the new version (design 11.2); attached once, with the runner.
            sp.GetRequiredService<ReprocessChain>().Attach();
            return new JobRunner(
                sp.GetRequiredService<JobQueue>(),
                sp.GetServices<IJobExecutor>(),
                sp.GetRequiredService<IDeviceConditions>(),
                sp.GetRequiredService<IRecordingActivity>(),
                () => settings.Current.History,
                sp.GetRequiredService<IJobsKeepAlive>());
        });
        return services;
    }
}
