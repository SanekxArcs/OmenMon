using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace OmenMon.WinUI.Services;

// Lets another application of the same user (e.g. Language Cursor) set a
// temporary keyboard colour without administrator rights.
//
// Protocol, ASCII lines over \\.\pipe\OmenMon.KeyboardBacklight:
//   server, once after connecting: "ready" or "unsupported"
//   client, any number of times:   "RRGGBB"
// The colour lasts as long as the connection: when the client disconnects,
// exits or crashes, the colour the user chose in OmenMon comes back.
public sealed class KeyboardPipeServer : IDisposable {

    public const string PipeName = "OmenMon.KeyboardBacklight";
    private const int MaxLine = 64;
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    private readonly Func<Task<bool>> isSupported;
    private readonly Func<string?, Task> setColor;
    private readonly Action<Exception> log;
    private readonly CancellationTokenSource stop = new();

    // setColor gets RRGGBB, or null when the temporary colour ends
    public KeyboardPipeServer(Func<Task<bool>> isSupported, Func<string?, Task> setColor, Action<Exception> log) {
        this.isSupported = isSupported;
        this.setColor = setColor;
        this.log = log;
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync() {
        while(!stop.IsCancellationRequested) {
            try {
                using NamedPipeServerStream pipe = Create();
                while(true) {
                    await pipe.WaitForConnectionAsync(stop.Token);
                    try {
                        await ServeAsync(pipe);
                    } catch(IOException) {   // The client went away
                    } finally {
                        await setColor(null);
                        pipe.Disconnect();
                    }
                }
            } catch(OperationCanceledException) {
                return;
            } catch(Exception e) {
                log(e);
                try {
                    await Task.Delay(RetryDelay, stop.Token);
                } catch(OperationCanceledException) {
                    return;
                }
            }
        }
    }

    // OmenMon runs elevated, so the default access rules would keep out
    // ordinary applications: allow this user, but only from this computer
    private static NamedPipeServerStream Create() {
        using var identity = WindowsIdentity.GetCurrent();
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null), PipeAccessRights.FullControl, AccessControlType.Deny));
        security.AddAccessRule(new PipeAccessRule(identity.User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return NamedPipeServerStreamAcl.Create(PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 0, 0, security);
    }

    private async Task ServeAsync(NamedPipeServerStream pipe) {
        bool supported = await isSupported();
        await pipe.WriteAsync(Encoding.ASCII.GetBytes(supported ? "ready\n" : "unsupported\n"), stop.Token);

        var buffer = new byte[MaxLine];
        string pending = "";
        int count;
        while((count = await pipe.ReadAsync(buffer, stop.Token)) > 0) {
            pending += Encoding.ASCII.GetString(buffer, 0, count);
            int end = pending.LastIndexOf('\n');
            if(end < 0) {
                if(pending.Length > MaxLine)
                    return;
                continue;
            }
            // Only the newest colour matters if several are waiting
            string line = pending[..end].Split('\n')[^1].Trim();
            pending = pending[(end + 1)..];
            if(supported && line.Length == 6 && line.All(char.IsAsciiHexDigit))
                await setColor(line);
        }
    }

    public void Dispose() => stop.Cancel();

}
