using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace TheSandbox.Plugin.Authentication;

internal sealed record LauncherAuthenticationState(LauncherAccount Account, bool IsRemembered);

/// <summary>Serializes account transitions and single-use refresh-token rotations.</summary>
internal sealed class LauncherAuthSession
{
    private static readonly TimeSpan RefreshMargin = TimeSpan.FromSeconds(15);

    private readonly LauncherAuthClient _client;
    private readonly DpapiRefreshTokenStore? _store;
    private readonly SemaphoreSlim _transition = new(1, 1);
    private ActiveSession? _active;

    internal LauncherAuthSession(LauncherAuthClient client, DpapiRefreshTokenStore? store = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        if (store is not null && store.Origin != client.Origin)
            throw new ArgumentException("The saved launcher account belongs to a different authentication origin.", nameof(store));

        _client = client;
        _store = store;
    }

    internal Uri Origin => _client.Origin;

    internal LauncherAuthenticationState? Current
    {
        get
        {
            var active = Volatile.Read(ref _active);
            return active is not null && active.Tokens.RefreshExpiresAt > _client.UtcNow ? active.View : null;
        }
    }

    /// <summary>Sign in or switch accounts. A failed sign-in retains the previous account.</summary>
    internal Task<LauncherAuthenticationState> SignInAsync(string login, string password, bool remember,
        CancellationToken token) => LockedAsync(async cancellation =>
    {
        var previous = _active;
        var signedIn = await _client.SignInAsync(login, password, cancellation).ConfigureAwait(false);
        if (previous?.Tokens.SessionId == signedIn.SessionId)
            throw new LauncherAuthException("invalid_response");

        try { ClearSaved(); }
        catch (LauncherAuthException)
        {
            await TryRevokeAsync(signedIn).ConfigureAwait(false);
            throw;
        }

        ActiveSession active = SetActive(signedIn, remember && TrySave(SavedLauncherRefresh.FromSession(signedIn)));
        if (previous is not null)
            await TryRevokeAsync(previous.Tokens).ConfigureAwait(false);

        return active.View;
    }, token);

    internal Task<LauncherAuthenticationState?> RestoreRememberedAsync(CancellationToken token) =>
        LockedAsync<LauncherAuthenticationState?>(async cancellation =>
        {
            if (_active is { } current)
            {
                if (current.Tokens.RefreshExpiresAt > _client.UtcNow)
                    return current.View;

                Volatile.Write(ref _active, null);
                ClearSaved();
                return null;
            }

            SavedLauncherRefresh? saved;
            try
            {
                saved = _store?.Read();
            }
            catch (Exception ex) when (ex is InvalidDataException or CryptographicException)
            {
                ClearSaved();
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new LauncherAuthException("saved_session_unavailable");
            }

            if (saved is null)
                return null;
            if (saved.ExpiresAt <= _client.UtcNow)
            {
                ClearSaved();
                return null;
            }

            try
            {
                return (await RotateAsync(saved, remember: true, cancellation).ConfigureAwait(false)).View;
            }
            catch (LauncherAuthException ex) when (ex.Status == HttpStatusCode.Unauthorized)
            {
                return null;
            }
        }, token);

    internal Task<bool> SetRememberedAsync(bool enabled, CancellationToken token) =>
        LockedAsync(cancellation =>
        {
            var current = _active;
            if (!enabled)
            {
                ClearSaved();
                if (current is not null)
                    SetActive(current.Tokens, remembered: false);
                return Task.FromResult(false);
            }

            if (current is null || current.Tokens.RefreshExpiresAt <= _client.UtcNow)
                return Task.FromResult(false);

            bool saved = TrySave(SavedLauncherRefresh.FromSession(current.Tokens));
            SetActive(current.Tokens, saved);
            return Task.FromResult(saved);
        }, token);

    internal Task<LauncherAuthenticationState> RefreshAsync(CancellationToken token) =>
        LockedAsync(async cancellation =>
            (await EnsureAccessAsync(forceRefresh: true, cancellation).ConfigureAwait(false)).View, token);

    internal Task<LauncherAccount> GetAccountAsync(CancellationToken token) =>
        WithAccessAsync(async (active, cancellation) =>
        {
            var account = await _client.GetAccountAsync(active.Tokens.AccessToken, cancellation).ConfigureAwait(false);
            if (account.AccountId != active.Tokens.AccountId || account.SessionId != active.Tokens.SessionId)
            {
                Volatile.Write(ref _active, null);
                ClearSaved();
                throw new LauncherAuthException("invalid_response");
            }

            if (account.Login != active.Tokens.Login)
                SetActive(active.Tokens with { Login = account.Login }, active.Remembered);
            return account;
        }, token);

    internal Task<LauncherLaunchTicket> IssueLaunchTicketAsync(string challenge, CancellationToken token) =>
        WithAccessAsync((active, cancellation) =>
            _client.IssueLaunchTicketAsync(active.Tokens.AccessToken, challenge, cancellation), token);

    internal Task SignOutAsync(CancellationToken token) => LockedAsync(async cancellation =>
    {
        var previous = _active;
        Volatile.Write(ref _active, null);
        bool forgotten = TryClearSaved();

        if (previous is not null)
            await RevokeAsync(previous.Tokens, cancellation).ConfigureAwait(false);

        if (!forgotten)
            throw new LauncherAuthException("saved_session_unavailable");

        return true;
    }, token);

