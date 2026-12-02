using Npgsql;
using NpgsqlRest.Defaults;
using System.Collections.Frozen;
using System.Text;
using NpgsqlRest.HttpClientType;
using NpgsqlRest.UploadHandlers;

namespace NpgsqlRest;

using Metadata = (
    List<NpgsqlRestMetadataEntry> entries,
    FrozenDictionary<string, NpgsqlRestMetadataEntry> overloads,
    bool hasStreamingEvents);

public class NpgsqlRestMetadataEntry
{
    internal NpgsqlRestMetadataEntry(RoutineEndpoint endpoint, IRoutineSourceParameterFormatter formatter, string key)
    {
        Endpoint = endpoint;
        Formatter = formatter;
        Key = key;
    }
    public RoutineEndpoint Endpoint { get; }
    public IRoutineSourceParameterFormatter Formatter { get; }
    public string Key { get; }
}

public static class NpgsqlRestBuilder
{
    public static IApplicationBuilder UseNpgsqlRest(this WebApplication builder, NpgsqlRestOptions options)
    {
        if (options.ConnectionString is null && options.DataSource is null && options.ServiceProviderMode == ServiceProviderObject.None)
        {
            throw new ArgumentException("ConnectionString and DataSource are null and ServiceProviderMode is set to None. You must specify connection with connection string, DataSource object or with ServiceProvider");
        }

        if (options.ConnectionString is not null && options.DataSource is not null && options.ServiceProviderMode == ServiceProviderObject.None)
        {
            throw new ArgumentException("Both ConnectionString and DataSource are provided. Please specify only one.");
        }
        
        Options = options;
        ParameterParsers.JsonTimestampsAreUtc = options.JsonTimestampsAreUtc;
        var factory = builder.Services.GetRequiredService<ILoggerFactory>();
        // Wrapped so that the warnings about an endpoint's comment can be kept with the endpoint (RoutineEndpoint.Diagnostics).
        Logger = new EndpointDiagnosticsLogger(factory.CreateLogger(options.LoggerName ?? typeof(NpgsqlRestBuilder).Namespace ?? "NpgsqlRest"));
        // What the plugins in use read from comments: part of the annotation reference, and known to the parser.
        foreach (var handler in options.EndpointCreateHandlers)
        {
            CommentAnnotations.Register(handler.Annotations);
        }
        // Upload handlers whose key is not the default one: their parameters under the configured prefix.
        var uploadKeys = options.UploadOptions.DefaultUploadHandlerOptions;
        CommentAnnotations.Register(UploadHandlers.UploadAnnotations.WithHandlerKey(UploadHandlers.UploadAnnotations.Core, "large_object", uploadKeys.LargeObjectKey));
        CommentAnnotations.Register(UploadHandlers.UploadAnnotations.WithHandlerKey(UploadHandlers.UploadAnnotations.Core, "file_system", uploadKeys.FileSystemKey));
        CommentAnnotations.Register(UploadHandlers.UploadAnnotations.WithHandlerKey(UploadHandlers.UploadAnnotations.Core, "csv", uploadKeys.CsvUploadKey));

        RetryStrategy? defaultStrategy = null;
        if (Options.CommandRetryOptions.Enabled is true && string.IsNullOrEmpty(Options.CommandRetryOptions.DefaultStrategy) is false)
        {
            if (Options.CommandRetryOptions.Strategies
                    .TryGetValue(Options.CommandRetryOptions.DefaultStrategy, out defaultStrategy) is false)
            {
                Logger?.LogWarning("Default retry strategy {defaultStrategy} not found in the list of strategies, command retry strategy will be ignored.",
                    Options.CommandRetryOptions.DefaultStrategy);
            }
        }
        
        if (Options.HttpClientOptions.Enabled is true)
        {
            new HttpClientTypes(builder, defaultStrategy);

            if (Options.HttpClientOptions.CacheEnabled)
            {
                HttpClientType.HttpResponseCache.Start(Options);
                if (builder is WebApplication httpCacheApp)
                {
                    httpCacheApp.Lifetime.ApplicationStopping.Register(HttpClientType.HttpResponseCache.Shutdown);
                }
            }
        }

        var (
            entries,
            overloads,
            hasStreamingEvents
            ) = Build(builder, defaultStrategy);

        // Which endpoints send their request context together with the routine, local to that one batch (overloads
        // are endpoints too: a request resolves to one of them by its parameters).
        foreach (var entry in entries)
        {
            entry.Endpoint.ContextInRoutineBatch = RequestContextBatch.CanUse(entry.Endpoint);
        }
        foreach (var entry in overloads.Values)
        {
            entry.Endpoint.ContextInRoutineBatch = RequestContextBatch.CanUse(entry.Endpoint);
        }
        if (RequestContextBatch.IsSupported is false)
        {
            foreach (var entry in entries)
            {
                if (RequestContextBatch.Qualifies(entry.Endpoint))
                {
                    // NpgsqlRest works the same, only slower: say why, once.
                    Logger?.LogInformation(
                        "The request context (user_context, request_headers context) is sent to PostgreSQL in a separate round trip before each routine, and pooled connections have to be reset after it: Npgsql {NpgsqlVersion} does not return the results of a batch as text.",
                        typeof(NpgsqlBatch).Assembly.GetName().Version);
                    break;
                }
            }
        }
        Options.ConnectionResetRequired = RequestsLeaveSessionState(entries, overloads);

        if (entries.Count == 0)
        {
            return builder;
        }

        // Initialize internal request handler for self-referencing calls (bypass HTTP).
        // Store root service provider for creating scoped contexts.
        // The RequestDelegate is set lazily on the first self-call request.
        InternalRequestHandler.Initialize(((IApplicationBuilder)builder).ApplicationServices);

        if (hasStreamingEvents is true)
        {
            builder.UseMiddleware<NpgsqlRestSseEventSource>();
            var lifetime = ((IApplicationBuilder)builder).ApplicationServices.GetService<IHostApplicationLifetime>();
            lifetime?.ApplicationStopping.Register(() =>
            {
                NpgsqlRestSseEventSource.Broadcaster.CompleteAll();
            });
        }

        var internalHandlers = new Dictionary<string, Func<HttpContext, Task>>(entries.Count, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in entries)
        {
            var handler = new NpgsqlRestEndpoint(entry, overloads);
            var endpoint = entry.Endpoint;
            var methodStr = endpoint.Method.ToString();
            var urlInfo = string.Concat(methodStr, " ", endpoint.Path);

            // Register for internal self-calls by method + path (capture handler for direct invocation)
            // Internal-only endpoints are still callable via InternalRequestHandler.
            internalHandlers[$"{methodStr} {endpoint.Path}"] = ctx =>
                handler.InvokeAsync(ctx, ctx.RequestServices, ctx.RequestAborted);

            if (options.CommandTimeout is not null && endpoint.CommandTimeout is null)
            {
                endpoint.CommandTimeout = options.CommandTimeout;
            }

            // Internal-only endpoints skip HTTP route registration — they are only
            // accessible via self-referencing calls (proxy, HTTP client types).
            if (endpoint.InternalOnly)
            {
                if (Options.DebugLogEndpointCreateEvents)
                {
                    Logger?.LogInformation("Internal-only endpoint {UrlInfo} (no HTTP route)", urlInfo);
                }
                continue;
            }

            // The route handler binds only HttpContext and CancellationToken: binding an IServiceProvider parameter made
            // ASP.NET resolve context.RequestServices - creating and disposing a DI scope - on every request, although the
            // provider is needed only with ServiceProviderMode (and is then taken from RequestServices on demand).
            // A method group (not a lambda or delegate variable) so the Request Delegate Generator binds it at compile
            // time (AOT-safe), and two parameters so it is not a RequestDelegate: MapMethods returns a RouteHandlerBuilder.
            var routeBuilder = builder.MapMethods(endpoint.Path, [methodStr], handler.HandleRequestAsync);

            // The generated route handler only forwards (HttpContext, RequestAborted) to the method above, through one
            // more async method per request. When the endpoint has no endpoint filters - they are the only other thing
            // that wrapper runs - the endpoint calls the handler directly. Decided last (Finally), so filters added by
            // RouteHandlerCreated or by a route group are seen.
            routeBuilder.Finally(endpointBuilder =>
            {
                if (endpointBuilder.FilterFactories.Count == 0)
                {
                    endpointBuilder.RequestDelegate = handler.HandleDirectAsync;
                }
            });

            if (endpoint.RateLimiterPolicy is not null || options.DefaultRateLimitingPolicy is not null)
            {
                var policy = endpoint.RateLimiterPolicy ?? options.DefaultRateLimitingPolicy!;
                routeBuilder.RequireRateLimiting(policy);
                Logger?.EndpointEnabledRateLimiterPolicy(urlInfo, policy);
            }

            if (options.RouteHandlerCreated is not null)
            {
                options.RouteHandlerCreated(routeBuilder, endpoint);
            }

            if (Options.DebugLogEndpointCreateEvents)
            {
                Logger?.EndpointCreated(urlInfo);
            }
            // Resolve the notice-level default for any endpoint that participates in SSE — both
            // subscribers (need it for filtering) and publishers (need it for the broadcast gate).
            // After B.1 these can be independent: an @sse_publish-only endpoint has no SseEventsPath
            // but still needs a configured level; an @sse_subscribe-only endpoint has a path but
            // doesn't publish.
            if (endpoint.SseEventsPath is not null || endpoint.SsePublishEnabled)
            {
                if (endpoint.SseEventNoticeLevel is null)
                {
                    endpoint.SseEventNoticeLevel = Options.DefaultSseEventNoticeLevel;
                }
                if (endpoint.SseEventsPath is not null)
                {
                    Logger?.EndpointSsePath($"{endpoint.Method} {endpoint.Path}", endpoint.SseEventsPath, endpoint.SseEventNoticeLevel);
                }
            }
        }

        WarnIfRequestContextCanOutliveRequest(entries, overloads);

        // Register internal handlers for self-referencing calls (bypass HTTP)
        InternalRequestHandler.SetEndpointHandlers(internalHandlers);

        return builder;
    }

