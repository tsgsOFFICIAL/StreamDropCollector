using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Core.Logging;

namespace Core.Services.Twitch
{
    /// <summary>Whether an account's Twitch app authorization can be used.</summary>
    public enum TwitchAppAuthState
    {
        /// <summary>A valid token for the signed-in account is available.</summary>
        Ready,

        /// <summary>The user has to approve the app (again).</summary>
        NotAuthorized,

        /// <summary>Twitch could not be reached; the stored authorization is kept and tried again later.</summary>
        Unavailable
    }

    /// <summary>Credentials for one GQL request made as the Twitch Android app.</summary>
    public sealed record TwitchAppCredentials(string AccessToken, string DeviceId);

    /// <summary>
    /// One account's authorization for Twitch's Android app client. Unlike the web client, GQL calls made with it need no
    /// Client-Integrity token (the approach DevilXD's TwitchDropsMiner uses). The token is obtained with the implicit
    /// grant in a browser window (Twitch refuses the device-code flow for this client), comes without a refresh token,
    /// and is stored DPAPI-protected, one file per account.
    /// </summary>
    public sealed class TwitchAppAuth
    {
        /// <summary>Client id of the Twitch Android app.</summary>
        public const string ClientId = "kd1unb4b3q4t58fwlpcbzcbnm76a8fp";

        /// <summary>User agent of the Twitch Android app.</summary>
        public const string UserAgent =
            "Dalvik/2.1.0 (Linux; U; Android 16; SM-S911B Build/TP1A.220624.014) tv.twitch.android.app/31.8.0/3108006";

        // Twitch only returns the app's token to this exact address, including the trailing slash.
        private const string RedirectUri = "https://www.twitch.tv/";

        private sealed record StoredLogin(string AccessToken, string UserId, string DeviceId);

        private readonly string _filePath;
        private readonly SemaphoreSlim _lock = new(1, 1);
        private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(30) };

        // The web and app tokens last checked against each other, so Twitch is only asked again when one changes.
        private string? _verifiedWebToken;
        private string? _verifiedAccessToken;

        /// <summary>Creates the authorization holder for an account.</summary>
        /// <param name="accountId">The account's stable id, used to name its token file.</param>
        public TwitchAppAuth(string accountId)
        {
            _filePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Stream Drop Collector",
                "twitch-app-auth",
                $"{accountId}.dat");

