using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Mono.Cecil.Rocks;

namespace OctaviPatcher;

/// <summary>
/// Patches managed Unity assemblies for the Octavi Navarro Collection on ARM64 PortMaster handhelds:
///  1. Disables SteamManager initialization so SteamAPI.RestartAppIfNecessary() cannot exit offline.
///  2. No-ops desktop-only Screen.SetResolution / Screen.resolutions[0] calls so ua_host's EGL
///     render resolution (e.g. UA_RENDER_SIZE=1280x720) is preserved without desktop fullscreen crashes.
///  3. Optional (--fps-rstick): injects framerate-independent right-stick 360-degree camera look into
///     AC.PlayerInput.InputGetFreeAim() for Uninvited (Unwelcome) using Unity Android Joy1Axis3 / Joy1Axis4.
///  4. Optional (--urp-light2d): clamps the denominator of 1/(1-innerRadius) and 1/(outerAngle-innerAngle)
///     in URP RendererLighting.SetPointLightShaderGlobals so 360-degree point lights do not pass +Infinity
///     into Hidden/Light2D-Point (which collapses to 0/NaN on ARM Mali GLES3 drivers).
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        bool fpsRstick = false;
        bool urpLight2d = false;
        var positional = args.Where(a =>
        {
            if (a == "--fps-rstick") { fpsRstick = true; return false; }
            if (a == "--urp-light2d") { urpLight2d = true; return false; }
            return true;
        }).ToArray();

        if (positional.Length != 2)
        {
            Console.Error.WriteLine("Usage: OctaviPatcher [--fps-rstick | --urp-light2d] <input.dll> <output.dll>");
            return 2;
        }

        string inputPath = Path.GetFullPath(positional[0]);
        string outputPath = Path.GetFullPath(positional[1]);
        string managedDir = Path.GetDirectoryName(inputPath)!;

        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);

        using var asm = AssemblyDefinition.ReadAssembly(
            inputPath,
            new ReaderParameters { AssemblyResolver = resolver, ReadWrite = false });

        var module = asm.MainModule;
        int changes = 0;

        if (urpLight2d)
        {
            changes += PatchUrpPointLightInfinity(module);
            if (changes == 0)
            {
                Console.WriteLine($"[OctaviPatcher] No URP 2D point-light edits needed for {Path.GetFileName(inputPath)}");
                return 0;
            }
        }
        else
        {
            changes += PatchSteamManager(module);
            changes += PatchDesktopResolutionScripts(module);
            if (fpsRstick)
                changes += PatchFpsRightStickLook(module);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outputPath)!);
        asm.Write(outputPath);
        Console.WriteLine($"[OctaviPatcher] Patched {Path.GetFileName(inputPath)} ({changes} edits) -> {outputPath}");
        return 0;
    }

    private static int PatchSteamManager(ModuleDefinition module)
    {
        var sm = module.Types.FirstOrDefault(t => t.Name == "SteamManager");
        if (sm == null)
            return 0;

        int edits = 0;

        // Awake: keep DontDestroyOnLoad if present, then return immediately before SteamAPI calls.
        var awake = sm.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
        if (awake != null)
        {
            var body = awake.Body;
            var ddolIdx = -1;
            for (int i = 0; i < body.Instructions.Count; i++)
            {
                if (body.Instructions[i].Operand is MethodReference mr && mr.Name == "DontDestroyOnLoad")
                {
                    ddolIdx = i;
                    break;
                }
            }

            if (ddolIdx >= 0)
            {
                var keep = body.Instructions.Take(ddolIdx + 1).ToList();
                body.ExceptionHandlers.Clear();
                body.Instructions.Clear();
                var il = body.GetILProcessor();
                foreach (var ins in keep)
                    il.Append(ins);
                il.Append(il.Create(OpCodes.Ret));
            }
            else
            {
                MakeVoidNoOp(awake);
            }
            Console.WriteLine("  - Disabled SteamManager.Awake");
            edits++;
        }

        var getInit = sm.Methods.FirstOrDefault(m => m.Name == "get_Initialized" && m.HasBody);
        if (getInit != null)
        {
            getInit.Body.ExceptionHandlers.Clear();
            getInit.Body.Variables.Clear();
            getInit.Body.Instructions.Clear();
            var il = getInit.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Ret));
            Console.WriteLine("  - Forced SteamManager.get_Initialized() -> false");
            edits++;
        }

        foreach (var name in new[] { "OnEnable", "OnDestroy", "Update" })
        {
            var m = sm.Methods.FirstOrDefault(x => x.Name == name && x.HasBody && x.ReturnType.FullName == "System.Void");
            if (m != null)
            {
                MakeVoidNoOp(m);
                Console.WriteLine($"  - No-op SteamManager.{name}");
                edits++;
            }
        }

        return edits;
    }

    private static int PatchDesktopResolutionScripts(ModuleDefinition module)
    {
        int edits = 0;

        void NoOpIfFound(string typeName, params string[] methodNames)
        {
            var t = module.Types.FirstOrDefault(x => x.Name == typeName);
            if (t == null) return;
            foreach (var mn in methodNames)
            {
                var m = t.Methods.FirstOrDefault(x => x.Name == mn && x.HasBody && x.ReturnType.FullName == "System.Void");
                if (m != null)
                {
                    MakeVoidNoOp(m);
                    Console.WriteLine($"  - No-op {typeName}.{mn}");
                    edits++;
                }
            }
        }

        // The Supper: New Blood — avoids Screen.resolutions[0] crash and forced 1600x900 windowed calls
        NoOpIfFound("FullscreenOnStart", "SetFullscreen", "SetRes", "CheckMaxResolution");
        // The Supper: New Blood / Unwelcome
        NoOpIfFound("FullscreenManager", "Start", "SetRes", "ToggleFullscreen", "ToggleScreen");
        // Midnight Scenes 1, 2, The Librarian — keep InitialScreenSettings.Update (Esc -> Pause)!
        NoOpIfFound("FullScreenManager", "ToggleFullScreen");
        NoOpIfFound("InitialScreenSettings", "Start");
        // Uninvited (Unwelcome) — avoid InvalidOperationException when Steamworks is offline
        NoOpIfFound("AchievementManager", "Start", "TriggerRelock", "UnlockAchievement", "TestSteamAchievement", "RelockAchievement");

        return edits;
    }

    private static int PatchFpsRightStickLook(ModuleDefinition module)
    {
        var pi = module.Types.FirstOrDefault(t => t.FullName == "AC.PlayerInput");
        if (pi == null)
            throw new InvalidOperationException("AC.PlayerInput not found for --fps-rstick");

        var freeAim = pi.Methods.FirstOrDefault(m => m.Name == "InputGetFreeAim" && m.HasBody);
        if (freeAim == null)
            throw new InvalidOperationException("AC.PlayerInput.InputGetFreeAim not found");

        // Resolve UnityEngine.Input.GetAxisRaw(string) and UnityEngine.Time.get_deltaTime()
        MethodReference getAxisRawRef = null;
        foreach (var t in module.Types)
        {
            foreach (var m in t.Methods.Where(x => x.HasBody))
            {
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Input" &&
                        mr.Name == "GetAxisRaw" &&
                        mr.Parameters.Count == 1)
                    {
                        getAxisRawRef = module.ImportReference(mr);
                        break;
                    }
                }
                if (getAxisRawRef != null) break;
            }
            if (getAxisRawRef != null) break;
        }

        MethodReference getDeltaTimeRef = null;
        foreach (var t in module.Types)
        {
            foreach (var m in t.Methods.Where(x => x.HasBody))
            {
                foreach (var ins in m.Body.Instructions)
                {
                    if (ins.Operand is MethodReference mr &&
                        mr.DeclaringType.FullName == "UnityEngine.Time" &&
                        mr.Name == "get_deltaTime" &&
                        mr.Parameters.Count == 0)
                    {
                        getDeltaTimeRef = module.ImportReference(mr);
                        break;
                    }
                }
                if (getDeltaTimeRef != null) break;
            }
            if (getDeltaTimeRef != null) break;
        }

        if (getAxisRawRef == null || getDeltaTimeRef == null)
            throw new InvalidOperationException($"Could not locate Input.GetAxisRaw ({getAxisRawRef != null}) or Time.deltaTime ({getDeltaTimeRef != null})");

        // Add private static float OctaviRightStickAxis(string axisName, float speed)
        var helper = new MethodDefinition(
            "OctaviRightStickAxis",
            MethodAttributes.Private | MethodAttributes.Static,
            module.TypeSystem.Single);
        helper.Parameters.Add(new ParameterDefinition("axisName", ParameterAttributes.None, module.TypeSystem.String));
        helper.Parameters.Add(new ParameterDefinition("speed", ParameterAttributes.None, module.TypeSystem.Single));
        var vLocal = new VariableDefinition(module.TypeSystem.Single);
        helper.Body.Variables.Add(vLocal);
        helper.Body.InitLocals = true;

        var hil = helper.Body.GetILProcessor();
        var lblZero = hil.Create(OpCodes.Ldc_R4, 0.0f);
        var lblActive = hil.Create(OpCodes.Ldloc, vLocal);

        // float v = Input.GetAxisRaw(axisName);
        hil.Append(hil.Create(OpCodes.Ldarg_0));
        hil.Append(hil.Create(OpCodes.Call, getAxisRawRef));
        hil.Append(hil.Create(OpCodes.Stloc, vLocal));

        // Deadzone: if (v > 0.15f || v < -0.15f) goto active; else return 0f;
        hil.Append(hil.Create(OpCodes.Ldloc, vLocal));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.15f));
        hil.Append(hil.Create(OpCodes.Bgt_S, lblActive));

        hil.Append(hil.Create(OpCodes.Ldloc, vLocal));
        hil.Append(hil.Create(OpCodes.Ldc_R4, -0.15f));
        hil.Append(hil.Create(OpCodes.Blt_S, lblActive));

        hil.Append(lblZero);
        hil.Append(hil.Create(OpCodes.Ret));

        // active: return v * speed * Time.deltaTime;
        hil.Append(lblActive);
        hil.Append(hil.Create(OpCodes.Ldarg_1));
        hil.Append(hil.Create(OpCodes.Mul));
        hil.Append(hil.Create(OpCodes.Call, getDeltaTimeRef));
        hil.Append(hil.Create(OpCodes.Mul));
        hil.Append(hil.Create(OpCodes.Ret));

        pi.Methods.Add(helper);

        // Inject into InputGetFreeAim right after each `mul` for CursorHorizontal and CursorVertical.
        // Original sequence:
        //   ldstr "CursorHorizontal" -> call InputGetAxis -> ldarg.2 -> mul -> [ADD Joy1Axis3]
        //   ldstr "CursorVertical"   -> call InputGetAxis -> ldarg.2 -> mul -> [ADD Joy1Axis4]
        var il = freeAim.Body.GetILProcessor();
        var insList = freeAim.Body.Instructions.ToList();
        int injected = 0;

        for (int i = 0; i < insList.Count; i++)
        {
            if (insList[i].OpCode == OpCodes.Ldstr && insList[i].Operand is string axis)
            {
                if (axis != "CursorHorizontal" && axis != "CursorVertical")
                    continue;

                // Find the following `mul` within next 5 instructions
                Instruction mulIns = null;
                for (int j = i + 1; j < Math.Min(insList.Count, i + 6); j++)
                {
                    if (insList[j].OpCode == OpCodes.Mul)
                    {
                        mulIns = insList[j];
                        break;
                    }
                }
                if (mulIns == null)
                    throw new InvalidOperationException($"Expected mul after {axis} in InputGetFreeAim");

                string joyAxis = axis == "CursorHorizontal" ? "Joy1Axis3" : "Joy1Axis4";
                float speed = axis == "CursorHorizontal" ? 95.0f : -75.0f;

                var a1 = il.Create(OpCodes.Ldstr, joyAxis);
                var a2 = il.Create(OpCodes.Ldc_R4, speed);
                var a3 = il.Create(OpCodes.Call, helper);
                var a4 = il.Create(OpCodes.Add);

                il.InsertAfter(mulIns, a1);
                il.InsertAfter(a1, a2);
                il.InsertAfter(a2, a3);
                il.InsertAfter(a3, a4);
                injected++;
            }
        }

        if (injected != 2)
            throw new InvalidOperationException($"Expected 2 free-aim axis injections, got {injected}");

        Console.WriteLine("  - Injected right-stick 360 FPS look (Joy1Axis3 / Joy1Axis4) into AC.PlayerInput.InputGetFreeAim");
        return 1;
    }

    private static int PatchUrpPointLightInfinity(ModuleDefinition module)
    {
        var rl = module.Types.FirstOrDefault(t =>
            t.Name == "RendererLighting" &&
            (t.Namespace == "UnityEngine.Experimental.Rendering.Universal" ||
             t.Namespace == "UnityEngine.Rendering.Universal"));
        if (rl == null)
            return 0;

        var method = rl.Methods.FirstOrDefault(m => m.Name == "SetPointLightShaderGlobals" && m.HasBody);
        if (method == null)
            return 0;

        var divs = method.Body.Instructions.Where(i => i.OpCode == OpCodes.Div).ToList();
        if (divs.Count == 0)
            return 0;

        // Idempotent: skip if already patched
        if (rl.Methods.Any(m => m.Name == "OctaviClampDenom"))
            return 0;

        // private static float OctaviClampDenom(float d) => d < 0.001f ? 0.001f : d;
        var helper = new MethodDefinition(
            "OctaviClampDenom",
            MethodAttributes.Private | MethodAttributes.Static,
            module.TypeSystem.Single);
        helper.Parameters.Add(new ParameterDefinition("d", ParameterAttributes.None, module.TypeSystem.Single));
        var hil = helper.Body.GetILProcessor();
        var lblKeep = hil.Create(OpCodes.Ldarg_0);
        hil.Append(hil.Create(OpCodes.Ldarg_0));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.001f));
        hil.Append(hil.Create(OpCodes.Bge_S, lblKeep));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.001f));
        hil.Append(hil.Create(OpCodes.Ret));
        hil.Append(lblKeep);
        hil.Append(hil.Create(OpCodes.Ret));
        rl.Methods.Add(helper);

        method.Body.SimplifyMacros();
        var il = method.Body.GetILProcessor();
        int patched = 0;
        foreach (var div in method.Body.Instructions.Where(i => i.OpCode == OpCodes.Div).ToList())
        {
            il.InsertBefore(div, il.Create(OpCodes.Call, helper));
            patched++;
        }
        method.Body.OptimizeMacros();

        Console.WriteLine($"  - Guarded {patched} denominator division(s) in {rl.FullName}.SetPointLightShaderGlobals against +Infinity");
        return patched;
    }

    private static void MakeVoidNoOp(MethodDefinition m)
    {
        m.Body.ExceptionHandlers.Clear();
        m.Body.Variables.Clear();
        m.Body.Instructions.Clear();
        var il = m.Body.GetILProcessor();
        il.Append(il.Create(OpCodes.Ret));
    }
}
