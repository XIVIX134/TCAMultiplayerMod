using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using TCAMP.TestIsolation;

internal static class Program
{
    private static void Require(bool condition, string reason)
    { if (!condition) throw new InvalidOperationException(reason); }

    private static int Main(string[] args)
    {
        try
        {
            Require(args.Length == 1, "Supply the Preview game's Managed directory");
            var resolver = new DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.GetFullPath(args[0]));
            foreach (string file in Patcher.TargetDLLs)
            {
                using (var assembly = AssemblyDefinition.ReadAssembly(Path.Combine(args[0], file), new ReaderParameters { AssemblyResolver = resolver }))
                {
                    Guid originalModule = assembly.MainModule.Mvid;
                    int count = Patcher.Apply(assembly);
                    using (var bytes = new MemoryStream())
                    {
                        assembly.Write(bytes); bytes.Position = 0;
                        using (var patched = AssemblyDefinition.ReadAssembly(bytes))
                        {
                            Require(patched.MainModule.Mvid == originalModule, "Native build identity changed");
                            if (file == "Assembly-CSharp-firstpass.dll")
                            {
                                var setter = patched.MainModule.GetType("FMOD.System").Methods.Single(m => m.Name == "setOutput");
                                int silent = Convert.ToInt32(patched.MainModule.GetType("FMOD.OUTPUTTYPE").Fields.Single(f => f.Name == "NOSOUND").Constant);
                                Require(setter.Body.Instructions[0].OpCode == OpCodes.Ldc_I4 && (int)setter.Body.Instructions[0].Operand == silent,
                                    "FMOD NOSOUND is not forced at method entry");
                                Require(setter.Body.Instructions[1].OpCode == OpCodes.Starg
                                    && ((ParameterDefinition)setter.Body.Instructions[1].Operand).Index == 0,
                                    "FMOD output argument is not overwritten before native code");
                            }
                            else if (file == "Rewired_Core.dll" || file == "UnityEngine.InputLegacyModule.dll")
                            {
                                var type = patched.MainModule.GetType(file == "Rewired_Core.dll" ? "Rewired.Player" : "UnityEngine.Input");
                                string[] reads = file == "Rewired_Core.dll" ? new[] { "GetAxis", "GetButtonDown", "GetButton" }
                                    : new[] { "GetAxis", "GetKeyDown", "GetMouseButton", "get_mousePosition", "get_inputString", "get_compositionString" };
                                foreach (string name in reads)
                                    foreach (var method in type.Methods.Where(m => m.Name == name))
                                    {
                                        Require(method.HasBody && !method.IsInternalCall, "Input read still reaches an internal call: " + name);
                                        Require(!method.Body.Instructions.Any(i => i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt),
                                            "Input read still calls hardware: " + name);
                                        Require(method.Body.Instructions.Last().OpCode == OpCodes.Ret, "Missing input return");
                                    }
                                if (file == "Rewired_Core.dll")
                                    foreach (var method in type.Methods.Where(m => m.Name == "AddInputEventDelegate"))
                                        Require(method.Body.Instructions.Count == 1, "Hardware input callbacks can still register");
                                else
                                {
                                    var dispatch = patched.MainModule.GetType("UnityEngine.SendMouseEvents").Methods
                                        .Single(m => m.Name == "DoSendMouseEvents" && m.Parameters.Count == 1);
                                    Require(dispatch.HasBody && dispatch.Body.Instructions.Count == 1
                                        && dispatch.Body.Instructions[0].OpCode == OpCodes.Ret && !dispatch.IsInternalCall,
                                        "Physical mouse callbacks can still raycast through native cameras");
                                }
                            }
                            else if (file == "UnityEngine.CoreModule.dll")
                            {
                                foreach (var render in patched.MainModule.GetType("UnityEngine.Graphics").Methods.Where(m => m.Name.StartsWith("DrawMeshInstanced")))
                                    Require(render.HasBody && render.Body.Instructions.Count == 1 && !render.IsInternalCall,
                                        "Instanced drawing can still reach the Null graphics device");
                            }
                            else
                            {
                                var render = patched.MainModule.GetType("SpriteLightRenderer").Methods.Single(m => m.Name == "Update");
                                Require(render.Body.Instructions.Count == 1 && render.Body.Instructions[0].OpCode == OpCodes.Ret,
                                    "Headless renderer still issues draw calls");
                            }
                        }
                    }
                    Console.WriteLine("PASS " + file + ": " + count + " methods; verified serialized patch without running the game");
                }
            }
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
