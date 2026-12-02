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

create function dartclient_test.shape_upload(_meta json = null) returns table (a int, b text) language sql as $$ select 1, 'x' $$;
comment on function dartclient_test.shape_upload(json) is '
dartclient_module=dart_shape
upload for file_system
param _meta is upload metadata';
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

Future<http.Response> _sendMultipart(
  http.MultipartRequest multipart, {
  void Function(int loaded, int total)? progress,
}) async {
  if (progress == null) {
    return http.Response.fromStream(await _client.send(multipart));
  }
  final total = multipart.contentLength;
  final bytes = multipart.finalize();
  final request = http.StreamedRequest(multipart.method, multipart.url);
  request.headers.addAll(multipart.headers);
  request.contentLength = total;
  var loaded = 0;
  bytes.listen(
    (chunk) {
      loaded += chunk.length;
      progress(loaded, total);
      request.sink.add(chunk);
    },
    onDone: request.sink.close,
    onError: request.sink.addError,
  );
  return http.Response.fromStream(await _client.send(request));
}

String _query(Map<String, Object?> query) {
  final parts = <String>[];
  query.forEach((key, value) {
    if (value is List) {
      for (final v in value) {
        parts.add(v == null ? '$key=' : '$key=${Uri.encodeQueryComponent(_str(v))}');
      }
    } else if (value == null) {
      parts.add('$key=');
    } else {
      parts.add('$key=${Uri.encodeQueryComponent(_str(value))}');
    }
  });
  return '?${parts.join('&')}';
}

String _str(Object value) =>
    value is DateTime ? value.toIso8601String() : value.toString();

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

class DartclientTestShapeUploadRequest {
  final dynamic meta;

  const DartclientTestShapeUploadRequest({
    this.meta,
  });

  factory DartclientTestShapeUploadRequest.fromJson(Map<String, dynamic> json) {
    return DartclientTestShapeUploadRequest(
      meta: json['meta'],
    );
  }

  Map<String, dynamic> toJson() {
    return {
      if (meta != null) 'meta': meta,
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

/// function dartclient_test.shape_upload(
///     _meta json DEFAULT NULL::json
/// )
/// returns table(
///     a integer,
///     b text
/// )
///
/// comment on function dartclient_test.shape_upload is 'dartclient_module=dart_shape
/// upload for file_system
/// param _meta is upload metadata';
///
/// [files] Multipart files to upload, sent as form field "file".
/// [request] Carries the endpoint parameters.
/// [progress] Optional callback reporting upload progress in bytes.
/// Returns `dynamic`.
///
/// See FUNCTION dartclient_test.shape_upload
Future<dynamic> dartclientTestShapeUpload(
  List<http.MultipartFile> files,
  DartclientTestShapeUploadRequest request, {
  void Function(int loaded, int total)? progress,
}) async {
  final uri = Uri.parse('$baseUrl/api/dartclient-test/shape-upload' + _query({
    if (request.meta != null) 'meta': request.meta,
  }));
  final multipart = http.MultipartRequest('POST', uri);
  multipart.files.addAll(files);
  final response = await _sendMultipart(multipart, progress: progress);
  if (response.statusCode < 200 || response.statusCode >= 300) {
    throw http.ClientException(utf8.decode(response.bodyBytes), uri);
  }
  return jsonDecode(utf8.decode(response.bodyBytes));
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
