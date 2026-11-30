using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace TCAMP.TestIsolation
{
    // BepInEx preloader: changes exist only in memory in explicitly isolated test processes.
    public static class Patcher
    {
        public static IEnumerable<string> TargetDLLs => new[] {
            "Assembly-CSharp-firstpass.dll", "Rewired_Core.dll", "UnityEngine.InputLegacyModule.dll",
            "UnityEngine.CoreModule.dll", "Assembly-CSharp.dll" };

        public static void Patch(AssemblyDefinition assembly)
        {
            var args = Environment.GetCommandLineArgs();
            if (!args.Contains("--tcamp-test-isolation")) return;
            try
            {
                bool allowRender = args.Contains("--tcamp-test-isolation-render");
                string note;
                if (allowRender && (assembly.Name.Name == "Assembly-CSharp" || assembly.Name.Name == "UnityEngine.CoreModule"))
                {
                    note = "Render-enabled isolation (--tcamp-test-isolation-render): audio/input isolated, GPU draw calls preserved";
                }
                else
                {
                    int count = Apply(assembly);
                    note = "Patched before startup: " + count + " methods";
                }
                string flag = args.Single(a => a.StartsWith("--tcamp-probe="));
                string directory = Path.GetFullPath(flag.Substring("--tcamp-probe=".Length));
                File.WriteAllText(Path.Combine(directory, "isolation-" + assembly.Name.Name + ".txt"),
                    note + "; module=" + assembly.MainModule.Mvid);
            }
            catch (Exception ex)
            {
                // BepInEx may continue after a failed patcher. Do not let an isolation
                // failure start a game with live audio or physical controls.
                System.Diagnostics.Debug.WriteLine("TCAMP test isolation failed: " + ex);
                Environment.Exit(78);
            }
        }

        // Public for the offline verifier; it edits Cecil metadata and never loads game code.
        public static int Apply(AssemblyDefinition assembly)
        {
            var module = assembly.MainModule;
            if (assembly.Name.Name == "Assembly-CSharp-firstpass")
            {
                var system = module.GetType("FMOD.System") ?? throw new InvalidOperationException("FMOD.System missing");
                var output = module.GetType("FMOD.OUTPUTTYPE") ?? throw new InvalidOperationException("FMOD.OUTPUTTYPE missing");
                int noSound = Convert.ToInt32(output.Fields.Single(f => f.Name == "NOSOUND").Constant);
                var setter = system.Methods.Single(m => m.Name == "setOutput" && m.Parameters.Count == 1);
                if (!setter.HasBody) throw new InvalidOperationException("Unexpected FMOD setter");
                var il = setter.Body.GetILProcessor();
                var original = setter.Body.Instructions[0];
                il.InsertBefore(original, il.Create(OpCodes.Ldc_I4, noSound));
                il.InsertBefore(original, il.Create(OpCodes.Starg, setter.Parameters[0]));
                return 1;
            }
            if (assembly.Name.Name == "Rewired_Core")
            {
                var player = module.GetType("Rewired.Player") ?? throw new InvalidOperationException("Rewired.Player missing");
                var methods = player.Methods.Where(m => m.IsPublic && m.Name.StartsWith("Get")
                    && (m.Name.Contains("Axis") || m.Name.Contains("Button"))
                    && IsSimpleState(m.ReturnType)).ToArray();
                if (!methods.Any(m => m.Name == "GetAxis") || !methods.Any(m => m.Name == "GetButtonDown"))
                    throw new InvalidOperationException("Unexpected Rewired input API");
                foreach (var method in methods) ReturnDefault(method);
                var events = player.Methods.Where(m => m.Name == "AddInputEventDelegate").ToArray();
                if (events.Length == 0) throw new InvalidOperationException("Rewired input event registration missing");
                foreach (var method in events) ReturnDefault(method);
                return methods.Length + events.Length;
            }
            if (assembly.Name.Name == "UnityEngine.InputLegacyModule")
            {
                var input = module.GetType("UnityEngine.Input") ?? throw new InvalidOperationException("Unity Input missing");
                var methods = input.Methods.Where(m => m.IsPublic && m.IsStatic
                    && (m.Name.StartsWith("Get") || m.Name.StartsWith("get_"))
                    && (IsSimpleState(m.ReturnType) || m.ReturnType is ArrayType
                        || m.ReturnType.FullName == "System.String" || m.ReturnType.FullName == "UnityEngine.Vector3"
                        || m.ReturnType.FullName == "UnityEngine.Touch")).ToArray();
                if (!methods.Any(m => m.Name == "GetKeyDown") || !methods.Any(m => m.Name == "GetMouseButton"))
                    throw new InvalidOperationException("Unexpected Unity input API");
                foreach (var method in methods) ReturnDefault(method);
                // The engine invokes this callback independently of Input reads.
                // Raycasting the synthetic zero mouse position through a damaged
                // headless camera can also emit frustum errors every frame.
                var mouse = module.GetType("UnityEngine.SendMouseEvents")
                    ?? throw new InvalidOperationException("Unity mouse callback dispatcher missing");
                var dispatch = mouse.Methods.Single(m => m.Name == "DoSendMouseEvents" && m.Parameters.Count == 1);
                ReturnDefault(dispatch);
                return methods.Length + 1;
            }
            if (assembly.Name.Name == "Assembly-CSharp")
            {
                var renders = new[] { ("SpriteLightRenderer", "Update"), ("Falcon.World.InstancedMeshPool", "RenderMeshes") };
                foreach (var entry in renders)
                {
                    var type = module.GetType(entry.Item1) ?? throw new InvalidOperationException("Missing headless render adapter: " + entry.Item1);
                    ReturnDefault(type.Methods.Single(m => m.Name == entry.Item2));
                }
                return renders.Length;
            }
            if (assembly.Name.Name == "UnityEngine.CoreModule")
            {
                var graphics = module.GetType("UnityEngine.Graphics") ?? throw new InvalidOperationException("Unity graphics API missing");
                var methods = graphics.Methods.Where(m => m.Name.StartsWith("DrawMeshInstanced") && m.ReturnType.FullName == "System.Void").ToArray();
                if (methods.Length == 0) throw new InvalidOperationException("Instanced drawing API missing");
                foreach (var method in methods) ReturnDefault(method);
                return methods.Length;
            }
            throw new InvalidOperationException("Unexpected isolation target: " + assembly.Name.Name);
        }

        private static bool IsSimpleState(TypeReference type) => type.FullName == "System.Boolean"
            || type.FullName == "System.Single" || type.FullName == "System.Double" || type.FullName == "System.Int32"
            || type.FullName == "UnityEngine.Vector2";

        private static void ReturnDefault(MethodDefinition method)
        {
            method.IsPInvokeImpl = false;
            method.ImplAttributes = MethodImplAttributes.IL | MethodImplAttributes.Managed;
            method.Body = new MethodBody(method) { InitLocals = true };
            var il = method.Body.GetILProcessor();
            var result = method.ReturnType;
            if (result.FullName != "System.Void")
            {
                if (result.FullName == "System.String") il.Append(il.Create(OpCodes.Ldstr, ""));
                else if (result is ArrayType array)
                { il.Append(il.Create(OpCodes.Ldc_I4_0)); il.Append(il.Create(OpCodes.Newarr, array.ElementType)); }
                else
                {
                    var variable = new VariableDefinition(result);
                    method.Body.Variables.Add(variable);
                    il.Append(il.Create(OpCodes.Ldloca, variable));
                    il.Append(il.Create(OpCodes.Initobj, result));
                    il.Append(il.Create(OpCodes.Ldloc, variable));
                }
            }
            il.Append(il.Create(OpCodes.Ret));
        }
    }
}
