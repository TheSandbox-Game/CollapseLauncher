using System;
using System.Buffers.Text;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;

#nullable enable
namespace TheSandbox.Plugin.Authentication;

/// <summary>Game API access for the launcher. Instance credentials are never shared with Distribution.</summary>
internal sealed class LauncherAuthClient : IDisposable
{
    private const string Prefix = "/game/v1/auth/";
    private const int JsonLimit = 4096;
    private static readonly LauncherAuthJson Json = LauncherAuthJson.Wire;
    private readonly HttpClient _http;
    private readonly TimeSpan _timeout;
    private readonly TimeProvider _clock;

    internal LauncherAuthClient(Uri address, TimeSpan? timeout = null)
        : this(address, null, timeout, TimeProvider.System) { }

    internal LauncherAuthClient(Uri address, HttpMessageHandler? testHandler, TimeSpan? timeout, TimeProvider clock)
    {
        Origin = AuthWire.NormalizeOrigin(address);
        _clock = clock;
        _timeout = timeout ?? TimeSpan.FromSeconds(10);
        if (_timeout <= TimeSpan.Zero || _timeout > TimeSpan.FromMinutes(2))
            throw new ArgumentOutOfRangeException(nameof(timeout));

        _http = new HttpClient(testHandler ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.None,
            UseCookies = false,
            MaxResponseHeadersLength = 16,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            BaseAddress = Origin,
            Timeout = Timeout.InfiniteTimeSpan
        };
    }

    internal Uri Origin { get; }
    internal DateTimeOffset UtcNow => _clock.GetUtcNow();

    internal async Task<LauncherSessionTokens> SignInAsync(string login, string password, CancellationToken token)
    {
        var request = new LauncherLoginRequest(login, password, "TheSandbox Launcher", "launcher");
        var response = await PostAsync("login", request, Json.LauncherLoginRequest,
            Json.LauncherSessionTokens, HttpStatusCode.OK, null, token).ConfigureAwait(false);
        return ValidateSession(response);
    }

    internal async Task<LauncherSessionTokens> RefreshAsync(string refreshToken, CancellationToken token)
    {
        if (!AuthWire.IsToken(refreshToken, "r_"))
            throw new LauncherAuthException("invalid_token");

        var response = await PostAsync("refresh", new LauncherRefreshRequest(refreshToken), Json.LauncherRefreshRequest,
            Json.LauncherSessionTokens, HttpStatusCode.OK, null, token).ConfigureAwait(false);
        return ValidateSession(response);
    }

    internal async Task<LauncherAccount> GetAccountAsync(string accessToken, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Get, "session", accessToken);
        var account = await SendAsync(request, Json.LauncherAccount, HttpStatusCode.OK, token).ConfigureAwait(false);
        if (account.AccountId == Guid.Empty || account.SessionId == Guid.Empty ||
            !AuthWire.IsLogin(account.Login) || account.ExpiresAt <= UtcNow)
            throw new LauncherAuthException("invalid_response");

