using System.Runtime.InteropServices;
using VoiceType.Uno.Meetings;

namespace VoiceType.Uno.Services.Meetings;

/// <summary>
/// Which programs record or play, from PulseAudio (or PipeWire's PulseAudio server) through libpulse. Only the lists of
/// streams are read, once a second, on a plain main loop of its own thread: no stream is opened.
/// </summary>
public sealed class LinuxAudioActivitySource : IAudioActivitySource
{
    private const string Library = "libpulse.so.0";
    private const int ContextReady = 4, ContextFailed = 5, ContextTerminated = 6, OperationRunning = 0;

    private readonly CancellationTokenSource _stop = new();
    private Thread? _thread;

    public event Action<IReadOnlyList<AudioClient>>? Changed;

    public Task StartAsync(CancellationToken cancellationToken = default)
    {
        var started = new TaskCompletionSource();
        _thread = new Thread(() => Run(started)) { IsBackground = true, Name = "VoiceType meeting watch" };
        _thread.Start();
        return started.Task;
    }

    public ValueTask DisposeAsync()
    {
        _stop.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(3));
        _stop.Dispose();
        return ValueTask.CompletedTask;
    }

    private void Run(TaskCompletionSource started)
    {
        nint loop = 0, context = 0;
        var token = _stop.Token;
        try
        {
            loop = pa_mainloop_new();
            context = pa_context_new(pa_mainloop_get_api(loop), "VoiceType meeting watch");
            if (pa_context_connect(context, null, 0, 0) < 0)
                throw new InvalidOperationException("PulseAudio is not reachable.");
            while (pa_context_get_state(context) != ContextReady)
            {
                var state = pa_context_get_state(context);
                if (state is ContextFailed or ContextTerminated || token.IsCancellationRequested || pa_mainloop_iterate(loop, 1, 0) < 0)
                    throw new InvalidOperationException("PulseAudio is not reachable.");
            }
            started.TrySetResult();

            var clients = new List<AudioClient>();
            // Offsets in pa_source_output_info and pa_sink_input_info (64-bit); both start with index and name.
            InfoCallback recording = (_, info, end, _) => Add(clients, info, end, proplistAt: 208, corkedAt: 216, capture: true);
            InfoCallback playing = (_, info, end, _) => Add(clients, info, end, proplistAt: 344, corkedAt: 352, capture: false);
            List<AudioClient>? last = null;
            do
            {
                clients.Clear();
                if (!Complete(loop, pa_context_get_source_output_info_list(context, recording, 0))
                    || !Complete(loop, pa_context_get_sink_input_info_list(context, playing, 0))
                    || pa_context_get_state(context) != ContextReady)
                    throw new InvalidOperationException("The connection to PulseAudio was lost.");
                var now = clients.Distinct().OrderBy(c => c.ProcessId).ThenBy(c => c.IsCapture).ThenBy(c => c.IsActive).ToList();
                if (last is null || !now.SequenceEqual(last))
                {
                    last = now;
                    Changed?.Invoke(now);
                }
            } while (!token.WaitHandle.WaitOne(1000));
            GC.KeepAlive(recording);
            GC.KeepAlive(playing);
        }
        catch (Exception ex)
        {
            if (!started.TrySetException(ex))
            {
                Console.WriteLine($"[VoiceType.Uno] Meeting detection stopped: {ex.Message}");
                Changed?.Invoke([]);
            }
        }
        finally
        {
            if (context != 0)
            {
                pa_context_disconnect(context);
                pa_context_unref(context);
            }
            if (loop != 0)
                pa_mainloop_free(loop);
        }
    }

    private static bool Complete(nint loop, nint operation)
    {
        if (operation == 0)
            return false;
        try
        {
            while (pa_operation_get_state(operation) == OperationRunning)
            {
                if (pa_mainloop_iterate(loop, 1, 0) < 0)
                    return false;
            }
            return true;
        }
        finally
        {
            pa_operation_unref(operation);
        }
    }

    private static void Add(List<AudioClient> clients, nint info, int end, int proplistAt, int corkedAt, bool capture)
    {
        if (end != 0 || info == 0)
            return;
        var properties = Marshal.ReadIntPtr(info, proplistAt);
        _ = int.TryParse(Property(properties, "application.process.id"), out var pid);
        var name = Property(properties, "application.process.binary") ?? Property(properties, "application.name");
        if (name is null || pid == Environment.ProcessId)
            return;
        clients.Add(new AudioClient(pid, name, capture, Marshal.ReadInt32(info, corkedAt) == 0));
    }

    private static string? Property(nint properties, string key) =>
        properties == 0 ? null : Marshal.PtrToStringUTF8(pa_proplist_gets(properties, key));

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void InfoCallback(nint context, nint info, int end, nint data);

    [DllImport(Library)] private static extern nint pa_mainloop_new();
    [DllImport(Library)] private static extern nint pa_mainloop_get_api(nint loop);
    [DllImport(Library)] private static extern int pa_mainloop_iterate(nint loop, int block, nint result);
    [DllImport(Library)] private static extern void pa_mainloop_free(nint loop);
    [DllImport(Library)] private static extern nint pa_context_new(nint api, [MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [DllImport(Library)] private static extern int pa_context_connect(nint context, [MarshalAs(UnmanagedType.LPUTF8Str)] string? server, int flags, nint spawn);
    [DllImport(Library)] private static extern int pa_context_get_state(nint context);
    [DllImport(Library)] private static extern void pa_context_disconnect(nint context);
    [DllImport(Library)] private static extern void pa_context_unref(nint context);
    [DllImport(Library)] private static extern nint pa_context_get_source_output_info_list(nint context, InfoCallback callback, nint data);
    [DllImport(Library)] private static extern nint pa_context_get_sink_input_info_list(nint context, InfoCallback callback, nint data);
    [DllImport(Library)] private static extern int pa_operation_get_state(nint operation);
    [DllImport(Library)] private static extern void pa_operation_unref(nint operation);
    [DllImport(Library)] private static extern nint pa_proplist_gets(nint properties, [MarshalAs(UnmanagedType.LPUTF8Str)] string key);
}
