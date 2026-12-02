using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Services;
using Google.Apis.YouTube.v3;
using YouTubeApp.Models;

namespace YouTubeApp.Services;

/// <summary>
/// Google sign-in. Sign-in happens once in your default web browser (Google does not allow sign-in
/// inside embedded app views); the app then keeps a DPAPI-encrypted refresh token so you stay signed in.
/// </summary>
public sealed class AuthService
{
    public static AuthService Instance { get; } = new();

    const string UserKey = "user", AskingKey = "asking";
    /// <summary>Reading and posting comments need their own permission; everything else needs the first.</summary>
    static readonly string CommentScope = YouTubeService.Scope.YoutubeForceSsl;
    static readonly string[] Scopes = [YouTubeService.Scope.Youtube, CommentScope];

    readonly ProtectedDataStore _store = new(Path.Combine(Settings.DataDir, "auth"));

    public YouTubeService? Api { get; private set; }
    public AccountInfo? Account { get; private set; }
    public bool IsSignedIn => Api != null;

    /// <summary>
    /// Signed in with permission for comments. Sign-ins from before 1.7.1 don't have it, and Google lets you untick it
    /// on its permission page.
    /// </summary>
    public bool CanComment => IsSignedIn && HasScope(_credential?.Token?.Scope, CommentScope);

    public static bool HasScope(string? granted, string scope) =>
        granted?.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(scope, StringComparer.Ordinal) == true;
    public event EventHandler? StateChanged;

    // Your Google client ID/secret live in the same DPAPI-encrypted store as the sign-in token
    // (not in settings.json), so they're not in plain text and a settings save can't wipe them.
    const string ClientKey = "client";
    ClientSecrets? _client;
    bool _clientLoaded;

    ClientSecrets? Client
    {
        get
        {
            if (_clientLoaded) return _client;
            _clientLoaded = true;
            _client = _store.GetAsync<ClientSecrets>(ClientKey).GetAwaiter().GetResult();
            // one-time move from older versions that kept them in settings.json
            if (_client == null && !string.IsNullOrWhiteSpace(Settings.Current.ClientId) && !string.IsNullOrWhiteSpace(Settings.Current.ClientSecret))
                SetClient(Settings.Current.ClientId!, Settings.Current.ClientSecret!);
            return _client;
        }
    }

    public string? ClientId => Client?.ClientId;
    public string? ClientSecret => Client?.ClientSecret;

    public void SetClient(string clientId, string clientSecret)
    {
        _client = new ClientSecrets { ClientId = clientId.Trim(), ClientSecret = clientSecret.Trim() };
        _clientLoaded = true;
        _store.StoreAsync(ClientKey, _client).GetAwaiter().GetResult();
        if (Settings.Current.ClientId != null || Settings.Current.ClientSecret != null)
        {
            Settings.Current.ClientId = null;
            Settings.Current.ClientSecret = null;
            Settings.Save();
        }
    }

    public bool HasClientConfig => !string.IsNullOrWhiteSpace(Client?.ClientId) && !string.IsNullOrWhiteSpace(Client?.ClientSecret);

