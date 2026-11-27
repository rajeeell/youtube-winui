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

    const string UserKey = "user";
    static readonly string[] Scopes = [YouTubeService.Scope.Youtube];

    readonly ProtectedDataStore _store = new(Path.Combine(Settings.DataDir, "auth"));

    public YouTubeService? Api { get; private set; }
    public AccountInfo? Account { get; private set; }
    public bool IsSignedIn => Api != null;
    public event EventHandler? StateChanged;

    public bool HasClientConfig =>
        !string.IsNullOrWhiteSpace(Settings.Current.ClientId) && !string.IsNullOrWhiteSpace(Settings.Current.ClientSecret);

    GoogleAuthorizationCodeFlow CreateFlow() => new(new GoogleAuthorizationCodeFlow.Initializer
    {
        ClientSecrets = new ClientSecrets { ClientId = Settings.Current.ClientId!.Trim(), ClientSecret = Settings.Current.ClientSecret!.Trim() },
        Scopes = Scopes,
        DataStore = _store,
    });

    /// <summary>Loads a saved token from disk (no network, no browser).</summary>
    public async Task TryRestoreAsync()
    {
        if (!HasClientConfig || !_store.HasAny) return;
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
        catch (TokenResponseException ex)
        {
            Settings.Log("Token rejected: " + ex.Message);
            await SignOutAsync(revoke: false);
        }
        catch (Exception ex) { Settings.Log("Account fetch failed: " + ex.Message); }
    }

    public async Task SignOutAsync(bool revoke = true)
    {
        if (revoke && _credential != null)
        {
            try { await _credential.RevokeTokenAsync(CancellationToken.None); } catch { }
        }
        await _store.ClearAsync();
        Api?.Dispose();
        Api = null;
        Account = null;
        _credential = null;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Called when an API call fails because the saved sign-in is no longer valid.</summary>
    public void HandleExpired() => _ = SignOutAsync(revoke: false);
}
