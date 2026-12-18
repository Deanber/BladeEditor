using Mono.Cecil;
using Mono.Cecil.Cil;
using MeshPrimitive = BladeEngine.MeshPrimitive;

namespace BladeEditor.Projects;

// Compile with the same SDK, references and asmdef graph as Play. Only retain IL reachable
// from selected script callbacks. Neither project constructors nor plug-ins run in the editor.
internal sealed class WebScriptCompiler(EditorProject project, IProgress<string> log, CancellationToken token) : IDisposable
{
    private readonly List<ModuleDefinition> _modules = [];
    private readonly Dictionary<string, TypeDefinition> _types = new(StringComparer.Ordinal);

    private void Compile()
    {
        string directory = ProjectFiles.TemporaryPath(Path.Combine(project.RootDirectory, ".blade"));
        Directory.CreateDirectory(directory);
        try
        {
            var graph = ScriptAssemblies.Load(project.RootDirectory);
            ScriptIdeWorkspace.WriteProjects(project.RootDirectory, directory,
                ScriptIdeWorkspace.ListSources(project).Select(s => s.RelativePath), graph, includeEditor: false);
            string output = Path.Combine(directory, "bin");
            string config = Path.Combine(directory, "offline.config");
            File.WriteAllText(config, "<configuration><packageSources><clear /></packageSources></configuration>");
            PlayerBuild.RunToolAsync("dotnet.exe", directory, log, token, "build", "BladeProject.Scripts.csproj",
                "-c", "Release", "--output", output, "--configfile", config, "--nologo", "-v:q",
                "-p:DebugType=none", "-p:DebugSymbols=false").GetAwaiter().GetResult();
            foreach (string name in graph.Definitions.Where(d => !d.EditorOnly).Select(d => d.Name).Prepend(ScriptAssemblies.Runtime))
            {
                var module = ModuleDefinition.ReadModule(Path.Combine(output, name + ".dll"), new ReaderParameters { InMemory = true });
                _modules.Add(module);
                foreach (var type in module.GetTypes().Where(t => !t.Name.StartsWith('<') || t.Name.StartsWith("<>c__DisplayClass")))
                    _types.Add(type.FullName, type);
            }
        }
        finally { Directory.Delete(directory, true); }
    }

    internal sealed record Program(object[] Methods, Dictionary<string, object> Classes, bool Physics,
        MeshPrimitive[] Primitives, int[] ActionKeys);

