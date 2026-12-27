using System.Reflection;
using CompreiNoTopo.Api.Endpoints;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class EndpointBoundaryTests
{
    private static IEnumerable<Type> Types(Type type)
    {
        yield return type;
        if (type.GetElementType() is { } element)
            foreach (var item in Types(element)) yield return item;
        foreach (var item in type.GetGenericArguments().SelectMany(Types)) yield return item;
    }

    [Fact]
    public void HandlersAndGeneratedClosuresDoNotDependOnInfrastructure()
    {
        const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance |
            BindingFlags.Static | BindingFlags.DeclaredOnly;
        var endpoints = typeof(AiEndpoints).Assembly.GetTypes()
            .Where(t => t.Namespace == typeof(AiEndpoints).Namespace).ToArray();
        var handlers = endpoints.SelectMany(t => t.GetMethods(flags)).ToArray();
        var types = handlers.SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType))
            .Concat(endpoints.SelectMany(t => t.GetFields(flags).Select(f => f.FieldType)))
            .SelectMany(Types).Distinct().ToArray();
        Assert.Contains(typeof(CompreiNoTopo.Application.DTOs.AnalyzeAssetRequest), types);
        Assert.DoesNotContain(types, t => t.Assembly.GetName().Name == "CompreiNoTopo.Infrastructure");
    }
}
