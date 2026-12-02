using System.Text.Json.Nodes;
using NpgsqlRestTests.Setup;

namespace NpgsqlRestTests.SqlFileSourceTests;

public static partial class SqlFiles
{
    public static void OpenApiSqlFileResponseTests()
    {
        // One statement, one row
        File.WriteAllText(Path.Combine(Dir, "oas_sf_single.sql"), """
            -- HTTP GET
            -- @single
            select 1 as id, 'a' as name;
            """);

        // Several statements: a single row, a skipped statement, a statement that returns nothing, a set
        File.WriteAllText(Path.Combine(Dir, "oas_sf_multi.sql"), """
            -- HTTP POST
            -- @single
            -- @result thing
            select 1 as id, 'a' as name;
            -- @skip
            select 1;
            -- @result changed
            update sql_describe_test set active = active where false;
            -- @result things
            select 2 as id, 'b' as name;
            """);

        // Several statements with the void annotation: all are run, nothing is returned
        File.WriteAllText(Path.Combine(Dir, "oas_sf_multi_void.sql"), """
            -- HTTP POST
            -- @void
            select 1 as id;
            select 2 as id;
            """);
    }
}

// What the OpenAPI document says an SQL file endpoint answers with, next to what the endpoint answers with.
// https://github.com/NpgsqlRest/NpgsqlRest/issues/36
[Collection("SqlFileSourceFixture")]
public class OpenApiSqlFileResponseTests(SqlFileSourceTestFixture test)
{
    private string Documented(string path, string method)
    {
        File.Exists(test.OpenApiFile).Should().BeTrue($"Expected file at {test.OpenApiFile}");
        var operation = JsonNode.Parse(File.ReadAllText(test.OpenApiFile))!["paths"]?[path]?[method];
        operation.Should().NotBeNull($"{method} {path} should be documented");
        return operation!["responses"]!.ToJsonString();
    }

    private async Task<string> Answered(string path, string method)
    {
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        using var response = await test.Client.SendAsync(request);
        return $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {await response.Content.ReadAsStringAsync()}";
    }

    private const string Thing = """{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"name":{"type":"string"}}}""";

    [Fact]
    public async Task Single_statement_with_single_is_one_object()
    {
        (await Answered("/api/oas-sf-single", "GET")).Should().Be("""200 application/json {"id":1,"name":"a"}""");
        Documented("/api/oas-sf-single", "get").Should().Be(
            """{"200":{"description":"Successful response","content":{"application/json":{"schema":""" + Thing + "}}}}");
    }

    [Fact]
    public async Task Several_statements_are_an_object_with_a_property_for_each()
    {
        (await Answered("/api/oas-sf-multi", "POST")).Should().Be(
            """200 application/json {"thing":{"id":1,"name":"a"},"changed":0,"things":[{"id":2,"name":"b"}]}""");
        Documented("/api/oas-sf-multi", "post").Should().Be(
            """{"200":{"description":"Successful response","content":{"application/json":{"schema":{"type":"object","properties":{"thing":"""
            + Thing + ""","changed":{"type":"integer"},"things":{"type":"array","items":""" + Thing + "}}}}}}}");
    }

    [Fact]
    public async Task Several_statements_with_void_have_no_body()
    {
        (await Answered("/api/oas-sf-multi-void", "POST")).Should().Be("204  ");
        Documented("/api/oas-sf-multi-void", "post").Should().Be("""{"204":{"description":"No content"}}""");
    }
}
