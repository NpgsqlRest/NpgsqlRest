using System.Text;
using System.Text.RegularExpressions;
using static NpgsqlRest.NpgsqlRestOptions;

namespace NpgsqlRest.TsClient;

public partial class TsClient(TsClientOptions options) : IEndpointCreateHandler
{
    /// <summary>What this plugin reads from comments (the annotation reference).</summary>
    public CommentAnnotation[] Annotations => TsClientAnnotations.All;

    private IApplicationBuilder _builder = default!;
    private NpgsqlRestOptions? _npgsqlRestoptions;

    private const string Enabled = "tsclient";
    private const string Module = "tsclient_module";
    
    private const string SseEvents = "tsclient_events";
    private const string IncludeParseUrl = "tsclient_parse_url";
    private const string IncludeParseRequest = "tsclient_parse_request";
    private const string IncludeStatusCode = "tsclient_status_code";
    private const string ExportUrl = "tsclient_export_url";
    private const string UrlOnly = "tsclient_url_only";
    private const string Hooks = "tsclient_hooks";

    // Resolved in the constructor so a misconfigured ReactQuery section fails fast at startup,
    // when the handler is built - not silently at generation time.
    private readonly TsClientReactQueryOptions _reactQuery = ValidateReactQuery(options.ReactQuery);

    private static TsClientReactQueryOptions ValidateReactQuery(TsClientReactQueryOptions reactQuery)
    {
        if (reactQuery.Enabled && reactQuery.FilePath is null)
        {
            throw new ArgumentException(
                "TsClientOptions.ReactQuery.Enabled is true but ReactQuery.FilePath is not set. " +
                "Set ReactQuery.FilePath to the hooks output path (use the {0} placeholder for the module or schema name in multi-file mode).");
        }
        if (reactQuery.Enabled && string.IsNullOrWhiteSpace(reactQuery.ImportFrom))
        {
            throw new ArgumentException(
                "TsClientOptions.ReactQuery.ImportFrom cannot be null or empty. " +
                "It must be a module specifier that re-exports useQuery, useMutation, UseQueryOptions and UseMutationOptions " +
                "with TanStack Query v5 semantics (default \"@tanstack/react-query\").");
        }
        return reactQuery;
    }

    public void Setup(IApplicationBuilder builder, NpgsqlRestOptions npgsqlRestoptions)
    {
        _builder = builder;
        _npgsqlRestoptions = npgsqlRestoptions;
    }

    private int _filesCreated;

    public void Cleanup(RoutineEndpoint[] endpoints)
    {
        if (options.FilePath is null)
        {
            return;
        }
        _filesCreated = 0;

        // Hooks output is TypeScript-only in v1: with SkipTypes (plain JS client) the run proceeds
        // without hooks generation instead of erroring.
        var hooksEnabled = _reactQuery.Enabled;
        if (hooksEnabled && options.SkipTypes)
        {
            Logger?.LogWarning("TsClient: ReactQuery hooks generation is TypeScript-only and SkipTypes is true. Skipping hooks generation for this run.");
            hooksEnabled = false;
        }

        var containsModuleParam = endpoints.Any(e => e.CustomParameters?.ContainsKey(Module) is true);
        // One file, unless files are split: by schema (BySchema), or by module when endpoints name one and the
        // path has a {0} to put the module in. (The test used to be "not BySchema AND some endpoint has a module",
        // so without any module a single-file configuration fell into the multi-file branch: an error about a
        // missing {0}, or files per schema although BySchema was off.)
        if (!options.BySchema && (!containsModuleParam || !options.FilePath.Contains("{0}")))
        {
            Run(endpoints, options.FilePath, hooksEnabled ? _reactQuery.FilePath : null);
        }
        else
        {
            if (!options.FilePath.Contains("{0}"))
            {
                Logger?.LogError("TsClient Option FilePath doesn't contain {{0}} formatter and BySchema options is true. Some files may be overwritten! Existing...");
                return;
            }
            // Mirror the FilePath {0} rule for the hooks path; a misconfigured hooks path only
            // disables hooks generation, it does not stop the client generation.
            if (hooksEnabled && !_reactQuery.FilePath!.Contains("{0}"))
            {
                Logger?.LogError("TsClient Option ReactQuery.FilePath doesn't contain {{0}} formatter while generating multiple files (BySchema or module annotations). Skipping hooks generation for this run.");
                hooksEnabled = false;
            }

            HashSet<string> processedModules = [];
            if (containsModuleParam)
            {
                foreach (var group in endpoints.GroupBy(e => e.CustomParameters?.GetValueOrDefault(Module)))
                {
                    if (group.Key is null)
                    {
                        continue;
                    }
                    if (!processedModules.Contains(group.Key))
                    {
                        processedModules.Add(group.Key);
                    }
                    var filename = string.Format(options.FilePath, group.Key);
                    if (options.SkipTypes && filename.EndsWith(".ts"))
                    {
                        filename = filename[..^3] + ".js";
                    }
                    Run([.. group], filename, hooksEnabled ? string.Format(_reactQuery.FilePath!, group.Key) : null);
                }
            }

            foreach (var group in endpoints.GroupBy(e => e.Routine.Schema))
            {
                var filename = string.Format(options.FilePath, ConvertToCamelCase(group.Key));
                if (options.SkipTypes && filename.EndsWith(".ts"))
                {
                    filename = filename[..^3] + ".js";
                }
                RoutineEndpoint[] groupArray = [.. group.Where(g =>
                    (g.CustomParameters?.ContainsKey(Module) is false) ||
                    (g.CustomParameters?.GetValueOrDefault(Module) is null) ||
                    (!processedModules.Contains(g.CustomParameters?.GetValueOrDefault(Module) ?? ""))
                )];
                if (groupArray.Length == 0)
                {
                    continue;
                }
                Run([.. groupArray], filename, hooksEnabled ? string.Format(_reactQuery.FilePath!, ConvertToCamelCase(group.Key)) : null);
            }
        }

        if (_filesCreated > 0)
        {
            Logger?.LogDebug("TsClient: Created {count} {type} file(s)", _filesCreated, options.SkipTypes ? "JavaScript" : "TypeScript");
        }
    }

