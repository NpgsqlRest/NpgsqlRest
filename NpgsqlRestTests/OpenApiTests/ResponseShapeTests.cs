using System.Text.Json.Nodes;

namespace NpgsqlRestTests
{
    public static partial class Database
    {
        public static void OpenApiResponseShapeTests()
        {
            script.Append("""
create function oas_shape_register_thing()
returns table (thing_id int, name text)
language sql
as $$
select 1, 'a';
$$;
comment on function oas_shape_register_thing() is '
@http POST /api/oas-shape/things
@single
Registers a thing.';

create function oas_shape_rows() returns table (thing_id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_rows() is 'HTTP GET';

create function oas_shape_values() returns setof text language sql as $$ select * from (values ('a'), ('b')) t(v) $$;
comment on function oas_shape_values() is 'HTTP GET';

create function oas_shape_single_value() returns setof text language sql as $$ select * from (values ('a'), ('b')) t(v) $$;
comment on function oas_shape_single_value() is '
HTTP GET
@single';

create function oas_shape_one_column() returns table (val text) language sql as $$ select 'a' $$;
comment on function oas_shape_one_column() is 'HTTP GET';

create function oas_shape_void_annotation() returns table (thing_id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_void_annotation() is '
HTTP GET
@void';

create function oas_shape_void() returns void language plpgsql as $$ begin end $$;
comment on function oas_shape_void() is 'HTTP GET';

create function oas_shape_text() returns text language sql as $$ select 'x' $$;
comment on function oas_shape_text() is 'HTTP GET';

create function oas_shape_int() returns int language sql as $$ select 42 $$;
comment on function oas_shape_int() is 'HTTP GET';

create function oas_shape_bool() returns boolean language sql as $$ select true $$;
comment on function oas_shape_bool() is 'HTTP GET';

create function oas_shape_json() returns json language sql as $$ select '[1,2]'::json $$;
comment on function oas_shape_json() is 'HTTP GET';

create function oas_shape_int_array() returns int[] language sql as $$ select array[1,2] $$;
comment on function oas_shape_int_array() is 'HTTP GET';

create function oas_shape_raw() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function oas_shape_raw() is '
HTTP GET
raw
separator ,';

create function oas_shape_bytes() returns bytea language sql as $$ select 'abc'::bytea $$;
comment on function oas_shape_bytes() is 'HTTP GET';

create function oas_shape_record() returns record language sql as $$ select 1, 'a'::text $$;
comment on function oas_shape_record() is 'HTTP GET';

create function oas_shape_json_column() returns table (id int, data json) language sql as $$ select 1, '[1,2]'::json $$;
comment on function oas_shape_json_column() is 'HTTP GET';

create type oas_shape_part as (id int, label text);

create function oas_shape_parts() returns table (id int, parts oas_shape_part[])
language sql as $$ select 1, array[row(10, 'x')::oas_shape_part] $$;
comment on function oas_shape_parts() is 'HTTP GET';

create function oas_shape_part_flat() returns table (code int, part oas_shape_part)
language sql as $$ select 1, row(10, 'x')::oas_shape_part $$;
comment on function oas_shape_part_flat() is 'HTTP GET';

create function oas_shape_part_nested() returns table (code int, part oas_shape_part)
language sql as $$ select 1, row(10, 'x')::oas_shape_part $$;
comment on function oas_shape_part_nested() is '
HTTP GET
nested';

create function oas_shape_html() returns table (id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_html() is '
HTTP GET
@table_format = html';

create function oas_shape_cached() returns table (id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_cached() is '
HTTP GET
cached';

create function oas_shape_proxy() returns void language plpgsql as $$ begin raise exception 'not called'; end $$;
comment on function oas_shape_proxy() is 'HTTP GET
proxy GET /api/oas-shape-text';

create function oas_shape_content_type(_type text) returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function oas_shape_content_type(text) is '
HTTP GET
raw
separator ,
Content-Type: {_type}';

create function oas_shape_login() returns table (name_identifier int, name text) language sql as $$ select 1, 'user' $$;
comment on function oas_shape_login() is '
HTTP POST
login';

create function oas_shape_hidden() returns table (id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_hidden() is '
HTTP GET
cached
openapi hide';

create function oas_shape_tagged() returns table (id int, name text) language sql as $$ select 1, 'a' $$;
comment on function oas_shape_tagged() is '
HTTP GET
cached
openapi tags Things';

create function oas_shape_upload(_meta json = null) returns json language sql as $$ select _meta $$;
comment on function oas_shape_upload(json) is '
upload for file_system
param _meta is upload metadata';

create function oas_shape_null_value() returns text language sql as $$ select null::text $$;
comment on function oas_shape_null_value() is '
HTTP GET
response_null_handling no_content';

create function oas_shape_no_row() returns table (id int, name text) language sql as $$ select 1, 'a' where false $$;
comment on function oas_shape_no_row() is '
HTTP GET
@single
response_null_handling no_content';

create function oas_shape_raw_array() returns int[] language sql as $$ select array[1,2] $$;
comment on function oas_shape_raw_array() is '
HTTP GET
raw';
""");
        }
    }
}

