using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Winhance.Core.Features.FileManager.Models;

namespace Winhance.Infrastructure.Features.FileManager.Services
{
    /// <summary>
    /// The running Winhance-FS's pipe for requests from Explorer's right-click menu (plan D7). A second start of
    /// Winhance.exe with <c>--open</c> (and the others) hands its request over here and closes; the Windows 11 menu
    /// handler (winhance_shell.dll) writes here directly when the app runs, so no UAC prompt appears. One message per
    /// connection: <see cref="ExplorerLaunchRequest.ToMessage"/>. Anything else is ignored: the message can only pick
    /// one of three pages and an existing folder to show.
    /// </summary>
    public sealed class ExplorerLaunchChannel : IDisposable
    {
        private readonly string _name;
        private readonly Action<ExplorerLaunchRequest> _received;
        private readonly Func<string, bool>? _directoryExists;
        private readonly CancellationTokenSource _stop = new();
        private Task? _loop;

        /// <summary>Initializes a new instance of the <see cref="ExplorerLaunchChannel"/> class.</summary>
        /// <param name="received">Called (on a worker thread) with each valid request.</param>
        /// <param name="name">The pipe name; the app's own (<see cref="CurrentPipeName"/>) when null.</param>
        /// <param name="directoryExists">Tests only: whether a folder exists.</param>
        public ExplorerLaunchChannel(Action<ExplorerLaunchRequest> received, string? name = null, Func<string, bool>? directoryExists = null)
        {
            _received = received;
            _name = name ?? CurrentPipeName;
            _directoryExists = directoryExists;
        }

        /// <summary>Gets the pipe name of this Windows session (the menu handler builds the same name).</summary>
        public static string CurrentPipeName => PipeName(Process.GetCurrentProcess().SessionId);

        /// <summary>The pipe name for a Windows session.</summary>
        public static string PipeName(int sessionId) => $"Winhance-FS.Explorer.{sessionId}";

        /// <summary>Starts listening (until <see cref="Dispose"/>).</summary>
        public void Start() => _loop ??= Task.Run(() => ListenAsync(_stop.Token));

        /// <summary>
        /// Hands <paramref name="request"/> to the running Winhance-FS. False when none answers within
        /// <paramref name="timeoutMs"/>.
        /// </summary>
        public static bool Send(ExplorerLaunchRequest request, string? name = null, int timeoutMs = 3000)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", name ?? CurrentPipeName, PipeDirection.Out);
                client.Connect(timeoutMs);
                var bytes = Encoding.UTF8.GetBytes(request.ToMessage());
                client.Write(bytes, 0, bytes.Length);
                client.Flush();
                return true;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _stop.Cancel();
            try
            {
                _loop?.Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // stopped
            }

            _stop.Dispose();
        }

        private async Task ListenAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream server;
                try
                {
                    server = Create();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The name is taken (by another program, or the previous instance still closing): try again.
                    if (!await Pause(stop).ConfigureAwait(false))
                    {
                        return;
                    }

                    continue;
                }

                using (server)
                {
                    try
                    {
                        await server.WaitForConnectionAsync(stop).ConfigureAwait(false);
                        var text = await ReadAsync(server, stop).ConfigureAwait(false);
                        var request = ExplorerLaunchRequest.FromMessage(text, _directoryExists);
                        if (request != null)
                        {
                            _received(request);
                        }
                    }
                    catch (OperationCanceledException) when (stop.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is IOException or OperationCanceledException or DecoderFallbackException)
                    {
                        // A client that left early, wrote too slowly or wrote garbage: wait for the next.
                    }
                }
            }
        }

        private static async Task<bool> Pause(CancellationToken stop)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), stop).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        /// <summary>
        /// The pipe, writable by this Windows user only. Winhance-FS runs as administrator; Explorer and its menu
        /// handler do not, so the user is named explicitly (an elevated process's default pipe permissions leave the
        /// user out). FirstPipeInstance: no other program may own the name meanwhile.
        /// </summary>
        private NamedPipeServerStream Create()
        {
            var security = new PipeSecurity();
            using (var identity = WindowsIdentity.GetCurrent())
            {
                if (identity.User is { } user)
                {
                    security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.ReadWrite | PipeAccessRights.Synchronize, AccessControlType.Allow));
                }

                if (identity.Owner is { } owner && owner != identity.User)
                {
                    // Elevated: the owner is the Administrators group, which this process uses to read the pipe.
                    security.AddAccessRule(new PipeAccessRule(owner, PipeAccessRights.FullControl, AccessControlType.Allow));
                }
            }

            return NamedPipeServerStreamAcl.Create(
                _name,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance,
                0,
                0,
                security);
        }

        private static async Task<string> ReadAsync(Stream stream, CancellationToken stop)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var limit = ExplorerLaunchRequest.MaxMessageLength * 3;
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int read;
            while ((read = await stream.ReadAsync(chunk, timeout.Token).ConfigureAwait(false)) > 0)
            {
                buffer.Write(chunk, 0, read);
                if (buffer.Length > limit)
                {
                    return string.Empty;
                }
            }

            return new UTF8Encoding(false, true).GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
    }
}
