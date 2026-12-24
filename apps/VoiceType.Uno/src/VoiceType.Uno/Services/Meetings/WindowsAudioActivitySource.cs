using System.Runtime.Versioning;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using VoiceType.Uno.Meetings;
using AudioClient = VoiceType.Uno.Meetings.AudioClient;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// Which programs have an audio session on a microphone or a loudspeaker (Core Audio sessions). Only the sessions are
/// listed: no stream is opened and no sound is read. They are polled once a second, which is well inside the detector's
/// delays and needs no COM callbacks.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsAudioActivitySource : IAudioActivitySource
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    private readonly WindowsProcesses _processes;
    private readonly CancellationTokenSource _stop = new();
    private Task? _loop;

    public WindowsAudioActivitySource(WindowsProcesses processes) => _processes = processes;

    public event Action<IReadOnlyList<AudioClient>>? Changed;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        _loop = Task.Run(async () =>
        {
            List<AudioClient>? last = null;
            using var timer = new PeriodicTimer(Interval);
            try
            {
                do
                {
                    try
                    {
                        var now = Read();
                        if (last is null || !now.SequenceEqual(last))
                        {
                            last = now;
                            Changed?.Invoke(now);
                        }
                    }
                    catch (Exception ex)
                    {
                        Console.WriteLine($"[VoiceType.Uno] Audio sessions could not be listed: {ex.Message}");
                    }
                } while (await timer.WaitForNextTickAsync(_stop.Token));
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellationToken);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_loop is { } loop)
            await loop;
        _stop.Dispose();
    }

    private List<AudioClient> Read()
    {
        var clients = new List<AudioClient>();
        using var enumerator = new MMDeviceEnumerator();
        foreach (var flow in new[] { DataFlow.Capture, DataFlow.Render })
        {
            foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
            {
                using (device)
                {
                    try
                    {
                        var sessions = device.AudioSessionManager.Sessions;
                        for (var i = 0; i < sessions.Count; i++)
                        {
                            using var session = sessions[i];
                            var pid = (int)session.GetProcessID;
                            // Our own capture and playback must never look like a meeting.
                            if (pid == 0 || pid == Environment.ProcessId || session.IsSystemSoundsSession
                                || session.State == AudioSessionState.AudioSessionStateExpired
                                || _processes.Get(pid) is not { } process)
                                continue;
                            var active = session.State == AudioSessionState.AudioSessionStateActive;
                            clients.Add(new AudioClient(pid, process.Name, flow == DataFlow.Capture, active));
                        }
                    }
                    catch (System.Runtime.InteropServices.COMException)
                    {
                        // The device went away while it was read.
                    }
                }
            }
        }

        return [.. clients.Distinct().OrderBy(c => c.ProcessId).ThenBy(c => c.IsCapture).ThenBy(c => c.IsActive)];
    }
}