    private async Task<T> WithAccessAsync<T>(Func<ActiveSession, CancellationToken, Task<T>> action,
        CancellationToken token) => await LockedAsync(async cancellation =>
    {
        ActiveSession active = await EnsureAccessAsync(forceRefresh: false, cancellation).ConfigureAwait(false);
        try
        {
            return await action(active, cancellation).ConfigureAwait(false);
        }
        catch (LauncherAuthException ex) when (ex.Status == HttpStatusCode.Unauthorized)
        {
            active = await EnsureAccessAsync(forceRefresh: true, cancellation).ConfigureAwait(false);
            return await action(active, cancellation).ConfigureAwait(false);
        }
    }, token).ConfigureAwait(false);

    private async Task<ActiveSession> EnsureAccessAsync(bool forceRefresh, CancellationToken token)
    {
        var active = _active ?? throw new LauncherAuthException("invalid_token", HttpStatusCode.Unauthorized);
        var now = _client.UtcNow;
        if (active.Tokens.RefreshExpiresAt <= now)
        {
            Volatile.Write(ref _active, null);
            ClearSaved();
            throw new LauncherAuthException("invalid_token", HttpStatusCode.Unauthorized);
        }

        if (!forceRefresh && active.Tokens.AccessExpiresAt > now + RefreshMargin)
            return active;

        return await RotateAsync(SavedLauncherRefresh.FromSession(active.Tokens), active.Remembered, token)
            .ConfigureAwait(false);
    }

    private async Task<ActiveSession> RotateAsync(SavedLauncherRefresh previous, bool remember, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        // Clear the stored input before submission. A process crash must not replay a possibly consumed token.
        if (remember)
            ClearSaved();

        try
        {
            // Complete bounded, submitted rotation under the same gate, including local persistence.
            // Retrying a consumed refresh token can revoke the entire server-side session.
            var updated = await _client.RefreshAsync(previous.RefreshToken, CancellationToken.None).ConfigureAwait(false);
            RequireRotation(previous, updated);
            return SetActive(updated, remember && TrySave(SavedLauncherRefresh.FromSession(updated)));
        }
        catch (LauncherAuthException ex) when (ex.Status == HttpStatusCode.TooManyRequests)
        {
            // AuthServer applies the limiter before token consumption.
            if (remember && !TrySave(previous) && _active is { } active)
                SetActive(active.Tokens, remembered: false);
            throw;
        }
        catch (LauncherAuthException ex)
        {
            Volatile.Write(ref _active, null);
            if (ex.Status == HttpStatusCode.Unauthorized)
                throw;

            throw new LauncherAuthException("refresh_result_unknown", ex.Status, ex.RetryAfter);
        }
    }

    private async Task RevokeAsync(LauncherSessionTokens tokens, CancellationToken token)
    {
        if (tokens.AccessExpiresAt > _client.UtcNow)
        {
            try
            {
                await _client.LogoutAsync(tokens.AccessToken, token).ConfigureAwait(false);
                return;
            }
            catch (LauncherAuthException ex) when (ex.Status == HttpStatusCode.Unauthorized) { }
        }

        if (tokens.RefreshExpiresAt <= _client.UtcNow)
            return;

        token.ThrowIfCancellationRequested();
        try
        {
            var refreshed = await _client.RefreshAsync(tokens.RefreshToken, CancellationToken.None).ConfigureAwait(false);
            RequireRotation(SavedLauncherRefresh.FromSession(tokens), refreshed);
            await _client.LogoutAsync(refreshed.AccessToken, CancellationToken.None).ConfigureAwait(false);
        }
        catch (LauncherAuthException ex) when (ex.Status == HttpStatusCode.Unauthorized) { }
    }

    private async Task TryRevokeAsync(LauncherSessionTokens tokens)
    {
        try { await RevokeAsync(tokens, CancellationToken.None).ConfigureAwait(false); }
        catch (LauncherAuthException) { }
    }

    private static void RequireRotation(SavedLauncherRefresh previous, LauncherSessionTokens updated)
    {
        if (updated.AccountId != previous.AccountId || updated.SessionId != previous.SessionId ||
            updated.RefreshToken == previous.RefreshToken || updated.RefreshExpiresAt != previous.ExpiresAt)
            throw new LauncherAuthException("invalid_response");
    }

    private ActiveSession SetActive(LauncherSessionTokens tokens, bool remembered)
    {
        var active = new ActiveSession(tokens, remembered);
        Volatile.Write(ref _active, active);
        return active;
    }

    private bool TrySave(SavedLauncherRefresh value)
    {
        if (_store is null)
            return false;

        try
        {
            _store.Write(value);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            return false;
        }
    }

    private bool TryClearSaved()
    {
        try
        {
            _store?.Write(null);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void ClearSaved()
    {
        if (!TryClearSaved())
            throw new LauncherAuthException("saved_session_unavailable");
    }

    private async Task<T> LockedAsync<T>(Func<CancellationToken, Task<T>> action, CancellationToken token)
    {
        await _transition.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            return await action(token).ConfigureAwait(false);
        }
        finally
        {
            _transition.Release();
        }
    }

    private sealed class ActiveSession(LauncherSessionTokens tokens, bool remembered)
    {
        internal LauncherSessionTokens Tokens { get; } = tokens;
        internal bool Remembered { get; } = remembered;
        internal LauncherAuthenticationState View => new(Tokens.Account, Remembered);
    }
}