            // Unvalidated: .NET rejects the app's "name/version/build" product token.
            _http.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
            _http.DefaultRequestHeaders.TryAddWithoutValidation("Client-Id", ClientId);
        }

        /// <summary>
        /// Returns usable credentials for the account signed in to the browser.
        /// </summary>
        /// <param name="webToken">The browser profile's "auth-token" cookie; the app token must belong to the same user.</param>
        /// <param name="rejectedToken">An access token Twitch just refused, so it is checked again rather than trusted.</param>
        /// <param name="ct">Cancellation token.</param>
        public async Task<(TwitchAppAuthState State, TwitchAppCredentials? Credentials)> GetCredentialsAsync(
            string webToken, string? rejectedToken = null, CancellationToken ct = default)
        {
            await _lock.WaitAsync(ct);
            try
            {
                StoredLogin? login = Load();
                if (login == null)
                    return (TwitchAppAuthState.NotAuthorized, null);

                if (login.AccessToken != rejectedToken &&
                    login.AccessToken == _verifiedAccessToken && webToken == _verifiedWebToken)
                    return (TwitchAppAuthState.Ready, new TwitchAppCredentials(login.AccessToken, login.DeviceId));

                _verifiedAccessToken = null;

                (TwitchAppAuthState webState, string? webUserId) = await ValidateAsync(webToken, ct);
                if (webState != TwitchAppAuthState.Ready)
                    return (TwitchAppAuthState.Unavailable, null); // The browser login is handled by the login service.

                if (webUserId != login.UserId)
                {
                    AppLogger.Warn("TwitchAppAuth", "The stored app authorization belongs to a different Twitch user than the signed-in one.");
                    return (TwitchAppAuthState.NotAuthorized, null);
                }

                (TwitchAppAuthState state, _) = await ValidateAsync(login.AccessToken, ct);
                if (state != TwitchAppAuthState.Ready)
                    return (state, null);

                _verifiedAccessToken = login.AccessToken;
                _verifiedWebToken = webToken;
                return (TwitchAppAuthState.Ready, new TwitchAppCredentials(login.AccessToken, login.DeviceId));
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException && !ct.IsCancellationRequested)
            {
                AppLogger.Warn("TwitchAppAuth", $"Could not check the app authorization: {ex.Message}");
                return (TwitchAppAuthState.Unavailable, null);
            }
            finally
            {
                _lock.Release();
            }
        }

        /// <summary>
        /// Returns the access token Twitch put in a redirect back to <c>twitch.tv</c>, or <see langword="null"/> when the
        /// address is not that redirect.
        /// </summary>
        public static string? ReadRedirectToken(string url)
        {
            if (!url.StartsWith(RedirectUri + "#", StringComparison.OrdinalIgnoreCase))
                return null;

            return url[(RedirectUri.Length + 1)..]
                .Split('&')
                .FirstOrDefault(part => part.StartsWith("access_token=", StringComparison.Ordinal))?["access_token=".Length..];
        }

        /// <summary>
        /// Asks the user to approve the app and stores the token when it belongs to the same user as the browser login.
        /// </summary>
        /// <param name="webToken">The browser profile's "auth-token" cookie.</param>
        /// <param name="signInAsync">Shows the authorization page at the given address and returns the token from the
        /// redirect, or <see langword="null"/> when the user closed it.</param>
        /// <param name="ct">Cancellation token.</param>
        /// <returns><see langword="false"/> when the user did not approve, or approved with another account.</returns>
        public async Task<bool> AuthorizeAsync(string webToken, Func<string, Task<string?>> signInAsync, CancellationToken ct = default)
        {
            (_, string? webUserId) = await ValidateAsync(webToken, ct);
            if (webUserId == null)
                throw new InvalidOperationException("The browser login could not be verified.");

            string? accessToken = await signInAsync(
                $"https://id.twitch.tv/oauth2/authorize?client_id={ClientId}&redirect_uri={Uri.EscapeDataString(RedirectUri)}&response_type=token&scope=");
            if (string.IsNullOrEmpty(accessToken))
                return false;

            (_, string? appUserId) = await ValidateAsync(accessToken, ct);
            if (appUserId != webUserId)
            {
                AppLogger.Warn("TwitchAppAuth", "The app was approved by a different Twitch user than the signed-in one; not saved.");
                return false;
            }

            await _lock.WaitAsync(ct);
            try
            {
                Save(new StoredLogin(accessToken, webUserId, Guid.NewGuid().ToString("N")));
                _verifiedAccessToken = null;
            }
            finally
            {
                _lock.Release();
            }

            return true;
        }

        /// <summary>Deletes the stored authorization.</summary>
        public void Forget()
        {
            try
            {
                File.Delete(_filePath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.Warn("TwitchAppAuth", $"Could not delete the stored authorization: {ex.Message}");
            }
        }

        private async Task<(TwitchAppAuthState State, string? UserId)> ValidateAsync(string token, CancellationToken ct)
        {
            using HttpRequestMessage request = new(HttpMethod.Get, "https://id.twitch.tv/oauth2/validate");
            request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {token}");
            using HttpResponseMessage response = await _http.SendAsync(request, ct);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
                return (TwitchAppAuthState.NotAuthorized, null);

            if (!response.IsSuccessStatusCode)
                return (TwitchAppAuthState.Unavailable, null);

            string? userId = JsonNode.Parse(await response.Content.ReadAsStringAsync(ct))?["user_id"]?.GetValue<string>();
            return userId == null ? (TwitchAppAuthState.Unavailable, null) : (TwitchAppAuthState.Ready, userId);
        }

        private StoredLogin? Load()
        {
            if (!File.Exists(_filePath))
                return null;

            try
            {
                byte[] plain = ProtectedData.Unprotect(File.ReadAllBytes(_filePath), null, DataProtectionScope.CurrentUser);
                return JsonSerializer.Deserialize<StoredLogin>(Encoding.UTF8.GetString(plain));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
            {
                AppLogger.Warn("TwitchAppAuth", $"Could not read the stored authorization: {ex.Message}");
                return null;
            }
        }

        private void Save(StoredLogin login)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_filePath)!);
            byte[] plain = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(login));
            File.WriteAllBytes(_filePath, ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser));
        }
    }
}