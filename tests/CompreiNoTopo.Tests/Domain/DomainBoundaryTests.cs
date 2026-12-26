using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CompreiNoTopo.Domain.Services;
using Xunit;

namespace CompreiNoTopo.Tests.Domain;

public sealed class DomainBoundaryTests
{
    [Fact]
    public void DomainDoesNotReadTheClockOrProcessOrReachOutside()
    {
        using var stream = File.OpenRead(typeof(PortfolioConsolidationEngine).Assembly.Location);
        using var pe = new PEReader(stream);
        var reader = pe.GetMetadataReader();
        var assemblies = reader.AssemblyReferences.Select(handle =>
            reader.GetString(reader.GetAssemblyReference(handle).Name)).ToArray();
        Assert.DoesNotContain(assemblies, name => name.StartsWith("CompreiNoTopo.", StringComparison.Ordinal)
            || name.StartsWith("Google.", StringComparison.Ordinal)
            || name.StartsWith("Microsoft.AspNetCore", StringComparison.Ordinal)
            || name is "Npgsql" or "System.Net.Http");
        Assert.Empty(ForbiddenMembers(reader));
    }

    [Fact]
    public void DetectsRealCompiledCallsEvenWhenTheSourceUsesAliases()
    {
        using var stream = File.OpenRead(typeof(DomainBoundaryTests).Assembly.Location);
        using var pe = new PEReader(stream);
        var violations = ForbiddenMembers(pe.GetMetadataReader()).ToHashSet();
        Assert.Contains("System.DateTimeOffset.get_UtcNow", violations);
        Assert.Contains("System.Environment.GetEnvironmentVariable", violations);
        Assert.Contains("System.IO.File.OpenRead", violations);
    }

    private static IEnumerable<string> ForbiddenMembers(MetadataReader reader)
    {
        foreach (var handle in reader.MemberReferences)
        {
            var member = reader.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
            var owner = reader.GetString(type.Namespace) + "." + reader.GetString(type.Name);
            var name = reader.GetString(member.Name);
            if (owner is "System.Environment" or "System.IO.File" or "System.IO.FileStream" or
                "System.IO.Directory" or "System.IO.DirectoryInfo" or "System.IO.FileInfo" ||
                owner == "System.TimeProvider" && name == "get_System" ||
                owner is "System.DateTime" or "System.DateTimeOffset" && name is "get_Now" or "get_UtcNow" or "get_Today")
                yield return owner + "." + name;
        }
    }
}
