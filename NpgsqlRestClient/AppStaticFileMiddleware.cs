using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using NpgsqlRest;
using NpgsqlRest.Auth;

namespace NpgsqlRestClient;

/// <summary>
/// The file that is answered when a GET or HEAD request matches no file and nothing else in the application
/// (StaticFiles:FallbackFilePath). It is what a single-page app with client-side routing needs: its own addresses
/// (/sites/42) exist only in the browser, and a reload or a shared link asks the server for them.
/// </summary>
public sealed class StaticFileFallback(string? file, string? apiPathPrefix = null)
{
    /// <summary>The path of the file in the web root, starting with "/". Null when there is no fallback.</summary>
    public string? File { get; } = Normalize(file);

    /// <summary>
    /// The path that the endpoints of the API are under (NpgsqlRest:UrlPathPrefix, "/api"). An address under it that
    /// is not an endpoint is a mistake in a call of the API, not an address of the application: it stays a 404.
    /// Null when the endpoints have no prefix of their own.
    /// </summary>
    public string? ApiPathPrefix { get; } = Normalize(apiPathPrefix?.Trim().Trim('/'));

    internal static string? Normalize(string? file)
    {
        if (string.IsNullOrWhiteSpace(file))
        {
            return null;
        }
        return string.Concat("/", file.Trim().Replace('\\', '/').TrimStart('/'));
    }

    /// <summary>
    /// True for a path whose last segment has no file extension: /sites/42 and /sites/ are addresses of the
    /// application, /assets/app-123.js is a file that is missing and stays a 404. And so does a path under the
    /// prefix of the API.
    /// </summary>
    public bool IsCandidate(string path)
    {
        var lastSegment = path.AsSpan(path.LastIndexOf('/') + 1);
        if (lastSegment.Contains('.'))
        {
            return false;
        }
        if (ApiPathPrefix is not null
            && path.StartsWith(ApiPathPrefix, StringComparison.OrdinalIgnoreCase)
            && (path.Length == ApiPathPrefix.Length || path[ApiPathPrefix.Length] == '/'))
        {
            return false;
        }
        return true;
    }
}

/// <summary>
/// Response headers for static files by path (StaticFiles:PathHeaders): a list of rules, each with the path patterns
/// it applies to and the headers it sets. Typically Cache-Control: a long life for files with a hash in the name,
/// no-cache for the page that refers to them.
/// </summary>
public sealed class StaticFilePathHeaders
{
    private readonly (string[] Paths, (string Name, string Value)[] Headers)[] _rules;

    /// <summary>Entries that were left out because they cannot be read, for a warning at startup.</summary>
    public List<string> Invalid { get; } = [];

    public int Count => _rules.Length;

    public StaticFilePathHeaders(IEnumerable<(IEnumerable<string>? Paths, IEnumerable<string>? Headers)>? rules)
    {
        List<(string[], (string, string)[])> list = [];
        foreach (var (paths, headers) in rules ?? [])
        {
            var patterns = (paths ?? []).Where(p => string.IsNullOrWhiteSpace(p) is false).Select(p => p.Trim()).ToArray();
            List<(string, string)> parsed = [];
            foreach (var header in headers ?? [])
            {
                // "Name: value" - the value may contain colons itself
                var colon = header?.IndexOf(':') ?? -1;
                var name = colon > 0 ? header![..colon].Trim() : "";
                var value = colon > 0 ? header![(colon + 1)..].Trim() : "";
                if (name.Length == 0 || value.Length == 0 || name.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)) || value.Any(char.IsControl))
                {
                    Invalid.Add(header ?? "null");
                    continue;
                }
                parsed.Add((name, value));
            }
            if (patterns.Length == 0 || parsed.Count == 0)
            {
                if (patterns.Length == 0 && parsed.Count > 0)
                {
                    Invalid.Add("a rule without Paths");
                }
                continue;
            }
            list.Add((patterns, parsed.ToArray()));
        }
        _rules = list.ToArray();
    }

    /// <summary>
    /// Sets the headers of every rule that has a pattern matching the path, in the order of the rules: a later rule
    /// replaces a header that an earlier one has set.
    /// </summary>
    public void Apply(string matchPath, IHeaderDictionary headers)
    {
        for (int i = 0; i < _rules.Length; i++)
        {
            var (paths, values) = _rules[i];
            for (int j = 0; j < paths.Length; j++)
            {
                if (Parser.IsPatternMatch(matchPath, paths[j]))
                {
                    for (int k = 0; k < values.Length; k++)
                    {
                        headers[values[k].Name] = values[k].Value;
                    }
                    break;
                }
            }
        }
    }
}