namespace NpgsqlRestTests.OpenApiTests
{
    // What the OpenAPI document says an endpoint answers with, next to what the endpoint answers with.
    // https://github.com/NpgsqlRest/NpgsqlRest/issues/36
    [Collection("TestFixture")]
    public class ResponseShapeTests(TestFixture test)
    {
        private static readonly Lazy<JsonNode> Document = new(() =>
        {
            var filePath = Path.Combine(Setup.Program.OpenApiOutputPath, "openapi.json");
            File.Exists(filePath).Should().BeTrue($"Expected file at {filePath}");
            return JsonNode.Parse(File.ReadAllText(filePath))!;
        });

        /// <summary>The "responses" of an operation in the document.</summary>
        private static string Documented(string path, string method = "get")
        {
            var operation = Document.Value["paths"]?[path]?[method];
            operation.Should().NotBeNull($"{method} {path} should be documented");
            return operation!["responses"]!.ToJsonString();
        }

        /// <summary>What the endpoint answers with: status, content type and body.</summary>
        private async Task<string> Answered(string path, string method = "GET")
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), path);
            using var response = await test.Client.SendAsync(request);
            return $"{(int)response.StatusCode} {response.Content.Headers.ContentType?.MediaType} {await response.Content.ReadAsStringAsync()}";
        }

        private const string ThingProperties = """{"thingId":{"type":"integer","format":"int32"},"name":{"type":"string"}}""";

        private static string Ok(string contentType, string schema) =>
            "{\"200\":{\"description\":\"Successful response\",\"content\":{\"" + contentType + "\":{\"schema\":" + schema + "}}}}";

        private const string NoContent = """{"204":{"description":"No content"}}""";

        [Fact]
        public async Task Single_on_a_set_of_rows_is_one_object()
        {
            (await Answered("/api/oas-shape/things", "POST")).Should().Be("""200 application/json {"thingId":1,"name":"a"}""");
            Documented("/api/oas-shape/things", "post").Should().Be(
                Ok("application/json", """{"type":"object","properties":""" + ThingProperties + "}"));
        }

        [Fact]
        public async Task Set_of_rows_is_an_array_of_objects()
        {
            (await Answered("/api/oas-shape-rows")).Should().Be("""200 application/json [{"thingId":1,"name":"a"}]""");
            Documented("/api/oas-shape-rows").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":""" + ThingProperties + "}}"));
        }

        [Fact]
        public async Task Set_of_values_is_an_array_of_values()
        {
            (await Answered("/api/oas-shape-values")).Should().Be("""200 application/json ["a","b"]""");
            Documented("/api/oas-shape-values").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"string"}}"""));
        }

        [Fact]
        public async Task Single_on_a_set_of_values_is_one_value()
        {
            (await Answered("/api/oas-shape-single-value")).Should().Be("""200 application/json "a" """.TrimEnd());
            Documented("/api/oas-shape-single-value").Should().Be(Ok("application/json", """{"type":"string"}"""));
        }

        [Fact]
        public async Task Set_with_one_named_column_is_an_array_of_objects()
        {
            (await Answered("/api/oas-shape-one-column")).Should().Be("""200 application/json [{"val":"a"}]""");
            Documented("/api/oas-shape-one-column").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"val":{"type":"string"}}}}"""));
        }

        [Fact]
        public async Task Void_annotation_has_no_body()
        {
            (await Answered("/api/oas-shape-void-annotation")).Should().Be("204  ");
            Documented("/api/oas-shape-void-annotation").Should().Be(NoContent);
        }

        [Fact]
        public async Task Routine_that_returns_nothing_has_no_body()
        {
            (await Answered("/api/oas-shape-void")).Should().Be("204  ");
            Documented("/api/oas-shape-void").Should().Be(NoContent);
        }

        [Fact]
        public async Task Text_value_is_plain_text()
        {
            (await Answered("/api/oas-shape-text")).Should().Be("200 text/plain x");
            Documented("/api/oas-shape-text").Should().Be(Ok("text/plain", """{"type":"string"}"""));
        }

        [Fact]
        public async Task Number_value_is_plain_text()
        {
            (await Answered("/api/oas-shape-int")).Should().Be("200 text/plain 42");
            Documented("/api/oas-shape-int").Should().Be(Ok("text/plain", """{"type":"integer","format":"int32"}"""));
        }

        [Fact]
        public async Task Boolean_value_is_plain_text_t_or_f()
        {
            (await Answered("/api/oas-shape-bool")).Should().Be("200 text/plain t");
            Documented("/api/oas-shape-bool").Should().Be(Ok("text/plain", """{"type":"string","enum":["t","f"]}"""));
        }

        [Fact]
        public async Task Json_value_is_any_json()
        {
            (await Answered("/api/oas-shape-json")).Should().Be("200 application/json [1,2]");
            Documented("/api/oas-shape-json").Should().Be(Ok("application/json", "{}"));
        }

        [Fact]
        public async Task Array_value_is_a_json_array()
        {
            (await Answered("/api/oas-shape-int-array")).Should().Be("200 application/json [1,2]");
            Documented("/api/oas-shape-int-array").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"integer","format":"int32"}}"""));
        }

        [Fact]
        public async Task Raw_is_text_and_not_an_array()
        {
            (await Answered("/api/oas-shape-raw")).Should().Be("""200 text/plain 1,"x" """.TrimEnd());
            Documented("/api/oas-shape-raw").Should().Be(Ok("text/plain", """{"type":"string"}"""));
        }

        [Fact]
        public async Task Bytea_value_is_bytes()
        {
            (await Answered("/api/oas-shape-bytes")).Should().Be("200 application/octet-stream abc");
            Documented("/api/oas-shape-bytes").Should().Be(
                Ok("application/octet-stream", """{"type":"string","format":"binary"}"""));
        }

        [Fact]
        public async Task Record_without_columns_is_an_array_of_texts()
        {
            (await Answered("/api/oas-shape-record")).Should().Be("""200 application/json ["1","a"]""");
            Documented("/api/oas-shape-record").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"string"}}"""));
        }

        [Fact]
        public async Task Json_column_is_any_json()
        {
            (await Answered("/api/oas-shape-json-column")).Should().Be("""200 application/json [{"id":1,"data":[1,2]}]""");
            Documented("/api/oas-shape-json-column").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"data":{}}}}"""));
        }

        [Fact]
        public async Task Array_of_composite_values_is_an_array_of_objects()
        {
            (await Answered("/api/oas-shape-parts")).Should().Be("""200 application/json [{"id":1,"parts":[{"id":10,"label":"x"}]}]""");
            Documented("/api/oas-shape-parts").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"parts":{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"label":{"type":"string"}}}}}}}"""));
        }

        [Fact]
        public async Task Composite_value_is_its_fields_in_the_row()
        {
            (await Answered("/api/oas-shape-part-flat")).Should().Be("""200 application/json [{"code":1,"id":10,"label":"x"}]""");
            Documented("/api/oas-shape-part-flat").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"code":{"type":"integer","format":"int32"},"id":{"type":"integer","format":"int32"},"label":{"type":"string"}}}}"""));
        }

        [Fact]
        public async Task Nested_composite_value_is_an_object_in_the_row()
        {
            (await Answered("/api/oas-shape-part-nested")).Should().Be("""200 application/json [{"code":1,"part":{"id":10,"label":"x"}}]""");
            Documented("/api/oas-shape-part-nested").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"code":{"type":"integer","format":"int32"},"part":{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"label":{"type":"string"}}}}}}"""));
        }

        [Fact]
        public async Task Table_format_is_the_content_type_of_the_format()
        {
            (await Answered("/api/oas-shape-html")).Should().StartWith("200 text/html ");
            Documented("/api/oas-shape-html").Should().Be(Ok("text/html; charset=utf-8", """{"type":"string"}"""));
        }

        [Fact]
        public async Task Cache_invalidation_endpoint_says_whether_it_removed_something()
        {
            (await Answered("/api/oas-shape-cached/invalidate")).Should().Be("""200 application/json {"invalidated":false}""");
            Documented("/api/oas-shape-cached/invalidate").Should().Be(
                """{"200":{"description":"Whether a cached response was removed","content":{"application/json":{"schema":{"type":"object","properties":{"invalidated":{"type":"boolean"}}}}}}}""");
            // the cached endpoint itself answers with the routine's rows
            Documented("/api/oas-shape-cached").Should().Be(
                Ok("application/json", """{"type":"array","items":{"type":"object","properties":{"id":{"type":"integer","format":"int32"},"name":{"type":"string"}}}}"""));
        }

        [Fact]
        public async Task Proxy_of_a_routine_that_returns_nothing_is_the_upstream_response()
        {
            (await Answered("/api/oas-shape-proxy")).Should().Be("200 text/plain x");
            Documented("/api/oas-shape-proxy").Should().Be(
                """{"200":{"description":"The response of the upstream service","content":{"*/*":{}}}}""");
        }

        [Fact]
        public async Task Content_type_from_a_parameter_is_not_known_in_advance()
        {
            (await Answered("/api/oas-shape-content-type?type=text/csv")).Should().Be("""200 text/csv 1,"x" """.TrimEnd());
            Documented("/api/oas-shape-content-type").Should().Be(
                """{"200":{"description":"Successful response","content":{"*/*":{"schema":{"type":"string"}}}}}""");
        }

        [Fact]
        public void Login_body_depends_on_the_authentication_scheme()
        {
            Documented("/api/oas-shape-login", "post").Should().Be(
                """{"200":{"description":"Signed in. The body depends on the authentication scheme","content":{"*/*":{}}}}""");
        }

        [Fact]
        public void Invalidation_endpoint_of_a_hidden_endpoint_is_hidden_too()
        {
            Document.Value["paths"]!["/api/oas-shape-hidden"].Should().BeNull();
            Document.Value["paths"]!["/api/oas-shape-hidden/invalidate"].Should().BeNull();
        }

        [Fact]
        public void Invalidation_endpoint_has_the_tags_of_its_endpoint()
        {
            Document.Value["paths"]!["/api/oas-shape-tagged"]!["get"]!["tags"]!.ToJsonString().Should().Be("""["Things"]""");
            Document.Value["paths"]!["/api/oas-shape-tagged/invalidate"]!["get"]!["tags"]!.ToJsonString().Should().Be("""["Things"]""");
        }

        [Fact]
        public void Upload_endpoint_takes_its_files_as_multipart_form_data()
        {
            Document.Value["paths"]!["/api/oas-shape-upload"]!["post"]!["requestBody"]!.ToJsonString().Should().Be(
                """{"required":true,"content":{"multipart/form-data":{"schema":{"type":"object","properties":{"file":{"type":"array","items":{"type":"string","format":"binary"}}}}}}}""");
            // it answers with what its routine returns: here a json value
            Documented("/api/oas-shape-upload", "post").Should().Be(Ok("application/json", "{}"));
        }

        [Fact]
        public async Task Null_value_that_is_answered_with_204_has_both_responses()
        {
            (await Answered("/api/oas-shape-null-value")).Should().Be("204 text/plain ");
            Documented("/api/oas-shape-null-value").Should().Be(
                """{"200":{"description":"Successful response","content":{"text/plain":{"schema":{"type":"string"}}}},"204":{"description":"No content: there is no value (NULL, or no row)"}}""");
        }

        [Fact]
        public async Task Single_without_a_row_that_is_answered_with_204_has_both_responses()
        {
            (await Answered("/api/oas-shape-no-row")).Should().Be("204 application/json ");
            Documented("/api/oas-shape-no-row").Should().Be(
                """{"200":{"description":"Successful response","content":{"application/json":{"schema":{"type":"object","properties":""" + ThingProperties.Replace("thingId", "id") + """}}}},"204":{"description":"No content: there is no value (NULL, or no row)"}}""");
        }

        [Fact]
        public async Task Raw_array_value_is_text_and_not_a_json_array()
        {
            (await Answered("/api/oas-shape-raw-array")).Should().Be("200 text/plain {1,2}");
            Documented("/api/oas-shape-raw-array").Should().Be(Ok("text/plain", """{"type":"string"}"""));
        }
    }
}
