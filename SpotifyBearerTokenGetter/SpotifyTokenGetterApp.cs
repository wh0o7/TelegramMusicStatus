using SharedConfig;
using SpotifyAPI.Web;
using SpotifyAPI.Web.Auth;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace SpotifyBearerTokenGetter;

internal sealed class SpotifyTokenGetterApp
{
    // Shared ConfigStore (same source file as the main app): atomic writes + locking.
    private ConfigStore _store = new("./config.json");

    private string? _clientId;
    private string? _clientSecret;
    private EmbedIOAuthServer? _server;
    private int _port;
    private Uri _uri = null!;

    internal async Task RunAsync()
    {
        if (!File.Exists(this._store.FilePath))
        {
            Console.WriteLine(
                "If you have config with ClientId and ClientSecret, write path to config. Or just write N: ");
            var path = Console.ReadLine() ?? string.Empty;
            if (path.ToUpperInvariant() is "N" || !File.Exists(path))
            {
                Console.WriteLine("Input Client Id of your Spotify app: ");
                this._clientId = Console.ReadLine();
                Console.WriteLine("Input Client Secret of your Spotify app: ");
                this._clientSecret = Console.ReadLine();
            }
            else
            {
                this._store = new ConfigStore(path);
                await this.LoadSpotifyApp();
            }
        }
        else
        {
            await this.LoadSpotifyApp();
        }

        if (string.IsNullOrEmpty(this._clientId) || string.IsNullOrEmpty(this._clientSecret))
        {
            Console.WriteLine("Client Id and Client Secret are required. Exiting.");
            return;
        }

        this._port = 5543;
        this._uri = new Uri($"http://127.0.0.1:{this._port}/callback");
        this._server = new EmbedIOAuthServer(this._uri, this._port);
        await this._server.Start();

        this._server.AuthorizationCodeReceived += this.OnAuthorizationCodeReceived;
        this._server.ErrorReceived += this.OnErrorReceived;

        var request = new LoginRequest(this._server.BaseUri, this._clientId,
            LoginRequest.ResponseType.Code)
        {
            Scope = new[] { Scopes.UserReadCurrentlyPlaying }
        };
        BrowserUtil.Open(request.ToUri());
        await Task.Delay(-1);
    }

    private async Task LoadSpotifyApp()
    {
        var doc = await this._store.ReadAsync();
        if (doc["SpotifyApp"] is not JsonObject spotifyApp) return;
        this._clientId = GetString(spotifyApp, "ClientId");
        this._clientSecret = GetString(spotifyApp, "ClientSecret");
    }

    private async Task OnAuthorizationCodeReceived(object sender, AuthorizationCodeResponse response)
    {
        try
        {
            if (this._server is null) return;
            await this._server.Stop();

            var spotifyConfig = SpotifyClientConfig.CreateDefault();
            var tokenResponse = await new OAuthClient(spotifyConfig).RequestToken(
                new AuthorizationCodeTokenRequest(
                    this._clientId!, this._clientSecret!, response.Code,
                    this._uri
                )
            );
            Console.WriteLine($"Success! Your Bearer token is: {tokenResponse.AccessToken}");

            var clientId = this._clientId!;
            var clientSecret = this._clientSecret!;
            if (File.Exists(this._store.FilePath))
            {
                // Same write-mode opt-in as the main app (single-file Docker mounts).
                var existing = await this._store.ReadAsync();
                this._store.AllowInPlaceFallback =
                    existing["AllowNonAtomicConfigWrites"] is JsonValue allow &&
                    allow.TryGetValue<bool>(out var allowed) && allowed;
            }

            await this._store.PatchAsync(config =>
            {
                if (config["SpotifyApp"] is not JsonObject spotifyApp)
                {
                    spotifyApp = new JsonObject();
                    config["SpotifyApp"] = spotifyApp;
                }

                spotifyApp["ClientId"] = clientId;
                spotifyApp["ClientSecret"] = clientSecret;

                if (config["SpotifyAccount"] is not JsonObject account)
                {
                    account = new JsonObject();
                    config["SpotifyAccount"] = account;
                }

                account["BearerToken"] = tokenResponse.AccessToken;
                account["Response"] = JsonSerializer.SerializeToNode(tokenResponse);
            });
            Console.WriteLine("Config successfully saved.");
            Console.Read();
            Environment.Exit(0);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to complete authorization: {ex.Message}");
            Environment.Exit(1);
        }
    }

    private async Task OnErrorReceived(object sender, string error, string? state)
    {
        Console.WriteLine($"Aborting authorization, error received: {error}");
        if (this._server is not null) await this._server.Stop();
        Environment.Exit(1);
    }

    private static string? GetString(JsonObject obj, string key)
    {
        return obj[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    }
}
