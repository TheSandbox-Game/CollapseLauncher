using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;
using TheSandbox.Plugin.Authentication;

#nullable enable
namespace TheSandbox.Plugin.Launch;

internal enum LaunchHandoffOutcome
{
    Unavailable,
    TimedOut,
    Cancelled,
    ProcessExited,
    InvalidPeer,
    InvalidFrame,
    ConfigurationSent,
    TicketSent
}

/// <summary>One local launch handoff. The authenticated request is bound to the directly started child process.</summary>
[SupportedOSPlatform("windows")]
internal sealed partial class WindowsLaunchPipe : IDisposable
{
    private const uint PipeAccessDuplex = 3;
    private const uint FirstPipeInstance = 0x00080000;
    private const uint FileFlagOverlapped = 0x40000000;
    private const uint RejectRemoteClients = 0x00000008;
    private const uint ProcessStillRunning = 0x00000102;
    private const int MaximumWrongPeers = 16;
    private static readonly TimeSpan TicketTimeout = TimeSpan.FromSeconds(8);

    private readonly NamedPipeServerStream _channel;
    private int _started;

    private WindowsLaunchPipe(string id, NamedPipeServerStream channel)
    {
        Identifier = id;
        _channel = channel;
    }

    internal string Identifier { get; }

    internal static unsafe WindowsLaunchPipe Create()
    {
        string id = RandomNumberGenerator.GetHexString(32, lowercase: true);
        string path = @"\\.\pipe\" + LaunchPipeProtocol.NamePrefix + id;
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("Could not identify the launcher user.");

        // CurrentUserOnly ACL. CreateNamedPipeW also lets us explicitly disable remote SMB connections.
        var security = new PipeSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        byte[] descriptor = security.GetSecurityDescriptorBinaryForm();

        fixed (byte* bytes = descriptor)
        {
            var attributes = new SecurityAttributes
            {
                Length = (uint)sizeof(SecurityAttributes),
                Descriptor = (nint)bytes,
                InheritHandle = 0
            };

            SafePipeHandle handle = CreateNamedPipe(path, PipeAccessDuplex | FirstPipeInstance | FileFlagOverlapped,
                RejectRemoteClients, 1, 128, 128, 0, &attributes);
            try
            {
                if (handle.IsInvalid)
                    throw new IOException("Could not create the local launch credential pipe.");

                var pipe = new NamedPipeServerStream(PipeDirection.InOut, isAsync: true, isConnected: false, handle);
                return new WindowsLaunchPipe(id, pipe);
            }
            catch
            {
                handle.Dispose();
                throw;
            }
        }
    }

