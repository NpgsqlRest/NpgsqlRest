namespace NpgsqlRestTests
{
    public static partial class Database
    {
        public static void DartClientResponseShapeTests()
        {
            script.Append("""
create schema if not exists dartclient_test;

create function dartclient_test.shape_raw() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function dartclient_test.shape_raw() is '
dartclient_module=dart_shape
raw
separator ,';

create function dartclient_test.shape_void() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function dartclient_test.shape_void() is '
dartclient_module=dart_shape
@void';

create function dartclient_test.shape_html() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function dartclient_test.shape_html() is '
dartclient_module=dart_shape
@table_format = html';

create function dartclient_test.shape_bytes() returns bytea language sql as $$ select 'abc'::bytea $$;
comment on function dartclient_test.shape_bytes() is '
dartclient_module=dart_shape';

create function dartclient_test.shape_cached() returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function dartclient_test.shape_cached() is '
dartclient_module=dart_shape
cached';
""");
        }
    }
}

namespace NpgsqlRestTests.DartClientTests
{
    // What the generated functions return, for endpoints that do not answer with the routine's rows as JSON.
    // https://github.com/NpgsqlRest/NpgsqlRest/issues/36
    [Collection("TestFixture")]
    public class ResponseShapeTests
    {
        private const string Expected = """
import 'dart:convert';
import 'package:http/http.dart' as http;

String baseUrl = '';

/// Override to inject a custom [http.Client] (e.g. MockClient in tests).
http.Client? httpClient;

http.Client get _client => httpClient ??= http.Client();

Future<http.Response> _send(
  String method,
  Uri uri, {
  Map<String, String>? headers,
  String? body,
}) async {
  final request = http.Request(method, uri);
  if (headers != null) {
    request.headers.addAll(headers);
  }
  if (body != null) {
    request.body = body;
  }
  return http.Response.fromStream(await _client.send(request));
}

class DartclientTestShapeCachedResponse {
  final int? a;
  final String? b;

  const DartclientTestShapeCachedResponse({
    this.a,
    this.b,
  });

  factory DartclientTestShapeCachedResponse.fromJson(Map<String, dynamic> json) {
    return DartclientTestShapeCachedResponse(
      a: (json['a'] as num?)?.toInt(),
      b: json['b'] as String?,
    );
  }

  Map<String, dynamic> toJson() {
    return {
      'a': a,
      'b': b,
    };
  }
}

/// function dartclient_test.shape_bytes()
/// returns bytea
///
/// comment on function dartclient_test.shape_bytes is 'dartclient_module=dart_shape';
///
/// Returns `http.Response`.
///
/// See FUNCTION dartclient_test.shape_bytes
Future<http.Response> dartclientTestShapeBytes() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-bytes');
  final response = await _send('POST', uri);
  return response;
}

/// function dartclient_test.shape_cached()
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_cached is 'dartclient_module=dart_shape
/// cached';
///
/// Returns `List<DartclientTestShapeCachedResponse>`.
///
/// See FUNCTION dartclient_test.shape_cached
Future<List<DartclientTestShapeCachedResponse>> dartclientTestShapeCached() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-cached');
  final response = await _send(
    'POST',
    uri,
    headers: {
      'Content-Type': 'application/json',
    },
  );
  return (jsonDecode(utf8.decode(response.bodyBytes)) as List)
      .map((e) => DartclientTestShapeCachedResponse.fromJson(e as Map<String, dynamic>))
      .toList();
}

/// function dartclient_test.shape_cached()
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_cached is 'dartclient_module=dart_shape
/// cached';
///
/// Returns `Map<String, dynamic>`.
///
/// See FUNCTION dartclient_test.shape_cached
Future<Map<String, dynamic>> dartclientTestShapeCachedInvalidate() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-cached/invalidate');
  final response = await _send('POST', uri);
  return jsonDecode(utf8.decode(response.bodyBytes)) as Map<String, dynamic>;
}

/// function dartclient_test.shape_html()
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_html is 'dartclient_module=dart_shape
/// @table_format = html';
///
/// Returns `http.Response`.
///
/// See FUNCTION dartclient_test.shape_html
Future<http.Response> dartclientTestShapeHtml() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-html');
  final response = await _send('POST', uri);
  return response;
}

/// function dartclient_test.shape_raw()
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_raw is 'dartclient_module=dart_shape
/// raw
/// separator ,';
///
/// Returns `String`.
///
/// See FUNCTION dartclient_test.shape_raw
Future<String> dartclientTestShapeRaw() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-raw');
  final response = await _send('POST', uri);
  return utf8.decode(response.bodyBytes);
}

/// function dartclient_test.shape_void()
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_void is 'dartclient_module=dart_shape
/// @void';
///
/// See FUNCTION dartclient_test.shape_void
Future<void> dartclientTestShapeVoid() async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-void');
  await _send('POST', uri);
}

""";

        [Fact]
        public void Test_ResponseShape_GeneratedFile()
        {
            var filePath = Path.Combine(Setup.Program.DartClientOutputPath, "dart_shape.dart");
            File.Exists(filePath).Should().BeTrue($"Expected file at {filePath}");

            var content = File.ReadAllText(filePath);
            content.Should().Be(Expected);
        }
    }
}