public class AppStaticFileMiddleware(RequestDelegate next, IWebHostEnvironment hostingEnv, StaticFileFallback? fallback = null, StaticFilePathHeaders? pathHeaders = null)
{
    private readonly StaticFilePathHeaders? _pathHeaders = pathHeaders is { Count: > 0 } ? pathHeaders : null;
    private readonly RequestDelegate _next = next ?? throw new ArgumentNullException(nameof(next));
    private readonly IWebHostEnvironment _hostingEnv = hostingEnv ?? throw new ArgumentNullException(nameof(hostingEnv));
    private readonly StaticFileFallback? _fallback = fallback?.File is null ? null : fallback;
    private readonly string? _fallbackFile = fallback?.File;
    private static readonly FileExtensionContentTypeProvider _fileTypeProvider = new();

    private static string[]? _parsePatterns = default!;
    private static ILogger? _logger = default!;

    // Parsed-file template cache, keyed by the physical file (never by the raw request path, which a client can vary
    // endlessly with "//" or case variants) and bounded in size.
    private static readonly ConcurrentDictionary<string, (byte[] Content, DateTimeOffset LastModified)> _parsedFileCache = new();
    private const int MaxParsedFileCacheEntries = 1000;
    private static bool _cacheParsedFiles = true;
    private static IAntiforgery? _antiforgery;
    private static DefaultResponseParser? _parser;

    private static string[]? _headers;
    private static string[]? _authorizePaths;
    private static string? _unauthorizedRedirectPath;
    private static string? _unauthorizedReturnToQueryParameter;
    private static bool _checkAuthorize = false;
    private static string[] _defaultFileNames = default!;
    
    public static void ConfigureStaticFileMiddleware(
        bool parse,
        string[]? parsePatterns,
        NpgsqlRestAuthenticationOptions options,
        bool cacheParsedFiles,
        string? antiforgeryFieldNameTag,
        string? antiforgeryTokenTag,
        IAntiforgery? antiforgery,
        string[]? headers,
        string[]? authorizePaths,
        string? unauthorizedRedirectPath,
        string? unautorizedReturnToQueryParameter,
        Dictionary<string, string?>? availableClaims,
        Dictionary<string, string?>? availableEnvVars,
        ILogger? logger)
    {
        _parsePatterns = parse == false || parsePatterns == null || parsePatterns.Length == 0 ? null : parsePatterns?.Where(p => !string.IsNullOrEmpty(p)).ToArray();
        if (parse is false || _parsePatterns is null)
        {
            _parser = null;
        }
        else
        {
            _parser = new DefaultResponseParser(options, antiforgeryFieldNameTag, antiforgeryTokenTag, availableClaims, availableEnvVars);
        }

        _antiforgery = antiforgery;
        _logger = logger;
        _cacheParsedFiles = cacheParsedFiles;
        _headers = headers;
        _authorizePaths = authorizePaths;
        _unauthorizedRedirectPath = unauthorizedRedirectPath;
        _unauthorizedReturnToQueryParameter = unautorizedReturnToQueryParameter;
        _checkAuthorize = authorizePaths is not null && authorizePaths.Length > 0;
        if (_checkAuthorize is true)
        {
            var dfo = new DefaultFilesOptions();
            _defaultFileNames = [.. dfo.DefaultFileNames];
        }
    }

