using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.AspNetCore;

namespace VoiceType.Uno.Mcp;

/// <summary>The Core tool objects one server instance serves (built when the server starts: they need the running app's services).</summary>
internal sealed record McpToolSet(McpHistoryTools History, McpRecordingTools Recording, McpFileTranscriber Transcriber, McpImportTools Import);

/// <summary>
/// The MCP server inside the running app: Kestrel on <b>127.0.0.1 only</b> with the MCP Streamable HTTP transport (stateless) at <c>/mcp</c>.
/// Every request first passes <see cref="McpRequestGuard"/> (Host and Origin must be loopback, then the bearer token), so nothing of the
/// protocol is reachable without the token. <see cref="ApplyAsync"/> follows the Settings switch and port and never throws.
/// </summary>
internal sealed class McpServerHost : IMcpServerController, IAsyncDisposable
{
    private readonly McpTokenStore _tokens;
    private readonly Func<McpToolSet> _tools;
    private readonly Action<string> _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private WebApplication? _app;
    private McpServerStatus _status = McpServerStatus.Off;

    public McpServerHost(McpTokenStore tokens, Func<McpToolSet> tools, Action<string>? log = null)
    {
        _tokens = tokens;
        _tools = tools;
        _log = log ?? (_ => { });
    }

    public McpServerStatus Status => Volatile.Read(ref _status);

    public event Action? StatusChanged;

    public async Task ApplyAsync(McpSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var wanted = settings.Enabled;
            var port = settings.EffectivePort;
            var running = Status is { State: McpServerState.Running or McpServerState.Starting };
            if (wanted && running && Status.Port == port)
                return;

            await StopCoreAsync().ConfigureAwait(false);
            if (!wanted)
            {
                SetStatus(new McpServerStatus(McpServerState.Off, port));
                return;
            }
            await StartCoreAsync(port).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // ApplyAsync is called without observing: nothing may leak out of it.
            _log($"MCP server apply failed: {ex}");
            SetStatus(new McpServerStatus(McpServerState.Error, settings.EffectivePort, ex.Message));
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task StartCoreAsync(int port)
    {
        SetStatus(new McpServerStatus(McpServerState.Starting, port));
        WebApplication? app = null;
        try
        {
            var tools = _tools();
            // The token exists (file written) before the first request, so a client configured from the file never races the first start.
            _ = _tokens.Current;
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
            {
                ApplicationName = "VoiceType.Mcp",
                ContentRootPath = AppContext.BaseDirectory,
            });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(kestrel =>
            {
                kestrel.AddServerHeader = false;
                // Loopback only, never 0.0.0.0: a socket on 127.0.0.1 cannot be reached from the network.
                kestrel.Listen(IPAddress.Loopback, port);
            });
            builder.Services.AddSingleton(tools.History);
            builder.Services.AddSingleton(tools.Recording);
            builder.Services.AddSingleton(tools.Transcriber);
            builder.Services.AddSingleton(tools.Import);
            builder.Services.AddMcpServer(options =>
            {
                options.ServerInfo = new() { Name = "VoiceType", Version = AppVersion() };
                options.ServerInstructions =
                    "VoiceType is an on-device speech-to-text app. Use list_recordings / search_recordings / get_transcript to read the user's "
                    + "recording History, transcribe_file for an audio file on this computer, and start_recording / stop_recording / get_live_text "
                    + "to follow a live dictation. delete_recording and the rename tools change the user's data: ask before using them.";
            })
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .WithTools<VoiceTypeMcpTools>();

            app = builder.Build();
            app.Use(Guard(port));
            app.MapMcp("/mcp");

            await app.StartAsync().ConfigureAwait(false);
            _app = app;
            SetStatus(new McpServerStatus(McpServerState.Running, port));
            _log($"MCP server listening on 127.0.0.1:{port}");
        }
        catch (Exception ex)
        {
            if (app is not null)
                await app.DisposeAsync().ConfigureAwait(false);
            var busy = IsPortBusy(ex);
            _log($"MCP server did not start on port {port}: {(busy ? "port busy" : ex.Message)}");
            SetStatus(busy
                ? new McpServerStatus(McpServerState.PortBusy, port)
                : new McpServerStatus(McpServerState.Error, port, ex.Message));
        }
    }

    private async Task StopCoreAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is null)
            return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await app.StopAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // A request that does not finish in 5 s is cut when the app is disposed.
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
        _log("MCP server stopped");
    }

    /// <summary>The middleware in front of everything: Host/Origin/token (<see cref="McpRequestGuard"/>), answered before the MCP layer sees the request.</summary>
    private Func<HttpContext, RequestDelegate, Task> Guard(int port) => async (context, next) =>
    {
        var request = context.Request;
        var verdict = McpRequestGuard.Check(
            request.Headers.Host.ToString(), request.Headers.Origin.ToString(), request.Headers.Authorization.ToString(), port, _tokens);
        if (verdict.Allowed)
        {
            await next(context).ConfigureAwait(false);
            return;
        }

        context.Response.StatusCode = verdict.StatusCode;
        if (verdict.StatusCode == StatusCodes.Status401Unauthorized)
            context.Response.Headers.WWWAuthenticate = "Bearer realm=\"VoiceType\"";
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(verdict.Reason).ConfigureAwait(false);
    };

    private static bool IsPortBusy(Exception ex)
    {
        // Kestrel: IOException("Failed to bind to address ...") > AddressInUseException > SocketException(AddressAlreadyInUse).
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            if (e is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse })
                return true;
        }
        return false;
    }

    private void SetStatus(McpServerStatus status)
    {
        Volatile.Write(ref _status, status);
        StatusChanged?.Invoke();
    }

    private static string AppVersion()
    {
        // The Uno SDK writes the display version as assembly metadata (the same key the Settings page reads).
        var assembly = typeof(McpServerHost).Assembly;
        var display = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "ApplicationDisplayVersion")?.Value;
        return string.IsNullOrWhiteSpace(display) ? "0" : display;
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }
}