    internal async Task<LaunchHandoffOutcome> SendAsync(Process exactChild, Uri origin,
        Func<string, CancellationToken, Task<LauncherLaunchTicket>>? issueTicket, TimeSpan timeout,
        CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref _started, 1) != 0)
            throw new InvalidOperationException("The launch handoff has already been used.");

        using var deadline = new CancellationTokenSource(timeout);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellation);
        using var shutdown = lifetime.Token.Register(static channel => ((NamedPipeServerStream)channel!).Dispose(), _channel);
        Task<LaunchHandoffOutcome>? exchange = null;
        Task? processExit = null;
        try
        {
            lifetime.Token.ThrowIfCancellationRequested();
            processExit = exactChild.WaitForExitAsync(lifetime.Token);
            if (processExit.IsCompletedSuccessfully)
                return LaunchHandoffOutcome.ProcessExited;

            exchange = ExchangeAsync(exactChild, origin, issueTicket, lifetime.Token);
            Task finished = await Task.WhenAny(exchange, processExit).WaitAsync(lifetime.Token).ConfigureAwait(false);
            if (finished == processExit && !exchange.IsCompleted)
            {
                await processExit.ConfigureAwait(false);
                return LaunchHandoffOutcome.ProcessExited;
            }

            return await exchange.WaitAsync(lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
            return cancellation.IsCancellationRequested ? LaunchHandoffOutcome.Cancelled : LaunchHandoffOutcome.TimedOut;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            if (cancellation.IsCancellationRequested)
                return LaunchHandoffOutcome.Cancelled;
            if (deadline.IsCancellationRequested)
                return LaunchHandoffOutcome.TimedOut;
            return LaunchHandoffOutcome.Unavailable;
        }
        finally
        {
            // Close immediately even if AuthServer is still completing a submitted refresh.
            lifetime.Cancel();
            Dispose();
            if (processExit is not null)
                _ = ObserveCompletionAsync(processExit);
            if (exchange is not null)
                _ = ObserveCompletionAsync(exchange);
        }
    }

    private async Task<LaunchHandoffOutcome> ExchangeAsync(Process exactChild, Uri origin,
        Func<string, CancellationToken, Task<LauncherLaunchTicket>>? issueTicket, CancellationToken token)
    {
        SafeProcessHandle child = exactChild.SafeHandle;
        bool retained = false;
        try
        {
            child.DangerousAddRef(ref retained);
            nint process = child.DangerousGetHandle();
            uint expectedPid = GetProcessId(process);
            if (expectedPid == 0 || expectedPid != (uint)exactChild.Id || !IsAlive(process))
                return LaunchHandoffOutcome.ProcessExited;

            for (int attempt = 0; attempt < MaximumWrongPeers; attempt++)
            {
                await _channel.WaitForConnectionAsync(token).ConfigureAwait(false);
                if (!IsAlive(process))
                    return LaunchHandoffOutcome.ProcessExited;
                if (IsExpectedPeer(expectedPid))
                    return await SendToPeerAsync(process, expectedPid, origin, issueTicket, token).ConfigureAwait(false);

                _channel.Disconnect();
            }

            return LaunchHandoffOutcome.InvalidPeer;
        }
        finally
        {
            if (retained)
                child.DangerousRelease();
        }
    }

    private async Task<LaunchHandoffOutcome> SendToPeerAsync(nint process, uint expectedPid, Uri origin,
        Func<string, CancellationToken, Task<LauncherLaunchTicket>>? issueTicket, CancellationToken token)
    {
        string challenge;
        try
        {
            challenge = await LaunchPipeProtocol.ReadChallengeAsync(_channel, token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return LaunchHandoffOutcome.InvalidFrame;
        }

        if (!IsAlive(process))
            return LaunchHandoffOutcome.ProcessExited;
        if (!IsExpectedPeer(expectedPid))
            return LaunchHandoffOutcome.InvalidPeer;

        LauncherLaunchTicket? ticket = issueTicket is null
            ? null : await TryIssueTicketAsync(issueTicket, challenge, token).ConfigureAwait(false);

        token.ThrowIfCancellationRequested();
        if (!IsAlive(process))
            return LaunchHandoffOutcome.ProcessExited;
        if (!IsExpectedPeer(expectedPid))
            return LaunchHandoffOutcome.InvalidPeer;

        if (!LaunchPipeProtocol.IsCurrentTicket(ticket)) ticket = null;
        await LaunchPipeProtocol.WriteConfigurationAsync(_channel, origin, ticket, token).ConfigureAwait(false);
        return ticket is null ? LaunchHandoffOutcome.ConfigurationSent : LaunchHandoffOutcome.TicketSent;
    }

    private static async Task<LauncherLaunchTicket?> TryIssueTicketAsync(
        Func<string, CancellationToken, Task<LauncherLaunchTicket>> issueTicket, string challenge, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TicketTimeout);
        Task<LauncherLaunchTicket>? issuing = null;
        try
        {
            issuing = issueTicket(challenge, deadline.Token);
            return await issuing.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (LauncherAuthException) { return null; }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (issuing is not null) _ = ObserveCompletionAsync(issuing);
            return null;
        }
    }

    private bool IsExpectedPeer(uint expectedPid) =>
        GetNamedPipeClientProcessId(_channel.SafePipeHandle, out uint pid) != 0 && pid == expectedPid;

    private static bool IsAlive(nint process) => WaitForSingleObject(process, 0) == ProcessStillRunning;

    private static async Task ObserveCompletionAsync(Task operation)
    {
        try { await operation.ConfigureAwait(false); }
        catch (Exception) { } // Background completion after cancellation cannot deliver to the closed pipe.
    }

    public void Dispose() => _channel.Dispose();

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal nint Descriptor;
        internal int InheritHandle;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", StringMarshalling = StringMarshalling.Utf16)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static unsafe partial SafePipeHandle CreateNamedPipe(string path, uint openMode, uint pipeMode,
        uint maxInstances, uint outputBufferSize, uint inputBufferSize, uint defaultTimeout,
        SecurityAttributes* attributes);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForSingleObject(nint handle, uint milliseconds);

    [LibraryImport("kernel32.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint GetProcessId(nint process);
}
