using System.Collections.Concurrent;
using SpeechLib;
using SpeechLib.Audio;

namespace VoiceType.Uno.Services.Audio;

/// <summary>One device for <see cref="MixedCapture"/>.</summary>
/// <param name="Name">Name of its thread.</param>
/// <param name="Read">Returns the next block and blocks until there is one, which can take forever when the device sleeps.</param>
/// <param name="Close">
/// Releases the device. Called once, by the thread that reads and never while it reads: libpulse ends the process when a stream is freed under a read.
/// </param>
public sealed record CaptureReader(string Name, Func<float[]> Read, Action Close);

/// <summary>
/// Captures from several blocking readers (PulseAudio: microphone and system sound) and publishes their mix. The blocks of two
/// devices never arrive together, so they are aligned by <see cref="MultiSourceMixer"/>; mixing whatever is there would put
/// them one after the other and stretch the recording.
/// </summary>
public static class MixedCapture
{
    private const int DrainMilliseconds = 20;

    /// <summary>
    /// Returns at most a second after capture stops. A reader that still waits for its device then is left alone: it closes the device as soon as a
    /// block arrives.
    /// </summary>
    public static void Run(
        IReadOnlyList<CaptureReader> readers, int sampleRate,
        ConcurrentQueueWrapper buffer, ManualResetEventSlim signal, CaptureState state)
    {
        // The same patience as the macOS capture: 250 ms for a late device, 200 ms until a silent one is no longer waited for.
        var mixer = new MultiSourceMixer(maxSkewSamples: sampleRate / 4, idleMixes: 200 / DrainMilliseconds);
        var queues = new List<(int Source, ConcurrentQueue<float[]> Blocks)>();
        var threads = new List<Thread>();
        Exception? failure = null;
        foreach (var reader in readers)
        {
            var blocks = new ConcurrentQueue<float[]>();
            queues.Add((mixer.AddSource(), blocks));
            threads.Add(new Thread(() =>
            {
                try
                {
                    while (state.IsRunning)
                        blocks.Enqueue(reader.Read());
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref failure, ex, null);
                    state.Stop();
                }
                finally
                {
                    reader.Close();
                }
            }) { IsBackground = true, Name = reader.Name });
        }

        threads.ForEach(t => t.Start());
        try
        {
            while (state.IsRunning)
            {
                state.Wait(DrainMilliseconds);
                foreach (var (source, blocks) in queues)
                {
                    while (blocks.TryDequeue(out var block))
                        mixer.Push(source, block);
                }

                var mixed = mixer.Mix();
                if (mixed.Length == 0)
                    continue;
                buffer.Enqueue(mixed);
                signal.Set();
            }
        }
        finally
        {
            state.Stop();
            signal.Set();
            threads.ForEach(t => t.Join(TimeSpan.FromSeconds(1)));
        }

        if (failure is not null)
            throw new InvalidOperationException("Mixed capture failed.", failure);
    }
}
