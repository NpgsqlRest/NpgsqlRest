using System.Text.Json.Nodes;
using NpgsqlRest.Common;

namespace NpgsqlRest.OpenAPI;

/// <summary>
/// What an endpoint answers with, for the OpenAPI document: the status code, the content type and the schema of the
/// body. It follows the same decisions, in the same order, as the code that writes the response
/// (NpgsqlRestEndpoint), so that the document and the response agree: an endpoint annotated <c>single</c> answers
/// with one object and not with an array, one annotated <c>void</c> has no body, a function returning text answers
/// with text/plain, and so on.
/// </summary>
internal static class OpenApiResponse
{
    private const string Json = "application/json";
    private const string Text = "text/plain";
    private const string Octet = "application/octet-stream";
    private const string Any = "*/*";
    private const string TableFormat = "table_format";

    /// <summary>The response's status code (the key under "responses") and its description object.</summary>
    public static (string Status, JsonObject Response) Describe(RoutineEndpoint endpoint, NpgsqlRestOptions? options)
    {
        var routine = endpoint.Routine;

        // The body of a login depends on the authentication scheme: none with cookies, tokens with bearer or JWT.
        if (endpoint.Login)
        {
            return Ok("Signed in. The body depends on the authentication scheme", Any, null);
        }
        if (endpoint.Logout)
        {
            return ("200", new JsonObject { ["description"] = "Signed out" });
        }

        // One decision for all generators (see RoutineEndpoint.GetResponseKind); what follows describes each kind.
        switch (endpoint.GetResponseKind(options))
        {
            case EndpointResponseKind.CacheInvalidation:
                return Ok("Whether a cached response was removed", Json, new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject { ["invalidated"] = new JsonObject { ["type"] = "boolean" } }
                });
            case EndpointResponseKind.Upstream:
                return Ok("The response of the upstream service", Any, null);
            case EndpointResponseKind.NoContent:
                return ("204", new JsonObject { ["description"] = "No content" });
            case EndpointResponseKind.Binary:
                return Ok(ContentType(endpoint, Octet), Binary());
            case EndpointResponseKind.TableFormat:
                // an HTML table, an Excel file... or a format taken from a parameter of the request
                if (options?.TableFormatHandlers is not null
                    && endpoint.CustomParameters is not null
                    && endpoint.CustomParameters.TryGetValue(TableFormat, out var format)
                    && options.TableFormatHandlers.TryGetValue(format, out var handler))
                {
                    return Ok(handler.ContentType,
                        handler.ContentType.StartsWith("text/", StringComparison.OrdinalIgnoreCase) ? String() : Binary());
                }
                return Ok(Any, null);
        }

        if (routine.IsMultiCommand && routine.MultiCommandInfo is not null)
        {
            // One property for each statement that is not skipped: its rows, or the number of rows it affected.
            var properties = new JsonObject();
            foreach (var command in routine.MultiCommandInfo)
            {
                if (command.IsSkipped)
                {
                    continue;
                }
                if (command.ColumnCount == 0)
                {
                    properties[command.Name] = new JsonObject { ["type"] = "integer" };
                    continue;
                }
                var row = command.ReturnsUnnamedSet
                    ? ValueSchema(command.ColumnTypeDescriptors[0])
                    : RowSchema(endpoint, command.ColumnNames, command.ColumnTypeDescriptors, command.ColumnCount, routineColumns: false);
                properties[command.Name] = command.IsSingle ? row : ArrayOf(row);
            }
            return Ok(Json, new JsonObject { ["type"] = "object", ["properties"] = properties });
        }