    private void Run(RoutineEndpoint[] endpoints, string? fileName, string? hooksFileName = null)
    {
        if (fileName is null)
        {
            return;
        }

        // Internal-only endpoints have no public HTTP route (404), so a generated client function for one
        // would be dead — e.g. a bare-`@mcp` MCP-only routine. Exclude them from the REST client.
        RoutineEndpoint[] filtered = [.. endpoints.Where(e => e.InternalOnly is false && e.CustomParameters.ParameterEnabled(Enabled) is not false)];

        // TanStack Query hooks entries collected while handling this module's endpoints:
        // (generated function name, PascalCase name, GET = useQuery vs useMutation, takes a request object)
        List<(string Camel, string Pascal, bool IsGet, bool HasRequest)> hookEntries = [];
        // For tools (EndpointReport): the function generated for each endpoint in this file.
        List<(RoutineEndpoint Endpoint, string Camel, string Pascal)> generated = [];

        Dictionary<string, string> modelsDict = [];
        Dictionary<string, int> names = [];
        // Track generated composite type interfaces to avoid duplicates
        // Key: composite type identifier (schema.typename), Value: generated interface name
        Dictionary<string, string> compositeTypeInterfaces = [];
        StringBuilder contentHeader = new();
        StringBuilder content = new();
        StringBuilder interfaces = new();
        StringBuilder compositeInterfaces = new();
        bool needsStatusTypes = false;
        // Plain `interface` (module-private inline / ambient in .d.ts) vs exported `export interface` (importable module).
        var interfaceDecl = options.ExportTypes ? "export interface" : "interface";

        foreach (var import in options.CustomImports)
        {
            contentHeader.AppendLine(import);
        }

        if (filtered.Where(e => e.RequestParamType == RequestParamType.QueryString).Any())
        {
            contentHeader.AppendLine(
                options.ImportBaseUrlFrom is not null ?
                    string.Format("import {{ baseUrl }} from \"{0}\";", options.ImportBaseUrlFrom) :
                    string.Format("const baseUrl = \"{0}\";", GetHost()));

            bool haveParseQuery = filtered
                .Where(e => e.RequestParamType == RequestParamType.QueryString &&
                            e.Routine.ParamCount > 0 &&
                            e.Routine.ParamCount > (e.PathParameters?.Length ?? 0))
                .Any();

            if (haveParseQuery)
            {
                if (!options.SkipTypes)
                {
                    contentHeader.AppendLine(options.ImportParseQueryFrom is not null ?
                        string.Format(
                        "import {{ parseQuery }} from \"{0}\";", options.ImportParseQueryFrom) :
                        """
                    const parseQuery = (query: Record<any, any>) => "?" + Object.keys(query ? query : {})
                        .map(key => {
                            const value = (query[key] != null ? query[key] : "") as string;
                            if (Array.isArray(value)) {
                                return value.map((s: string) => s ? `${key}=${encodeURIComponent(s)}` : `${key}=`).join("&");
                            }
                            return `${key}=${encodeURIComponent(value)}`;
                        })
                        .join("&");
                    """);
                }
                else
                {
                    contentHeader.AppendLine(options.ImportParseQueryFrom is not null ?
                        string.Format(
                        "import {{ parseQuery }} from \"{0}\";", options.ImportParseQueryFrom) :
                        """
                    const parseQuery = query => "?" + Object.keys(query ? query : {})
                        .map(key => {
                            const value = query[key] != null ? query[key] : "";
                            if (Array.isArray(value)) {
                                return value.map(s => s ? `${key}=${encodeURIComponent(s)}` : `${key}=`).join("&");
                            }
                            return `${key}=${encodeURIComponent(value)}`;
                        })
                        .join("&");
                    """);
                }
            }
        }
        else
        {
            contentHeader.AppendLine(
                options.ImportBaseUrlFrom is not null ?
                    string.Format("import {{ baseUrl }} from \"{0}\";", options.ImportBaseUrlFrom) :
                    string.Format("const baseUrl = \"{0}\";", GetHost()));
        }
        if (options.ExportUrls)
        {
            contentHeader.AppendLine();
        }

        bool handled = false;
        var lastContentHeaderWasUrl = false;
        foreach (var endpoint in filtered
            .Where(e => e.Routine.Type == RoutineType.Table || e.Routine.Type == RoutineType.View)
            .OrderBy(e => e.Routine.Schema)
            .ThenBy(e => e.Routine.Type)
            .ThenBy(e => e.Routine.Name))
        {
            if (Handle(endpoint) && !handled)
            {
                handled = true;
            }
        }

        foreach (var endpoint in filtered
            .Where(e => !(e.Routine.Type == RoutineType.Table || e.Routine.Type == RoutineType.View))
            .OrderBy(e => e.Routine.Schema)
            .ThenBy(e => e.Routine.Name))
        {
            if (Handle(endpoint) && !handled)
            {
                handled = true;
            }
        }

        // Emit type aliases for error and result types when needed
        if (needsStatusTypes && !options.SkipTypes)
        {
            var errorTypeBody = options.ErrorType.EndsWith(" | undefined")
                ? options.ErrorType[..^12]
                : options.ErrorType;
            contentHeader.AppendLine();
            contentHeader.AppendLine($"type {options.ErrorTypeName} = {errorTypeBody};");
            contentHeader.AppendLine($"type {options.ResultTypeName}<T> = {{status: number, response: T, error: {options.ErrorTypeName} | undefined}};");
        }

        if (!handled)
        {
            if (filtered.Length == 0 && options.FileOverwrite)
            {
                if (File.Exists(fileName))
                {
                    try
                    {
                        File.Delete(fileName);
                        Logger?.LogTrace("Deleted file: {fileName}", fileName);
                    }
                    catch (Exception ex)
                    {
                        Logger?.LogError(ex, "Failed to delete file: {fileName}", fileName);

                        try
                        {
                            File.WriteAllText(fileName, "// No endpoints found.");
                        }
                        catch (Exception ex2)
                        {
                            Logger?.LogError(ex2, "Failed to empty file: {fileName}", fileName);
                        }
                    }
                }
            }
            return;
        }

        if (!options.FileOverwrite && File.Exists(fileName))
        {
            return;
        }

        var dir = Path.GetDirectoryName(fileName);
        if (dir is not null && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }
        // Insert composite type interfaces at the beginning of interfaces
        if (compositeInterfaces.Length > 0)
        {
            interfaces.Insert(0, compositeInterfaces.ToString());
        }

        if (!options.CreateSeparateTypeFile)
        {
            if (!options.SkipTypes)
            {
                interfaces.AppendLine(content.ToString());
                if (contentHeader.Length > 0)
                {
                    contentHeader.AppendLine();
                    interfaces.Insert(0, contentHeader.ToString());
                }
                AddHeader(interfaces);
                File.WriteAllText(fileName, interfaces.ToString());
                ReportGenerated(fileName, interfaces.ToString(), generated);
                _filesCreated++;
                Logger?.LogTrace("Created Typescript file: {fileName}", fileName);
            }
            else
            {
                if (contentHeader.Length > 0)
                {
                    content.Insert(0, contentHeader.ToString());
                }
                AddHeader(content);
                File.WriteAllText(fileName, content.ToString());
                ReportGenerated(fileName, content.ToString(), generated);
                _filesCreated++;
                Logger?.LogTrace("Created Javascript file: {fileName}", fileName);
            }
        }
        else
        {
            if (!options.SkipTypes)
            {
                // ExportTypes turns the separate file into an importable module (`{name}Types.ts` with `export interface`);
                // otherwise it stays an ambient global declaration file (`{name}Types.d.ts`) referenced without an import.
                var typeFile = fileName.Replace(".ts", options.ExportTypes ? "Types.ts" : "Types.d.ts");
                if (options.ExportTypes)
                {
                    var typeNames = ExtractExportedTypeNames(interfaces.ToString());
                    if (typeNames.Count > 0)
                    {
                        var moduleName = Path.GetFileNameWithoutExtension(typeFile);
                        contentHeader.Insert(0, $"import type {{ {string.Join(", ", typeNames)} }} from \"./{moduleName}\";{Environment.NewLine}");
                    }
                }
                AddHeader(interfaces);
                File.WriteAllText(typeFile, interfaces.ToString());
                EndpointReport.AddGenerated("tsclient", typeFile, "types", "", []);
                Logger?.LogTrace("Created Typescript type file: {typeFile}", typeFile);
            }

            if (contentHeader.Length > 0)
            {
                content.Insert(0, contentHeader.ToString());
            }
            AddHeader(content);
            File.WriteAllText(fileName, content.ToString());
            ReportGenerated(fileName, content.ToString(), generated);
            if (!options.SkipTypes)
            {
                _filesCreated++;
                Logger?.LogTrace("Created Typescript file: {fileName}", fileName);
            }
            else
            {
                _filesCreated++;
                Logger?.LogTrace("Created Javascript file: {fileName}", fileName);
            }
        }
        WriteHooks(hooksFileName, fileName, hookEntries, generated);
        return;

        void AddHeader(StringBuilder sb)
        {
            if (options.HeaderLines.Count == 0)
            {
                return;
            }
            var now = DateTime.Now.ToString("O");
            sb.Insert(0, string.Concat(string.Join(
                Environment.NewLine, 
                options.HeaderLines.Select(l => string.Format(l, now).Trim())), Environment.NewLine)
            );
        }

        bool Handle(RoutineEndpoint endpoint)
        {
            Routine routine = endpoint.Routine;
            var eventsStreamingEnabled = endpoint.SseEventsPath is not null;
            if (endpoint.CustomParameters.ParameterEnabled(SseEvents) is false)
            {
                eventsStreamingEnabled = false;
            }
            var includeParseUrlParam = endpoint.CustomParameters.ParameterEnabled(IncludeParseUrl) ?? options.IncludeParseUrlParam;
            var includeParseRequestParam = endpoint.CustomParameters.ParameterEnabled(IncludeParseRequest) ?? options.IncludeParseRequestParam;
            var includeStatusCode = endpoint.CustomParameters.ParameterEnabled(IncludeStatusCode) ?? options.IncludeStatusCode;
            if (includeStatusCode)
            {
                needsStatusTypes = true;
            }
            var exportUrl = endpoint.CustomParameters.ParameterEnabled(ExportUrl) ?? options.ExportUrls;
            var urlOnly = endpoint.CustomParameters.ParameterEnabled(UrlOnly) is true;
            if (urlOnly)
            {
                exportUrl = true;
            }

            if (options.SkipRoutineNames.Contains(routine.Name))
            {
                return false;
            }
            if (options.SkipSchemas.Contains(routine.Schema))
            {
                return false;
            }
            if (options.SkipPaths.Contains(endpoint.Path))
            {
                return false;
            }

            string? name;
            try
            {
                if (options.UseRoutineNameInsteadOfEndpoint)
                {
                    name = options.IncludeSchemaInNames ? string.Concat(routine.Schema, "/", routine.Name) : routine.Name;
                }
                else
                {
                    string pathName;
                    if (string.IsNullOrEmpty(_npgsqlRestoptions?.UrlPathPrefix) || _npgsqlRestoptions.UrlPathPrefix.Length > endpoint.Path.Length)
                    {
                        pathName = endpoint.Path;
                    }
                    else
                    {
                        pathName = endpoint.Path[_npgsqlRestoptions.UrlPathPrefix.Length..];
                    }
                    name = options.IncludeSchemaInNames ? string.Concat(routine.Schema, "/", pathName) : pathName;
                }
            }
            catch
            {
                name = options.IncludeSchemaInNames ? string.Concat(routine.Schema, "/", routine.Name) : routine.Name;
            }
            if (name.Length < 3)
            {
                name = options.IncludeSchemaInNames ? string.Concat(routine.Schema, "/", routine.Name) : routine.Name;
            }
            
            var routineType = routine.Type;
            var paramCount = routine.ParamCount;
            //var paramTypeDescriptors = routine.ParamTypeDescriptor;
            // endpoint.Void: the void annotation. The endpoint answers 204 with no body whatever the routine
            // returns, so the client function must not read a JSON body from it.
            var isVoid = routine.IsVoid || endpoint.Void;
            var returnsSet = routine.ReturnsSet;
            var columnCount = routine.ColumnCount;
            var returnsRecordType = routine.ReturnsRecordType;
            var columnsTypeDescriptor = routine.ColumnsTypeDescriptor;
            var returnsUnnamedSet = routine.ReturnsUnnamedSet;

            if (endpoint.Login)
            {
                isVoid = false;
                returnsSet = false;
                columnCount = 1;
                returnsRecordType = false;
                columnsTypeDescriptor = [new TypeDescriptor("text")];
            }

            if (endpoint.Logout)
            {
                isVoid = true;
            }

            if (routineType == RoutineType.Table || routineType == RoutineType.View)
            {
                name = string.Concat(name, "-", endpoint.Method.ToString().ToLowerInvariant());
            }

            if (names.TryGetValue(name, out var count))
            {
                names[name] = count + 1;
                name = string.Concat(name, "-", count);
            }
            else
            {
                names.Add(name, 1);
            }
            name = SanitizeJavaScriptVariableName(name);
            var pascal = ConvertToPascalCase(name);
            var camel = ConvertToCamelCase(name);

            if (options.SkipFunctionNames.Contains(camel))
            {
                return false;
            }
            generated.Add((endpoint, camel, pascal));

            content.AppendLine();

            string? requestName = null;
            string[] paramNames = new string[paramCount];
            // Parameters that are filled server-side and cannot be set by the client are omitted from the
            // generated request shape when OmitAutomaticParameters is enabled (interface, query, body).
            bool[] omitParam = new bool[paramCount];
            int requestParamCount = 0;
            string? bodyParameterName = null;
            for (var i = 0; i < paramCount; i++)
            {
                var parameter = routine.Parameters[i];
                var descriptor = parameter.TypeDescriptor;//paramTypeDescriptors[i];
                if (options.OmitAutomaticParameters && endpoint.OmitParameterFromGeneratedRequest(parameter))
                {
                    omitParam[i] = true;
                    continue;
                }
                requestParamCount++;
                var nameSuffix = (descriptor.HasDefault || descriptor.CustomType is not null) ? "?" : "";
                paramNames[i] = QuoteJavaScriptVariableName($"{parameter.ConvertedName}{nameSuffix}");
                if (endpoint.IsBodyParameter(parameter))
                {
                    // Use the bare converted name for emission — NOT paramNames[i], which carries the TS
                    // optional "?" suffix (e.g. "responseBody?"). That suffix is only for the interface
                    // property declaration; it must not leak into the runtime property name used for the
                    // body expression (request.responseBody) or the query-exclusion key (["responseBody"]).
                    bodyParameterName = parameter.ConvertedName;
                }
            }
            string requestDesc = "";
            if (requestParamCount > 0)
            {
                StringBuilder req = new();
                requestName = $"I{pascal}Request";
                requestDesc = string.Concat(requestDesc, "{");
                var seenParamNames = new HashSet<string>(StringComparer.Ordinal);
                for (var i = 0; i < paramCount; i++)
                {
                    // Skip omitted (server-filled) parameters — their name was not assigned.
                    if (omitParam[i])
                    {
                        continue;
                    }
                    // Skip duplicate parameter names (e.g., when multiple HTTP custom types share field names)
                    if (!seenParamNames.Add(paramNames[i]))
                    {
                        continue;
                    }
                    var descriptor = routine.Parameters[i].TypeDescriptor;
                    var type = GetTsType(descriptor, false);
                    req.AppendLine($"    {paramNames[i]}: {type} | null;");
                    requestDesc = string.Concat(requestDesc, $"{paramNames[i]}: {type} | null;");
                }
                requestDesc = string.Concat(requestDesc, "}");
                if (modelsDict.TryGetValue(req.ToString(), out var newName))
                {
                    requestName = newName;
                }
                else
                {
                    if (!options.SkipTypes)
                    {
                        if (options.UniqueModels)
                        {
                            modelsDict.Add(req.ToString(), requestName);
                        }
                        req.Insert(0, $"{interfaceDecl} {requestName} {{{Environment.NewLine}");
                        req.AppendLine("}");
                        req.AppendLine();
                        interfaces.Append(req);
                    }
                }
            }

            string responseName = "void";
            bool json = false;
            string? returnExp = null;
            string GetReturnExp(string responseExp)
            {
                if (includeStatusCode)
                {
                    var errorCast = options.SkipTypes
                        ? options.ErrorExpression
                        : $"{options.ErrorExpression} as {options.ErrorTypeName}";
                    return string.Concat(
                        "return {",
                        Environment.NewLine,
                        "        status: response.status,",
                        Environment.NewLine,
                        "        response: ",
                        (responseExp == "await response.text()" ?
                            "response.ok ? " + responseExp + " : undefined!" :
                            string.Concat("response.ok ? ", responseExp, " : undefined!")),
                        ",",
                        Environment.NewLine,
                        $"        error: !response.ok && response.headers.get(\"content-length\") !== \"0\" ? {errorCast} : undefined",
                        Environment.NewLine,
                        "    };");
                }
                return string.Concat("return ", responseExp, ";");
            }

            // proxy_out: always returns raw upstream response (function runs first, then proxies to upstream).
            // proxy pass-through: when the routine is void, returns raw upstream response.
            // Transform proxies (non-void @proxy routines) return processed data — fall through to normal handling.
            // What the endpoint answers with is decided in one place for all generators (GetResponseKind). A response
            // that is not JSON or text of the routine's value is returned as it is: the response of an upstream
            // service, rows in a table format (an HTML table, an Excel file) and bytes (bytea).
            var responseKind = endpoint.Login || endpoint.Logout
                ? EndpointResponseKind.Routine
                : endpoint.GetResponseKind(_npgsqlRestoptions);
            var rawResponse = false;
            if (responseKind is EndpointResponseKind.Upstream or EndpointResponseKind.TableFormat or EndpointResponseKind.Binary && !urlOnly)
            {
                responseName = "Response";
                returnExp = "return response;";
                rawResponse = true;
            }
            else if (responseKind == EndpointResponseKind.CacheInvalidation && !urlOnly)
            {
                // the cache invalidation endpoint of a cached endpoint: the routine is not run
                responseName = "{ invalidated: boolean }";
                returnExp = GetReturnExp(options.SkipTypes ? "await response.json()" : $"await response.json() as {responseName}");
            }
            else if (responseKind == EndpointResponseKind.RawText && !urlOnly)
            {
                // the raw annotation: the values as text, not JSON
                responseName = "string";
                returnExp = GetReturnExp("await response.text()");
            }
            else if (routine.IsMultiCommand && routine.MultiCommandInfo is not null && !urlOnly && !endpoint.Void)
            {
                // Multi-command SQL file: generate response interface with one property per command result
                responseName = $"I{pascal}Response";
                StringBuilder mcResp = new();

                mcResp.AppendLine($"{interfaceDecl} {responseName} {{");
                foreach (var cmdInfo in routine.MultiCommandInfo)
                {
                    if (cmdInfo.IsSkipped) continue;
                    if (cmdInfo.ColumnCount == 0)
                    {
                        // Void command → rows affected count
                        mcResp.AppendLine($"    {cmdInfo.Name}: number;");
                    }
                    else if (cmdInfo.ColumnCount == 1 && cmdInfo.ReturnsUnnamedSet)
                    {
                        // Single column with UnnamedSingleColumnSet — flat array or scalar with @single
                        var tsType = GetTsType(cmdInfo.ColumnTypeDescriptors[0], true);
                        var arraySuffix = cmdInfo.IsSingle ? "" : "[]";
                        mcResp.AppendLine($"    {cmdInfo.Name}: {tsType}{arraySuffix};");
                    }
                    else if (cmdInfo.ColumnCount == 1)
                    {
                        // Single column — object array or object with @single
                        var tsType = GetTsType(cmdInfo.ColumnTypeDescriptors[0], true);
                        var arraySuffix = cmdInfo.IsSingle ? "" : "[]";
                        mcResp.AppendLine($"    {cmdInfo.Name}: {{ {cmdInfo.ColumnNames[0]}: {tsType} }}{arraySuffix};");
                    }
                    else
                    {
                        // Multiple columns — inline object type array or object with @single
                        var fields = new StringBuilder();
                        for (int ci = 0; ci < cmdInfo.ColumnCount; ci++)
                        {
                            if (ci > 0) fields.Append(", ");
                            fields.Append(cmdInfo.ColumnNames[ci]);
                            fields.Append(": ");
                            fields.Append(GetTsType(cmdInfo.ColumnTypeDescriptors[ci], true));
                        }
                        var arraySuffix = cmdInfo.IsSingle ? "" : "[]";
                        mcResp.AppendLine($"    {cmdInfo.Name}: {{ {fields} }}{arraySuffix};");
                    }
                }
                mcResp.AppendLine("}");
                mcResp.AppendLine();
                if (!options.SkipTypes)
                {
                    interfaces.Append(mcResp);
                }
                returnExp = GetReturnExp($"await response.json() as {responseName}");
            }
            else if (!isVoid && !urlOnly)
            {
                // An upload endpoint answers with what its routine returns. Routines that return a single json value
                // return the upload metadata (the usual way to write them): a list of file descriptions. Any other
                // routine returns something else, and the response is not described as file descriptions.
                var returnsUploadMetadata = returnsSet == false && columnCount == 1 && !returnsRecordType
                    && columnsTypeDescriptor.Length > 0 && columnsTypeDescriptor[0].IsJson;
                if (endpoint.Upload && !returnsUploadMetadata)
                {
                    responseName = "any";
                    returnExp = GetReturnExp("await response.json()");
                }
                else if (endpoint.Upload)
                {
                    responseName = $"I{pascal}Response";
                    StringBuilder resp = new();

                    resp.AppendLine($"{interfaceDecl} {responseName} {{");
                    resp.AppendLine("    type: string;");
                    resp.AppendLine("    fileName: string;");
                    resp.AppendLine("    contentType: string;");
                    resp.AppendLine("    size: number;");
                    resp.AppendLine("    success: boolean;");
                    resp.AppendLine("    status: string;");
                    resp.AppendLine("    [key: string]: string | number | boolean;");
                    resp.AppendLine("}");
                    resp.AppendLine();
                    interfaces.Append(resp);
                    responseName = string.Concat(responseName, "[]");
                    // Note: Don't set json = true here because upload endpoints use FormData,
                    // and the Content-Type header should be set automatically by the browser
                    if (!options.SkipTypes)
                    {
                        returnExp = GetReturnExp($"await response.json() as {responseName}");
                    }
                    else
                    {
                        returnExp = GetReturnExp("await response.json()");
                    }
                }
                else if (returnsSet == false && columnCount == 1 && !returnsRecordType)
                {
                    var descriptor = columnsTypeDescriptor[0];
                    responseName = descriptor.IsJson ? "any" : GetTsType(descriptor, true);
                    if (descriptor.IsArray)
                    {
                        json = true;
                        //if (options.SkipTypes is false)
                        //{
                        //    returnExp = GetReturnExp($"await response.json() as {responseName}[]");
                        //}
                        //else
                        //{
                        //    returnExp = GetReturnExp("await response.json()");
                        //}
                        returnExp = GetReturnExp("await response.json()");
                    }
                    else
                    {
                        if (descriptor.IsDate || descriptor.IsDateTime)
                        {
                            returnExp = GetReturnExp("new Date(await response.text())");
                        }
                        else if (descriptor.IsNumeric)
                        {
                            returnExp = GetReturnExp("Number(await response.text())");
                        }
                        else if (descriptor.IsBoolean)
                        {
                            returnExp = GetReturnExp("await response.text() == \"t\"");
                        }
                        else if (descriptor.IsJson)
                        {
                            returnExp = GetReturnExp("await response.json()");
                        }
                        else
                        {
                            returnExp = GetReturnExp("await response.text()");
                        }
                    }
                }
                else
                {
                    json = true;
                    if (returnsUnnamedSet)
                    {
                        if (columnCount > 0)
                        {
                            responseName = GetTsType(columnsTypeDescriptor[0], false);
                        }
                        else
                        {
                            responseName = "string[]";
                        }
                    }
                    else
                    {
                        StringBuilder resp = new();
                        responseName = $"I{pascal}Response";

                        // Check if nested JSON for composite types is enabled
                        // When false (default), composite fields are flattened in the JSON response
                        // When true, composite fields are nested under their column name
                        var useNestedCompositeTypes = endpoint.NestedJsonForCompositeTypes == true;

                        // Collect column indices to skip (expanded composite columns) - only when using nested types
                        HashSet<int> skipIndices = [];
                        if (useNestedCompositeTypes && routine.CompositeColumnInfo is not null)
                        {
                            foreach (var kvp in routine.CompositeColumnInfo)
                            {
                                // Skip all expanded column indices except the first one (which becomes the composite property)
                                foreach (var idx in kvp.Value.ExpandedColumnIndices.Skip(1))
                                {
                                    skipIndices.Add(idx);
                                }
                            }
                        }

                        for (var i = 0; i < columnCount; i++)
                        {
                            // Skip expanded composite columns (only when nested types are enabled)
                            if (skipIndices.Contains(i))
                            {
                                continue;
                            }

                            // Check if this is a nested composite column - only generate nested interface when NestedJsonForCompositeTypes is true
                            if (useNestedCompositeTypes &&
                                routine.CompositeColumnInfo is not null &&
                                routine.CompositeColumnInfo.TryGetValue(i, out var compositeInfo))
                            {
                                // Generate interface for this composite type if not already done
                                var compositeInterfaceName = GetOrCreateCompositeInterface(
                                    compositeInfo.FieldNames,
                                    compositeInfo.FieldDescriptors,
                                    compositeInfo.ConvertedColumnName,
                                    compositeTypeInterfaces,
                                    compositeInterfaces);
                                resp.AppendLine($"    {compositeInfo.ConvertedColumnName}: {compositeInterfaceName} | null;");
                                continue;
                            }

                            // Check if this is an array of composite types
                            if (routine.ArrayCompositeColumnInfo is not null &&
                                routine.ArrayCompositeColumnInfo.TryGetValue(i, out var arrayCompositeInfo))
                            {
                                // Generate interface for this composite type if not already done
                                var compositeInterfaceName = GetOrCreateCompositeInterface(
                                    arrayCompositeInfo.FieldNames,
                                    arrayCompositeInfo.FieldDescriptors,
                                    routine.ColumnNames[i],
                                    compositeTypeInterfaces,
                                    compositeInterfaces);
                                resp.AppendLine($"    {routine.ColumnNames[i]}: {compositeInterfaceName}[] | null;");
                                continue;
                            }

                            var descriptor = columnsTypeDescriptor[i];

                            // SQL file composite type column: expand fields to match actual JSON response
                            if (descriptor.IsCompositeType &&
                                descriptor.CompositeFieldNames is not null &&
                                descriptor.CompositeFieldDescriptors is not null)
                            {
                                if (useNestedCompositeTypes)
                                {
                                    // Nested mode: generate nested interface under column name
                                    var compositeInterfaceName = GetOrCreateCompositeInterface(
                                        descriptor.CompositeFieldNames,
                                        descriptor.CompositeFieldDescriptors,
                                        routine.ColumnNames[i],
                                        compositeTypeInterfaces,
                                        compositeInterfaces);
                                    resp.AppendLine($"    {routine.ColumnNames[i]}: {compositeInterfaceName} | null;");
                                }
                                else
                                {
                                    // Flat mode: inline each composite field as a separate property
                                    for (var fi = 0; fi < descriptor.CompositeFieldNames.Length; fi++)
                                    {
                                        var fieldName = ConvertToCamelCase(descriptor.CompositeFieldNames[fi]);
                                        var fieldDescriptor = descriptor.CompositeFieldDescriptors[fi];

                                        // Handle nested composite fields
                                        if (fieldDescriptor.CompositeFieldNames is not null &&
                                            fieldDescriptor.CompositeFieldDescriptors is not null)
                                        {
                                            var nestedInterfaceName = GetOrCreateCompositeInterface(
                                                fieldDescriptor.CompositeFieldNames,
                                                fieldDescriptor.CompositeFieldDescriptors,
                                                fieldName,
                                                compositeTypeInterfaces,
                                                compositeInterfaces);
                                            resp.AppendLine($"    {fieldName}: {nestedInterfaceName} | null;");
                                        }
                                        else if (fieldDescriptor.ArrayCompositeFieldNames is not null &&
                                                 fieldDescriptor.ArrayCompositeFieldDescriptors is not null)
                                        {
                                            var nestedInterfaceName = GetOrCreateCompositeInterface(
                                                fieldDescriptor.ArrayCompositeFieldNames,
                                                fieldDescriptor.ArrayCompositeFieldDescriptors,
                                                fieldName,
                                                compositeTypeInterfaces,
                                                compositeInterfaces);
                                            resp.AppendLine($"    {fieldName}: {nestedInterfaceName}[] | null;");
                                        }
                                        else
                                        {
                                            var fieldType = GetTsType(fieldDescriptor, false);
                                            resp.AppendLine($"    {fieldName}: {fieldType} | null;");
                                        }
                                    }
                                }
                                continue;
                            }

                            var type = GetTsType(descriptor, false);
                            if (descriptor.IsJson)
                            {
                                resp.AppendLine($"    {routine.ColumnNames[i]}: any; // JSON");
                            }
                            else
                            {
                                resp.AppendLine($"    {routine.ColumnNames[i]}: {type} | null;");
                            }
                        }

                        if (modelsDict.TryGetValue(resp.ToString(), out var newName))
                        {
                            responseName = newName;
                        }
                        else
                        {
                            if (!options.SkipTypes)
                            {
                                if (options.UniqueModels)
                                {
                                    modelsDict.Add(resp.ToString(), responseName);
                                }
                                resp.Insert(0, $"{interfaceDecl} {responseName} {{{Environment.NewLine}");
                                resp.AppendLine("}");
                                resp.AppendLine();
                                interfaces.Append(resp);
                            }
                        }
                    }
                    if (returnsSet && !endpoint.ReturnSingleRecord)
                    {
                        responseName = string.Concat(responseName, "[]");
                    }
                    if (!options.SkipTypes)
                    {
                        returnExp = GetReturnExp($"await response.json() as {responseName}");
                    }
                    else
                    {
                        returnExp = GetReturnExp("await response.json()");
                    }
                }
            }
            else
            {
                if (includeStatusCode)
                {
                    var errorCast = options.SkipTypes
                        ? options.ErrorExpression
                        : $"{options.ErrorExpression} as {options.ErrorTypeName}";
                    returnExp = string.Concat(
                        "return {",
                        Environment.NewLine,
                        "        status: response.status,",
                        Environment.NewLine,
                        $"        error: !response.ok && response.headers.get(\"content-length\") !== \"0\" ? {errorCast} : undefined",
                        Environment.NewLine,
                        "    };");
                }
            }

            string NewLine(string? input, int ident) =>
                input is null ? "" : string.Concat(Environment.NewLine, string.Concat(Enumerable.Repeat("    ", ident)), input);

            Dictionary<string, string> headersDict = [];
            if (json)
            {
                headersDict.Add("Content-Type", "\"application/json\"");
            }
            if (eventsStreamingEnabled && _npgsqlRestoptions?.ExecutionIdHeaderName is not null)
            {
                headersDict.Add(_npgsqlRestoptions.ExecutionIdHeaderName, "executionId");
            }
            if (options.CustomHeaders.Count > 0)
            {
                foreach (var header in options.CustomHeaders)
                {
                    if (string.IsNullOrEmpty(header.Value))
                    {
                        headersDict.Remove(header.Key);
                    }
                    else
                    {
                        headersDict[header.Key] = header.Value;
                    }
                }
            }

            var body = endpoint.RequestParamType == RequestParamType.BodyJson && requestName is not null ?
                @"body: JSON.stringify(request)" : null;

            // For path parameters, we need to exclude them from the query string and from the body
            var hasPathParams = endpoint.HasPathParameters;
            var pathParamCount = endpoint.PathParameters?.Length ?? 0;
            var bodyParamCount = bodyParameterName is not null ? 1 : 0;
            // requestParamCount already excludes omitted (server-filled) parameters; path parameters are
            // never omitted, so subtracting them and the body parameter yields the query parameter count.
            var queryParamCount = requestParamCount - pathParamCount - bodyParamCount;

            string qs;
            if (endpoint.RequestParamType == RequestParamType.QueryString && requestName is not null && queryParamCount > 0)
            {
                if (hasPathParams || bodyParameterName is not null)
                {
                    // Exclude path parameters and body parameter from query string
                    var exclusion = CreatePathParamExclusionExpression(
                        endpoint.PathParameters ?? [],
                        bodyParameterName);
                    qs = $" + parseQuery(({exclusion})";
                }
                else
                {
                    qs = " + parseQuery(request)";
                }
            }
            else
            {
                qs = "";
            }

            string? parameters = null;
            List<(string name, string type, string desc)> paramComments = new();

            if (requestName is not null) 
            {
                if (!string.IsNullOrEmpty(parameters))
                {
                    parameters = string.Concat(parameters, ",", Environment.NewLine);
                }
                else
                {
                    parameters = string.Concat(parameters, Environment.NewLine);
                }
                
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    request: ", requestName);
                }
                else
                {
                    parameters = string.Concat(parameters, "    request");
                }
                paramComments.Add(("request", requestDesc, "Object containing request parameters."));
            }
            if (eventsStreamingEnabled)
            {
                if (!string.IsNullOrEmpty(parameters))
                {
                    parameters = string.Concat(parameters, ",", Environment.NewLine);
                }
                else
                {
                    parameters = string.Concat(parameters, Environment.NewLine);
                }
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    onMessage?: (message: string) => void");
                }
                else
                {
                    parameters = string.Concat(parameters, "    onMessage");
                }
                paramComments.Add(("onMessage", "(message: string) => void", "Optional callback function to handle incoming SSE messages."));
                parameters = string.Concat(parameters, ",", Environment.NewLine);
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    id: string | undefined = undefined");
                }
                else
                {
                    parameters = string.Concat(parameters, "    id = undefined");
                }
                paramComments.Add(("id", "string | undefined", "Optional execution ID for SSE connection. When supplied, only EventSource object with this ID in query string will will receive events."));
                
