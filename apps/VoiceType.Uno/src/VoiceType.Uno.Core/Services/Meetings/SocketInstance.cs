using System.Net.Sockets;

namespace VoiceType.Uno.Meetings;

/// <summary>One instance per data folder where there are no named events (Linux): a Unix socket a second start connects to.</summary>
public sealed class SocketInstance(string path) : IDisposable
{
    private Socket? _listener;

    /// <summary>True when another instance listens: it was asked to show its window.</summary>
    public bool SignalRunning()
    {
        if (_listener is not null || !File.Exists(path))
            return false;
        try
        {
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Connect(new UnixDomainSocketEndPoint(path));
            return true;
        }
        catch (SocketException)
        {
            return false; // left over by a process that ended
        }
    }

    public void Claim(Action showRequested)
    {
        if (_listener is not null)
            return;
        File.Delete(path);
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(path));
        listener.Listen(4);
        _listener = listener;
        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    using var client = await listener.AcceptAsync();
                    showRequested();
                }
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
            {
                // Released.
            }
        });
    }

    public void Dispose()
    {
        if (_listener is null)
            return;
        _listener.Dispose();
        _listener = null;
        File.Delete(path);
    }
}