        // One value
        if (routine.ReturnsSet is false && routine.ColumnCount == 1 && routine.ReturnsRecordType is false
            && routine.ColumnsTypeDescriptor is { Length: > 0 })
        {
            var descriptor = routine.ColumnsTypeDescriptor[0];
            if (descriptor.IsArray && endpoint.Raw is false)
            {
                return Ok(ContentType(endpoint, Json), ValueSchema(descriptor));
            }
            if (descriptor.IsJson)
            {
                return Ok(ContentType(endpoint, Json), new JsonObject());
            }
            var contentType = ContentType(endpoint, Text);
            if (IsJson(contentType))
            {
                // text that the endpoint declares to be JSON: any JSON value
                return Ok(contentType, endpoint.Raw ? String() : new JsonObject());
            }
            // The value as text. A boolean is written as PostgreSQL writes it: t or f.
            if (descriptor.IsBoolean)
            {
                return Ok(contentType, new JsonObject { ["type"] = "string", ["enum"] = new JsonArray((JsonNode)"t", (JsonNode)"f") });
            }
            return Ok(contentType, descriptor.IsArray ? String() : SchemaMapper.GetSchemaForType(descriptor));
        }

        // Rows
        if (endpoint.Raw)
        {
            return Ok(ContentType(endpoint, Text), String());
        }

        var rowSchema = routine.ReturnsUnnamedSet && routine.ColumnsTypeDescriptor is { Length: > 0 }
            ? ValueSchema(routine.ColumnsTypeDescriptor[0])
            : RowSchema(endpoint, routine.ColumnNames ?? [], routine.ColumnsTypeDescriptor ?? [], routine.ColumnCount, routineColumns: true);

