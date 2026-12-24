using System.Diagnostics;
using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>macOS: the <c>watch</c> mode of the voicetype-audio helper (Core Audio process objects, macOS 14.2 or later).</summary>
public sealed class MacAudioActivitySource(string helperPath) : IAudioActivitySource
{
    private Process? _helper;
    private volatile bool _stopping;

    public event Action<IReadOnlyList<AudioClient>>? Changed;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        var helper = Process.Start(new ProcessStartInfo(helperPath, "watch")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("The audio helper did not start.");
        _helper = helper;
        helper.OutputDataReceived += (_, e) =>
        {
            if (e.Data is { } line && HelperActivity.Parse(line) is { } clients)
                Changed?.Invoke([.. clients.Where(c => c.ProcessId != Environment.ProcessId)]);
        };
        helper.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is { Length: > 0 } line && !_stopping)
                Console.WriteLine($"[VoiceType.Uno] Meeting detection: {line}");
        };
        helper.BeginOutputReadLine();
        helper.BeginErrorReadLine();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _stopping = true;
        if (_helper is { } helper)
        {
            _helper = null;
            try
            {
                helper.StandardInput.Close(); // the helper stops on end of input
                if (!helper.WaitForExit(2000))
                    helper.Kill();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
            helper.Dispose();
        }
        return ValueTask.CompletedTask;
    }
}
