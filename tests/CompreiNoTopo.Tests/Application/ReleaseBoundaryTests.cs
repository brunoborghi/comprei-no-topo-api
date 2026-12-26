using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using CompreiNoTopo.Application.UseCases.Portfolio;
using Xunit;

namespace CompreiNoTopo.Tests.Application;

public sealed class ReleaseBoundaryTests
{
    [Fact]
    public void ApplicationDoesNotReadPhysicalFilesOrHostSettings()
    {
        using var input = File.OpenRead(typeof(GetPortfolioUseCase).Assembly.Location);
        using var pe = new PEReader(input);
        var metadata = pe.GetMetadataReader();
        var forbidden = metadata.TypeReferences.Select(handle =>
        {
            var type = metadata.GetTypeReference(handle);
            return metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
        }).Where(type => type is "System.AppContext" or
            "System.IO.File" or "System.IO.FileStream" or "System.IO.FileInfo" or
            "System.IO.Directory" or "System.IO.DirectoryInfo" or "System.IO.Path" or "System.IO.FileSystemWatcher" ||
            type.StartsWith("Microsoft.Extensions.Configuration.", StringComparison.Ordinal)).ToList();
        foreach (var handle in metadata.MemberReferences)
        {
            var member = metadata.GetMemberReference(handle);
            if (member.Parent.Kind != HandleKind.TypeReference) continue;
            var type = metadata.GetTypeReference((TypeReferenceHandle)member.Parent);
            var owner = metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name);
            var method = metadata.GetString(member.Name);
            // The C# compiler emits this property for iterator state machines.
            if (owner == "System.Environment" && method != "get_CurrentManagedThreadId")
                forbidden.Add(owner + "." + method);
            if (owner is "System.IO.StreamReader" or "System.IO.StreamWriter" && method == ".ctor")
            {
                var signature = metadata.GetBlobReader(member.Signature);
                signature.ReadSignatureHeader();
                signature.ReadCompressedInteger();
                signature.ReadSignatureTypeCode(); // return value
                if (signature.ReadSignatureTypeCode() == SignatureTypeCode.String)
                    forbidden.Add(owner + "(path)");
            }
        }
        Assert.Empty(forbidden);
    }
}