    internal Program Build(IEnumerable<string> bindings)
    {
        if (_modules.Count == 0) Compile();
        var methods = new List<object>();
        var ids = new Dictionary<MethodDefinition, int>();
        var classes = new Dictionary<string, object>();
        bool physics = false;
        var primitives = new HashSet<MeshPrimitive>();
        var actions = new HashSet<int>();
        foreach (string name in bindings.Distinct())
        {
            if (!_types.TryGetValue(name, out var type))
                throw new InvalidDataException($"Web Player cannot find C# script '{name}'. Check its namespace and runtime assembly.");
            if (type.BaseType?.FullName != "BladeEngine.MonoBehaviour" || type.IsAbstract || type.HasGenericParameters)
                throw new InvalidDataException($"Web Player needs a concrete MonoBehaviour: {name}.");
            var callbacks = new Dictionary<string, int>();
            foreach (var m in type.Methods.Where(m => !m.IsStatic && m.Name is ".ctor" or "Awake" or "Start" or
                "OnEnable" or "Update" or "FixedUpdate" or "LateUpdate" or "OnDisable" or "OnDestroy" or "OnAction"))
            {
                if (m.IsConstructor && m.HasParameters) continue;
                if (!callbacks.TryAdd(m.Name, Encode(m))) throw Unsupported(m, "overloaded callbacks");
            }
            if (!callbacks.ContainsKey(".ctor")) throw new InvalidDataException($"Missing parameterless constructor on {name}.");
            var fields = type.Fields.Where(f => !f.IsStatic).ToDictionary(f => f.Name, f =>
                f.FieldType.IsValueType ? f.FieldType.Name : "");
            var setters = new Dictionary<string, int>();
            foreach (var prop in type.Properties.Where(p => p.SetMethod != null && !p.SetMethod.IsStatic &&
                p.CustomAttributes.Any(a => a.AttributeType.Name == "SerializeFieldAttribute")))
                setters[Alias(prop.CustomAttributes, prop.Name)] = Encode(prop.SetMethod);
            var aliases = type.Fields.Where(f => !f.IsStatic).ToDictionary(f => Alias(f.CustomAttributes, f.Name), f => f.Name);
            classes.Add(name, new { callbacks, fields, setters, aliases });
        }
        log.Report($"Web C# • {classes.Count} script types, {methods.Count} reachable methods.");
        return new(methods.ToArray(), classes, physics, primitives.Order().ToArray(), actions.Order().ToArray());

        static string Alias(IEnumerable<CustomAttribute> attributes, string name)
        {
            var field = attributes.FirstOrDefault(a => a.AttributeType.Name == "SerializeFieldAttribute");
            return field?.HasConstructorArguments == true && field.ConstructorArguments[0].Value is string alias ? alias : name;
        }

        int Encode(MethodDefinition m)
        {
            if (ids.TryGetValue(m, out var existing)) return existing;
            token.ThrowIfCancellationRequested();
            if (!m.HasBody || m.Body.HasExceptionHandlers || m.HasGenericParameters) throw Unsupported(m, "method body");
            int index = methods.Count;
            ids.Add(m, index);
            methods.Add(null!);
            var body = m.Body.Instructions;
            var targets = body.Select((op, i) => (op, i)).ToDictionary(p => p.op, p => p.i);
            var ops = new List<object>();
            foreach (var ins in body)
            {
                string code = ins.OpCode.Name;
                object? arg = ins.Operand;
                if (code.EndsWith(".s", StringComparison.Ordinal)) code = code[..^2];
                if (code.StartsWith("ldc.i4.") || code.StartsWith("ldloc.") || code.StartsWith("stloc.") || code.StartsWith("ldarg."))
                {
                    int dot = code.LastIndexOf('.');
                    arg = code.EndsWith(".m1") ? -1 : code[^1] - '0';
                    code = code[..dot];
                }
                switch (arg)
                {
                    case Instruction jump: arg = targets[jump]; break;
                    case Instruction[] jumps: arg = jumps.Select(j => targets[j]).ToArray(); break;
                    case VariableDefinition local: arg = local.Index; break;
                    case ParameterDefinition param: arg = param.Index + (m.HasThis ? 1 : 0); break;
                    case FieldReference f:
                        if (f.Name == "__proto__") throw Unsupported(m, f.FullName);
                        arg = f.Name;
                        if (code == "ldsfld" && (f.DeclaringType.Name is not ("Vector3d" or "Vector3f" or "Quaterniond") ||
                            !Supported(f.DeclaringType.FullName, f.DeclaringType.Name, f.Name))) throw Unsupported(m, f.FullName);
                        if (code == "ldtoken") arg = f.Resolve().InitialValue;
                        break;
                    case MethodReference call:
                        string type = call.DeclaringType.GetElementType().FullName;
                        if (type == "BladeEngine.Application" && call.Name is "get_productName" or "get_companyName" or "get_version")
                        {
                            code = "ldstr";
                            arg = call.Name switch
                            {
                                "get_productName" => project.Settings.DisplayName(project.Name),
                                "get_companyName" => project.Settings.CompanyName,
                                _ => project.Settings.Version
                            };
                            break;
                        }
                        object id;
                        if (_types.TryGetValue(type, out var localType))
                        {
                            var target = localType.Methods.SingleOrDefault(x => x.FullName == call.FullName);
                            if (target == null || code == "newobj" && !localType.Name.StartsWith("<>c__DisplayClass"))
                                throw Unsupported(m, call.FullName);
                            id = Encode(target);
                        }
                        else
                        {
                            string owner = type.Split('.').Last().Split('`')[0];
                            if (!Supported(type, owner, call.Name)) throw Unsupported(m, call.FullName);
                            if (type.StartsWith("BladeEngine.Physics.")) physics = true;
                            // Only trim literals when all paths enter through the preceding load.
                            int? literal = ops.LastOrDefault() is object[] { Length: 2 } prior &&
                                prior[0] is "ldc.i4" && !body.Any(o => o.Operand == ins ||
                                    o.Operand is Instruction[] jumps && jumps.Contains(ins)) ? Convert.ToInt32(prior[1]) : null;
                            if (owner == "Mesh")
                            {
                                if (call.Name == "CreatePrimitive" && literal is int indexValue &&
                                    Enum.IsDefined((MeshPrimitive)indexValue)) primitives.Add((MeshPrimitive)indexValue);
                                else if (call.Name.StartsWith("get_") && Enum.TryParse<MeshPrimitive>(call.Name[4..], out var shape))
                                    primitives.Add(shape);
                                else primitives.UnionWith(Enum.GetValues<MeshPrimitive>());
                            }
                            if (owner == "Input" && call.Name == "GetKeyDown" && literal is >= 65 and <= 90)
                                actions.Add(literal.Value);
                            id = owner + "." + call.Name;
                        }
                        string? generic = (call as GenericInstanceMethod)?.GenericArguments.FirstOrDefault()?.Name;
                        if (generic != null && call.Name == "AddComponent" && generic is not
                            ("MeshRenderer" or "MeshFilter" or "RigidBody" or "SphereCollider" or "BoxCollider"))
                            throw Unsupported(m, call.FullName);
                        if (call is GenericInstanceMethod g && g.GenericArguments.Any(t => t.Namespace == "BladeEngine.Physics"))
                            physics = true;
                        arg = new object?[] { id, call.Parameters.Count, call.HasThis, call.ReturnType.MetadataType != MetadataType.Void, generic };
                        break;
                    case TypeReference t: arg = t.Name; break;
                }
                if (!Opcodes.Contains(code)) throw Unsupported(m, code);
                ops.Add(arg == null ? new object[] { code } : new[] { (object)code, arg });
            }
            methods[index] = new { name = m.DeclaringType.Name + "." + m.Name, ops,
                locals = m.Body.Variables.Select(v => v.VariableType.IsValueType ? v.VariableType.Name : "") };
            return index;
        }
    }

