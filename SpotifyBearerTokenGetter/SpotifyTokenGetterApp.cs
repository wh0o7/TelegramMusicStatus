using SpotifyAPI.Web;
using SpotifyAPI.Web.Auth;
using SpotifyBearerTokenGetter.Config;

namespace SpotifyBearerTokenGetter;

internal sealed class SpotifyTokenGetterApp
{
    private string? _clientId;
    private string? _clientSecret;
    private EmbedIOAuthServer? _server;
    private int _port;
    private Uri _uri = null!;

    internal async Task RunAsync()
    {
        if (!File.Exists(ConfigStore.FilePath))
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
                ConfigStore.FilePath = path;
                this.LoadSpotifyApp();
            }
        }
        else
        {
            this.LoadSpotifyApp();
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

    private void LoadSpotifyApp()
    {
        var spotifyApp = ConfigStore.ReadSpotifyApp();
        this._clientId = spotifyApp?.ClientId;
        this._clientSecret = spotifyApp?.ClientSecret;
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
            ConfigStore.WriteSpotifyTokens(this._clientId!, this._clientSecret!, tokenResponse);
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
}
