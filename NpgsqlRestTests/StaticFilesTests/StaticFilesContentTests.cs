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

    private async Task<string> GetRange(string path, string range, Action<HttpRequestMessage>? with = null)
    {
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, Url(path));
        request.Headers.TryAddWithoutValidation("Range", range);
        with?.Invoke(request);
        using var response = await client.SendAsync(request);
        return $"{(int)response.StatusCode} [{response.Content.Headers.ContentRange}] {response.Content.Headers.ContentLength} {await response.Content.ReadAsStringAsync()}";
    }

    [Theory]
    [InlineData("bytes=0-6", "206 [bytes 0-6/19] 7 console")]
    [InlineData("bytes=8-10", "206 [bytes 8-10/19] 3 log")]
    [InlineData("bytes=8-", "206 [bytes 8-18/19] 11 log('app');")]
    [InlineData("bytes=-7", "206 [bytes 12-18/19] 7 'app');")]
    [InlineData("bytes=-100", "206 [bytes 0-18/19] 19 console.log('app');")]
    [InlineData("bytes=8-1000", "206 [bytes 8-18/19] 11 log('app');")]
    [InlineData("bytes=0-0", "206 [bytes 0-0/19] 1 c")]
    [InlineData("bytes=18-18", "206 [bytes 18-18/19] 1 ;")]
    public async Task Range_request_is_answered_with_the_part_of_the_file(string range, string expected)
    {
        (await GetRange("/assets/app.js", range)).Should().Be(expected);
    }

    [Theory]
    [InlineData("bytes=19-")]
    [InlineData("bytes=100-200")]
    [InlineData("bytes=-0")]
    public async Task Range_outside_of_the_file_is_416(string range)
    {
        (await GetRange("/assets/app.js", range)).Should().Be("416 [bytes */19] 0 ");
    }

    [Theory]
    [InlineData("bytes=0-2,5-7")] // several ranges
    [InlineData("items=0-2")]     // another unit
    [InlineData("bytes=abc")]     // not a range
    [InlineData("bytes=5-2")]     // the end before the start
    public async Task Range_that_is_not_one_range_of_bytes_is_answered_with_the_whole_file(string range)
    {
        (await GetRange("/assets/app.js", range)).Should().Be("200 [] 19 " + AppJs);
    }

    [Fact]
    public async Task If_range_answers_the_part_only_when_the_file_is_the_same()
    {
        using var client = Client();
        using var first = await client.GetAsync(Url("/assets/app.js"));
        var etag = first.Headers.ETag!.ToString();
        var lastModified = first.Content.Headers.LastModified!.Value;

        (await GetRange("/assets/app.js", "bytes=8-10", r => r.Headers.TryAddWithoutValidation("If-Range", etag)))
            .Should().Be("206 [bytes 8-10/19] 3 log");
        (await GetRange("/assets/app.js", "bytes=8-10", r => r.Headers.TryAddWithoutValidation("If-Range", "\"another\"")))
            .Should().Be("200 [] 19 " + AppJs);
        (await GetRange("/assets/app.js", "bytes=8-10", r => r.Headers.TryAddWithoutValidation("If-Range", lastModified.ToString("R"))))
            .Should().Be("206 [bytes 8-10/19] 3 log");
        (await GetRange("/assets/app.js", "bytes=8-10", r => r.Headers.TryAddWithoutValidation("If-Range", lastModified.AddDays(-1).ToString("R"))))
            .Should().Be("200 [] 19 " + AppJs);
    }

    [Fact]
    public async Task Head_request_with_a_range_is_answered_with_the_headers_of_the_part()
    {
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Head, Url("/assets/app.js"));
        request.Headers.TryAddWithoutValidation("Range", "bytes=8-10");
        using var response = await client.SendAsync(request);

        $"{(int)response.StatusCode} [{response.Content.Headers.ContentRange}] {response.Content.Headers.ContentLength}".Should().Be("206 [bytes 8-10/19] 3");
    }

    [Fact]
    public async Task Range_of_a_large_file_is_answered_byte_for_byte()
    {
        // larger than the buffer the part is copied with
        var bytes = new byte[300_000];
        new Random(7).NextBytes(bytes);
        var path = Path.Combine(test.WebRootPath, "assets", "large.bin");
        File.WriteAllBytes(path, bytes);

        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, Url("/assets/large.bin"));
        request.Headers.TryAddWithoutValidation("Range", "bytes=1000-250999");
        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsByteArrayAsync();

        $"{(int)response.StatusCode} [{response.Content.Headers.ContentRange}] {body.Length}".Should().Be("206 [bytes 1000-250999/300000] 250000");
        body.AsSpan().SequenceEqual(bytes.AsSpan(1000, 250_000)).Should().BeTrue();
    }

    [Fact]
    public async Task Parsed_file_is_answered_whole_and_does_not_offer_ranges()
    {
        using var client = Client();
        using var request = new HttpRequestMessage(HttpMethod.Get, Url("/index.html"));
        request.Headers.TryAddWithoutValidation("Range", "bytes=0-5");
        using var response = await client.SendAsync(request);

        $"{(int)response.StatusCode} [{response.Content.Headers.ContentRange}] [{response.Headers.AcceptRanges}] {await response.Content.ReadAsStringAsync()}"
            .Should().Be("200 [] [] <html><body><div id=\"app\"></div><p>user=null</p></body></html>");
    }

    /// <summary>
    /// The same requests to the static file middleware of ASP.NET Core, on the same file: the answers are the same
    /// (status, Content-Range, Content-Length and the bytes).
    /// The one difference is left out: a range in another unit ("items=0-2") is answered as a range of bytes there, and
    /// with the whole file here, as RFC 9110 says for a unit the server does not know.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("bytes=0-6")]
    [InlineData("bytes=8-")]
    [InlineData("bytes=-7")]
    [InlineData("bytes=-100")]
    [InlineData("bytes=8-1000")]
    [InlineData("bytes=0-0")]
    [InlineData("bytes=18-18")]
    [InlineData("bytes=19-")]
    [InlineData("bytes=100-200")]
    [InlineData("bytes=-0")]
    [InlineData("bytes=0-2,5-7")]
    [InlineData("bytes=abc")]
    [InlineData("bytes=5-2")]
    [InlineData("bytes= 2 - 4 ")]
    [InlineData("BYTES=2-4")]
    public async Task Range_requests_are_answered_as_the_static_files_of_aspnet_core_answer_them(string? range)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder(new Microsoft.AspNetCore.Builder.WebApplicationOptions { WebRootPath = test.WebRootPath });
        Microsoft.AspNetCore.Hosting.HostingAbstractionsWebHostBuilderExtensions.UseUrls(builder.WebHost, "http://127.0.0.1:0");
        await using var reference = builder.Build();
        Microsoft.AspNetCore.Builder.StaticFileExtensions.UseStaticFiles(reference);
        await reference.StartAsync();
        try
        {
            async Task<string> Answer(string address)
            {
                using var client = Client();
                using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(address.TrimEnd('/') + "/assets/app.js"));
                if (range is not null)
                {
                    request.Headers.TryAddWithoutValidation("Range", range);
                }
                using var response = await client.SendAsync(request);
                return $"{(int)response.StatusCode} [{response.Content.Headers.ContentRange}] {response.Content.Headers.ContentLength} {await response.Content.ReadAsStringAsync()}";
            }

            (await Answer(test.SpaAddress)).Should().Be(await Answer(reference.Urls.First()));
        }
        finally
        {
            await reference.StopAsync();
        }
    }
}