        return Ok(ContentType(endpoint, Json),
            routine.ReturnsSet && endpoint.ReturnSingleRecord is false ? ArrayOf(rowSchema) : rowSchema);
    }

    /// <summary>
    /// True when the endpoint answers 204 instead of its usual response when there is no value: a single value that
    /// is NULL, or `single` with no row, on an endpoint that answers NULL with 204 (TextResponseNullHandling.NoContent).
    /// </summary>
    public static bool NoContentWhenNull(RoutineEndpoint endpoint, NpgsqlRestOptions? options)
    {
        var routine = endpoint.Routine;
        if (endpoint.TextResponseNullHandling != TextResponseNullHandling.NoContent
            || endpoint.Login || endpoint.Logout || routine.IsMultiCommand
            || endpoint.GetResponseKind(options) is not (EndpointResponseKind.Routine or EndpointResponseKind.RawText))
        {
            return false;
        }
        var oneValue = routine.ReturnsSet is false && routine.ColumnCount == 1 && routine.ReturnsRecordType is false;
        return endpoint.ReturnSingleRecord || (oneValue && endpoint.Raw is false);
    }

    private static (string, JsonObject) Ok(string contentType, JsonObject? schema) => Ok("Successful response", contentType, schema);

    private static (string, JsonObject) Ok(string description, string contentType, JsonObject? schema)
    {
        var media = new JsonObject();
        if (schema is not null)
        {
            media["schema"] = schema;
        }
        return ("200", new JsonObject
        {
            ["description"] = description,
            ["content"] = new JsonObject { [contentType] = media }
        });
    }

    /// <summary>
    /// The content type the endpoint sets, or the one the response gets by default. A content type built from a
    /// parameter of the request ("{_type}") is not known in advance.
    /// </summary>
    private static string ContentType(RoutineEndpoint endpoint, string byDefault)
    {
        var contentType = endpoint.ResponseContentType;
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return byDefault;
        }
        return contentType.Contains('{') ? Any : contentType;
    }

    private static bool IsJson(string contentType) => contentType.Contains("json", StringComparison.OrdinalIgnoreCase);

    private static JsonObject String() => new() { ["type"] = "string" };

    private static JsonObject Binary() => new() { ["type"] = "string", ["format"] = "binary" };

    private static JsonObject ArrayOf(JsonObject items) => new() { ["type"] = "array", ["items"] = items };

    /// <summary>A row as a JSON object: a property for each column.</summary>
    private static JsonObject RowSchema(
        RoutineEndpoint endpoint,
        string[] columnNames,
        TypeDescriptor[] descriptors,
        int columnCount,
        bool routineColumns)
    {
        var routine = endpoint.Routine;
        var nested = endpoint.NestedJsonForCompositeTypes == true;
        var properties = new JsonObject();

        // With nested composite types, the columns a composite value was expanded into are one property again.
        var composites = nested ? routine.CompositeColumnInfo : null;
        HashSet<int>? expanded = null;
        if (composites is not null)
        {
            expanded = [];
            foreach (var info in composites.Values)
            {
                foreach (var index in info.ExpandedColumnIndices)
                {
                    if (index < columnCount)
                    {
                        expanded.Add(index);
                    }
                }
            }
        }

        for (var i = 0; i < columnCount && i < columnNames.Length && i < descriptors.Length; i++)
        {
            if (composites is not null && composites.TryGetValue(i, out var composite))
            {
                properties[composite.ConvertedColumnName] = ObjectOf(composite.FieldNames, composite.FieldDescriptors);
                continue;
            }
            if (expanded is not null && expanded.Contains(i))
            {
                continue;
            }

            var descriptor = descriptors[i];
            if (routineColumns
                && routine.ArrayCompositeColumnInfo is not null
                && routine.ArrayCompositeColumnInfo.TryGetValue(i, out var elements))
            {
                properties[columnNames[i]] = ArrayOf(ObjectOf(elements.FieldNames, elements.FieldDescriptors));
                continue;
            }

            // A composite value in the result of an SQL file: one property, or its fields in place of it.
            if (descriptor.CompositeFieldNames is not null && descriptor.CompositeFieldDescriptors is not null)
            {
                if (nested)
                {
                    properties[columnNames[i]] = ObjectOf(descriptor.CompositeFieldNames, descriptor.CompositeFieldDescriptors);
                }
                else
                {
                    AddFields(properties, descriptor.CompositeFieldNames, descriptor.CompositeFieldDescriptors);
                }
                continue;
            }

            properties[columnNames[i]] = ValueSchema(descriptor);
        }

        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static JsonObject ObjectOf(string[] fieldNames, TypeDescriptor[] fieldDescriptors)
    {
        var properties = new JsonObject();
        AddFields(properties, fieldNames, fieldDescriptors);
        return new JsonObject { ["type"] = "object", ["properties"] = properties };
    }

    private static void AddFields(JsonObject properties, string[] fieldNames, TypeDescriptor[] fieldDescriptors)
    {
        for (var i = 0; i < fieldNames.Length && i < fieldDescriptors.Length; i++)
        {
            properties[fieldNames[i]] = ValueSchema(fieldDescriptors[i]);
        }
    }

    /// <summary>One value in a JSON response.</summary>
    private static JsonObject ValueSchema(TypeDescriptor descriptor)
    {
        if (descriptor.ArrayCompositeFieldNames is not null && descriptor.ArrayCompositeFieldDescriptors is not null)
        {
            return ArrayOf(ObjectOf(descriptor.ArrayCompositeFieldNames, descriptor.ArrayCompositeFieldDescriptors));
        }
        if (descriptor.CompositeFieldNames is not null && descriptor.CompositeFieldDescriptors is not null)
        {
            return ObjectOf(descriptor.CompositeFieldNames, descriptor.CompositeFieldDescriptors);
        }
        if (descriptor.IsArray)
        {
            // An array of json values holds any JSON values. The number of dimensions is not part of a PostgreSQL
            // array type, so an array of more than one dimension is described as one of a single dimension.
            return ArrayOf(descriptor.IsJson ? new JsonObject() : SchemaMapper.GetSchemaForType(new TypeDescriptor(descriptor.Type)));
        }
        if (descriptor.IsJson)
        {
            // json and jsonb hold any JSON value: an object, an array, a string, a number...
            return new JsonObject();
        }
        if (string.Equals(descriptor.Type, "record", StringComparison.OrdinalIgnoreCase))
        {
            // a record with no declared columns: an array of its values, as text
            return ArrayOf(String());
        }
        return SchemaMapper.GetSchemaForType(descriptor);
    }
}