                parameters = string.Concat(parameters, ",", Environment.NewLine);
                parameters = string.Concat(parameters, "    closeAfterMs = 1000");
                paramComments.Add(("closeAfterMs", "number", "Time in milliseconds to wait before closing the EventSource connection. Used only when onMessage callback is provided."));
                parameters = string.Concat(parameters, ",", Environment.NewLine);
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    awaitConnectionMs: number | undefined = 0");
                }
                else
                {
                    parameters = string.Concat(parameters, "    awaitConnectionMs = 0");
                }
                paramComments.Add(("awaitConnectionMs", "number", "Time in milliseconds to wait after opening the EventSource connection before sending the request. Used only when onMessage callback is provided."));
            }
            if (includeParseUrlParam)
            {
                if (!string.IsNullOrEmpty(parameters))
                {
                    parameters = string.Concat(parameters, ",", Environment.NewLine);
                }
                else
                {
                    parameters = string.Concat(parameters, Environment.NewLine);
                }
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    parseUrl: (url: string) => string = url => url");
                }
                else
                {
                    parameters = string.Concat(parameters, "    parseUrl = url => url");
                }
                paramComments.Add(("parseUrl", "(url: string) => string", "Optional function to parse constructed URL before making the request."));
            }
            if (includeParseRequestParam)
            {
                if (!string.IsNullOrEmpty(parameters))
                {
                    parameters = string.Concat(parameters, ",", Environment.NewLine);
                }
                else
                {
                    parameters = string.Concat(parameters, Environment.NewLine);
                }
                if (!options.SkipTypes)
                {
                    parameters = string.Concat(parameters, "    parseRequest: (request: RequestInit) => RequestInit = request => request");
                }
                else
                {
                    parameters = string.Concat(parameters, "    parseRequest = request => request");
                }
                paramComments.Add(("parseRequest", "(request: RequestInit) => RequestInit", "Optional function to parse constructed request before making the request."));
            }
            if (!string.IsNullOrEmpty(parameters))
            {
                parameters = string.Concat(parameters, Environment.NewLine);
            }

            string url;
            // Convert path for template literals if it has path parameters
            var pathForUrl = hasPathParams ? ConvertPathToTemplateLiteral(endpoint.Path) : endpoint.Path;

            if (!exportUrl)
            {
                if (hasPathParams)
                {
                    // Use template literal for path parameters
                    url = includeParseUrlParam ?
                        string.Format("parseUrl(`${{baseUrl}}{0}`{1})", pathForUrl, qs) :
                        string.Format("`${{baseUrl}}{0}`{1}", pathForUrl, qs);
                }
                else
                {
                    url = includeParseUrlParam ?
                        string.Format("parseUrl(baseUrl + \"{0}\"{1})", endpoint.Path, qs) :
                        string.Format("baseUrl + \"{0}\"{1}", endpoint.Path, qs);
                }
            }
            else
            {
                url = includeParseUrlParam ?
                    (requestName is not null && body is null ? string.Format("parseUrl({0}Url(request))", camel) : string.Format("parseUrl({0}Url())", camel)) :
                    (requestName is not null && body is null ? string.Format("{0}Url(request)", camel) : string.Format("{0}Url()", camel));

                if (!lastContentHeaderWasUrl)
                {
                    contentHeader.AppendLine();
                }
                lastContentHeaderWasUrl = true;
                if (!options.SkipTypes)
                {
                    if (hasPathParams)
                    {
                        contentHeader.AppendLine(string.Format(
                            "export const {0}Url = {1} => `${{baseUrl}}{2}`{3};",
                            camel,
                            requestName is not null ? string.Format("(request: {0})", requestName) : "()",
                            pathForUrl,
                            qs));
                    }
                    else
                    {
                        contentHeader.AppendLine(string.Format(
                            "export const {0}Url = {1} => baseUrl + \"{2}\"{3};",
                            camel,
                            requestName is not null && body is null ? string.Format("(request: {0})", requestName) : "()",
                            endpoint.Path,
                            qs));
                    }
                }
                else
                {
                    if (hasPathParams)
                    {
                        contentHeader.AppendLine(string.Format(
                            "export const {0}Url = {1} => `${{baseUrl}}{2}`{3};",
                            camel,
                            requestName is not null ? "request" : "()",
                            pathForUrl,
                            qs));
                    }
                    else
                    {
                        contentHeader.AppendLine(string.Format(
                            "export const {0}Url = {1} => baseUrl + \"{2}\"{3};",
                            camel,
                            requestName is not null && body is null ? "request" : "()",
                            endpoint.Path,
                            qs));
                    }
                }
            }
            if (urlOnly)
            {
                return true;
            }

            string? createEventSourceFunc = null;
            if (eventsStreamingEnabled)
            {
                createEventSourceFunc = string.Concat("create", pascal, "EventSource");
                contentHeader.AppendLine(string.Format(
                    "{0}const {1} = {2} => new EventSource(baseUrl + \"{3}?\" + id);",
                    options.ExportEventSources ? "export " : "", //0
                    createEventSourceFunc, //1
                    options.SkipTypes ? "(id = \"\")" : "(id: string = \"\")", //2
                    endpoint.SseEventsPath)); //3
                lastContentHeaderWasUrl = false;
            }

            // Emit the request body for a designated body parameter only when the method can carry one.
            // fetch() forbids a body on GET, so a GET endpoint with @body_parameter_name still excludes
            // that parameter from the query string (above) but does not send it as a body — e.g. when it
            // is server-filled (an HTTP Custom Type field) and forwarded by a proxy POST upstream.
            if (body is null && bodyParameterName is not null && endpoint.Method != Method.GET)
            {
                body = $"body: request.{bodyParameterName}";
            }

            string resultType;
            if (rawResponse)
            {
                // The function returns the fetch Response itself (return response;), never the
                // {status, response, error} object - also when status codes are included.
                resultType = responseName;
            }
            else if (string.Equals(responseName, "void", StringComparison.OrdinalIgnoreCase))
            {
                if (includeStatusCode)
                {
                    resultType = options.SkipTypes
                        ? string.Concat("{status: number, error: ", options.ErrorType, "}")
                        : string.Concat("{status: number, error: ", options.ErrorTypeName, " | undefined}");
                }
                else
                {
                    resultType = responseName;
                }
            }
            else
            {
                if (includeStatusCode)
                {
                    resultType = options.SkipTypes
                        ? string.Concat("{status: number, response: ", responseName, ", error: ", options.ErrorType, "}")
                        : string.Concat(options.ResultTypeName, "<", responseName, ">");
                }
                else
                {
                    resultType = responseName;
                }
            }

            if (endpoint.Upload)
            {
                string onloadExp;
                if (!isVoid)
                {
                    var uploadErrorType = options.SkipTypes
                        ? (options.ErrorType.EndsWith(" | undefined") ? options.ErrorType[..^12] : options.ErrorType)
                        : options.ErrorTypeName;
                    if (includeStatusCode)
                    {
                        if (!options.SkipTypes)
                        {
                            onloadExp = $$"""
                                    xhr.onload = function () {
                                        if (this.status >= 200 && this.status < 300) {
                                            resolve({status: this.status, response: JSON.parse(this.responseText) as {{responseName}}, error: undefined});
                                        } else {
                                            resolve({status: this.status, response: [], error: JSON.parse(this.responseText) as {{uploadErrorType}}});
                                        }
                                    };
                            """;
                        }
                        else
                        {
                            onloadExp =
                                """
                                    xhr.onload = function () {
                                        if (this.status >= 200 && this.status < 300) {
                                            resolve({status: this.status, response: JSON.parse(this.responseText), error: undefined});
                                        } else {
                                            resolve({status: this.status, response: [], error: JSON.parse(this.responseText)});
                                        }
                                    };
                            """;
                        }
                    }
                    else
                    {
                        if (!options.SkipTypes)
                        {
                            onloadExp = $$"""
                                    xhr.onload = function () {
                                        if (this.status >= 200 && this.status < 300) {
                                            resolve(JSON.parse(this.responseText) as {{responseName}});
                                        } else {
                                            throw new Error(this.responseText);
                                        }
                                    };
                            """;
                        }
                        else
                        {
                            onloadExp =
                                """
                                    xhr.onload = function () {
                                        if (this.status >= 200 && this.status < 300) {
                                            resolve(JSON.parse(this.responseText));
                                        } else {
                                            throw new Error(this.responseText);
                                        }
                                    };
                            """;
                        }
                    }
                }
                else
                {
                    onloadExp =
                    """
                            xhr.onload = function () {
                                resolve(this.status);
                            };
                    """;
                }
                string sendExp;
                if (eventsStreamingEnabled)
                {
                    sendExp = string.Format(
                    """
                            let eventSource: EventSource;
                            if (onMessage) {{
                                eventSource = {0}(executionId);
                                eventSource.onmessage = {1} => {{
                                    onMessage(event.data);
                                }};
                                if (awaitConnectionMs !== undefined) {{
                                    await new Promise(resolve => setTimeout(resolve, awaitConnectionMs));
                                }}
                            }}
                            try {{
                                xhr.send(formData);
                            }}
                            finally {{
                                if (onMessage) {{
                                    setTimeout(() => eventSource.close(), closeAfterMs);
                                }}
                            }}
                    """,
                    createEventSourceFunc, // 0
                    options.SkipTypes ? "event" : "(event: MessageEvent)"); // 1;
                }
                else
                {
                    sendExp =
                    """
                            xhr.send(formData);
                    """;
                }
                string? headers = null;
                if (headersDict.Count > 0)
                {
                    headers = string.Join("", headersDict.Select(h => NewLine($"xhr.setRequestHeader({Quote(h.Key)}, {h.Value});", 2)));
                }
                if (!options.SkipTypes)
                {
                    //returnExp = $"{{status: this.status, response: JSON.parse(this.responseText) as {responseName}}}";
                    parameters = (parameters ?? "").Trim('\n', '\r').Replace("RequestInit", "XMLHttpRequest");
                    content.AppendLine(string.Format(
                    """
                    /**
                    {0}
                    */
                    export async function {1}(
                        files: FileList | null,
                    {2},
                        progress?: (loaded: number, total: number) => void,{3}
                    ): Promise<{4}> {{
                        return new Promise((resolve, reject) => {{
                            if (!files || files.length === 0) {{
                                reject(new Error("No files to upload"));
                                return;
                            }}
                            var xhr = new XMLHttpRequest();{11}
                            if (progress) {{
                                xhr.upload.addEventListener(
                                    "progress",
                                    (event) => {{
                                        if (event.lengthComputable && progress) {{
                                            progress(event.loaded, event.total);
                                        }}
                                    }},
                                    false
                                );
                            }}{5}
                            xhr.onerror = function () {{
                                reject({{
                                    xhr: this, 
                                    status: this.status,
                                    statusText: this.statusText || 'Network error occurred',
                                    response: this.response
                                }});
                            }};
                            xhr.open("POST", {6});{10}{7}
                            const formData = new FormData();
                            for(let i = 0; i < files.length; i++) {{
                                const file = files[i];
                                formData.append("file", file, file.name);
                            }}{8}{9}
                        }});
                    }}
                    """,
                        GetComment(routine, resultType, paramComments),//0
                        camel,//1
                        parameters,//2
                        options.XsrfTokenHeaderName is not null ?
                        string.Format("""
                        {0}    xsrfToken?: string
                        """, Environment.NewLine) : "", //3
                        resultType,//4
                        NewLine(onloadExp, 0),//5
                        url,//6
                        options.XsrfTokenHeaderName is not null ?
                        NewLine(string.Format("""
                                if (xsrfToken) {{
                                    xhr.setRequestHeader("{0}", xsrfToken);
                                }}
                        """, options.XsrfTokenHeaderName), 0) : "", //7
                        includeParseRequestParam ? NewLine(
                        """
                                if (parseRequest) {
                                    const modifiedXhr = parseRequest(xhr);
                                    if (modifiedXhr instanceof XMLHttpRequest) {
                                        xhr = modifiedXhr;
                                    } else {
                                        console.warn('parseRequest did not return an XMLHttpRequest object');
                                    }
                                }
                        """, 0) : "", //8
                        NewLine(sendExp, 0), //9
                        headers, //10
                        eventsStreamingEnabled ? NewLine("const executionId = id ? id : window.crypto.randomUUID();", 2) : "" //11
                     ));
                }
                else
                {
                    resultType = $"{{status: number, response: object[], error: {options.ErrorType}}}";
                    //returnExp = "{status: this.status, response: JSON.parse(this.responseText)}";
                    parameters = (parameters ?? "").Trim('\n', '\r');
                    content.AppendLine(string.Format(
                    """
                    /**
                    {0}
                    */
                    export async function {1}(
                        files,
                    {2},
                        progress,{3}
                    ) {{
                        return new Promise((resolve, reject) => {{
                            if (!files || files.length === 0) {{
                                reject(new Error("No files to upload"));
                                return;
                            }}
                            var xhr = new XMLHttpRequest();{10}
                            if (progress) {{
                                xhr.upload.addEventListener(
                                    "progress",
                                    (event) => {{
                                        if (event.lengthComputable && progress) {{
                                            progress(event.loaded, event.total);
                                        }}
                                    }},
                                    false
                                );
                            }}{4}
                            xhr.onerror = function () {{
                                reject({{
                                    xhr: this, 
                                    status: this.status,
                                    statusText: this.statusText || 'Network error occurred',
                                    response: this.response
                                }});
                            }};
                            xhr.open("POST", {5});{9}{6}
                            const formData = new FormData();
                            for(let i = 0; i < files.length; i++) {{
                                const file = files[i];
                                formData.append("file", file, file.name);
                            }}{7}{8}
                        }});
                    }}
                    """,
                        GetComment(routine, resultType, paramComments),//0
                        camel,//1
                        parameters,//2
                        options.XsrfTokenHeaderName is not null ?
                        string.Format("""
                        {0}    xsrfToken
                        """, Environment.NewLine) : "", //3
                        NewLine(onloadExp, 0),//4
                        url,//5
                        options.XsrfTokenHeaderName is not null ?
                        NewLine(string.Format("""
                                if (xsrfToken) {{
                                    xhr.setRequestHeader("{0}", xsrfToken);
                                }}
                        """, options.XsrfTokenHeaderName), 0) : "", //6
                        includeParseRequestParam ? NewLine(
                        """
                                if (parseRequest) {
                                    const modifiedXhr = parseRequest(xhr);
                                    if (modifiedXhr instanceof XMLHttpRequest) {
                                        xhr = modifiedXhr;
                                    } else {
                                        console.warn('parseRequest did not return an XMLHttpRequest object');
                                    }
                                }
                        """, 0) : "", //7
                        NewLine(sendExp, 0),//8
                        headers, //9
                        eventsStreamingEnabled ? NewLine("const executionId = id ? id : window.crypto.randomUUID();", 2) : "" //10
                     ));

                }
            }
            else
            {
                string funcBody;
                string? headers = null;
                if (eventsStreamingEnabled)
                {
                    if (headersDict.Count > 0)
                    {
                        headers = "headers: {" + string.Join(", ", headersDict.Select(h => NewLine($"{Quote(h.Key)}: {h.Value}", 4))) + NewLine("},", 3);
                    }
                    funcBody = string.Format(
                    """
                    const executionId = id ? id : window.crypto.randomUUID();
                    let eventSource: EventSource;
                    if (onMessage) {{
                        eventSource = {0}(executionId);
                        eventSource.onmessage = {1} => {{
                            onMessage(event.data);
                        }};
                        if (awaitConnectionMs !== undefined) {{
                            await new Promise(resolve => setTimeout(resolve, awaitConnectionMs));
                        }}
                    }}
                    try {{
                        {2}await fetch({3}, {4}{{
                            method: "{5}",{6}{7}
                        }}{8});{9}
                    }}
                    finally {{
                        if (onMessage) {{
                            setTimeout(() => eventSource.close(), closeAfterMs);
                        }}
                    }}
                """,
                    createEventSourceFunc, // 0
                    options.SkipTypes ? "event" : "(event: MessageEvent)", // 1
                    isVoid && !includeStatusCode ? "" : "const response = ",//2
                    url,//3
                    includeParseRequestParam ? "parseRequest(" : "",//4
                    endpoint.Method,//5
                    NewLine(headers, 3),//6
                    NewLine(body, 3),//7
                    includeParseRequestParam ? ")" : "",//8
                    NewLine(
                        returnExp?.Replace(
                                string.Concat(Environment.NewLine, "    "), 
                                string.Concat(Environment.NewLine, string.Concat(Enumerable.Repeat("    ", 2)))
                                ), 2));//9
                }
                else
                {
                    if (headersDict.Count > 0)
                    {
                        headers = "headers: {" + string.Join(", ", headersDict.Select(h => NewLine($"{Quote(h.Key)}: {h.Value}", 3))) + NewLine("},", 2);
                    }
                    funcBody = string.Format(
                    """
                    {0}await fetch({1}, {2}{{
                        method: "{3}",{4}{5}
                    }}{6});{7}
                """,
                    isVoid && !includeStatusCode && !endpoint.IsProxy && !endpoint.IsProxyOut ? "" : "const response = ",//0
                    url,//1
                    includeParseRequestParam ? "parseRequest(" : "",//2
                    endpoint.Method,//3
                    NewLine(headers, 2),//4
                    NewLine(body, 2),//5
                    includeParseRequestParam ? ")" : "",//6
                    NewLine(returnExp, 1));//7
                }

                if (!options.SkipTypes)
                {
                    content.AppendLine(string.Format(
                        """
                /**
                {0}
                */
                export async function {1}({2}) : Promise<{3}> {{
                {4}
                """,
                        GetComment(routine, resultType, paramComments), // 0
                        camel, // 1
                        parameters,  // 2
                        resultType,  // 3
                        funcBody));  // 4
                    content.AppendLine("}");
                }
                else
                {
                    content.AppendLine(string.Format(
                        """
                /**
                {0}
                */
                export async function {1}({2}) {{
                {3}
                """,
                        GetComment(routine, resultType, paramComments),
                        camel,
                        parameters,
                        funcBody));
                    content.AppendLine("}");
                }
            }
            // TanStack Query hooks: only plain fetch functions are eligible. SSE, upload and
            // url-only endpoints (the latter returned earlier above) are skipped, as are routines
            // opted out with the tsclient_hooks=off annotation.
            if (hooksFileName is not null &&
                !endpoint.Upload &&
                !eventsStreamingEnabled &&
                endpoint.CustomParameters.ParameterEnabled(Hooks) is not false)
            {
                // GET and QUERY are both safe, idempotent read methods -> useQuery; everything else -> useMutation.
                hookEntries.Add((camel, pascal, endpoint.Method is Method.GET or Method.QUERY, requestName is not null));
            }
            return true;
        } // void Handle
    }

    /// <summary>
    /// Writes the TanStack Query (React Query) hooks module for one generated client module:
    /// useQuery hooks for GET endpoints, useMutation hooks for everything else, importing the
    /// client functions via a relative import. Types are derived from the client functions
    /// (Parameters / Awaited-ReturnType), so the hooks file never references request/response
    /// type names directly (they are not reliably exported).
    /// </summary>
    private static void ReportGenerated(string fileName, string text, List<(RoutineEndpoint Endpoint, string Camel, string Pascal)> generated)
    {
        EndpointReport.AddGenerated("tsclient", fileName, "client", text,
            generated.Select(g => (g.Endpoint, g.Camel, new[] { $"function {g.Camel}(", $"const {g.Camel}Url " })));
    }

    private void WriteHooks(string? hooksFileName, string clientFileName, List<(string Camel, string Pascal, bool IsGet, bool HasRequest)> hookEntries,
        List<(RoutineEndpoint Endpoint, string Camel, string Pascal)> generated)
    {
        // No eligible routines in this module - don't write an empty hooks file.
        if (hooksFileName is null || hookEntries.Count == 0)
        {
            return;
        }
        if (!_reactQuery.FileOverwrite && File.Exists(hooksFileName))
        {
            return;
        }
        var dir = Path.GetDirectoryName(hooksFileName);
        if (dir is not null && !Directory.Exists(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var prefix = _reactQuery.QueryKeyPrefix is not null ? $"\"{_reactQuery.QueryKeyPrefix}\", " : "";

        StringBuilder sb = new();
        sb.AppendLine("import {");
        sb.AppendLine("    useQuery,");
        sb.AppendLine("    useMutation,");
        sb.AppendLine("    type UseQueryOptions,");
        sb.AppendLine("    type UseMutationOptions,");
        sb.AppendLine($"}} from \"{_reactQuery.ImportFrom}\";");
        sb.AppendLine($"import * as api from \"{GetRelativeModuleImport(hooksFileName, clientFileName)}\";");

        // future: @invalidates annotation will generate onSuccess invalidation
        // against the exported key factories
        foreach (var (camel, pascal, isGet, hasRequest) in hookEntries)
        {
            sb.AppendLine();
            if (hasRequest)
            {
                sb.AppendLine($"type {pascal}Request = Parameters<typeof api.{camel}>[0];");
            }
            sb.AppendLine($"type {pascal}Result = Awaited<ReturnType<typeof api.{camel}>>;");
            sb.AppendLine();

            if (isGet)
            {
                if (_reactQuery.ExposeQueryKeys)
                {
                    sb.AppendLine($"export const {camel}Keys = {{");
                    sb.AppendLine($"    all: [{prefix}\"{camel}\"] as const,");
                    if (hasRequest)
                    {
                        sb.AppendLine($"    byRequest: (request: {pascal}Request) =>");
                        sb.AppendLine($"        [{prefix}\"{camel}\", request] as const,");
                    }
                    sb.AppendLine("};");
                    sb.AppendLine();
                }
                sb.AppendLine($"export function use{pascal}(");
                if (hasRequest)
                {
                    sb.AppendLine($"    request: {pascal}Request,");
                }
                sb.AppendLine("    options?: Omit<");
                sb.AppendLine($"        UseQueryOptions<{pascal}Result>,");
                sb.AppendLine("        \"queryKey\" | \"queryFn\"");
                sb.AppendLine("    >,");
                sb.AppendLine(") {");
                sb.AppendLine("    return useQuery({");
                if (_reactQuery.ExposeQueryKeys)
                {
                    sb.AppendLine(hasRequest
                        ? $"        queryKey: {camel}Keys.byRequest(request),"
                        : $"        queryKey: {camel}Keys.all,");
                }
                else
                {
                    sb.AppendLine(hasRequest
                        ? $"        queryKey: [{prefix}\"{camel}\", request] as const,"
                        : $"        queryKey: [{prefix}\"{camel}\"] as const,");
                }
                sb.AppendLine(hasRequest
                    ? $"        queryFn: () => api.{camel}(request),"
                    : $"        queryFn: () => api.{camel}(),");
                sb.AppendLine("        ...options,");
                sb.AppendLine("    });");
                sb.AppendLine("}");
            }
            else
            {
                sb.AppendLine($"export function use{pascal}Mutation(");
                sb.AppendLine("    options?: Omit<");
                sb.AppendLine(hasRequest
                    ? $"        UseMutationOptions<{pascal}Result, unknown, {pascal}Request>,"
                    : $"        UseMutationOptions<{pascal}Result, unknown, void>,");
                sb.AppendLine("        \"mutationFn\"");
                sb.AppendLine("    >,");
                sb.AppendLine(") {");
                sb.AppendLine("    return useMutation({");
                sb.AppendLine(hasRequest
                    ? $"        mutationFn: (request: {pascal}Request) => api.{camel}(request),"
                    : $"        mutationFn: () => api.{camel}(),");
                sb.AppendLine("        ...options,");
                sb.AppendLine("    });");
                sb.AppendLine("}");
            }
        }

        if (_reactQuery.HeaderLines.Count > 0)
        {
            var now = DateTime.Now.ToString("O");
            sb.Insert(0, string.Concat(string.Join(
                Environment.NewLine,
                _reactQuery.HeaderLines.Select(l => string.Format(l, now).Trim())), Environment.NewLine)
            );
        }

        File.WriteAllText(hooksFileName, sb.ToString());
        var hooked = hookEntries.Select(h => h.Camel).ToHashSet();
        EndpointReport.AddGenerated("tsclient", hooksFileName, "hooks", sb.ToString(),
            generated.Where(g => hooked.Contains(g.Camel)).Select(g => (g.Endpoint, $"use{g.Pascal}", new[] { $"function use{g.Pascal}(", $"function use{g.Pascal}Mutation(" })));
        _filesCreated++;
        Logger?.LogTrace("Created TanStack Query hooks file: {hooksFileName}", hooksFileName);
    }

    /// <summary>
    /// Relative import specifier from the hooks module to its client module
    /// (extension stripped, always explicitly relative).
    /// </summary>
    private static string GetRelativeModuleImport(string hooksFileName, string clientFileName)
    {
        var hooksDir = Path.GetDirectoryName(Path.GetFullPath(hooksFileName)) ?? "";
        var relative = Path.GetRelativePath(hooksDir, Path.GetFullPath(clientFileName)).Replace('\\', '/');
        if (relative.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
        {
            relative = relative[..^3];
        }
        if (!relative.StartsWith('.'))
        {
            relative = "./" + relative;
        }
        return relative;
    }

    //paramComments.Add(("parseRequest", "(request: RequestInit) => RequestInit", "Optional function to parse constructed request before making the request."));
    private string GetComment(Routine routine, string resultType, List<(string name, string type, string desc)>? paramComments)
    {
        StringBuilder sb = new();
        if (options.CommentHeader != CommentHeader.None)
        {
            var comment = options.CommentHeader switch
            {
                CommentHeader.Simple => routine.SimpleDefinition,
                CommentHeader.Full => routine.FullDefinition,
                _ => "",
            };
            foreach (var line in comment.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (line == "\r")
                {
                    continue;
                }
                sb.AppendLine(string.Concat("* ", line.TrimEnd('\r')));
            }

            //sb.AppendLine("* ");
            //sb.AppendLine("* @remarks");
            //sb.AppendLine(string.Format("* {0} {1}", endpoint.Method, endpoint.Url));
            if (options.CommentHeaderIncludeComments && !string.IsNullOrEmpty(routine.Comment?.Trim()))
            {
                sb.AppendLine("* ");
                sb.AppendLine("* @remarks");
                var lines = routine
                    .Comment
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries);

                if (routine.Type == RoutineType.SqlFile)
                {
                    // SQL files: output comment lines, stripping leading @ to avoid
                    // conflicting with JSDoc tags (@param, @returns, etc.)
                    foreach (var line in lines)
                    {
                        if (line == "\r")
                        {
                            continue;
                        }
                        var trimmed = line.TrimEnd('\r');
                        var content = trimmed.TrimStart();
                        if (content.StartsWith('@'))
                        {
                            // Strip the @ prefix — annotation names work without it
                            trimmed = string.Concat(trimmed.AsSpan(0, trimmed.Length - content.Length), content.AsSpan(1));
                        }
                        sb.AppendLine(string.Concat("* ", trimmed));
                    }
                }
                else
                {
                    // Functions/procedures: wrap in COMMENT ON statement
                    foreach (var (line, index) in lines.Select((l, i) => (l, i)))
                    {
                        if (line == "\r" && index > 0)
                        {
                            continue;
                        }
                        var commentLine = line.Replace("'", "''").TrimEnd('\r');
                        // Strip leading @ to avoid conflicting with JSDoc tags
                        var content = commentLine.TrimStart();
                        if (content.StartsWith('@'))
                        {
                            commentLine = string.Concat(commentLine.AsSpan(0, commentLine.Length - content.Length), content.AsSpan(1));
                        }
                        if (index == 0)
                        {
                            commentLine = string.Concat($"comment on {routine.Type.ToString().ToLowerInvariant()} {routine.Schema}.{routine.Name} is '", commentLine);
                        }
                        else if (index == lines.Length - 1)
                        {
                            commentLine = string.Concat(commentLine, "';");
                        }
                        sb.AppendLine(string.Concat("* ", commentLine));
                    }
                }
            }
        }
        else
        {
            //sb.AppendLine(string.Format("* {0} {1}", endpoint.Method, endpoint.Url));
        }
        sb.AppendLine("* ");

        foreach (var pc in paramComments ?? [])
        {
            if (options.SkipTypes)
            {
                sb.AppendLine(string.Concat("* @param {", pc.type, "} ", pc.name, " - ", pc.desc));
            }
            else
            {
                sb.AppendLine(string.Concat("* @param ", pc.name, " - ", pc.desc));
            }
        }
        // if (string.IsNullOrEmpty(parameters) is false)
        // {
        //     foreach(var p in parameters.Trim().Split(','))
        //     {
        //         var param = p.Trim();
        //         if (string.IsNullOrEmpty(param))
        //         {
        //             continue;
        //         }
        //         if (param.Contains(':'))
        //         {
        //             var parts = param.Split(':');
        //             var name = parts[0].Trim();
        //             var type = string.Join(':', parts[1..]).Trim();
        //             if (type.Contains(" = "))
        //             {
        //                 type = type.Split(" = ")[0].Trim();
        //             }
        //             sb.AppendLine(string.Concat("* @param {", type, "} ", name.Trim('?')));
        //         }
        //         else
        //         {
        //             if (param.Contains('='))
        //             {
        //                 param = param.Split('=')[0].Trim();
        //             }
        //             sb.AppendLine(string.Concat("* @param ", param.Trim('?')));
        //         }
        //     }
        // }
        
        if (!string.IsNullOrEmpty(resultType))
        {
            if (resultType.StartsWith('{') && resultType.EndsWith('}'))
            {
                sb.AppendLine(string.Concat("* @returns ", resultType));
            }
            else
            {
                sb.AppendLine(string.Concat("* @returns {", resultType, "}"));
            }
        }
        if (routine.Type != RoutineType.SqlFile)
        {
            sb.AppendLine("* ");
            sb.Append(string.Format("* @see {0} {1}.{2}", routine.Type.ToString().ToUpperInvariant(), routine.Schema, routine.Name));
        }
        // The text goes inside a /** ... */ block: a "*/" in a routine comment or definition (e.g. a /* ... */ comment
        // in the body with CommentHeader Full) would end the block early and turn the rest into code.
        return sb.ToString().TrimEnd('\n', '\r').Replace("*/", "*\\/");
    }

    private string GetTsType(TypeDescriptor descriptor, bool useDateType)
    {
        var type = "string";
        
        if (useDateType && (descriptor.IsDate || descriptor.IsDateTime))
        {
            type = "Date";
        }
        else if (descriptor.IsNumeric)
        {
            type = "number";
        }
        else if (descriptor.IsBoolean)
        {
            type = "boolean";
        }
        else if (descriptor.IsJson)
        {
            type = options.DefaultJsonType;
        }

        if (descriptor.IsArray)
        {
            type = string.Concat(type, "[]");
        }
        return type;
    }

    private static readonly char[] separator = ['_', '-', '/', '\\'];

    public string SanitizeJavaScriptVariableName(string name)
    {
        // Replace invalid starting characters with underscore
        name = InvalidChars1().Replace(name, "_");

        // Replace any other invalid characters with underscore
        name = InvalidChars2().Replace(name, "_");

        return name;
    }

    public string QuoteJavaScriptVariableName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }

        var invalidChars1 = InvalidChars1();
        var invalidChars2 = InvalidChars2();

        if (name.EndsWith('?'))
        {
            var part = name[..^1];
            if (invalidChars1.IsMatch(part) || invalidChars2.IsMatch(part))
            {
                return $"\"{part}\"?";
            }
            return name;
        }

        if (invalidChars1.IsMatch(name) || invalidChars2.IsMatch(name))
        {
            return $"\"{name}\"";
        }

        return name;
    }

    public static string ConvertToPascalCase(string value)
    {
        return value
            .Split(separator, StringSplitOptions.RemoveEmptyEntries)
            .Select((s) =>
                string.Concat(char.ToUpperInvariant(s[0]), s[1..]))
            .Aggregate(string.Empty, string.Concat)
            .Trim('"');
    }

    public static string ConvertToCamelCase(string value)
    {
        return value
            .Split(separator, StringSplitOptions.RemoveEmptyEntries)
            .Select((s, i) =>
                string.Concat(i == 0 ? char.ToLowerInvariant(s[0]) : char.ToUpperInvariant(s[0]), s[1..]))
            .Aggregate(string.Empty, string.Concat)
            .Trim('"');
    }

    private string GetHost()
    {
        if (!options.IncludeHost)
        {
            return "";
        }
        if (options.CustomHost is not null)
        {
            return options.CustomHost;
        }
        string? host = null;
        if (_builder is WebApplication app)
        {
            if (app.Urls.Count != 0)
            {
                host = app.Urls.FirstOrDefault();
            }
            else
            {
                var section = app.Configuration.GetSection("ASPNETCORE_URLS");
                if (section.Value is not null)
                {
                    host = section.Value.Split(";").LastOrDefault();
                }
                if (host is null && app.Configuration["urls"] is not null)
                {
                    host = app.Configuration["urls"];
                }
            }
        }
        // default, assumed host
        host ??= "http://localhost:5000";
        return host;
    }

    public string Quote(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return name;
        }
        if (!( 
            (name.StartsWith('"') && name.StartsWith('"')) || 
            (name.StartsWith('\'') && name.StartsWith('\''))
            ))
        {
            return $"\"{name}\"";
        }
        return name;
    }

    [GeneratedRegex("^[^a-zA-Z_$]")]
    private static partial Regex InvalidChars1();
    [GeneratedRegex("[^a-zA-Z0-9_$]")]
    private static partial Regex InvalidChars2();
    [GeneratedRegex(@"\{(\w+)\}")]
    private static partial Regex PathParamRegex();

    /// <summary>
    /// Converts a path with {param} placeholders to a JavaScript template literal.
    /// Example: "/products/{p_id}" => "/products/${request.p_id}"
    /// </summary>
    private static string ConvertPathToTemplateLiteral(string path)
    {
        return PathParamRegex().Replace(path, @"${request.$1}");
    }

    /// <summary>
    /// Creates an exclusion expression for path parameters in parseQuery.
    /// Example: ["p_id", "review_id"] => "(({ [\"p_id\"]: _1, [\"review_id\"]: _2, ...rest }) => rest)(request)"
    /// </summary>
    private static string CreatePathParamExclusionExpression(string[] pathParams, string? bodyParameterName)
    {
        var excludeParams = new List<string>(pathParams);
        if (bodyParameterName is not null)
        {
            excludeParams.Add(bodyParameterName);
        }

        var destructured = string.Join(", ", excludeParams.Select((p, i) => $"[\"{p}\"]: _{i + 1}"));
        return $"({{ {destructured}, ...rest }}) => rest)(request)";
    }

    /// <summary>
    /// Gets or creates a TypeScript interface for a composite type.
    /// Returns the interface name to use in type declarations.
    /// Handles nested composite types recursively.
    /// </summary>
    private string GetOrCreateCompositeInterface(
        string[] fieldNames,
        TypeDescriptor[] fieldDescriptors,
        string columnName,
        Dictionary<string, string> compositeTypeInterfaces,
        StringBuilder compositeInterfaces)
    {
        // Create a unique key based on field names and types (including nested composite info)
        var keyParts = new List<string>();
        for (var i = 0; i < fieldNames.Length; i++)
        {
            var descriptor = fieldDescriptors[i];
            var typePart = descriptor.Type;
            // Include nested composite info in key for uniqueness
            if (descriptor.CompositeFieldNames != null)
            {
                typePart += $"[composite:{string.Join(";", descriptor.CompositeFieldNames)}]";
            }
            if (descriptor.ArrayCompositeFieldNames != null)
            {
                typePart += $"[array_composite:{string.Join(";", descriptor.ArrayCompositeFieldNames)}]";
            }
            keyParts.Add($"{fieldNames[i]}:{typePart}");
        }
        var key = string.Join(",", keyParts);

        if (compositeTypeInterfaces.TryGetValue(key, out var existingName))
        {
            return existingName;
        }

        // Generate interface name from column name
        var interfaceName = $"I{ConvertToPascalCase(columnName)}";

        // Ensure unique interface name
        var baseName = interfaceName;
        var counter = 1;
        while (compositeTypeInterfaces.ContainsValue(interfaceName))
        {
            interfaceName = $"{baseName}{counter++}";
        }

        // Register the interface name early to handle circular references
        compositeTypeInterfaces[key] = interfaceName;

        // Build the interface
        StringBuilder interfaceBuilder = new();
        interfaceBuilder.AppendLine($"{(options.ExportTypes ? "export interface" : "interface")} {interfaceName} {{");

        for (var i = 0; i < fieldNames.Length; i++)
        {
            var fieldName = ConvertToCamelCase(fieldNames[i]);
            var descriptor = fieldDescriptors[i];
            string tsType;

            // Check if this field is a nested composite type
            if (descriptor.CompositeFieldNames != null && descriptor.CompositeFieldDescriptors != null)
            {
                // Recursively create interface for nested composite
                var nestedInterfaceName = GetOrCreateCompositeInterface(
                    descriptor.CompositeFieldNames,
                    descriptor.CompositeFieldDescriptors,
                    fieldNames[i],
                    compositeTypeInterfaces,
                    compositeInterfaces);
                tsType = nestedInterfaceName;
            }
            // Check if this field is an array of composite types
            else if (descriptor.ArrayCompositeFieldNames != null && descriptor.ArrayCompositeFieldDescriptors != null)
            {
                // Recursively create interface for the array element composite type
                var elementInterfaceName = GetOrCreateCompositeInterface(
                    descriptor.ArrayCompositeFieldNames,
                    descriptor.ArrayCompositeFieldDescriptors,
                    fieldNames[i],
                    compositeTypeInterfaces,
                    compositeInterfaces);
                tsType = $"{elementInterfaceName}[]";
            }
            else
            {
                tsType = GetTsType(descriptor, false);
            }

            interfaceBuilder.AppendLine($"    {fieldName}: {tsType} | null;");
        }

        interfaceBuilder.AppendLine("}");
        interfaceBuilder.AppendLine();

        compositeInterfaces.Append(interfaceBuilder);

        return interfaceName;
    }

    /// <summary>
    /// Extracts the names of `export interface {name} {` declarations from generated type-file content,
    /// so the client file can import them. Top-level declarations only — indented field lines and inline
    /// object types never start with the keyword, so they are not matched.
    /// </summary>
    private static List<string> ExtractExportedTypeNames(string typeFileContent)
    {
        const string prefix = "export interface ";
        var names = new List<string>();
        foreach (var rawLine in typeFileContent.Split('\n'))
        {
            var line = rawLine.TrimStart();
            if (!line.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }
            var rest = line.Substring(prefix.Length);
            var brace = rest.IndexOf('{');
            var name = (brace >= 0 ? rest.Substring(0, brace) : rest).Trim();
            if (name.Length > 0 && !names.Contains(name))
            {
                names.Add(name);
            }
        }
        return names;
    }
}