using NpgsqlRestClient;

namespace NpgsqlRestTests.StaticFilesTests;

/// <summary>
/// StaticFiles:PathHeaders: response headers for static files by path. The rules of the application under test:
/// /assets/** -> Cache-Control: public, max-age=31536000, immutable
/// *.js, *.css -> X-Kind: script-or-style
/// /assets/override.js -> Cache-Control: no-cache
/// *.html -> Cache-Control: max-age=60 and X-Page: yes
/// </summary>
[Collection("StaticFilesFallbackTestFixture")]
public class StaticFilesPathHeadersTests(StaticFilesFallbackTestFixture test)
{
    private static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private static string Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : "";

    private async Task<string> Headers(string address, string path, Action<HttpRequestMessage>? with = null)
    {
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address.TrimEnd('/') + path));
        with?.Invoke(request);
        using var response = await client.SendAsync(request);
        return $"{(int)response.StatusCode} cache-control=[{Header(response, "Cache-Control")}] x-kind=[{Header(response, "X-Kind")}] x-page=[{Header(response, "X-Page")}]";
    }

    [Fact]
    public async Task File_gets_the_headers_of_every_rule_that_matches_its_path()
    {
        (await Headers(test.SpaAddress, "/assets/app.js"))
            .Should().Be("200 cache-control=[public, max-age=31536000, immutable] x-kind=[script-or-style] x-page=[]");
    }

    [Fact]
    public async Task Later_rule_replaces_a_header_of_an_earlier_rule()
    {
        (await Headers(test.SpaAddress, "/assets/override.js"))
            .Should().Be("200 cache-control=[no-cache] x-kind=[script-or-style] x-page=[]");
    }

    [Fact]
    public async Task File_that_matches_no_rule_gets_no_headers()
    {
        (await Headers(test.SpaAddress, "/robots.txt")).Should().Be("200 cache-control=[] x-kind=[] x-page=[]");
    }

    [Fact]
    public async Task Not_modified_answer_has_the_headers_too()
    {
        using var client = Client();
        using var first = await client.GetAsync(new Uri(test.SpaAddress.TrimEnd('/') + "/assets/app.js"));
        var etag = first.Headers.ETag!.ToString();

        (await Headers(test.SpaAddress, "/assets/app.js", r => r.Headers.TryAddWithoutValidation("If-None-Match", etag)))
            .Should().Be("304 cache-control=[public, max-age=31536000, immutable] x-kind=[script-or-style] x-page=[]");
    }

    [Fact]
    public async Task Part_of_a_file_has_the_headers_too()
    {
        (await Headers(test.SpaAddress, "/assets/app.js", r => r.Headers.TryAddWithoutValidation("Range", "bytes=0-3")))
            .Should().Be("206 cache-control=[public, max-age=31536000, immutable] x-kind=[script-or-style] x-page=[]");
    }

    [Fact]
    public async Task Parsed_file_gets_the_headers_and_its_own_headers_after_them()
    {
        // index.html is parsed: ParseContentOptions.Headers (Cache-Control: no-store, no-cache, must-revalidate) replace
        // the rule's Cache-Control (the test client lists the directives in its own order)
        (await Headers(test.SpaAddress, "/index.html"))
            .Should().Be("200 cache-control=[no-store, must-revalidate, no-cache] x-kind=[] x-page=[yes]");
    }

    [Fact]
    public async Task Fallback_file_gets_the_headers_of_the_file_and_not_of_the_requested_address()
    {
        // /assets/42 is not a file: the fallback file (index.html) is answered, with the headers of *.html
        (await Headers(test.SpaAddress, "/assets/42"))
            .Should().Be("200 cache-control=[no-store, must-revalidate, no-cache] x-kind=[] x-page=[yes]");
    }

    [Fact]
    public async Task Application_without_rules_sets_no_headers()
    {
        (await Headers(test.MissingAddress, "/assets/app.js")).Should().Be("200 cache-control=[] x-kind=[] x-page=[]");
    }

    [Fact]
    public void Header_value_may_contain_colons_and_rules_that_cannot_be_read_are_left_out()
    {
        var rules = new StaticFilePathHeaders(
        [
            (["/a/*"], ["Link: <https://example.com/x>; rel=preload", "no colon", ": no name", "No-Value:", "Bad Name: x"]),
            ([], ["Cache-Control: no-cache"]),
            (["/b/*"], []),
            (null, null),
        ]);

        rules.Count.Should().Be(1);
        rules.Invalid.Should().BeEquivalentTo(["no colon", ": no name", "No-Value:", "Bad Name: x", "a rule without Paths"]);

        var headers = new Microsoft.AspNetCore.Http.HeaderDictionary();
        rules.Apply("/a/file.js", headers);
        headers["Link"].ToString().Should().Be("<https://example.com/x>; rel=preload");
        headers.Count.Should().Be(1);
    }
}
