using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

internal static class CompiledWindowChecks
{
    // Use metadata only. Running this test must not start WinUI or load plugins.
    private static readonly Dictionary<short, OperandType> Operands = typeof(OpCodes)
        .GetFields(BindingFlags.Static | BindingFlags.Public).Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(op => op.Value, op => op.OperandType);

    private static async Task Probe(string path)
    {
        await Task.Yield();
        _ = File.Exists(path);
    }

    internal static void Verify(string path)
    {
        var probe = Scan(typeof(CompiledWindowChecks).Assembly.Location, nameof(CompiledWindowChecks));
        if (!probe.Where(Forbidden).Contains("System.IO.File.Exists"))
            throw new InvalidOperationException("Async call probe missing");
        var calls = Scan(path, "LauncherVI.MainWindow");
        foreach (var call in calls.Where(Forbidden))
            throw new InvalidOperationException($"Window directly calls {call}");
        Console.WriteLine($"PASS compiled MainWindow including nested methods ({calls.Count} distinct call targets)");
    }

    private static bool Forbidden(string call) =>
        call.StartsWith("System.IO.File.", StringComparison.Ordinal) ||
        call.StartsWith("System.IO.Directory.", StringComparison.Ordinal) ||
        call.StartsWith("System.Net.Http.HttpClient.", StringComparison.Ordinal) ||
        call is "System.IO.FileStream..ctor" or "System.IO.DirectoryInfo..ctor" or "System.IO.FileInfo..ctor"
        or "System.Diagnostics.Process.Start" or "System.Diagnostics.Process.Kill" or "System.Diagnostics.Process.WaitForExit"
        or "LauncherVI.WindowSettings.Edit" or "LauncherVI.Engine.LauncherSettingsStore.Save" or "LauncherVI.Engine.LauncherRepositoryInstall.FindVerifiedLocalAsync"
        or "LauncherVI.Engine.ManagedExtraInstaller.InstallAsync" or "LauncherVI.Engine.ManagedExtraInstaller.Plan";

    private static HashSet<string> Scan(string path, string root)
    {
        using var file = File.OpenRead(path);
        using var pe = new PEReader(file);
        var reader = pe.GetMetadataReader();
        var calls = new HashSet<string>(StringComparer.Ordinal);
        string Name(StringHandle ns, StringHandle name) =>
            ns.IsNil ? reader.GetString(name) : reader.GetString(ns) + "." + reader.GetString(name);
        var type = reader.TypeDefinitions.Select(reader.GetTypeDefinition)
            .Single(t => Name(t.Namespace, t.Name) == root);
        Visit(type);
        if (calls.Count == 0) throw new InvalidDataException($"No calls in {root}");
        return calls;

        void Visit(TypeDefinition owner)
        {
            foreach (var nested in owner.GetNestedTypes()) Visit(reader.GetTypeDefinition(nested));
            foreach (var handle in owner.GetMethods())
            {
                int rva = reader.GetMethodDefinition(handle).RelativeVirtualAddress;
                if (rva == 0) continue;
                var il = pe.GetMethodBody(rva).GetILReader();
                while (il.RemainingBytes > 0)
                {
                    short op = il.ReadByte();
                    if (op == 0xfe) op = unchecked((short)(0xfe00 | il.ReadByte()));
                    var operand = Operands[op];
                    if (operand == OperandType.InlineMethod)
                    {
                        Record(MetadataTokens.EntityHandle(il.ReadInt32()));
                        continue;
                    }
                    int size = operand switch
                    {
                        OperandType.InlineNone => 0,
                        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                        OperandType.InlineVar => 2,
                        OperandType.InlineI8 or OperandType.InlineR => 8,
                        OperandType.InlineSwitch => checked(4 * il.ReadInt32()),
                        _ => 4
                    };
                    il.Offset += size;
                }
            }
        }

        void Record(EntityHandle handle)
        {
            if (handle.Kind == HandleKind.MethodSpecification)
                handle = reader.GetMethodSpecification((MethodSpecificationHandle)handle).Method;
            if (handle.Kind == HandleKind.MethodDefinition)
            {
                var method = reader.GetMethodDefinition((MethodDefinitionHandle)handle);
                var owner = reader.GetTypeDefinition(method.GetDeclaringType());
                calls.Add(Name(owner.Namespace, owner.Name) + "." + reader.GetString(method.Name));
            }
            else if (handle.Kind == HandleKind.MemberReference)
            {
                var member = reader.GetMemberReference((MemberReferenceHandle)handle);
                if (member.Parent.Kind != HandleKind.TypeReference) return;
                var owner = reader.GetTypeReference((TypeReferenceHandle)member.Parent);
                calls.Add(Name(owner.Namespace, owner.Name) + "." + reader.GetString(member.Name));
            }
        }
    }
}