    private static InvalidDataException Unsupported(MethodDefinition method, string feature) =>
        new($"Web C# does not support '{feature}' in {method.FullName}.");

    private static readonly HashSet<string> Opcodes = new((
        "nop ldnull ldstr ldc.i4 ldc.i8 ldc.r4 ldc.r8 ldarg ldarga starg ldloc ldloca stloc ldfld ldflda stfld " +
        "ldsfld ldtoken dup pop add sub mul div rem neg and or xor not shl shr shr.un ceq cgt cgt.un clt clt.un br brtrue brfalse " +
        "beq bne.un bge bgt ble blt bge.un bgt.un ble.un blt.un switch call callvirt newobj ldftn ret " +
        "conv.r4 conv.r8 conv.i4 conv.u4 conv.i8 conv.u8 conv.r.un conv.i conv.u box initobj ldobj stobj " +
        "newarr ldlen ldelem.ref ldelem.r4 ldelem.r8 ldelem.i4 stelem.ref stelem.r4 stelem.r8 stelem.i4").Split(' '));

    private static bool Supported(string type, string owner, string name)
    {
        if (!type.StartsWith("BladeEngine.") && !type.StartsWith("System.")) return false;
        string member = name.StartsWith("get_") || name.StartsWith("set_") ? name[4..] : name;
        return owner switch
        {
            "MonoBehaviour" or "Component" or "GameObject" or "Transform" or "Scene" or "Object" =>
                member is ".ctor" or "transform" or "gameObject" or "Transform" or "Scene" or "GetComponent" or
                "GetComponentInChildren" or "AddComponent" or "CreateGameObject" or "Destroy" or "SetActive" or
                "enabled" or "Position" or "LocalPosition" or "LocalRotation" or "Rotation" or "LocalScale" or
                "position" or "localPosition" or "localRotation" or "rotation" or "localScale" or
                "Forward" or "Up" or "Right" or "Name" or "name" or "op_Equality" or "op_Inequality",
            "Vector3d" or "Vector3f" or "Quaterniond" or "Quaternionf" => member is ".ctor" or "Zero" or "One" or
                "zero" or "one" or "normalized" or "magnitude" or "identity" or "Distance" or "sqrMagnitude" or
                "Up" or "Forward" or "Right" or "Identity" or "Normalized" or "Length" or "Magnitude" or "X" or "Y" or
                "Z" or "W" or "op_Addition" or "op_Subtraction" or "op_Multiply" or "op_Division" or "op_UnaryNegation" or
                "op_Explicit" or "op_Implicit" or "Euler" or "FromAxisAngle" or "Dot" or "Cross" or "Lerp",
            "Math" or "MathF" => member is "Abs" or "Asin" or "Acos" or "Atan" or "Atan2" or "Clamp" or "Cos" or
                "Sin" or "Tan" or "Min" or "Max" or "PI" or "Sqrt" or "Pow" or "IEEERemainder" or "Floor" or "Ceiling" or "Round",
            "Input" => member is "HasFocus" or "MouseDelta" or "GetKeyDown" or "GetKeyUp" or "GetKey" or "GetMouseButton",
            "Time" => member is "deltaTime" or "unscaledDeltaTime" or "unscaledTime" or "frameCount",
            "Application" => type == "BladeEngine.Application" && member == "CloseStartupLogo",
            "MeshFilter" or "MeshRenderer" or "Mesh" or "Material" => member is "SharedMesh" or "Material" or "Color"
                or "CreatePrimitive" or "CreatePbr" or "Cube" or "Sphere" or "Plane" or "Cylinder" or "Capsule" or "Quad",
            "RigidBody" or "Collider" or "SphereCollider" or "BoxCollider" => member is "LinearVelocity" or "AngularVelocity" or
                "Restitution" or "Friction" or "GravityScale" or "Mass" or "Radius" or "Size" or "AddForce" or "AddImpulse",
            "Queue" => member is ".ctor" or "Enqueue" or "Dequeue" or "Count",
            "Text" or "Button" => member is "Value" or "Label" or "add_Clicked" or "remove_Clicked",
            "Action" => member == ".ctor",
            "RuntimeHelpers" => member == "InitializeArray",
            "DefaultInterpolatedStringHandler" => member is ".ctor" or "AppendLiteral" or "AppendFormatted" or "ToStringAndClear",
            "String" => member is "Concat" or "op_Equality" or "op_Inequality",
            "Debug" or "Console" => member is "Log" or "WriteLine",
            _ => false
        };
    }

    public void Dispose()
    {
        foreach (var module in _modules) module.Dispose();
    }
}