    GoogleAuthorizationCodeFlow CreateFlow() => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = Client,
        Scopes = Scopes,
        DataStore = _store,
    });

    /// <summary>Loads a saved token from disk (no network, no browser).</summary>
    public async Task TryRestoreAsync()
    {
        if (!HasClientConfig) return;
        try
        {
            var flow = CreateFlow();
            var token = await flow.LoadTokenAsync(UserKey, CancellationToken.None);
            if (token?.RefreshToken == null) return;
            SetCredential(new UserCredential(flow, UserKey, token));
        }
        catch (Exception ex) { Settings.Log("Restore failed: " + ex); }
    }

    /// <summary>Opens the browser for Google sign-in and waits for it to finish.</summary>
    public async Task SignInAsync(CancellationToken ct)
    {
        var flow = CreateFlow();
        var app = new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver());
        var cred = await app.AuthorizeAsync(UserKey, ct);
        SetCredential(cred);
        await RefreshAccountAsync();
    }

    /// <summary>
    /// Asks Google for the comment permission on top of the current sign-in. The current sign-in is only replaced once
    /// Google has answered, so cancelling leaves you signed in as before. (It isn't revoked: revoking a token removes
    /// everything this app was ever allowed, including the new one.)
    /// </summary>
    public async Task AllowCommentsAsync(CancellationToken ct)
    {
        var flow = CreateFlow();
        await _store.DeleteAsync<TokenResponse>(AskingKey);   // an earlier attempt's answer may lack it again
        try
        {
            var asked = await new AuthorizationCodeInstalledApp(flow, new LocalServerCodeReceiver()).AuthorizeAsync(AskingKey, ct);
            await _store.StoreAsync(UserKey, asked.Token);
            SetCredential(new UserCredential(flow, UserKey, asked.Token));
        }
        finally { await _store.DeleteAsync<TokenResponse>(AskingKey); }
        await RefreshAccountAsync();
    }

    void SetCredential(UserCredential cred)
    {
        Api = new YouTubeService(new BaseClientService.Initializer
        {
            HttpClientInitializer = cred,
            ApplicationName = "FluentTube",
        });
        _credential = cred;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    UserCredential? _credential;

    /// <summary>Fetches the signed-in user's channel name and avatar. Signs out if the token was revoked.</summary>
    public async Task RefreshAccountAsync()
    {
        if (Api == null) return;
        try
        {
            var req = Api.Channels.List("snippet");
            req.Mine = true;
            var res = await req.ExecuteAsync();
            var ch = res.Items?.FirstOrDefault();
            Account = new AccountInfo
            {
                Name = ch?.Snippet?.Title ?? "Signed in",
                ChannelId = ch?.Id,
                Avatar = Uri.TryCreate(ch?.Snippet?.Thumbnails?.Default__?.Url, UriKind.Absolute, out var u) ? u : null,
            };
            StateChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (TokenResponseException ex) when (IsRevoked(ex))
        {
            Settings.Log("Token rejected: " + ex.Message);
            await SignOutAsync(revoke: false);
        }
        catch (Exception ex) { Settings.Log("Account fetch failed: " + ex.Message); }
    }

    /// <summary>The sign-in itself is gone, as opposed to Google having a temporary problem.</summary>
    public static bool IsRevoked(TokenResponseException ex) => ex.Error?.Error is "invalid_grant" or "unauthorized_client" or "invalid_client";

    public async Task SignOutAsync(bool revoke = true)
    {
        DataApi.ForgetAccount();
        FeedService.Invalidate();
        RecommendationService.Invalidate();
        if (revoke && _credential != null)
        {
            try { await _credential.RevokeTokenAsync(CancellationToken.None); } catch { }
        }
        await _store.DeleteAsync<TokenResponse>(UserKey);   // keep the client ID/secret so signing back in is one click
        Api?.Dispose();
        Api = null;
        Account = null;
        _credential = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called when an API call fails because the saved sign-in is no longer valid.</summary>
    public void HandleExpired() => _ = SignOutAsync(revoke: false);

#if TESTHOOKS
    /// <summary>A pretend sign-in with the given permissions: its requests go out without credentials, and nothing is stored.</summary>
    public void TestSignIn(string scope)
    {
        var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = new ClientSecrets { ClientId = "test", ClientSecret = "test" },
            Scopes = Scopes,
            DataStore = new Google.Apis.Util.Store.NullDataStore(),
        });
        _credential = new UserCredential(flow, "test", new TokenResponse { AccessToken = "test", Scope = scope, IssuedUtc = DateTime.UtcNow, ExpiresInSeconds = 3600 });
        Api = new YouTubeService(new BaseClientService.Initializer { ApplicationName = "FluentTube" });
        Account = new AccountInfo { Name = "Test" };
        StateChanged?.Invoke(this, EventArgs.Empty);
    }
#endif
}