    public async Task InvokeAsync(HttpContext context)
    {
        string method = context.Request.Method;
        bool isGet = HttpMethods.IsGet(method);
        if (!isGet && !HttpMethods.IsHead(method))
        {
            await _next(context);
            return;
        }
        PathString path = context.Request.Path; // Cache PathString
        IFileInfo fileInfo = _hostingEnv.WebRootFileProvider.GetFileInfo(path);
        var pathString = path.ToString();
        bool isFallback = false;
        if (!fileInfo.Exists || fileInfo.IsDirectory)
        {
            await _next(context);
            if (_fallbackFile is null)
            {
                return;
            }
            // The fallback file is answered only when everything else had its turn and nothing took the request:
            // no endpoint matched (an endpoint that answers 404 itself keeps its answer) and no other middleware
            // answered. A path with a file extension is a file that is missing, not an address of the application.
            if (context.Response.HasStarted
                || context.Response.StatusCode != StatusCodes.Status404NotFound
                || context.GetEndpoint() is not null
                || _fallback is null
                || _fallback.IsCandidate(pathString) is false)
            {
                return;
            }
            fileInfo = _hostingEnv.WebRootFileProvider.GetFileInfo(_fallbackFile);
            if (!fileInfo.Exists || fileInfo.IsDirectory)
            {
                return;
            }
            isFallback = true;
        }

        // Patterns (AuthorizePaths, ParsePatterns) are matched against the canonical web-root-relative path of the file
        // that was actually found - not the raw request path. The file provider normalizes "//", "\" and similar
        // variants, so matching the raw path let "//protected/page.html" bypass an AuthorizePaths "/protected/*" rule.
        var matchPath = GetMatchPath(fileInfo, pathString, _hostingEnv.WebRootPath);
        if (HasHiddenSegment(matchPath))
        {
            // dot-directories (.git, .svn, .vscode, ...) are never served; dotfiles are already excluded by the provider
            if (isFallback is false)
            {
                await _next(context);
            }
            return;
        }
        long length = fileInfo.Length;
        DateTimeOffset lastModified = fileInfo.LastModified.ToUniversalTime();
        bool isInParsePattern = false;
        // the part of the file that is answered: all of it, unless the request asks for a range
        long rangeStart = 0;
        long rangeLength = length;

        if (_checkAuthorize is true)
        {
            bool isInAuthPattern = false;
            for (int i = 0; i < _authorizePaths?.Length; i++)
            {
                if (Parser.IsPatternMatch(matchPath, _authorizePaths[i]))
                {
                    isInAuthPattern = true;
                    break;
                }
            }
            if (isInAuthPattern is true)
            {
                if (context.User.Identity is not null && context.User.Identity.IsAuthenticated is false)
                {
                    context.Response.Clear();

                    if (string.IsNullOrEmpty(_unauthorizedRedirectPath) is false)
                    {
                        if (string.IsNullOrEmpty(_unauthorizedReturnToQueryParameter) is false)
                        {
                            context.Response.Redirect(new StringBuilder()
                                .Append(_unauthorizedRedirectPath)
                                .Append(_unauthorizedRedirectPath.Contains('?') ? "&" : "?")
                                .Append(_unauthorizedReturnToQueryParameter)
                                .Append('=')
                                .Append(Uri.EscapeDataString(string.Concat(GetOriginalRequestPath(pathString), context.Request.QueryString.ToString())))
                                .ToString());
                        }
                        else
                        {
                            context.Response.Redirect(_unauthorizedRedirectPath);
                        }
                    }
                    else
                    {
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    }
                    return;
                }
            }
        }

        if (isGet)
        {
            for (int i = 0; i < _parsePatterns?.Length; i++)
            {
                if (Parser.IsPatternMatch(matchPath, _parsePatterns[i]))
                {
                    isInParsePattern = true;
                    break;
                }
            }
        }

        AntiforgeryTokenSet? tokenSet = null;
        if (_antiforgery is not null)
        {
            if (matchPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || matchPath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
            {
                tokenSet = _antiforgery.GetAndStoreTokens(context);
            }
        }
        
        string contentType = fileInfo.PhysicalPath != null && _fileTypeProvider.TryGetContentType(fileInfo.PhysicalPath, out var ct)
            ? ct
            : "application/octet-stream";
        context.Response.StatusCode = StatusCodes.Status200OK;
        context.Response.ContentType = contentType;
        // headers by path (StaticFiles:PathHeaders); the headers of parsed files are set after them and win
        _pathHeaders?.Apply(matchPath, context.Response.Headers);

        if (isInParsePattern is false)
        {
            long etagHash = lastModified.ToFileTime() ^ length;
            string etagString = string.Concat("\"", Convert.ToString(etagHash, 16), "\"");

            var ifNoneMatch = context.Request.Headers[HeaderNames.IfNoneMatch];
            if (!string.IsNullOrEmpty(ifNoneMatch) &&
                System.Net.Http.Headers.EntityTagHeaderValue.TryParse(ifNoneMatch, out var clientEtag) &&
                string.Equals(etagString, clientEtag.ToString(), StringComparison.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            var ifModifiedSince = context.Request.Headers[HeaderNames.IfModifiedSince];
            if (!string.IsNullOrEmpty(ifModifiedSince) && DateTimeOffset.TryParse(ifModifiedSince, out var since) && since >= lastModified)
            {
                context.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }
            context.Response.Headers[HeaderNames.LastModified] = lastModified.ToString("R");
            context.Response.Headers[HeaderNames.ETag] = etagString;
            context.Response.Headers[HeaderNames.AcceptRanges] = "bytes";
            // the size of the file, for download progress and for HEAD requests
            context.Response.ContentLength = length;

            // A part of the file (Range: bytes=...): what a browser asks for to seek in a video or an audio file
            // and to resume a download.
            switch (GetRange(context.Request, etagString, lastModified, length, out rangeStart, out rangeLength))
            {
                case RangeResult.Partial:
                    context.Response.StatusCode = StatusCodes.Status206PartialContent;
                    context.Response.Headers[HeaderNames.ContentRange] = string.Concat(
                        "bytes ", rangeStart.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "-", (rangeStart + rangeLength - 1).ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "/", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    context.Response.ContentLength = rangeLength;
                    break;
                case RangeResult.NotSatisfiable:
                    context.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                    context.Response.Headers[HeaderNames.ContentRange] = string.Concat("bytes */", length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    context.Response.ContentLength = 0;
                    context.Response.Headers.Remove(HeaderNames.ContentType);
                    return;
            }
        }
        else
        {
            if (_headers is not null)
            {
                for (int i = 0; i < _headers.Length; i++)
                {
                    if (string.IsNullOrEmpty(_headers[i]))
                    {
                        continue;
                    }
                    var parts = _headers[i].Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length != 2 || string.IsNullOrWhiteSpace(parts[0]) || string.IsNullOrWhiteSpace(parts[1]))
                    {
                        continue;
                    }
                    context.Response.Headers[parts[0]] = parts[1];
                }
            }
        }
        if (isGet)
        {
            try
            {
                byte[] buffer;
                if (_parser is null || isInParsePattern is false)
                {
                    using var fileStream = new FileStream(fileInfo.PhysicalPath!, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192, useAsync: true);
                    if (rangeStart == 0 && rangeLength == length)
                    {
                        await fileStream.CopyToAsync(context.Response.Body, context.RequestAborted);
                        return;
                    }
                    fileStream.Seek(rangeStart, SeekOrigin.Begin);
                    byte[] part = ArrayPool<byte>.Shared.Rent(64 * 1024);
                    try
                    {
                        long left = rangeLength;
                        while (left > 0)
                        {
                            int read = await fileStream.ReadAsync(part.AsMemory(0, (int)Math.Min(part.Length, left)), context.RequestAborted);
                            if (read == 0)
                            {
                                break;
                            }
                            await context.Response.Body.WriteAsync(part.AsMemory(0, read), context.RequestAborted);
                            left -= read;
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(part);
                    }
                    return;
                }

                // Check cache for parsed files
                var cacheKey = fileInfo.PhysicalPath ?? matchPath;
                if (isInParsePattern && _cacheParsedFiles && _parsedFileCache.TryGetValue(cacheKey, out var cached) && cached.LastModified >= lastModified)
                {
                    buffer = cached.Content;
                }
                else
                {
                    // Read file from disk
                    using var fileStream = new FileStream(fileInfo.PhysicalPath!, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 8192, useAsync: true);
                    buffer = new byte[(int)fileInfo.Length];
                    await fileStream.ReadExactlyAsync(buffer, context.RequestAborted);

                    // Cache the file content if enabled
                    if (_cacheParsedFiles && (_parsedFileCache.Count < MaxParsedFileCacheEntries || _parsedFileCache.ContainsKey(cacheKey)))
                    {
                        _parsedFileCache[cacheKey] = (buffer, lastModified);
                    }
                }

                int charCount = Encoding.UTF8.GetCharCount(buffer);
                char[] chars = ArrayPool<char>.Shared.Rent(charCount);
                try
                {
                    Encoding.UTF8.GetChars(buffer, 0, buffer.Length, chars, 0);
                    ReadOnlySpan<char> result = _parser.Parse(new ReadOnlySpan<char>(chars, 0, charCount), context, tokenSet);
                    var writer = PipeWriter.Create(context.Response.Body);
                    try
                    {
                        int maxBytesNeeded = Encoding.UTF8.GetMaxByteCount(result.Length);
                        Memory<byte> memory = writer.GetMemory(maxBytesNeeded);
                        int actualBytesWritten = Encoding.UTF8.GetBytes(result, memory.Span);
                        writer.Advance(actualBytesWritten);
                        context.Response.ContentLength = actualBytesWritten;
                        await writer.FlushAsync(context.RequestAborted);
                    }
                    finally
                    {
                        await writer.CompleteAsync();
                    }
                }
                finally
                {
                    ArrayPool<char>.Shared.Return(chars);
                }
            }
            catch (IOException ex)
            {
                _logger?.LogError(ex, "Failed to serve static file {Path}", path);

                context.Response.Clear();
                if (isFallback)
                {
                    // the rest of the application already had its turn with this request
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    return;
                }
                await _next(context);
                return;
            }
        }

        // HEAD request completes here
    }

    internal enum RangeResult { Whole, Partial, NotSatisfiable }

    /// <summary>
    /// Reads the Range header of a request for a file of the given length. One range of bytes is answered
    /// (bytes=0-99, bytes=100-, bytes=-100). A request for several ranges, another unit, a header that cannot be read
    /// or an If-Range condition that does not hold is answered with the whole file, as the standard allows.
    /// </summary>
    internal static RangeResult GetRange(HttpRequest request, string etag, DateTimeOffset lastModified, long length, out long start, out long rangeLength)
    {
        start = 0;
        rangeLength = length;
        var value = request.Headers[HeaderNames.Range];
        if (value.Count != 1
            || RangeHeaderValue.TryParse(value[0], out var range) is false
            || range is null
            || range.Unit.Equals("bytes", StringComparison.OrdinalIgnoreCase) is false
            || range.Ranges.Count != 1)
        {
            return RangeResult.Whole;
        }

        // If-Range: the range is wanted only if the file is still the one the client has a part of
        var ifRange = request.Headers[HeaderNames.IfRange];
        if (ifRange.Count > 0)
        {
            if (ifRange.Count != 1 || RangeConditionHeaderValue.TryParse(ifRange[0], out var condition) is false || condition is null)
            {
                return RangeResult.Whole;
            }
            if (condition.EntityTag is not null)
            {
                if (condition.EntityTag.IsWeak || string.Equals(condition.EntityTag.Tag.Value, etag, StringComparison.Ordinal) is false)
                {
                    return RangeResult.Whole;
                }
            }
            else if (condition.LastModified is null || lastModified.ToUnixTimeSeconds() > condition.LastModified.Value.ToUnixTimeSeconds())
            {
                return RangeResult.Whole;
            }
        }

        var item = range.Ranges.First();
        long end;
        if (item.From is null)
        {
            // the last N bytes
            var last = item.To ?? 0;
            if (last <= 0 || length == 0)
            {
                return RangeResult.NotSatisfiable;
            }
            start = Math.Max(0, length - last);
            end = length - 1;
        }
        else
        {
            start = item.From.Value;
            if (start >= length)
            {
                start = 0;
                return RangeResult.NotSatisfiable;
            }
            end = item.To is null ? length - 1 : Math.Min(item.To.Value, length - 1);
        }
        rangeLength = end - start + 1;
        return RangeResult.Partial;
    }

    /// <summary>
    /// "/" + the file's path relative to the web root, with "/" separators. Falls back to the request path with
    /// repeated and backward slashes collapsed when the file has no physical path.
    /// </summary>
    internal static string GetMatchPath(IFileInfo fileInfo, string requestPath, string? webRootPath)
    {
        if (fileInfo.PhysicalPath is not null && string.IsNullOrEmpty(webRootPath) is false)
        {
            var relative = Path.GetRelativePath(Path.GetFullPath(webRootPath), Path.GetFullPath(fileInfo.PhysicalPath));
            if (relative.StartsWith("..", StringComparison.Ordinal) is false && Path.IsPathRooted(relative) is false)
            {
                return string.Concat("/", relative.Replace('\\', '/'));
            }
        }
        var normalized = requestPath.Replace('\\', '/');
        while (normalized.Contains("//", StringComparison.Ordinal))
        {
            normalized = normalized.Replace("//", "/", StringComparison.Ordinal);
        }
        return normalized;
    }

    /// <summary>True when any path segment starts with "." (except ".well-known").</summary>
    internal static bool HasHiddenSegment(string matchPath)
    {
        foreach (var segment in matchPath.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment[0] == '.' && string.Equals(segment, ".well-known", StringComparison.OrdinalIgnoreCase) is false)
            {
                return true;
            }
        }
        return false;
    }

    private static string GetOriginalRequestPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Length < 2)
        {
            return path;
        }
        ReadOnlySpan<char> pathSpan = path.AsSpan();
        for (int i = 0; i < _defaultFileNames.Length; i++)
        {
            string defaultFile = _defaultFileNames[i];
            if (pathSpan.EndsWith(defaultFile.AsSpan(), StringComparison.OrdinalIgnoreCase) &&
                pathSpan.Length > defaultFile.Length && pathSpan[^(defaultFile.Length + 1)] == '/')
            {
                return path[..^defaultFile.Length];
            }
        }
        return path;
    }
}