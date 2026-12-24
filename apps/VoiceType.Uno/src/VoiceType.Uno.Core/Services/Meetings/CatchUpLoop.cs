using VoiceType.Uno.Services;

namespace VoiceType.Uno.Meetings;

/// <summary>Where the recogniser stands compared with the call.</summary>
/// <param name="CatchingUp">It works through kept audio faster than real time.</param>
/// <param name="BehindSeconds">Audio still waiting.</param>
public readonly record struct CatchUpState(bool CatchingUp, double BehindSeconds);

/// <summary>
/// The decode loop of a meeting recording: the same steps as an ordinary one, over a <see cref="MeetingFeed"/> that may
/// hold minutes of audio. It reports how far behind it is, and gives up (the audio is complete in the file, the History job
/// recognises it) only when the computer cannot catch up.
/// </summary>
public sealed class CatchUpLoop
{
    /// <summary>Behind by more than this is "catching up"; below the second value it is over.</summary>
    public const double CatchUpFrom = 3, CatchUpUntil = 1;

    /// <summary>After Stop the rest is recognised only when that takes at most this long.</summary>
    public static readonly TimeSpan MaxDrain = TimeSpan.FromSeconds(60);

    /// <summary>Queued audio beyond this ends live recognition (memory).</summary>
    public const double MaxBehindSeconds = 20 * 60;

    private readonly TimeProvider _time;

    public CatchUpLoop(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    /// <summary>True when recognition was given up: the transcript is incomplete and the audio file is the source of truth.</summary>
    public bool GaveUp { get; private set; }

    /// <param name="step">Processes one batch and publishes its result (the tap included).</param>
    /// <param name="stopRequested">The recording was stopped: only the rest of the queue remains.</param>
    /// <param name="audioIsKept">The sound goes to a file, so recognition may be given up. Without a file the rest is always recognised after Stop.</param>
    /// <param name="progress">Called when the state changes and at most once a second while catching up.</param>
    public void Run(MeetingFeed feed, Action<float[]> step, Action<string> sourceChanged, Func<bool> stopRequested,
        Action<CatchUpState>? progress = null, bool audioIsKept = true)
    {
        var state = new CatchUpState(false, 0);
        long reportedAt = 0;
        double processed = 0, busy = 0; // seconds of audio, and the time they took

        while (!GaveUp && (!feed.IsCompleted || feed.BehindSeconds > 0))
        {
            var behind = feed.BehindSeconds;
            var catching = behind > CatchUpFrom || (state.CatchingUp && behind > CatchUpUntil);
            if (catching != state.CatchingUp || (catching && _time.GetElapsedTime(reportedAt) >= TimeSpan.FromSeconds(1)))
            {
                state = new CatchUpState(catching, behind);
                reportedAt = _time.GetTimestamp();
                progress?.Invoke(state);
            }

            var speed = busy > 1 ? processed / busy : double.PositiveInfinity;
            if (behind > MaxBehindSeconds || (audioIsKept && stopRequested() && behind / speed > MaxDrain.TotalSeconds))
            {
                GaveUp = true;
                feed.DropRecognition();
                break;
            }

            if (!feed.TryTake(out var item))
            {
                feed.Signal.Wait(50);
                feed.Signal.Reset();
                continue;
            }

            if (item.Source is { } source)
            {
                sourceChanged(source);
                continue;
            }

            var audio = item.Audio!;
            var started = _time.GetTimestamp();
            step(audio);
            busy += _time.GetElapsedTime(started).TotalSeconds;
            processed += audio.Length / (double)feed.SampleRate;
        }

        if (state.CatchingUp)
            progress?.Invoke(new CatchUpState(false, 0));
    }
}
