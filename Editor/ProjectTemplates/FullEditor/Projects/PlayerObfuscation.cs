using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace BladeEditor.Projects;

internal static class PlayerObfuscation
{
    // Keep script identities, serialized fields, attributed members, named callbacks and ABI contracts.
    // Direct calls use MethodDef tokens. Exclude MemberRef names too (e.g. generic declaring types).
    internal static Stream Open(string path, IProgress<string> log, IReadOnlySet<string>? reserved = null)
    {
        using (var pe = new System.Reflection.PortableExecutable.PEReader(File.OpenRead(path)))
        {
            if (!pe.HasMetadata || pe.PEHeaders.PEHeader?.CertificateTableDirectory.Size > 0 ||
                pe.PEHeaders.CorHeader?.ManagedNativeHeaderDirectory.Size > 0)
            {
                log.Report($"Keeping signed or native module intact: {Path.GetFileName(path)}.");
                return File.OpenRead(path);
            }
        }
        // Cecil resolves default parameters whose enum is defined in a sibling assembly.
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        using var module = ModuleDefinition.ReadModule(path, new ReaderParameters { AssemblyResolver = resolver });
        if (module.Assembly.Name.HasPublicKey || !module.Attributes.HasFlag(ModuleAttributes.ILOnly) ||
            module.Attributes.HasFlag(ModuleAttributes.StrongNameSigned) ||
            module.Assembly.CustomAttributes.Any(IsOptOut) || module.CustomAttributes.Any(IsOptOut))
        {
            log.Report($"Keeping signed, native or opted-out assembly intact: {Path.GetFileName(path)}.");
            return File.OpenRead(path);
        }

        var types = module.GetTypes().ToArray();
        var keep = new HashSet<string>(module.GetMemberReferences().Select(m => m.Name), StringComparer.Ordinal)
        {
            "Main", "Awake", "Start", "Update", "LateUpdate", "FixedUpdate", "Reset", "Dispose", "Finalize"
        };
        foreach (var method in types.SelectMany(t => t.Methods).Where(m => m.HasBody))
            foreach (var instruction in method.Body.Instructions)
                if (instruction.OpCode == OpCodes.Ldstr) keep.Add((string)instruction.Operand);

        int count = 0;
        foreach (var type in types)
        {
            if (type.HasGenericParameters || type.IsInterface || type.IsExplicitLayout || OptedOut(type)) continue;
            foreach (var method in type.Methods)
            {
                if (!method.IsPrivate || method.IsConstructor || method.IsSpecialName || method.IsVirtual ||
                    method.HasOverrides || method.IsPInvokeImpl || method.HasCustomAttributes || !method.HasBody ||
                    method.HasGenericParameters || method == module.EntryPoint || keep.Contains(method.Name) ||
                    reserved?.Contains(method.Name) == true ||
                    method.Name.StartsWith("On", StringComparison.Ordinal)) continue;
                method.Name = "_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12));
                count++;
            }
        }
        log.Report($"Obfuscated {count} private methods in {Path.GetFileName(path)}.");
        if (count == 0) return File.OpenRead(path);
        // Write directly to the archive pipeline. Published DLLs can be read-only, signed
        // or hard-linked to build outputs and must never be modified in place.
        var rewritten = new MemoryStream();
        module.Write(rewritten);
        rewritten.Position = 0;
        return rewritten;

        static bool IsOptOut(CustomAttribute a) => a.AttributeType.FullName == "System.Reflection.ObfuscationAttribute";
        static bool OptedOut(TypeDefinition type) => type.CustomAttributes.Any(IsOptOut) ||
            type.DeclaringType != null && OptedOut(type.DeclaringType);
    }
}
