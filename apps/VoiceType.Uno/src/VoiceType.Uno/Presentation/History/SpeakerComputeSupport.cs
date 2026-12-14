namespace VoiceType.Uno.Presentation.History;

/// <summary>
/// Whether the speaker compute setting is offered: a desktop head (never Android or iOS) where the WebGPU plugin finds a DISCRETE adapter
/// (the integrated GPU measured slower than the processor). Asked once, off the UI thread, and cached.
/// </summary>
internal static class SpeakerComputeSupport
{
    private static Task<bool>? s_available;

    public static Task<bool> AvailableAsync() => s_available ??= Task.Run(Probe);

    private static bool Probe()
    {
        if (OperatingSystem.IsAndroid() || OperatingSystem.IsIOS())
            return false;
        try
        {
            return SpeechLib.WebGpuExecutionProvider.GetDevices().Any(d => d.IsDiscrete == true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[VoiceType.Uno] WebGPU adapters could not be listed: {ex.Message}");
            return false;
        }
    }
}
