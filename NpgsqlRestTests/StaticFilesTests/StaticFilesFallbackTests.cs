using NpgsqlRestClient;

namespace NpgsqlRestTests.StaticFilesTests;

/// <summary>
/// StaticFiles:FallbackFilePath: the file answered for a GET or HEAD request that matches no file and nothing else in the
/// application. A single-page app with client-side routing needs it for its own addresses (/sites/42).
/// </summary>
[Collection("StaticFilesFallbackTestFixture")]
public class StaticFilesFallbackTests(StaticFilesFallbackTestFixture test)
{
    private const string Index = "<html><body><div id=\"app\"></div><p>user=null</p></body></html>";

    private static HttpClient Anonymous() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private static async Task<string> Get(string address, string path, HttpClient? client = null)
    {
        var own = client is null;
        client ??= Anonymous();
        try
        {
            using var response = await client.GetAsync(new Uri(address.TrimEnd('/') + path));
            return $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {await response.Content.ReadAsStringAsync()}";
        }
        finally
        {
            if (own)
            {
                client.Dispose();
            }
        }
    }

    [Theory]
    [InlineData("/sites/42")]
    [InlineData("/sites/42/")]
    [InlineData("/sites")]
    [InlineData("/sites/42?tab=map")]
    [InlineData("/docs")] // a directory without a default file
    [InlineData("/apix/42")] // not under the prefix of the API (/api)
    [InlineData("/app/api/42")]
    public async Task Address_of_the_application_is_answered_with_the_fallback_file(string path)
    {
        (await Get(test.SpaAddress, path)).Should().Be("200 text/html " + Index);
    }

    [Fact]
    public async Task Root_and_the_file_itself_are_served_as_before()
    {
        (await Get(test.SpaAddress, "/")).Should().Be("200 text/html " + Index);
        (await Get(test.SpaAddress, "/index.html")).Should().Be("200 text/html " + Index);
        (await Get(test.SpaAddress, "/assets/app.js")).Should().Be("200 text/javascript " + StaticFilesFallbackTestFixture.AppJs);
    }

    [Theory]
    [InlineData("/assets/app-123.js")]
    [InlineData("/favicon.ico")]
    [InlineData("/sites/42.json")]
    [InlineData("/missing.html")]
    public async Task Missing_file_with_an_extension_stays_404(string path)
    {
        (await Get(test.SpaAddress, path)).Should().Be("404  ");
    }

    [Theory]
    [InlineData("/api/not-an-endpoint")]
    [InlineData("/api/sites/42")]
    [InlineData("/api")]
    [InlineData("/api/")]
    [InlineData("/API/Not-An-Endpoint")]
    public async Task Address_under_the_prefix_of_the_api_that_is_not_an_endpoint_stays_404(string path)
    {
        (await Get(test.SpaAddress, path)).Should().Be("404  ");
    }

    [Theory]
    [InlineData("/api", "/api/x", false)]
    [InlineData("/api", "/api", false)]
    [InlineData("/api", "/Api/x/y", false)]
    [InlineData("/api", "/apix", true)]
    [InlineData("/api", "/sites/42", true)]
    [InlineData("api/", "/api/x", false)]
    [InlineData("/api/v1/", "/api/v1/x", false)]
    [InlineData("/api/v1/", "/api/v2/x", true)]
    [InlineData("/", "/api/x", true)]   // endpoints without a prefix of their own: nothing is left out
    [InlineData("", "/api/x", true)]
    [InlineData(null, "/api/x", true)]
    [InlineData("/api", "/sites/app.js", false)] // a file extension
    public void Address_is_a_candidate_for_the_fallback_file(string? apiPathPrefix, string path, bool expected)
    {
        new StaticFileFallback("index.html", apiPathPrefix).IsCandidate(path).Should().Be(expected);
    }

    [Fact]
    public async Task Endpoints_keep_their_answers()
    {
        (await Get(test.SpaAddress, "/api/hello")).Should().Be("200 text/plain hello");
        // an endpoint that answers 404 itself is not replaced by the fallback file
        (await Get(test.SpaAddress, "/api/things/7")).Should().Be("404 application/json \"thing 7 does not exist\"");
        // an endpoint for another method: 405, not the fallback file
        (await Get(test.SpaAddress, "/api/post-only")).Should().Be("405  ");
    }

    [Fact]
    public async Task Request_answered_by_another_middleware_keeps_its_answer()
    {
        (await Get(test.SpaAddress, "/handled-by-middleware")).Should().Be("200 text/plain middleware");
    }

    [Fact]
    public async Task Only_get_and_head_requests_get_the_fallback_file()
    {
        using var client = Anonymous();
        using var post = await client.PostAsync(new Uri(test.SpaAddress.TrimEnd('/') + "/sites/42"), new StringContent(""));
        $"{(int)post.StatusCode} {await post.Content.ReadAsStringAsync()}".Should().Be("404 ");

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, new Uri(test.SpaAddress.TrimEnd('/') + "/sites/42")));
        $"{(int)head.StatusCode} {head.Content.Headers.ContentType?.MediaType} {await head.Content.ReadAsStringAsync()}".Should().Be("200 text/html ");
    }

    [Fact]
    public async Task Fallback_file_behind_authorization_redirects_an_anonymous_user_with_the_requested_address()
    {
        using var client = Anonymous();
        using var response = await client.GetAsync(new Uri(test.ProtectedAddress.TrimEnd('/') + "/dashboard/3?tab=map"));

        response.StatusCode.Should().Be(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().Should().Be("/login.html?return_to=%2Fdashboard%2F3%3Ftab%3Dmap");
    }

    [Fact]
    public async Task Fallback_file_behind_authorization_is_served_and_parsed_for_a_signed_in_user()
    {
        using var client = new HttpClient(new HttpClientHandler { CookieContainer = new System.Net.CookieContainer(), UseCookies = true });
        (await Get(test.ProtectedAddress, "/test-login", client)).Should().Be("200  Logged in");

        (await Get(test.ProtectedAddress, "/dashboard/3", client)).Should().Be("200 text/html <html><body><h1>App for \"TestUser\"</h1></body></html>");
    }

    [Fact]
    public async Task Fallback_file_that_does_not_exist_leaves_the_404()
    {
        (await Get(test.MissingAddress, "/sites/42")).Should().Be("404  ");
        (await Get(test.MissingAddress, "/index.html")).Should().Be("200 text/html " + Index);
    }

    [Theory]
    [InlineData("index.html", "/index.html")]
    [InlineData("/index.html", "/index.html")]
    [InlineData("  app/index.html ", "/app/index.html")]
    [InlineData("app\\index.html", "/app/index.html")]
    [InlineData("", null)]
    [InlineData("   ", null)]
    [InlineData(null, null)]
    public void Fallback_file_setting_is_a_path_in_the_web_root(string? configured, string? expected)
    {
        new StaticFileFallback(configured).File.Should().Be(expected);
    }
}
