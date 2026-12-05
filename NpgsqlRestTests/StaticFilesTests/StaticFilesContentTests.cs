namespace NpgsqlRestTests.StaticFilesTests;

/// <summary>
/// How a static file that is served as it is (not parsed) is answered: its length, parts of it (Range requests)
/// and its headers.
/// </summary>
[Collection("StaticFilesFallbackTestFixture")]
public class StaticFilesContentTests(StaticFilesFallbackTestFixture test)
{
    private const string AppJs = StaticFilesFallbackTestFixture.AppJs; // console.log('app'); - 19 bytes

    private static HttpClient Client() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });

    private Uri Url(string path) => new(test.SpaAddress.TrimEnd('/') + path);

    [Fact]
    public async Task File_is_answered_with_its_length()
    {
        using var client = Client();
        using var response = await client.GetAsync(Url("/assets/app.js"), HttpCompletionOption.ResponseHeadersRead);

        response.Content.Headers.ContentLength.Should().Be(19);
        response.Headers.TransferEncodingChunked.Should().NotBe(true);
        (await response.Content.ReadAsStringAsync()).Should().Be(AppJs);
    }

    [Fact]
    public async Task Head_request_is_answered_with_the_length_and_no_body()
    {
        using var client = Client();
        using var response = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, Url("/assets/app.js")));

        $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {response.Content.Headers.ContentLength} {await response.Content.ReadAsStringAsync()}"
            .Should().Be("200 text/javascript 19 ");
    }
}