        return account;
    }

    internal async Task LogoutAsync(string accessToken, CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Post, "logout", accessToken);
        var result = await SendAsync(request, Json.LauncherLogoutReply, HttpStatusCode.OK, token).ConfigureAwait(false);
        if (result.Affected is < 0 or > 1)
            throw new LauncherAuthException("invalid_response");
    }

    internal async Task<LauncherRegistrationPolicy> GetRegistrationPolicyAsync(CancellationToken token)
    {
        using var request = CreateRequest(HttpMethod.Get, "registration", null);
        var policy = await SendAsync(request, Json.LauncherRegistrationPolicy, HttpStatusCode.OK, token).ConfigureAwait(false);
        if (policy.Mode is not ("open" or "approval" or "invite" or "disabled"))
            throw new LauncherAuthException("invalid_response");

        return policy;
    }

    internal async Task<LauncherRegistrationReply> RegisterAsync(string login, string? email, string password,
        string? invitation, CancellationToken token)
    {
        var request = new LauncherRegistrationRequest(login, email, password, invitation);
        var response = await PostAsync("register", request, Json.LauncherRegistrationRequest,
            Json.LauncherRegistrationReply, HttpStatusCode.Created, null, token).ConfigureAwait(false);
        if (response.AccountId == Guid.Empty || !AuthWire.IsLogin(response.Login))
            throw new LauncherAuthException("invalid_response");

        return response;
    }

    internal Task VerifyEmailAsync(string code, CancellationToken token) =>
        PostAsync<LauncherVerifyEmailRequest, LauncherLogoutReply>("verify-email", new(code),
            Json.LauncherVerifyEmailRequest, null, HttpStatusCode.NoContent, null, token);

    internal Task ResendVerificationAsync(string login, string email, CancellationToken token) =>
        PostAsync<LauncherResendVerificationRequest, LauncherLogoutReply>("resend-verification", new(login, email),
            Json.LauncherResendVerificationRequest, null, HttpStatusCode.NoContent, null, token);

    internal async Task<LauncherLaunchTicket> IssueLaunchTicketAsync(string accessToken, string challenge,
        CancellationToken token)
    {
        if (!IsCanonicalProof(challenge))
            throw new LauncherAuthException("invalid_request");

        var ticket = await PostAsync("launch-ticket", new LauncherIssueTicketRequest(challenge),
            Json.LauncherIssueTicketRequest, Json.LauncherLaunchTicket, HttpStatusCode.OK, accessToken, token)
            .ConfigureAwait(false);
        if (ticket.Ticket is not { Length: 46 } || !ticket.Ticket.StartsWith("lt_", StringComparison.Ordinal) ||
            !IsCanonicalProof(ticket.Ticket.AsSpan(3)) || ticket.ExpiresAt <= UtcNow)
            throw new LauncherAuthException("invalid_response");

        return ticket;
    }

    private static bool IsCanonicalProof(ReadOnlySpan<char> encoded)
    {
        Span<byte> decoded = stackalloc byte[32];
        try
        {
            return encoded.Length == 43 && Base64Url.TryDecodeFromChars(encoded, decoded, out int length) &&
                length == decoded.Length && encoded.SequenceEqual(Base64Url.EncodeToString(decoded));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private LauncherSessionTokens ValidateSession(LauncherSessionTokens tokens)
    {
        if (tokens.AccountId == Guid.Empty || tokens.SessionId == Guid.Empty || !AuthWire.IsLogin(tokens.Login) ||
            !AuthWire.IsToken(tokens.AccessToken, "a_") || !AuthWire.IsToken(tokens.RefreshToken, "r_") ||
            tokens.AccessExpiresAt <= UtcNow || tokens.RefreshExpiresAt < tokens.AccessExpiresAt)
            throw new LauncherAuthException("invalid_response");

        return tokens;
    }

    private static HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, string? bearer)
    {
        if (bearer is not null && !AuthWire.IsToken(bearer, "a_"))
            throw new LauncherAuthException("invalid_token");

        var request = new HttpRequestMessage(method, Prefix + endpoint);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoStore = true };
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("identity"));
        if (bearer is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string endpoint, TRequest value,
        JsonTypeInfo<TRequest> requestType, JsonTypeInfo<TResponse>? responseType, HttpStatusCode status,
        string? bearer, CancellationToken token) where TResponse : class
    {
        token.ThrowIfCancellationRequested();
        using var request = CreateRequest(HttpMethod.Post, endpoint, bearer);
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(value, requestType);
        try
        {
            if (body.Length > JsonLimit)
                throw new LauncherAuthException("request_too_large");

            request.Content = new ByteArrayContent(body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            return await SendAsync(request, responseType, status, token).ConfigureAwait(false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(body);
        }
    }

    private async Task<T> SendAsync<T>(HttpRequestMessage request, JsonTypeInfo<T>? responseType,
        HttpStatusCode expectedStatus, CancellationToken token) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(_timeout);
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                .ConfigureAwait(false);
            if (response.StatusCode != expectedStatus)
            {
                string? code = null;
                if (IsJson(response))
                {
                    try { code = (await ReadAsync(response, Json.LauncherAuthError, deadline.Token).ConfigureAwait(false)).Error; }
                    catch (LauncherAuthException) { }
                }

                throw new LauncherAuthException(SanitizeCode(code, response.StatusCode), response.StatusCode,
                    RetryDelay(response.Headers.RetryAfter));
            }

            if (responseType is null)
                return null!; // The endpoint returned the expected 204 acknowledgment.

            if (!IsJson(response))
                throw new LauncherAuthException("invalid_response");

            return await ReadAsync(response, responseType, deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new LauncherAuthException("timeout");
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(token);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            throw new LauncherAuthException("connection_failed");
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type,
        CancellationToken token) where T : class
    {
        long? length = response.Content.Headers.ContentLength;
        if (length is <= 0 or > JsonLimit)
            throw new LauncherAuthException("invalid_response");

        var buffer = new byte[JsonLimit + 1];
        try
        {
            using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            int read = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, token)
                .ConfigureAwait(false);
            if (read is 0 or > JsonLimit || length.HasValue && length != read)
                throw new LauncherAuthException("invalid_response");

            return JsonSerializer.Deserialize(buffer.AsSpan(0, read), type)
                ?? throw new LauncherAuthException("invalid_response");
        }
        catch (JsonException)
        {
            throw new LauncherAuthException("invalid_response");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    private static bool IsJson(HttpResponseMessage response) =>
        string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) &&
        response.Content.Headers.ContentEncoding.Count == 0;

    private TimeSpan? RetryDelay(RetryConditionHeaderValue? header)
    {
        var delay = header?.Delta ?? (header?.Date is { } date ? date - UtcNow : null);
        return delay > TimeSpan.Zero ? delay : null;
    }

    private static string SanitizeCode(string? code, HttpStatusCode status) => code switch
    {
        "invalid_request" or "invalid_credentials" or "invalid_token" or "try_again_later" or
        "registration_disabled" or "invalid_invitation" or "email_required" or "registration_unavailable" or
        "registration_conflict" or "invalid_registration" or "invalid_code" or "launch_ticket_busy" or
        "request_too_large" or "unsupported_media_type" => code,
        _ when status == HttpStatusCode.TooManyRequests => "try_again_later",
        _ => "request_failed"
    };

    public void Dispose() => _http.Dispose();
}
