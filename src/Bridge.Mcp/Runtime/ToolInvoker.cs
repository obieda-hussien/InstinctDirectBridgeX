using System.Reflection;
using System.Text.Json;
using Bridge.Engines;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;

namespace Bridge.Mcp.Runtime;

/// <summary>Invokes a registered MCP tool by name from inside the host, with JSON argument binding.</summary>
public interface IToolInvoker
{
    Task<string> InvokeAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken);
    IReadOnlyCollection<string> ToolNames { get; }
}

public sealed class ToolInvoker : IToolInvoker
{
    private readonly IServiceProvider _services;
    private readonly Dictionary<string, (Type Owner, MethodInfo Method)> _tools = new(StringComparer.Ordinal);

    public ToolInvoker(IServiceProvider services)
    {
        _services = services;
        foreach (var type in typeof(ToolInvoker).Assembly.GetTypes())
        {
            if (type.GetCustomAttribute<McpServerToolTypeAttribute>() is null) continue;
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            {
                var attribute = method.GetCustomAttribute<McpServerToolAttribute>();
                if (attribute?.Name is null) continue;
                _tools[attribute.Name] = (type, method);
            }
        }
    }

    public IReadOnlyCollection<string> ToolNames => _tools.Keys.ToArray();

    public async Task<string> InvokeAsync(string toolName, JsonElement arguments, CancellationToken cancellationToken)
    {
        if (!_tools.TryGetValue(toolName, out var entry))
            throw new BridgeToolException("tasks.unknown_tool", "no tool named " + toolName);

        var instance = entry.Method.IsStatic ? null : ActivatorUtilities.GetServiceOrCreateInstance(_services, entry.Owner);
        var parameters = entry.Method.GetParameters();
        var values = new object?[parameters.Length];

        for (var i = 0; i < parameters.Length; i++)
        {
            var parameter = parameters[i];
            if (parameter.ParameterType == typeof(CancellationToken))
            {
                values[i] = cancellationToken;
                continue;
            }
            values[i] = Bind(arguments, parameter);
        }

        object? result;
        try
        {
            result = entry.Method.Invoke(instance, values);
        }
        catch (TargetInvocationException ex) when (ex.InnerException is not null)
        {
            throw ex.InnerException;
        }

        return result switch
        {
            Task<string> task => await task.ConfigureAwait(false),
            string text => text,
            null => "{\"ok\":false,\"error\":{\"code\":\"tasks.no_result\",\"message\":\"the tool returned nothing\"}}",
            _ => result.ToString() ?? ""
        };
    }

    private static object? Bind(JsonElement arguments, ParameterInfo parameter)
    {
        var type = Nullable.GetUnderlyingType(parameter.ParameterType) ?? parameter.ParameterType;
        JsonElement value = default;
        var found = false;

        if (arguments.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in arguments.EnumerateObject())
            {
                if (!string.Equals(property.Name, parameter.Name, StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(property.Name.Replace("-", "_"), parameter.Name, StringComparison.OrdinalIgnoreCase))
                    continue;
                value = property.Value;
                found = true;
                break;
            }
        }

        if (!found || value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return parameter.HasDefaultValue ? parameter.DefaultValue : (parameter.ParameterType.IsValueType && Nullable.GetUnderlyingType(parameter.ParameterType) is null ? Activator.CreateInstance(parameter.ParameterType) : null);

        try
        {
            if (type == typeof(string)) return value.ValueKind == JsonValueKind.String ? value.GetString() : value.GetRawText();
            if (type == typeof(int)) return value.GetInt32();
            if (type == typeof(long)) return value.GetInt64();
            if (type == typeof(bool)) return value.GetBoolean();
            if (type == typeof(double)) return value.GetDouble();
            if (type == typeof(decimal)) return value.GetDecimal();
            if (type.IsEnum) return Enum.Parse(type, value.GetString() ?? "0", ignoreCase: true);
            return JsonSerializer.Deserialize(value.GetRawText(), type, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        }
        catch
        {
            throw new BridgeToolException("tasks.bad_argument",
                "argument '" + parameter.Name + "' could not be read as " + type.Name);
        }
    }
}
