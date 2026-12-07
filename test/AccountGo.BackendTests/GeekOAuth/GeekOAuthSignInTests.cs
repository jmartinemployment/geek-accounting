#nullable enable
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Api.Service.GeekOAuth;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace AccountGo.BackendTests.GeekOAuth;

/// <summary>Sign in with Geek @ Your Spot: what is checked on the ID token, with no network.</summary>
public sealed class GeekOAuthSignInTests
{
    private const string Issuer = "https://auth.example/";
    private const string ClientId = "geek-accounting";
    private static readonly GeekOAuthOptions Options = new(
        new Uri(Issuer), ClientId, "secret-secret-secret", new Uri("https://books.example/api/auth/geek/callback"));

    private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "k1" };

    [Fact]
    public async Task A_signed_token_for_this_client_with_the_nonce_signs_the_person_in()
    {
        var attempt = GeekOAuthAttempt.New();
        var signIn = SignIn(Token(attempt.Nonce));

        var identity = await signIn.RedeemAsync("code", attempt, CancellationToken.None);

        Assert.Equal("person-1", identity.Subject);
        Assert.Equal("demo@geekatyourspot.com", identity.Email);
    }

    [Fact]
    public async Task Another_attempts_nonce_is_refused()
    {
        var attempt = GeekOAuthAttempt.New();
        var signIn = SignIn(Token("someone-elses-nonce"));

        var refused = await Assert.ThrowsAsync<GeekOAuthException>(() => signIn.RedeemAsync("code", attempt, CancellationToken.None));
        Assert.Equal("nonce_mismatch", refused.Code);
    }

    [Fact]
    public async Task A_token_for_another_app_or_signed_by_another_key_is_refused()
    {
        var attempt = GeekOAuthAttempt.New();

        var otherApp = await Assert.ThrowsAsync<GeekOAuthException>(() =>
            SignIn(Token(attempt.Nonce, audience: "orderstack-catering")).RedeemAsync("code", attempt, CancellationToken.None));
        Assert.Equal("invalid_token", otherApp.Code);

        var stranger = new RsaSecurityKey(RSA.Create(2048)) { KeyId = "k1" };
        var forged = await Assert.ThrowsAsync<GeekOAuthException>(() =>
            SignIn(Token(attempt.Nonce, key: stranger)).RedeemAsync("code", attempt, CancellationToken.None));
        Assert.Equal("invalid_token", forged.Code);
    }

    [Fact]
    public async Task A_refused_code_exchange_says_so()
    {
        var attempt = GeekOAuthAttempt.New();
        var signIn = SignInWithBody(null);

        var refused = await Assert.ThrowsAsync<GeekOAuthException>(() => signIn.RedeemAsync("code", attempt, CancellationToken.None));
        Assert.Equal("code_refused", refused.Code);
    }

    [Fact]
    public async Task The_authorize_address_carries_the_state_nonce_and_an_S256_challenge()
    {
        var attempt = GeekOAuthAttempt.New();

        var url = await SignIn(null).AuthorizeUrlAsync(attempt, CancellationToken.None);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(url.Query);

        Assert.StartsWith("https://auth.example/connect/authorize?", url.ToString(), StringComparison.Ordinal);
        Assert.Equal(attempt.State, query["state"].ToString());
        Assert.Equal(attempt.Nonce, query["nonce"].ToString());
        Assert.Equal("S256", query["code_challenge_method"].ToString());
        Assert.Equal(attempt.CodeChallenge(), query["code_challenge"].ToString());
        Assert.NotEqual(attempt.CodeVerifier, attempt.CodeChallenge());
        Assert.Equal(ClientId, query["client_id"].ToString());
    }

    [Fact]
    public void Settings_are_all_or_none_and_the_callback_is_this_apps()
    {
        static IConfiguration Config(params (string Key, string Value)[] pairs) =>
            new ConfigurationBuilder().AddInMemoryCollection(pairs.ToDictionary(p => p.Key, p => (string?)p.Value)).Build();

        Assert.Null(GeekOAuthOptions.From(Config()));
        Assert.Throws<InvalidOperationException>(() => GeekOAuthOptions.From(Config(("GEEKOAUTH_ISSUER", Issuer))));
        Assert.Throws<InvalidOperationException>(() => GeekOAuthOptions.From(Config(
            ("GEEKOAUTH_ISSUER", Issuer), ("GEEKOAUTH_CLIENT_ID", ClientId), ("GEEKOAUTH_CLIENT_SECRET", "s"),
            ("GEEKOAUTH_REDIRECT_URI", "https://books.example/somewhere-else"))));
        var options = GeekOAuthOptions.From(Config(
            ("GEEKOAUTH_ISSUER", "https://auth.example"), ("GEEKOAUTH_CLIENT_ID", ClientId), ("GEEKOAUTH_CLIENT_SECRET", "s"),
            ("GEEKOAUTH_REDIRECT_URI", "https://books.example/api/auth/geek/callback")));
        Assert.NotNull(options);
        Assert.Equal(Issuer, options!.Issuer.ToString());
    }

    private string Token(string nonce, string audience = ClientId, SecurityKey? key = null) =>
        new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer,
            Audience = audience,
            Subject = new ClaimsIdentity([
                new Claim("sub", "person-1"),
                new Claim("email", "demo@geekatyourspot.com"),
                new Claim("nonce", nonce),
            ]),
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(key ?? _key, SecurityAlgorithms.RsaSha256),
        });

    private GeekOAuthSignIn SignIn(string? idToken) => SignInWithBody(idToken is null ? null : $$"""{"id_token":"{{idToken}}"}""");

    private GeekOAuthSignIn SignInWithBody(string? tokenResponse)
    {
        var metadata = new OpenIdConnectConfiguration
        {
            Issuer = Issuer,
            AuthorizationEndpoint = Issuer + "connect/authorize",
            TokenEndpoint = Issuer + "connect/token",
        };
        metadata.SigningKeys.Add(_key);
        return new GeekOAuthSignIn(
            Options,
            new Factory(new TokenEndpoint(tokenResponse)),
            NullLogger<GeekOAuthSignIn>.Instance,
            new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata));
    }

    private sealed class TokenEndpoint(string? body) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(Issuer + "connect/token", request.RequestUri!.ToString());
            var form = await request.Content!.ReadAsStringAsync(cancellationToken);
            Assert.Contains("code_verifier=", form, StringComparison.Ordinal);
            Assert.Contains("grant_type=authorization_code", form, StringComparison.Ordinal);
            return body is null
                ? new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("""{"error":"invalid_grant"}""") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
