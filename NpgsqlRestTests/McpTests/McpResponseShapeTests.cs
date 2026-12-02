using NpgsqlRestTests.Setup;

namespace NpgsqlRestTests;

public static partial class Database
{
    // Return shapes on which a tool's outputSchema and its structuredContent used to disagree with what the
    // endpoint answers. https://github.com/NpgsqlRest/NpgsqlRest/issues/36
    public static void McpResponseShapeTools()
    {
        script.Append(@"
create schema if not exists mcp;

-- a set with ONE NAMED column: rows are objects, not values
create function mcp.shape_one_column() returns table(val text) language sql as 'select ''a''';
comment on function mcp.shape_one_column() is '
HTTP GET
@mcp A set of rows with one column.';

-- the same with `single`: one row, an object
create function mcp.shape_one_column_single() returns table(val text) language sql as 'select ''a''';
comment on function mcp.shape_one_column_single() is '
HTTP GET
@mcp One row with one column.
single';

-- a set of values with `single`: one value
create function mcp.shape_value_single() returns setof text language sql as 'select ''a''';
comment on function mcp.shape_value_single() is '
HTTP GET
@mcp One value of a set.
single';

-- the `void` annotation on a routine that returns rows: no body
create function mcp.shape_void() returns table(val text) language sql as 'select ''a''';
comment on function mcp.shape_void() is '
HTTP GET
@mcp Runs and returns nothing.
void';

-- a cached tool: its cache invalidation endpoint is not a second tool
create function mcp.shape_cached() returns table(val text) language sql as 'select ''a''';
comment on function mcp.shape_cached() is '
HTTP GET
@mcp A cached set of rows.
cached';
");
    }
}

[Collection("McpPluginFixture")]
public class McpResponseShapeTests(McpPluginTestFixture test)
{
    private async Task<string> CallAsync(string tool)
    {
        var json = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"tools/call\",\"params\":{\"name\":\""
            + tool + "\",\"arguments\":{}}}";
        using var content = new StringContent(json, Encoding.UTF8, "application/json");
        using var response = await test.Client.PostAsync("/mcp", content);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> ToolDefAsync(string tool)
    {
        using var content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json");
        using var response = await test.Client.PostAsync("/mcp", content);
        var tools = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray();
        return tools.First(t => t!["name"]!.GetValue<string>() == tool)!.ToJsonString();
    }

    [Fact]
    public async Task Set_with_one_named_column_is_items_of_objects()
    {
        (await CallAsync("shape_one_column")).Should().Be(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"items\":[{\"val\":\"a\"}]}"}],"isError":false,"structuredContent":{"items":[{"val":"a"}]}}}""");
        (await ToolDefAsync("shape_one_column")).Should().Be(
            """{"name":"shape_one_column","description":"A set of rows with one column.","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true},"outputSchema":{"type":"object","properties":{"items":{"type":"array","items":{"type":"object","properties":{"val":{"type":["string","null"]}}}}}}}""");
    }

    [Fact]
    public async Task Single_row_with_one_named_column_is_the_object_itself()
    {
        (await CallAsync("shape_one_column_single")).Should().Be(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"val\":\"a\"}"}],"isError":false,"structuredContent":{"val":"a"}}}""");
        (await ToolDefAsync("shape_one_column_single")).Should().Be(
            """{"name":"shape_one_column_single","description":"One row with one column.","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true},"outputSchema":{"type":"object","properties":{"val":{"type":["string","null"]}}}}""");
    }

    [Fact]
    public async Task Single_value_of_a_set_is_wrapped_as_value()
    {
        (await CallAsync("shape_value_single")).Should().Be(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"value\":\"a\"}"}],"isError":false,"structuredContent":{"value":"a"}}}""");
        (await ToolDefAsync("shape_value_single")).Should().Be(
            """{"name":"shape_value_single","description":"One value of a set.","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true},"outputSchema":{"type":"object","properties":{"value":{"type":["string","null"]}}}}""");
    }

    [Fact]
    public async Task Void_annotation_has_no_structured_content_and_no_output_schema()
    {
        (await CallAsync("shape_void")).Should().Be(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":""}],"isError":false}}""");
        (await ToolDefAsync("shape_void")).Should().Be(
            """{"name":"shape_void","description":"Runs and returns nothing.","inputSchema":{"type":"object","properties":{}},"annotations":{"readOnlyHint":true}}""");
    }
    [Fact]
    public async Task Cache_invalidation_endpoint_of_a_tool_is_not_a_tool()
    {
        using var content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"tools/list"}""", Encoding.UTF8, "application/json");
        using var response = await test.Client.PostAsync("/mcp", content);
        var names = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["result"]!["tools"]!.AsArray()
            .Select(t => t!["name"]!.GetValue<string>())
            .Where(n => n.StartsWith("shape_cached"))
            .ToArray();
        names.Should().BeEquivalentTo(["shape_cached"]);

        // the tool is the cached endpoint: it answers with the rows
        (await CallAsync("shape_cached")).Should().Be(
            """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"{\"items\":[{\"val\":\"a\"}]}"}],"isError":false,"structuredContent":{"items":[{"val":"a"}]}}}""");

        // and the invalidation endpoint exists and works
        using var invalidate = await test.Client.GetAsync("/api/mcp/shape-cached/invalidate");
        (await invalidate.Content.ReadAsStringAsync()).Should().StartWith("{\"invalidated\":");
    }
}
