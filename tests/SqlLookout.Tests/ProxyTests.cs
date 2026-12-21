using System.Net;
using System.Security.Cryptography.X509Certificates;
using SqlLookout.Web;

namespace SqlLookout.Tests;

/// <summary>Running behind a reverse proxy on the same machine, such as IIS with ARR.</summary>
public class ProxyTests : IAsyncLifetime
{
    private const string PublicHost = "sqllookout.example.com";
    private WebFixture _web = null!;

    public async Task InitializeAsync() => _web = await WebFixture.StartAsync();
    public async Task DisposeAsync() => await _web.DisposeAsync();

    private async Task<HttpResponseMessage> SendAsync(string path, string? forwardedFor = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", "https");
        request.Headers.TryAddWithoutValidation("X-Forwarded-Host", PublicHost);
        if (forwardedFor is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", forwardedFor);
        return await _web.Client.SendAsync(request);
    }

    [Fact]
    public async Task Sign_in_redirect_keeps_the_address_the_browser_used()
    {
        await _web.SignInAsAdminAsync();
        _web.ForgetCookies();
        _web.RemoteAddress = IPAddress.Loopback;

        var home = await SendAsync("/", "10.1.2.3");

        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.StartsWith("/login?ReturnUrl=", home.Headers.Location!.ToString()); // relative, so the browser stays on the address it used
    }

    [Fact]
    public async Task Forwarded_headers_from_another_machine_are_ignored()
    {
        await _web.SignInAsAdminAsync();
        _web.ForgetCookies();
        _web.RemoteAddress = IPAddress.Parse("10.9.9.9");

        var home = await SendAsync("/", "127.0.0.1");

        Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
        Assert.DoesNotContain(PublicHost, home.Headers.Location!.ToString());
    }

    [Fact]
    public async Task First_time_setup_through_the_proxy_is_refused_for_a_remote_client()
    {
        _web.RemoteAddress = IPAddress.Loopback;

        var remote = await SendAsync("/setup", "10.1.2.3");
        Assert.Equal(HttpStatusCode.Forbidden, remote.StatusCode);

        // A client that sends its own X-Forwarded-For gets the proxy's entry added last; only that one is believed.
        var spoofed = await SendAsync("/setup", "127.0.0.1, 10.1.2.3");
        Assert.Equal(HttpStatusCode.Forbidden, spoofed.StatusCode);

        // ARR can send the address with the client's port.
        var withPort = await SendAsync("/setup", "10.1.2.3:54321");
        Assert.Equal(HttpStatusCode.Forbidden, withPort.StatusCode);

        var local = await SendAsync("/setup", "127.0.0.1");
        Assert.Equal(HttpStatusCode.OK, local.StatusCode);
    }

    /// <summary>
    /// A real browser throws away a Secure cookie on an http page. Signing in has to work whatever the proxy says about
    /// the scheme: a fixed or missing X-Forwarded-Proto once made every sign-in fail with "this form has expired".
    /// </summary>
    [Theory]
    [InlineData("http", "http", "10.1.2.3")]
    [InlineData("http", "https", "10.1.2.3")]
    [InlineData("http", null, "10.1.2.3")]
    [InlineData("http", null, null)]
    [InlineData("http", "http", "not an address")]
    [InlineData("https", "https", "10.1.2.3")]
    [InlineData("https", "http", "10.1.2.3")]
    [InlineData("https", null, null)]
    public async Task Sign_in_works_in_a_browser_whatever_the_proxy_says(string pageScheme, string? claimedScheme, string? client)
    {
        await _web.SignInAsAdminAsync();
        _web.RemoteAddress = IPAddress.Loopback;
        foreach (var sendsOrigin in new[] { true, false })
        {
            var jar = new Dictionary<string, string>();

            async Task<HttpResponseMessage> BrowseAsync(HttpMethod method, string path, HttpContent? form = null)
            {
                using var http = new HttpMessageInvoker(_web.NewHandler());
                var request = new HttpRequestMessage(method, "https://localhost" + path) { Content = form };
                if (claimedScheme is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", claimedScheme);
                if (client is not null) request.Headers.TryAddWithoutValidation("X-Forwarded-For", client);
                if (jar.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", jar.Select(c => $"{c.Key}={c.Value}")));
                if (method == HttpMethod.Post) request.Headers.TryAddWithoutValidation(sendsOrigin ? "Origin" : "Referer", $"{pageScheme}://{PublicHost}" + (sendsOrigin ? "" : path));
                var response = await http.SendAsync(request, CancellationToken.None);
                foreach (var cookie in response.Headers.TryGetValues("Set-Cookie", out var set) ? set : [])
                {
                    var secure = cookie.Contains("; secure", StringComparison.OrdinalIgnoreCase);
                    if (secure && pageScheme == "http") continue;
                    var pair = cookie.Split(';')[0].Split('=', 2);
                    if (pair[0].StartsWith("__Host-", StringComparison.Ordinal) && !(secure && cookie.Contains("path=/;"))) continue;
                    jar[pair[0]] = pair[1];
                }
                return response;
            }

            var token = System.Text.RegularExpressions.Regex.Match(await (await BrowseAsync(HttpMethod.Get, "/login")).Content.ReadAsStringAsync(),
                "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
            var signIn = await BrowseAsync(HttpMethod.Post, "/login", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token, ["username"] = "admin", ["password"] = "a-long-enough-password", ["returnUrl"] = "/",
            }));

            Assert.Equal(HttpStatusCode.Redirect, signIn.StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await BrowseAsync(HttpMethod.Get, "/")).StatusCode);
            // On https the sign-in cookie must stay Secure, even when the proxy says http.
            Assert.Contains(jar.Keys, name => name == (pageScheme == "https" ? "__Host-sqllookout.auth" : "sqllookout-http.auth"));
        }
    }

    [Fact]
    public async Task A_form_without_its_cookie_is_refused_and_the_page_says_so()
    {
        await _web.SignInAsAdminAsync();
        _web.ForgetCookies();
        var page = await _web.GetAsync("/login");
        var token = System.Text.RegularExpressions.Regex.Match(page.Body, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value;
        var fields = new[] { ("__RequestVerificationToken", token), ("username", "admin"), ("password", "a-long-enough-password") };

        _web.ForgetCookies();
        var missing = await _web.PostRawAsync("/login", fields);
        Assert.Equal(HttpStatusCode.BadRequest, missing.Status);
        Assert.Contains("did not send back the cookie", missing.Body);
        Assert.Contains("cookie missing", missing.Body);

        // Another browser's cookie does not fit this form.
        await _web.GetAsync("/login");
        var foreign = await _web.PostRawAsync("/login", fields);
        Assert.Equal(HttpStatusCode.BadRequest, foreign.Status);
        Assert.Contains("cookie received", foreign.Body);
    }

    [Fact]
    public async Task Mcp_key_page_shows_the_public_address()
    {
        await _web.SignInAsAdminAsync();
        _web.RemoteAddress = IPAddress.Loopback;

        var page = await SendAsync("/settings/mcp", "10.1.2.3");

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains($"https://{PublicHost}/mcp", await page.Content.ReadAsStringAsync());
    }
}

public class CertificatePublicCopyTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"sqllookout-cert-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    [Fact]
    public void Self_signed_certificate_leaves_its_public_half_as_cert_cer()
    {
        using var first = CertificateProvider.LoadOrCreate(_dir, new FakeSecretProtector(), null, null, out _);
        var cer = Path.Combine(_dir, "cert.cer");

        Assert.True(File.Exists(cer));
        using var copy = X509CertificateLoader.LoadCertificateFromFile(cer);
        Assert.Equal(first.Thumbprint, copy.Thumbprint);
        Assert.False(copy.HasPrivateKey);
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(cer));

        // A later start with the same certificate leaves the file as it is; a lost file comes back.
        var written = File.GetLastWriteTimeUtc(cer);
        using (CertificateProvider.LoadOrCreate(_dir, new FakeSecretProtector(), null, null, out _)) { }
        Assert.Equal(written, File.GetLastWriteTimeUtc(cer));
        File.Delete(cer);
        using var again = CertificateProvider.LoadOrCreate(_dir, new FakeSecretProtector(), null, null, out _);
        Assert.Equal(first.Thumbprint, again.Thumbprint);
        Assert.True(File.Exists(cer));
    }
}
