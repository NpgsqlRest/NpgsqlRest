namespace NpgsqlRestTests
{
    public static partial class Database
    {
        public static void TsClientResponseShapeTests()
        {
            script.Append("""
create schema if not exists tsclient_test;

create function tsclient_test.shape_raw() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function tsclient_test.shape_raw() is '
tsclient_module=shape
raw
separator ,';

create function tsclient_test.shape_void() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function tsclient_test.shape_void() is '
tsclient_module=shape
@void';

create function tsclient_test.shape_html() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function tsclient_test.shape_html() is '
tsclient_module=shape
@table_format = html';

create function tsclient_test.shape_bytes() returns bytea language sql as $$ select 'abc'::bytea $$;
comment on function tsclient_test.shape_bytes() is '
tsclient_module=shape';

create function tsclient_test.shape_cached() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function tsclient_test.shape_cached() is '
tsclient_module=shape
cached';
""");
        }
    }
}

namespace NpgsqlRestTests.TsClientTests
{
    // What the generated functions return, for endpoints that do not answer with the routine's rows as JSON.
    // https://github.com/NpgsqlRest/NpgsqlRest/issues/36
    [Collection("TestFixture")]
    public class ResponseShapeTests
    {
        private const string Expected = """
const baseUrl = "";

interface ITsclientTestShapeCachedResponse {
    a: number | null;
    b: string | null;
}


/**
* function tsclient_test.shape_bytes()
* returns bytea
* 
* @remarks
* comment on function tsclient_test.shape_bytes is 'tsclient_module=shape
* 
* @returns {Response}
* 
* @see FUNCTION tsclient_test.shape_bytes
*/
export async function tsclientTestShapeBytes() : Promise<Response> {
    const response = await fetch(baseUrl + "/api/tsclient-test/shape-bytes", {
        method: "POST",
    });
    return response;
}

/**
* function tsclient_test.shape_cached()
* returns table(
*     a integer,
*     b text
* )
* 
* @remarks
* comment on function tsclient_test.shape_cached is 'tsclient_module=shape
* cached';
* 
* @returns {ITsclientTestShapeCachedResponse[]}
* 
* @see FUNCTION tsclient_test.shape_cached
*/
export async function tsclientTestShapeCached() : Promise<ITsclientTestShapeCachedResponse[]> {
    const response = await fetch(baseUrl + "/api/tsclient-test/shape-cached", {
        method: "POST",
        headers: {
            "Content-Type": "application/json"
        },
    });
    return await response.json() as ITsclientTestShapeCachedResponse[];
}

/**
* function tsclient_test.shape_cached()
* returns table(
*     a integer,
*     b text
* )
* 
* @remarks
* comment on function tsclient_test.shape_cached is 'tsclient_module=shape
* cached';
* 
* @returns { invalidated: boolean }
* 
* @see FUNCTION tsclient_test.shape_cached
*/
export async function tsclientTestShapeCachedInvalidate() : Promise<{ invalidated: boolean }> {
    const response = await fetch(baseUrl + "/api/tsclient-test/shape-cached/invalidate", {
        method: "POST",
    });
    return await response.json() as { invalidated: boolean };
}

/**
* function tsclient_test.shape_html()
* returns table(
*     a integer,
*     b text
* )
* 
* @remarks
* comment on function tsclient_test.shape_html is 'tsclient_module=shape
* table_format = html';
* 
* @returns {Response}
* 
* @see FUNCTION tsclient_test.shape_html
*/
export async function tsclientTestShapeHtml() : Promise<Response> {
    const response = await fetch(baseUrl + "/api/tsclient-test/shape-html", {
        method: "POST",
    });
    return response;
}

/**
* function tsclient_test.shape_raw()
* returns table(
*     a integer,
*     b text
* )
* 
* @remarks
* comment on function tsclient_test.shape_raw is 'tsclient_module=shape
* raw
* separator ,';
* 
* @returns {string}
* 
* @see FUNCTION tsclient_test.shape_raw
*/
export async function tsclientTestShapeRaw() : Promise<string> {
    const response = await fetch(baseUrl + "/api/tsclient-test/shape-raw", {
        method: "POST",
    });
    return await response.text();
}

/**
* function tsclient_test.shape_void()
* returns table(
*     a integer,
*     b text
* )
* 
* @remarks
* comment on function tsclient_test.shape_void is 'tsclient_module=shape
* void';
* 
* @returns {void}
* 
* @see FUNCTION tsclient_test.shape_void
*/
export async function tsclientTestShapeVoid() : Promise<void> {
    await fetch(baseUrl + "/api/tsclient-test/shape-void", {
        method: "POST",
    });
}


""";

        [Fact]
        public void Test_ResponseShape_GeneratedFile()
        {
            var filePath = Path.Combine(Setup.Program.TsClientOutputPath, "shape.ts");
            File.Exists(filePath).Should().BeTrue($"Expected file at {filePath}");

            var content = File.ReadAllText(filePath);
            content.Should().Be(Expected);
        }
    }
}
