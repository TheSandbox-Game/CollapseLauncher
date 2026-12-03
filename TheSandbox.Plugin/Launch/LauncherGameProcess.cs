using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using TheSandbox.Plugin.Authentication;

#nullable enable
namespace TheSandbox.Plugin.Launch;

internal sealed record LauncherGameStart(Process Game, Task<LaunchHandoffOutcome> Handoff);

internal static class LauncherGameProcess
{
    private static readonly TimeSpan HandoffTimeout = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Starts the validated executable directly, with no shell or process intermediary.
    /// The caller owns the returned process and uses the handoff outcome only as status.
    /// </summary>
    internal static LauncherGameStart Start(string executable, LauncherAuthSession? session,
        CancellationToken handoffCancellation = default, string additionalArguments = "", string? workingDirectory = null)
    {
        string path = Path.GetFullPath(executable);
        var startInfo = new ProcessStartInfo(path)
        {
            WorkingDirectory = workingDirectory ?? Path.GetDirectoryName(path)!,
            Arguments = additionalArguments,
            UseShellExecute = false
        };
        LauncherAccount? launchingAccount = session?.Current?.Account;
        if (session is null || launchingAccount is null || handoffCancellation.IsCancellationRequested)
            return StartWithoutHandoff(startInfo, LaunchHandoffOutcome.NotRequested);

        if (!OperatingSystem.IsWindows())
            return StartWithoutHandoff(startInfo, LaunchHandoffOutcome.Unavailable);

        WindowsLaunchPipe pipe;
        try
        {
            pipe = WindowsLaunchPipe.Create();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or
            CryptographicException or Win32Exception)
        {
            return StartWithoutHandoff(startInfo, LaunchHandoffOutcome.Unavailable);
        }

        // The extra launcher settings already contain a Windows argument string. Keep its
        // quoting intact and prepend the generated arguments so they cannot be absorbed by it.
        string pipeArguments = $"{LaunchPipeProtocol.ArgumentName} {pipe.Identifier}";
        startInfo.Arguments = string.IsNullOrEmpty(additionalArguments)
            ? pipeArguments
            : $"{pipeArguments} {additionalArguments}";
        try
        {
            Process child = StartProcess(startInfo);
            return new LauncherGameStart(child,
                pipe.SendAsync(child, (challenge, token) => IssueForSessionAsync(session, launchingAccount, challenge, token),
                    HandoffTimeout, handoffCancellation));
        }
        catch
        {
            pipe.Dispose();
            throw;
        }
    }

    private static async Task<LauncherLaunchTicket> IssueForSessionAsync(LauncherAuthSession session,
        LauncherAccount expected, string challenge, CancellationToken token)
    {
        RequireSession(session, expected);
        var ticket = await session.IssueLaunchTicketAsync(challenge, token).ConfigureAwait(false);
        RequireSession(session, expected);
        return ticket;
    }

    private static void RequireSession(LauncherAuthSession session, LauncherAccount expected)
    {
        var current = session.Current?.Account;
        if (current is null || current.SessionId != expected.SessionId || current.AccountId != expected.AccountId)
            throw new LauncherAuthException("invalid_token");
    }

    private static LauncherGameStart StartWithoutHandoff(ProcessStartInfo startInfo, LaunchHandoffOutcome outcome) =>
        new(StartProcess(startInfo), Task.FromResult(outcome));

    private static Process StartProcess(ProcessStartInfo info) =>
        Process.Start(info) ?? throw new InvalidOperationException("TheSandbox process did not start.");
}
