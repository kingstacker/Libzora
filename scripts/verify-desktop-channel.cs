#:property PublishAot=false
// Inspect the published assemblies without loading native dependencies or executing client code.
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

if (args.Length != 2 || args[1] is not ("production" or "full-beta" or "local-fixture")) return 2;
using var head = new PEReader(File.OpenRead(Path.Combine(args[0], "Libzora.dll")));
var metadata = head.GetMetadataReader();
var channels = new List<string?>();
foreach (var handle in metadata.GetAssemblyDefinition().GetCustomAttributes())
{
    var attribute = metadata.GetCustomAttribute(handle);
    if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
    var parent = metadata.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
    if (parent.Kind != HandleKind.TypeReference) continue;
    var type = metadata.GetTypeReference((TypeReferenceHandle)parent);
    if (metadata.GetString(type.Namespace) != "System.Reflection" || metadata.GetString(type.Name) != "AssemblyMetadataAttribute") continue;
    var value = metadata.GetBlobReader(attribute.Value);
    if (value.ReadUInt16() == 1 && value.ReadSerializedString() == "Libzora.Desktop.Accounts")
        channels.Add(value.ReadSerializedString());
}
using var core = new PEReader(File.OpenRead(Path.Combine(args[0], "Libzora.Core.dll")));
var reader = core.GetMetadataReader();
var endpoints = reader.TypeDefinitions.Select(reader.GetTypeDefinition).Single(t =>
    reader.GetString(t.Namespace) == "Libzora.Core" && reader.GetString(t.Name) == "AccountServerEndpoints");
string Origin(string name)
{
    var field = endpoints.GetFields().Select(reader.GetFieldDefinition).Single(f => reader.GetString(f.Name) == name);
    var value = reader.GetConstant(field.GetDefaultValue());
    return Encoding.Unicode.GetString(reader.GetBlobBytes(value.Value));
}
if (!channels.SequenceEqual([args[1]]) || Origin("InternationalDefaultServerUrl") != "https://api.libzora.org"
    || Origin("AppleStoreKitSandboxServerUrl") != "https://sandbox.libzora.org")
{
    Console.Error.WriteLine("Published desktop account channel or server configuration mismatch.");
    return 1;
}
Console.WriteLine($"Verified desktop account channel {args[1]} and compiled origins.");
return 0;