    /// <summary>
    /// True when a request can leave session-level settings on its connection (see
    /// <see cref="NpgsqlRestOptions.ConnectionResetRequired"/>). These are all the places where NpgsqlRest runs
    /// set_config(..., false): the request context when it is set by a separate batch (SetRequestContextAsync; not
    /// when it is sent with the routine, local to that batch, see RequestContextBatch) and the upload metadata key
    /// (UploadAsync).
    /// BeforeRoutineCommands are the application's own SQL, typically set_config calls, so they count as well.
    /// </summary>
    private static bool RequestsLeaveSessionState(List<NpgsqlRestMetadataEntry> entries, FrozenDictionary<string, NpgsqlRestMetadataEntry> overloads)
    {
        if (Options.WrapInTransaction)
        {
            // every set_config NpgsqlRest issues is local to the request's transaction
            return false;
        }
        if (Options.BeforeRoutineCommands.Length > 0)
        {
            return true;
        }
        var auth = Options.AuthenticationOptions;
        var userContextWrites = auth.IpAddressContextKey is not null
            || auth.ClaimsJsonContextKey is not null
            || auth.ContextKeyClaimsMapping.Count > 0;
        var headersContextWrites = Options.RequestHeadersContextKey is not null;
        var uploadContextWrites = Options.UploadOptions.UseDefaultUploadMetadataContextKey
            && Options.UploadOptions.DefaultUploadMetadataContextKey is not null;
        bool LeavesSessionState(RoutineEndpoint endpoint)
        {
            var setsContext = (endpoint.UserContext && userContextWrites)
                || (endpoint.RequestHeadersMode == RequestHeadersMode.Context && headersContextWrites);
            return (setsContext && endpoint.ContextInRoutineBatch is false) || (endpoint.Upload && uploadContextWrites);
        }

        foreach (var entry in entries)
        {
            if (LeavesSessionState(entry.Endpoint))
            {
                return true;
            }
        }
        foreach (var entry in overloads.Values)
        {
            if (LeavesSessionState(entry.Endpoint))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// user_context / request_headers context values are session-level settings (set_config(..., false)) for the
    /// endpoints that cannot send them together with the routine (see RequestContextBatch), unless the request runs
    /// in a transaction. With "No Reset On Close" the pooled connection keeps them, so the next request on that
    /// connection - including endpoints that never set a context - can read the previous caller's identity.
    /// </summary>
    private static void WarnIfRequestContextCanOutliveRequest(List<NpgsqlRestMetadataEntry> entries, FrozenDictionary<string, NpgsqlRestMetadataEntry> overloads)
    {
        if (Options.WrapInTransaction)
        {
            return;
        }
        // Endpoints whose context is sent with the routine (RequestContextBatch) leave nothing on the connection.
        static bool SetsSessionContext(RoutineEndpoint endpoint) =>
            (endpoint.UserContext || endpoint.RequestHeadersMode == RequestHeadersMode.Context) && endpoint.ContextInRoutineBatch is false;

        var usesContext = false;
        foreach (var entry in entries)
        {
            if (SetsSessionContext(entry.Endpoint))
            {
                usesContext = true;
                break;
            }
        }
        if (usesContext is false)
        {
            foreach (var entry in overloads.Values)
            {
                if (SetsSessionContext(entry.Endpoint))
                {
                    usesContext = true;
                    break;
                }
            }
        }
        if (usesContext is false)
        {
            return;
        }
        var connectionString = Options.DataSource?.ConnectionString ?? Options.ConnectionString;
        if (connectionString is null)
        {
            return;
        }
        try
        {
            if (new NpgsqlConnectionStringBuilder(connectionString).NoResetOnClose)
            {
                Logger?.LogWarning(
                    "The connection string sets \"No Reset On Close\" and endpoints set user_context or request_headers context at session level " +
                    "(procedures, upload, login and logout endpoints, SQL files that are not a single query or data change, or any endpoint with a command callback). " +
                    "Those values stay on the pooled connection, so the next request using that connection " +
                    "can read the previous caller's values (for example request.user_id in an RLS policy). Remove \"No Reset On Close\" " +
                    "or enable WrapInTransaction.");
            }
        }
        catch (ArgumentException)
        {
            // unparsable connection string - connection errors are reported elsewhere
        }
    }
    
    private const int MaxPathLength = 2048;

    private static Metadata Build(IApplicationBuilder? builder, RetryStrategy? defaultStrategy)
    {
        // Pre-size dictionaries with reasonable capacity to reduce allocations
        Dictionary<string, NpgsqlRestMetadataEntry> lookup = new(capacity: 128);
        Dictionary<string, NpgsqlRestMetadataEntry> overloads = new(capacity: 16);
        // Which source produced each key - a collision within one source is the PostgreSQL function
        // overload mechanism (silent, intentional); a collision ACROSS sources is shadowing and warns.
        Dictionary<string, IEndpointSource> keyOwner = new(capacity: 128);

        // Endpoint/source pairs for opt-in connection verification (collected per registration so
        // overloads and cache-invalidation endpoints associate with their true source).
        List<(RoutineEndpoint Endpoint, IEndpointSource Source)>? verifyPairs =
            Options.EndpointConnectionVerification == EndpointConnectionVerification.None ? null : new(capacity: 32);

        // Create default upload handlers from upload handler options
        Options.UploadOptions.UploadHandlers ??= Options.UploadOptions.CreateUploadHandlers();

        var hasLogin = false;
        if (builder is not null)
        {
            foreach (var handler in Options.EndpointCreateHandlers)
            {
                handler.Setup(builder, Options);
            }
        }

        Options.EndpointSourcesCreated(Options.EndpointSources);
        EndpointReport.Reset();
        var hasCachedRoutine = false;
        CommentsMode optionsCommentsMode = Options.CommentsMode;
        bool hasStreamingEvents = false;
        foreach (var source in Options.EndpointSources)
        {
            if (source.CommentsMode.HasValue)
            {
                Options.CommentsMode = source.CommentsMode.Value;
            }
            else
            {
                Options.CommentsMode = optionsCommentsMode;
            }
            
            foreach (var (routine, formatter) in source.Read(builder?.ApplicationServices, defaultStrategy))
            {
                RoutineEndpoint? endpoint = DefaultEndpoint.Create(routine);

                if (endpoint is null)
                {
                    var (code, message) = DefaultCommentParser.NotExposedReason
                        ?? ("rejected_by_callback", "The source's endpoint handler returned no endpoint for it.");
                    EndpointReport.AddNotExposed(new NotExposedEntry
                    {
                        Kind = EndpointReport.KindOf(routine),
                        Schema = routine.Schema,
                        Name = routine.Name,
                        Definition = routine.SimpleDefinition,
                        SourceFile = routine.SourceFile,
                        Reason = code,
                        Message = message,
                        Diagnostics = DefaultCommentParser.NotExposedDiagnostics
                    });
                    continue;
                }

                if (Options.EndpointCreated is not null)
                {
                    Options.EndpointCreated(endpoint);
                    if (endpoint is null)
                    {
                        continue;
                    }
                }

                // Apply source's NestedJsonForCompositeTypes default if not set by comment annotation
                if (endpoint.NestedJsonForCompositeTypes is null && source.NestedJsonForCompositeTypes)
                {
                    endpoint.NestedJsonForCompositeTypes = true;
                }

                // Endpoints execute on the connection they were discovered from: a source bound to a
                // named connection is the execution default. An explicit `connection` comment
                // annotation (or the EndpointCreated callback) has already set the property and wins.
                endpoint.ConnectionName ??= source.ConnectionName;

                if (defaultStrategy is not null && endpoint.RetryStrategy is null)
                {
                    endpoint.RetryStrategy = defaultStrategy;
                }

                if (endpoint.Path.Length == 0)
                {
                    throw new ArgumentException($"URL path for URL {endpoint.Path}, routine {routine.Name}  is empty.");
                }

                if (endpoint.Path.Length > MaxPathLength)
                {
                    throw new ArgumentException($"URL path for URL {endpoint.Path}, routine {routine.Name} length exceeds {MaxPathLength} characters.");
                }

                // Cache method string to avoid repeated ToString() calls
                var method = endpoint.Method.ToString();
                if (endpoint.HasBodyParameter is true && endpoint.RequestParamType == RequestParamType.BodyJson)
                {
                    endpoint.RequestParamType = RequestParamType.QueryString;
                    Logger?.EndpointTypeChangedBodyParam(method, endpoint.Path, endpoint.BodyParameterName ?? "");
                }
                if (endpoint.Upload is true)
                {
                    if (endpoint.Method != Method.POST)
                    {
                        Logger?.EndpointMethodChangedUpload(method, endpoint.Path, Method.POST.ToString());
                        endpoint.Method = Method.POST;
                        method = "POST"; // Update cached string
                    }
                    if (endpoint.RequestParamType == RequestParamType.BodyJson)
                    {
                        endpoint.RequestParamType = RequestParamType.QueryString;
                        Logger?.EndpointTypeChangedUpload(method, endpoint.Path);
                    }
                }

                var key = string.Concat(method, endpoint.Path);
                var value = new NpgsqlRestMetadataEntry(endpoint, formatter, key);
                if (lookup.TryGetValue(key, out var existing))
                {
                    if (keyOwner.TryGetValue(key, out var owner) && ReferenceEquals(owner, source) is false)
                    {
                        Logger?.CrossSourceEndpointCollision(
                            method,
                            endpoint.Path,
                            source.GetType().Name,
                            source.ConnectionName ?? "default",
                            owner.GetType().Name,
                            owner.ConnectionName ?? "default",
                            existing.Endpoint.Routine.ParamCount == routine.ParamCount
                                ? "the later registration is used"
                                : "requests resolve by parameter count");
                    }
                    overloads[string.Concat(key, existing.Endpoint.Routine.ParamCount)] = existing;
                }
                lookup[key] = value;
                keyOwner[key] = source;
                verifyPairs?.Add((endpoint, source));

                // Create cache invalidation endpoint if configured and this endpoint is cached
                if (endpoint.Cached is true && Options.CacheOptions.InvalidateCacheSuffix is not null)
                {
                    var invalidatePath = endpoint.Path.EndsWith('/')
                        ? string.Concat(endpoint.Path, Options.CacheOptions.InvalidateCacheSuffix)
                        : string.Concat(endpoint.Path, "/", Options.CacheOptions.InvalidateCacheSuffix);

                    var invalidateEndpoint = new RoutineEndpoint(
                        routine: routine,
                        path: invalidatePath,
                        method: endpoint.Method,
                        requestParamType: endpoint.RequestParamType,
                        requiresAuthorization: endpoint.RequiresAuthorization,
                        responseContentType: "application/json",
                        responseHeaders: endpoint.ResponseHeaders,
                        requestHeadersMode: endpoint.RequestHeadersMode,
                        requestHeadersParameterName: endpoint.RequestHeadersParameterName,
                        bodyParameterName: endpoint.BodyParameterName,
                        textResponseNullHandling: endpoint.TextResponseNullHandling,
                        queryStringNullHandling: endpoint.QueryStringNullHandling,
                        authorizeRoles: endpoint.AuthorizeRoles,
                        cached: true,
                        cachedParams: endpoint.CachedParams?.ToArray(),
                        connectionName: endpoint.ConnectionName,
                        // the endpoint's custom parameters, so that the settings of the code generators (the
                        // module of a generated client function, whether one is generated at all) apply to
                        // this endpoint as they do to the endpoint it belongs to
                        customParameters: endpoint.CustomParameters
                    )
                    {
                        InvalidateCache = true,
                        BasicAuth = endpoint.BasicAuth,
                        RateLimiterPolicy = endpoint.RateLimiterPolicy,
                        CacheProfile = endpoint.CacheProfile
                    };

                    endpoint.CopyItemsTo(invalidateEndpoint);

                    var invalidateKey = string.Concat(method, invalidatePath);
                    var invalidateValue = new NpgsqlRestMetadataEntry(invalidateEndpoint, formatter, invalidateKey);
                    lookup[invalidateKey] = invalidateValue;
                    keyOwner[invalidateKey] = source;
                    verifyPairs?.Add((invalidateEndpoint, source));

                    // Notify endpoint create handlers about the invalidation endpoint
                    if (builder is not null)
                    {
                        foreach (var handler in Options.EndpointCreateHandlers)
                        {
                            handler.Handle(invalidateEndpoint);
                        }
                    }
                }

                if (routine.ColumnsTypeDescriptor is not null && routine.ColumnsTypeDescriptor.Length == 1)
                {
                    bool[] unknownResultTypeList = new bool[routine.ColumnsTypeDescriptor.Length];
                    bool hasKnownType = false;
                    for (var i = 0; i < routine.ColumnsTypeDescriptor.Length; i++)
                    {
                        unknownResultTypeList[i] = routine.ColumnsTypeDescriptor[i].ShouldRenderAsUnknownType;
                        if (routine.ColumnsTypeDescriptor[i].ShouldRenderAsUnknownType is false)
                        {
                            hasKnownType = true;
                        }
                    }
                    if (hasKnownType)
                    {
                        routine.UnknownResultTypeList = unknownResultTypeList;
                    }
                }

                if (builder is not null)
                {
                    foreach (var handler in Options.EndpointCreateHandlers)
                    {
                        handler.Handle(endpoint);
                    }
                }

                // Fail-fast if a claim-mapped parameter is declared with a known non-text type.
                // Claim values are strings, so binding to e.g. an Integer parameter would crash
                // every authenticated request with a misleading InvalidCastException deep inside
                // Npgsql ("Writing values of 'System.String' is not supported for parameters
                // having NpgsqlDbType '<X>'"). NpgsqlDbType.Unknown is allowed — Npgsql resolves
                // it server-side, which is the SqlFileSource path where param types aren't
                // inferred. There is no scenario where the known-non-text configuration is valid,
                // so surface it as a hard error at startup rather than letting it ship to prod.
                if (endpoint.UseUserParameters is true && Options.AuthenticationOptions.ParameterNameClaimsMapping.Count > 0)
                {
                    for (int p = 0; p < routine.Parameters.Length; p++)
                    {
                        var param = routine.Parameters[p];
                        if (param.UserClaim is not null
                            && param.TypeDescriptor.IsText is false
                            && param.TypeDescriptor.BaseDbType != NpgsqlTypes.NpgsqlDbType.Unknown)
                        {
                            throw new ArgumentException(
                                $"Endpoint {method} {endpoint.Path} parameter {param.ActualName} is mapped to claim '{param.UserClaim}' but its type is '{param.TypeDescriptor.OriginalType}' which is not text-compatible. Claim values are strings, so binding would fail at runtime with InvalidCastException. Declare the parameter as text/varchar/char/json/jsonb/xml/jsonpath, or remove '{param.ActualName}' from ParameterNameClaimsMapping.");
                        }
                    }
                }

                // Warn if @table_format is set on non-applicable endpoints
                if (Options.TableFormatHandlers is not null
                    && endpoint.CustomParameters is not null
                    && endpoint.CustomParameters.TryGetValue("table_format", out var tableFormatValue))
                {
                    if (!Options.TableFormatHandlers.ContainsKey(tableFormatValue)
                        && !(tableFormatValue.Contains('{') && tableFormatValue.Contains('}')))
                    {
                        Logger?.LogWarning("Endpoint {path} has @table_format = {format} but no table format handler with that name is registered. The annotation will be ignored.",
                            endpoint.Path, tableFormatValue);
                    }
                    else if (routine.IsVoid)
                    {
                        Logger?.LogWarning("Endpoint {path} has @table_format but routine returns void. Table format rendering only applies to set/record results. The annotation will be ignored.",
                            endpoint.Path);
                    }
                    else if (routine.ReturnsSet == false && routine.ColumnCount == 1 && routine.ReturnsRecordType is false)
                    {
                        Logger?.LogWarning("Endpoint {path} has @table_format but routine returns a single scalar value. Table format rendering only applies to set/record results. The annotation will be ignored.",
                            endpoint.Path);
                    }
                }

                if (endpoint.SseEventsPath is not null)
                {
                    if (endpoint.SseEventsPath.StartsWith(endpoint.Path) is false)
                    {
                        // Optimize path concatenation
                        var basePath = endpoint.Path.EndsWith('/') ? endpoint.Path[..^1] : endpoint.Path;
                        var streamPath = endpoint.SseEventsPath.StartsWith('/')
                            ? endpoint.SseEventsPath[1..]
                            : endpoint.SseEventsPath;
                        endpoint.SseEventsPath = string.Concat(basePath, "/", streamPath);
                    }

                    NpgsqlRestSseEventSource.Paths.Add(endpoint.SseEventsPath);
                    NpgsqlRestSseEventSource.HasAnySseEndpoints = true;
                    hasStreamingEvents = true;
                }

                // Track whether anything in this build publishes to the broadcaster — both feeds the
                // SSE middleware and (combined with subscribe registrations above) gates the
                // unbound-RAISE warning so projects that don't use SSE see zero noise.
                if (endpoint.SsePublishEnabled)
                {
                    NpgsqlRestSseEventSource.HasAnySseEndpoints = true;
                    hasStreamingEvents = true;
                }

                if (endpoint.Login is true)
                {
                    hasLogin = true;
                    if (routine.IsVoid is true || routine.ReturnsUnnamedSet is true)
                    {
                        throw new ArgumentException($"{routine.Type.ToString().ToLowerInvariant()} {routine.Schema}.{routine.Name} is marked as login and it can't be void or returning unnamed data sets.");
                    }
                }

                if (endpoint.Cached is true && hasCachedRoutine is false)
                {
                    hasCachedRoutine = true;
                }
            }
        }

        if (hasLogin is true)
        {
            if (Options.AuthenticationOptions.DefaultAuthenticationType is null)
            {
                string db = new NpgsqlConnectionStringBuilder(Options.ConnectionString).Database ?? "NpgsqlRest";
                Options.AuthenticationOptions.DefaultAuthenticationType = db;
                Logger?.SetDefaultAuthenticationType(db);
            }
        }

        // Cache profile resolution pass: bind each endpoint's @cache_profile name to the profile's IRoutineCache instance,
        // inherit profile defaults (Expiration, Parameters, When rules) into the endpoint, and verify every referenced
        // profile name actually exists. Unresolved names are accumulated into a single error so users see all typos
        // at once rather than discovering them one rebuild at a time.
        if (Options.CacheOptions.Profiles is not null && Options.CacheOptions.Profiles.Count > 0)
        {
            var usedProfiles = new HashSet<string>(StringComparer.Ordinal);
            var unresolved = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var entry in lookup.Values)
            {
                var endpoint = entry.Endpoint;
                if (endpoint.CacheProfile is null)
                {
                    continue;
                }

                if (Options.CacheOptions.Profiles.TryGetValue(endpoint.CacheProfile, out var profile))
                {
                    usedProfiles.Add(endpoint.CacheProfile);
                    endpoint.ResolvedCache = profile.Cache;
                    endpoint.CacheKeyPrefix = endpoint.CacheProfile;

                    // Annotation wins: endpoint's explicit @cache_expires overrides profile.Expiration.
                    if (endpoint.CacheExpiresIn is null && profile.Expiration is not null)
                    {
                        endpoint.CacheExpiresIn = profile.Expiration;
                    }

                    // Annotation wins: endpoint's @cached p1, p2 (CachedParams non-null) overrides profile.Parameters.
                    // null Parameters → all routine params; [] → URL-only cache; named list → those params only.
                    if (endpoint.CachedParams is null)
                    {
                        if (profile.Parameters is null)
                        {
                            // Profile says "use all params" — populate with every routine parameter name.
                            var all = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var p in endpoint.Routine.Parameters)
                            {
                                all.Add(p.ActualName);
                                if (!string.Equals(p.ConvertedName, p.ActualName, StringComparison.Ordinal))
                                {
                                    all.Add(p.ConvertedName);
                                }
                            }
                            endpoint.CachedParams = all;
                        }
                        else if (profile.Parameters.Length == 0)
                        {
                            // Profile says "URL-only" — empty hash set means no params in the key.
                            endpoint.CachedParams = [];
                        }
                        else
                        {
                            endpoint.CachedParams = [.. profile.Parameters];
                        }
                    }

                    // Validate When rules: each rule's Parameter must be (a) a real routine parameter and
                    // (b) present in the resolved CachedParams (so different rule-evaluations don't collide
                    // on a shared cache entry). Rules failing either check are dropped with a Warning. The
                    // surviving subset is stored on the endpoint for runtime evaluation.
                    if (profile.When is not null && profile.When.Length > 0)
                    {
                        var validRules = new List<CacheWhenRule>(profile.When.Length);
                        foreach (var rule in profile.When)
                        {
                            if (string.IsNullOrWhiteSpace(rule.Parameter))
                            {
                                Logger?.CacheWhenRuleDropped(endpoint.CacheProfile, "(unnamed)", "missing 'Parameter'");
                                continue;
                            }

                            // Is rule.Parameter a real routine parameter?
                            bool isRoutineParam = false;
                            foreach (var rp in endpoint.Routine.Parameters)
                            {
                                if (string.Equals(rp.ActualName, rule.Parameter, StringComparison.Ordinal) ||
                                    string.Equals(rp.ConvertedName, rule.Parameter, StringComparison.Ordinal))
                                {
                                    isRoutineParam = true;
                                    break;
                                }
                            }
                            if (!isRoutineParam)
                            {
                                Logger?.CacheWhenRuleDropped(endpoint.CacheProfile, rule.Parameter,
                                    $"not a parameter of routine {endpoint.Routine.Schema}.{endpoint.Routine.Name}");
                                continue;
                            }

                            // Is rule.Parameter in the resolved cache key set?
                            // CachedParams null is impossible at this point (we set it from profile.Parameters above),
                            // but we'd accept any param name as in-key if it ever were null (= use-all-params).
                            if (endpoint.CachedParams is not null &&
                                !endpoint.CachedParams.Contains(rule.Parameter))
                            {
                                Logger?.CacheWhenRuleDropped(endpoint.CacheProfile, rule.Parameter,
                                    $"not in the cache-key parameter list for endpoint {endpoint.Method} {endpoint.Path}; would cause cache entries to collide across different rule-matches");
                                continue;
                            }

                            validRules.Add(rule);
                        }
                        endpoint.CacheWhen = validRules.Count == 0 ? null : [.. validRules];
                    }

                    Logger?.CacheProfileResolved(
                        endpoint.CacheProfile,
                        string.Concat(endpoint.Method.ToString(), " ", endpoint.Path),
                        endpoint.CacheExpiresIn?.ToString() ?? "(none)",
                        endpoint.CachedParams is null ? "(none)" : string.Join(",", endpoint.CachedParams),
                        endpoint.CacheWhen is null ? "(none)" : string.Join(",", endpoint.CacheWhen.Select(r => r.Parameter)));
                }
                else
                {
                    if (!unresolved.TryGetValue(endpoint.CacheProfile, out var endpoints))
                    {
                        endpoints = new List<string>();
                        unresolved[endpoint.CacheProfile] = endpoints;
                    }
                    endpoints.Add(string.Concat(endpoint.Method.ToString(), " ", endpoint.Path));
                }
            }

            if (unresolved.Count > 0)
            {
                var sb = new StringBuilder();
                sb.AppendLine("Unknown cache profile name(s) referenced by @cache_profile annotation:");
                foreach (var (name, endpoints) in unresolved)
                {
                    sb.Append("  - '").Append(name).Append("' referenced by ").Append(endpoints.Count).AppendLine(" endpoint(s):");
                    foreach (var ep in endpoints)
                    {
                        sb.Append("      ").AppendLine(ep);
                    }
                }
                sb.Append("Available profiles: ").AppendLine(string.Join(", ", Options.CacheOptions.Profiles.Keys));
                throw new InvalidOperationException(sb.ToString());
            }

            // Information-level warning: profile registered but no endpoint references it (likely typo in annotation).
            foreach (var profileName in Options.CacheOptions.Profiles.Keys)
            {
                if (!usedProfiles.Contains(profileName))
                {
                    Logger?.CacheProfileUnused(profileName);
                }
            }
        }
        else
        {
            // No profiles configured but endpoints reference one — fail with a clear message rather than silently
            // ignoring the annotation (which would leave caching half-broken at runtime).
            foreach (var entry in lookup.Values)
            {
                if (entry.Endpoint.CacheProfile is not null)
                {
                    throw new InvalidOperationException(
                        $"Endpoint {entry.Endpoint.Method} {entry.Endpoint.Path} references cache profile " +
                        $"'{entry.Endpoint.CacheProfile}' but no profiles are configured in CacheOptions.Profiles.");
                }
            }
        }

        if (hasCachedRoutine is true && Options.CacheOptions.DefaultRoutineCache is RoutineCache)
        {
            RoutineCache.Start(Options);
            if (builder is WebApplication app)
            {
                app.Lifetime.ApplicationStopping.Register(() =>
                {
                    RoutineCache.Shutdown();
                });
            }
        }

        if (Options.UploadOptions.UploadHandlers is not null && Options.UploadOptions.UploadHandlers.ContainsKey(Options.UploadOptions.DefaultUploadHandler) is false)
        {
            Logger?.LogWarning("Default upload handler {defaultUploadHandler} not found in the list of upload handlers. Using upload endpoint with default handler may cause an error.", 
                Options.UploadOptions.DefaultUploadHandler);
        }

        // Avoid multiple enumerations by creating the list once
        var entries = new List<NpgsqlRestMetadataEntry>(lookup.Values);

        // Create array once if needed by callbacks or handlers
        RoutineEndpoint[]? endpointsArray = null;
        bool arrayPopulated = false;

        if (Options.EndpointsCreated is not null)
        {
            endpointsArray = new RoutineEndpoint[entries.Count];
            for (int i = 0; i < entries.Count; i++)
            {
                endpointsArray[i] = entries[i].Endpoint;
            }
            arrayPopulated = true;
            Options.EndpointsCreated(endpointsArray);
        }

        if (builder is not null)
        {
            foreach (var handler in Options.EndpointCreateHandlers)
            {
                if (endpointsArray is null)
                {
                    endpointsArray = new RoutineEndpoint[entries.Count];
                }
                if (!arrayPopulated)
                {
                    for (int i = 0; i < entries.Count; i++)
                    {
                        endpointsArray[i] = entries[i].Endpoint;
                    }
                    arrayPopulated = true;
                }
                handler.Cleanup(endpointsArray);
                handler.Cleanup();
            }
        }

        // Runs last so callback/handler mutations of endpoint ConnectionName are what gets verified.
        ConnectionVerifier.Verify(verifyPairs);

        return (entries, overloads.ToFrozenDictionary(), hasStreamingEvents);
    }
}
