using System;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

#nullable enable
namespace TheSandbox.Plugin.Authentication;

internal sealed record LauncherAccount(
    [property: JsonRequired] Guid AccountId,
    [property: JsonRequired] string Login,
    [property: JsonRequired] Guid SessionId,
    [property: JsonRequired] DateTimeOffset ExpiresAt);

internal sealed record LauncherRegistrationPolicy(
    [property: JsonRequired] string Mode,
    [property: JsonRequired] bool RequireEmailVerification);

internal sealed record LauncherRegistrationReply(
    [property: JsonRequired] Guid AccountId,
    [property: JsonRequired] string Login,
    [property: JsonRequired] bool RequiresApproval,
    [property: JsonRequired] bool RequiresEmailVerification,
    [property: JsonRequired] bool VerificationDelivered);

internal sealed record LauncherLaunchTicket(
    [property: JsonRequired] string Ticket,
    [property: JsonRequired] DateTimeOffset ExpiresAt)
{
    public override string ToString() => nameof(LauncherLaunchTicket);
}

internal sealed record LauncherSessionTokens(
    [property: JsonRequired] Guid AccountId,
    [property: JsonRequired] string Login,
    [property: JsonRequired] Guid SessionId,
    [property: JsonRequired] string AccessToken,
    [property: JsonRequired] string RefreshToken,
    [property: JsonRequired] DateTimeOffset AccessExpiresAt,
    [property: JsonRequired] DateTimeOffset RefreshExpiresAt)
{
    internal LauncherAccount Account => new(AccountId, Login, SessionId, AccessExpiresAt);

    public override string ToString() => nameof(LauncherSessionTokens);
}

internal sealed record LauncherLoginRequest(string Login, string Password, string DeviceName, string Purpose)
{
    public override string ToString() => nameof(LauncherLoginRequest);
}

internal sealed record LauncherRefreshRequest(string RefreshToken)
{
    public override string ToString() => nameof(LauncherRefreshRequest);
}

internal sealed record LauncherRegistrationRequest(string Login, string? Email, string Password, string? Invitation)
{
    public override string ToString() => nameof(LauncherRegistrationRequest);
}

internal sealed record LauncherVerifyEmailRequest(string Code)
{
    public override string ToString() => nameof(LauncherVerifyEmailRequest);
}

internal sealed record LauncherResendVerificationRequest(string Login, string Email)
{
    public override string ToString() => nameof(LauncherResendVerificationRequest);
}

internal sealed record LauncherIssueTicketRequest(string Challenge)
{
    public override string ToString() => nameof(LauncherIssueTicketRequest);
}

internal sealed record LauncherLogoutReply([property: JsonRequired] int Affected);
internal sealed record LauncherAuthError([property: JsonRequired] string Error)
{
    public override string ToString() => nameof(LauncherAuthError);
}

[JsonSerializable(typeof(LauncherLoginRequest))]
[JsonSerializable(typeof(LauncherRefreshRequest))]
[JsonSerializable(typeof(LauncherRegistrationRequest))]
[JsonSerializable(typeof(LauncherVerifyEmailRequest))]
[JsonSerializable(typeof(LauncherResendVerificationRequest))]
[JsonSerializable(typeof(LauncherIssueTicketRequest))]
[JsonSerializable(typeof(LauncherSessionTokens))]
[JsonSerializable(typeof(LauncherAccount))]
[JsonSerializable(typeof(LauncherRegistrationReply))]
[JsonSerializable(typeof(LauncherRegistrationPolicy))]
[JsonSerializable(typeof(LauncherLaunchTicket))]
[JsonSerializable(typeof(LauncherLogoutReply))]
[JsonSerializable(typeof(LauncherAuthError))]
internal sealed partial class LauncherAuthJson : JsonSerializerContext
{
    internal static readonly LauncherAuthJson Wire = new(new JsonSerializerOptions(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 8
    });
}

internal sealed class LauncherAuthException : Exception
{
    internal LauncherAuthException(string code, HttpStatusCode? status = null, TimeSpan? retryAfter = null)
        : base("Launcher authentication: " + code)
    {
        Code = code;
        Status = status;
        RetryAfter = retryAfter;
    }

    internal string Code { get; }
    internal HttpStatusCode? Status { get; }
    internal TimeSpan? RetryAfter { get; }
}

internal static class AuthWire
{
    internal const int SessionTokenLength = 66;

    internal static Uri NormalizeOrigin(Uri address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (!address.IsAbsoluteUri || address.Scheme != Uri.UriSchemeHttps || address.Host.Length == 0 ||
            address.UserInfo.Length != 0 || address.Query.Length != 0 || address.Fragment.Length != 0)
            throw new ArgumentException("The launcher requires an HTTPS authentication origin.", nameof(address));

        return new Uri(address.GetLeftPart(UriPartial.Authority));
    }

    internal static bool IsLogin(string? login) =>
        login is { Length: >= 3 and <= 32 } && login.All(c => char.IsAsciiLetterOrDigit(c) || c == '_');

    internal static bool IsToken(string? token, string prefix) =>
        token is { Length: SessionTokenLength } && token.StartsWith(prefix, StringComparison.Ordinal) &&
        token.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789ABCDEF") < 0;
}
