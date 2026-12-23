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
///  5. Optional (--urp-perf): mobile GPU optimizations for 3D URP titles (Uninvited / Unwelcome) —
///     culls occluded duplicate fullscreen Base cameras in UniversalRenderPipeline.Render, disables the
///     49-tap Bokeh DepthOfField pass, and runs Bloom at quarter-res with 3 mip levels and bilinear BloomLQ.
/// </summary>
internal static class Program
{
    public static int Main(string[] args)
    {
        bool fpsRstick = false;
        bool urpLight2d = false;
        bool urpPerf = false;
        var positional = args.Where(a =>
        {
            if (a == "--fps-rstick") { fpsRstick = true; return false; }
            if (a == "--urp-light2d") { urpLight2d = true; return false; }
            if (a == "--urp-perf") { urpPerf = true; return false; }
            return true;
        }).ToArray();

        if (positional.Length != 2)
        {
            Console.Error.WriteLine("Usage: OctaviPatcher [--fps-rstick | --urp-light2d | --urp-perf] <input.dll> <output.dll>");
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

        if (urpLight2d || urpPerf)
        {
            if (urpLight2d)
                changes += PatchUrpPointLightInfinity(module);
            if (urpPerf)
                changes += PatchUrpMobilePostProcess(module);
            if (changes == 0)
            {
                Console.WriteLine($"[OctaviPatcher] No URP edits needed for {Path.GetFileName(inputPath)}");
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

    private static int PatchUrpMobilePostProcess(ModuleDefinition module)
    {
        int edits = 0;

        // 1. Disable URP Bokeh/Gaussian DepthOfField (49-tap full-screen Bokeh kernel on Mali-G52)
        var dof = module.Types.FirstOrDefault(t => t.FullName == "UnityEngine.Rendering.Universal.DepthOfField");
        var dofActive = dof?.Methods.FirstOrDefault(m => m.Name == "IsActive" && m.HasBody);
        if (dofActive != null)
        {
            dofActive.Body.ExceptionHandlers.Clear();
            dofActive.Body.Variables.Clear();
            dofActive.Body.Instructions.Clear();
            var il = dofActive.Body.GetILProcessor();
            il.Append(il.Create(OpCodes.Ldc_I4_0));
            il.Append(il.Create(OpCodes.Ret));
            Console.WriteLine("  - Disabled URP DepthOfField.IsActive() (eliminates 49-tap Bokeh DoF passes)");
            edits++;
        }

        // 2. Optimize URP Bloom in PostProcessPass.SetupBloom:
        //    - Quarter-res initial downsample (>> 2 instead of >> 1)
        //    - Cap pyramid mip count at 3 (instead of 16)
        //    - Force BloomLQ bilinear filtering instead of 9-tap bicubic BloomHQ
        var ppp = module.Types.FirstOrDefault(t => t.FullName == "UnityEngine.Rendering.Universal.Internal.PostProcessPass");
        var setupBloom = ppp?.Methods.FirstOrDefault(m => m.Name == "SetupBloom" && m.HasBody);
        if (setupBloom != null)
        {
            setupBloom.Body.SimplifyMacros();
            var il = setupBloom.Body.GetILProcessor();
            var ins = setupBloom.Body.Instructions.ToList();

            // (a) Downsample width/height by >> 2 instead of >> 1 (first two shr instructions)
            int shrChanged = 0;
            for (int i = 1; i < ins.Count && shrChanged < 2; i++)
            {
                if (ins[i].OpCode == OpCodes.Shr && ins[i - 1].OpCode == OpCodes.Ldc_I4 && (int)ins[i - 1].Operand == 1)
                {
                    ins[i - 1].Operand = 2;
                    shrChanged++;
                }
            }
            if (shrChanged > 0)
            {
                Console.WriteLine($"  - Quarter-res URP Bloom downsample ({shrChanged} shifts -> >> 2)");
                edits += shrChanged;
            }

            // (b) Clamp max mip iterations to 3 instead of 16
            for (int i = 2; i < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Call &&
                    ins[i].Operand is MethodReference mr &&
                    mr.DeclaringType.FullName == "UnityEngine.Mathf" &&
                    mr.Name == "Clamp" &&
                    ins[i - 1].OpCode == OpCodes.Ldc_I4 && (int)ins[i - 1].Operand == 16)
                {
                    ins[i - 1].Operand = 3;
                    Console.WriteLine("  - Capped URP Bloom mip iterations to 3");
                    edits++;
                    break;
                }
            }

            // (c) Force m_Bloom.highQualityFiltering.value -> false (BloomLQ bilinear)
            int hqForced = 0;
            ins = setupBloom.Body.Instructions.ToList();
            for (int i = 0; i + 3 < ins.Count; i++)
            {
                if (ins[i].OpCode == OpCodes.Ldarg &&
                    ins[i + 1].OpCode == OpCodes.Ldfld && (ins[i + 1].Operand as FieldReference)?.Name == "m_Bloom" &&
                    ins[i + 2].OpCode == OpCodes.Ldfld && (ins[i + 2].Operand as FieldReference)?.Name == "highQualityFiltering" &&
                    ins[i + 3].OpCode == OpCodes.Callvirt && (ins[i + 3].Operand as MethodReference)?.Name == "get_value")
                {
                    // Replace the 4 instructions (keeping ins[i] as target of any incoming branches!)
                    ins[i].OpCode = OpCodes.Ldc_I4_0;
                    ins[i].Operand = null;
                    il.Remove(ins[i + 1]);
                    il.Remove(ins[i + 2]);
                    il.Remove(ins[i + 3]);
                    hqForced++;
                    i += 3;
                }
            }
            if (hqForced > 0)
            {
                Console.WriteLine($"  - Forced URP BloomLQ bilinear filtering ({hqForced} sites)");
                edits += hqForced;
            }

            setupBloom.Body.OptimizeMacros();
        }

        // 3. Skip Base game cameras targeting the screen backbuffer that are 100% occluded
        //    by a later fullscreen opaque Base game camera (e.g. Uninvited renders both
        //    Main Camera at depth=-1 and FirstPersonCamera at depth=0 with clear=SolidColor,
        //    doubling the entire 3D world draw + post-processing cost for zero visible pixels).
        edits += PatchUrpOccludedCameraSkip(module);

        return edits;
    }

    private static int PatchUrpOccludedCameraSkip(ModuleDefinition module)
    {
        var urp = module.Types.FirstOrDefault(t =>
            t.FullName == "UnityEngine.Rendering.Universal.UniversalRenderPipeline");
        if (urp == null) return 0;

        if (urp.Methods.Any(m => m.Name == "OctaviIsOccludedByLaterCamera"))
            return 0;

        var renderMethod = urp.Methods.FirstOrDefault(m =>
            m.Name == "Render" &&
            m.HasBody &&
            m.Parameters.Count == 2 &&
            m.Parameters[1].ParameterType.FullName.StartsWith("System.Collections.Generic.List`1<UnityEngine.Camera>"));
        var renderStackMethod = urp.Methods.FirstOrDefault(m =>
            m.Name == "RenderCameraStack" && m.HasBody);
        var isGameCameraMethod = urp.Methods.FirstOrDefault(m =>
            m.Name == "IsGameCamera" && m.Parameters.Count == 1);
        var uacdType = module.Types.FirstOrDefault(t =>
            t.FullName == "UnityEngine.Rendering.Universal.UniversalAdditionalCameraData");
        var getRenderType = uacdType?.Methods.FirstOrDefault(m => m.Name == "get_renderType");

        if (renderMethod == null || renderStackMethod == null || isGameCameraMethod == null ||
            uacdType == null || getRenderType == null)
            return 0;

        // Grab existing MemberReferences already imported in this URP module
        MethodReference FindRef(string declType, string name) =>
            module.GetMemberReferences()
                .OfType<MethodReference>()
                .FirstOrDefault(r => r.DeclaringType.FullName == declType && r.Name == name);

        var listType = renderMethod.Parameters[1].ParameterType;
        var listGetCount = renderMethod.Body.Instructions
            .Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.Name == "get_Count" && r.DeclaringType.FullName == listType.FullName);
        var listGetItem = renderMethod.Body.Instructions
            .Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.Name == "get_Item" && r.DeclaringType.FullName == listType.FullName);
        var tryGetUacd = renderStackMethod.Body.Instructions
            .Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.Name == "TryGetComponent" &&
                r.FullName.Contains("UniversalAdditionalCameraData"));
        var objOpInequality = renderStackMethod.Body.Instructions
            .Select(i => i.Operand as MethodReference)
            .FirstOrDefault(r => r != null && r.DeclaringType.FullName == "UnityEngine.Object" && r.Name == "op_Inequality");

        var camGetTargetTexture = FindRef("UnityEngine.Camera", "get_targetTexture");
        var camGetClearFlags = FindRef("UnityEngine.Camera", "get_clearFlags");
        var camGetRect = FindRef("UnityEngine.Camera", "get_rect");
        var rectGetX = FindRef("UnityEngine.Rect", "get_x");
        var rectGetY = FindRef("UnityEngine.Rect", "get_y");
        var rectGetW = FindRef("UnityEngine.Rect", "get_width");
        var rectGetH = FindRef("UnityEngine.Rect", "get_height");

        if (listGetCount == null || listGetItem == null || tryGetUacd == null || objOpInequality == null ||
            camGetTargetTexture == null || camGetClearFlags == null || camGetRect == null ||
            rectGetX == null || rectGetY == null || rectGetW == null || rectGetH == null)
            return 0;

        var cameraType = isGameCameraMethod.Parameters[0].ParameterType;
        var rectType = camGetRect.ReturnType;

        // Build: private static bool OctaviIsOccludedByLaterCamera(List<Camera> cameras, int index)
        var helper = new MethodDefinition(
            "OctaviIsOccludedByLaterCamera",
            MethodAttributes.Private | MethodAttributes.Static,
            module.TypeSystem.Boolean);
        helper.Parameters.Add(new ParameterDefinition("cameras", ParameterAttributes.None, listType));
        helper.Parameters.Add(new ParameterDefinition("index", ParameterAttributes.None, module.TypeSystem.Int32));
        helper.Body.InitLocals = true;

        var vCur = new VariableDefinition(cameraType);       // V_0
        var vJ = new VariableDefinition(module.TypeSystem.Int32);     // V_1
        var vCount = new VariableDefinition(module.TypeSystem.Int32); // V_2
        var vLater = new VariableDefinition(cameraType);     // V_3
        var vCf = new VariableDefinition(module.TypeSystem.Int32);    // V_4
        var vRect = new VariableDefinition(rectType);        // V_5
        var vUacd = new VariableDefinition(uacdType);        // V_6
        helper.Body.Variables.Add(vCur);
        helper.Body.Variables.Add(vJ);
        helper.Body.Variables.Add(vCount);
        helper.Body.Variables.Add(vLater);
        helper.Body.Variables.Add(vCf);
        helper.Body.Variables.Add(vRect);
        helper.Body.Variables.Add(vUacd);

        var hil = helper.Body.GetILProcessor();
        var lblRetFalse = hil.Create(OpCodes.Ldc_I4_0);
        var lblRetTrue = hil.Create(OpCodes.Ldc_I4_1);
        var lblLoopCheck = hil.Create(OpCodes.Ldloc, vJ);
        var lblLoopNext = hil.Create(OpCodes.Ldloc, vJ);
        var lblLoopBody = hil.Create(OpCodes.Ldarg_0);
        var lblClearOk = hil.Create(OpCodes.Ldloc, vLater);

        // cur = cameras[index];
        hil.Append(hil.Create(OpCodes.Ldarg_0));
        hil.Append(hil.Create(OpCodes.Ldarg_1));
        hil.Append(hil.Create(OpCodes.Callvirt, listGetItem));
        hil.Append(hil.Create(OpCodes.Stloc, vCur));

        // if (cur == null) return false;
        hil.Append(hil.Create(OpCodes.Ldloc, vCur));
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Call, objOpInequality));
        hil.Append(hil.Create(OpCodes.Brfalse, lblRetFalse));

        // if (cur.targetTexture != null) return false;
        hil.Append(hil.Create(OpCodes.Ldloc, vCur));
        hil.Append(hil.Create(OpCodes.Callvirt, camGetTargetTexture));
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Call, objOpInequality));
        hil.Append(hil.Create(OpCodes.Brtrue, lblRetFalse));

        // count = cameras.Count; j = index + 1;
        hil.Append(hil.Create(OpCodes.Ldarg_0));
        hil.Append(hil.Create(OpCodes.Callvirt, listGetCount));
        hil.Append(hil.Create(OpCodes.Stloc, vCount));
        hil.Append(hil.Create(OpCodes.Ldarg_1));
        hil.Append(hil.Create(OpCodes.Ldc_I4_1));
        hil.Append(hil.Create(OpCodes.Add));
        hil.Append(hil.Create(OpCodes.Stloc, vJ));
        hil.Append(hil.Create(OpCodes.Br, lblLoopCheck));

        // loop body: later = cameras[j];
        hil.Append(lblLoopBody);
        hil.Append(hil.Create(OpCodes.Ldloc, vJ));
        hil.Append(hil.Create(OpCodes.Callvirt, listGetItem));
        hil.Append(hil.Create(OpCodes.Stloc, vLater));

        // if (later == null) continue;
        hil.Append(hil.Create(OpCodes.Ldloc, vLater));
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Call, objOpInequality));
        hil.Append(hil.Create(OpCodes.Brfalse, lblLoopNext));

        // if (!IsGameCamera(later)) continue;
        hil.Append(hil.Create(OpCodes.Ldloc, vLater));
        hil.Append(hil.Create(OpCodes.Call, isGameCameraMethod));
        hil.Append(hil.Create(OpCodes.Brfalse, lblLoopNext));

        // if (later.targetTexture != null) continue;
        hil.Append(hil.Create(OpCodes.Ldloc, vLater));
        hil.Append(hil.Create(OpCodes.Callvirt, camGetTargetTexture));
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Call, objOpInequality));
        hil.Append(hil.Create(OpCodes.Brtrue, lblLoopNext));

        // cf = (int)later.clearFlags; if (cf != 1 && cf != 2) continue;
        hil.Append(hil.Create(OpCodes.Ldloc, vLater));
        hil.Append(hil.Create(OpCodes.Callvirt, camGetClearFlags));
        hil.Append(hil.Create(OpCodes.Stloc, vCf));
        hil.Append(hil.Create(OpCodes.Ldloc, vCf));
        hil.Append(hil.Create(OpCodes.Ldc_I4_1));
        hil.Append(hil.Create(OpCodes.Beq, lblClearOk));
        hil.Append(hil.Create(OpCodes.Ldloc, vCf));
        hil.Append(hil.Create(OpCodes.Ldc_I4_2));
        hil.Append(hil.Create(OpCodes.Bne_Un, lblLoopNext));

        // r = later.rect; if (r.x > 0.001f || r.y > 0.001f || r.width < 0.999f || r.height < 0.999f) continue;
        hil.Append(lblClearOk);
        hil.Append(hil.Create(OpCodes.Callvirt, camGetRect));
        hil.Append(hil.Create(OpCodes.Stloc, vRect));

        hil.Append(hil.Create(OpCodes.Ldloca, vRect));
        hil.Append(hil.Create(OpCodes.Call, rectGetX));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.001f));
        hil.Append(hil.Create(OpCodes.Bgt, lblLoopNext));

        hil.Append(hil.Create(OpCodes.Ldloca, vRect));
        hil.Append(hil.Create(OpCodes.Call, rectGetY));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.001f));
        hil.Append(hil.Create(OpCodes.Bgt, lblLoopNext));

        hil.Append(hil.Create(OpCodes.Ldloca, vRect));
        hil.Append(hil.Create(OpCodes.Call, rectGetW));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.999f));
        hil.Append(hil.Create(OpCodes.Blt, lblLoopNext));

        hil.Append(hil.Create(OpCodes.Ldloca, vRect));
        hil.Append(hil.Create(OpCodes.Call, rectGetH));
        hil.Append(hil.Create(OpCodes.Ldc_R4, 0.999f));
        hil.Append(hil.Create(OpCodes.Blt, lblLoopNext));

        // uacd = null; if (later.TryGetComponent<UACD>(out uacd) && uacd != null && uacd.renderType != 0) continue;
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Stloc, vUacd));
        hil.Append(hil.Create(OpCodes.Ldloc, vLater));
        hil.Append(hil.Create(OpCodes.Ldloca, vUacd));
        hil.Append(hil.Create(OpCodes.Callvirt, tryGetUacd));
        hil.Append(hil.Create(OpCodes.Brfalse, lblRetTrue));
        hil.Append(hil.Create(OpCodes.Ldloc, vUacd));
        hil.Append(hil.Create(OpCodes.Ldnull));
        hil.Append(hil.Create(OpCodes.Call, objOpInequality));
        hil.Append(hil.Create(OpCodes.Brfalse, lblRetTrue));
        hil.Append(hil.Create(OpCodes.Ldloc, vUacd));
        hil.Append(hil.Create(OpCodes.Callvirt, getRenderType));
        hil.Append(hil.Create(OpCodes.Brtrue, lblLoopNext));

        // return true;
        hil.Append(lblRetTrue);
        hil.Append(hil.Create(OpCodes.Ret));

        // loop next: j++;
        hil.Append(lblLoopNext);
        hil.Append(hil.Create(OpCodes.Ldc_I4_1));
        hil.Append(hil.Create(OpCodes.Add));
        hil.Append(hil.Create(OpCodes.Stloc, vJ));

        // loop check: if (j < count) goto loopBody;
        hil.Append(lblLoopCheck);
        hil.Append(hil.Create(OpCodes.Ldloc, vCount));
        hil.Append(hil.Create(OpCodes.Blt, lblLoopBody));

        // return false;
        hil.Append(lblRetFalse);
        hil.Append(hil.Create(OpCodes.Ret));

        helper.Body.OptimizeMacros();
        urp.Methods.Add(helper);

        // Inject guard into UniversalRenderPipeline.Render right before RenderCameraStack(context, camera)
        renderMethod.Body.SimplifyMacros();
        var ril = renderMethod.Body.GetILProcessor();
        var ins = renderMethod.Body.Instructions.ToList();
        for (int i = 2; i + 1 < ins.Count; i++)
        {
            if (ins[i].OpCode == OpCodes.Call &&
                ins[i].Operand is MethodReference mr &&
                mr.Name == "RenderCameraStack" &&
                ins[i - 2].OpCode == OpCodes.Ldarg &&
                ins[i + 1].OpCode == OpCodes.Br &&
                ins[i + 1].Operand is Instruction loopIncTarget)
            {
                var insertBefore = ins[i - 2]; // ldarg.1 (context)
                var ldCameras = ril.Create(OpCodes.Ldarg, renderMethod.Parameters[1]);
                var ldIdx = ril.Create(OpCodes.Ldloc, renderMethod.Body.Variables[2]);
                var callGuard = ril.Create(OpCodes.Call, helper);
                var brSkip = ril.Create(OpCodes.Brtrue, loopIncTarget);
                ril.InsertBefore(insertBefore, ldCameras);
                ril.InsertBefore(insertBefore, ldIdx);
                ril.InsertBefore(insertBefore, callGuard);
                ril.InsertBefore(insertBefore, brSkip);
                renderMethod.Body.OptimizeMacros();
                Console.WriteLine("  - Added occluded duplicate Base camera culling in UniversalRenderPipeline.Render");
                return 1;
            }
        }

        renderMethod.Body.OptimizeMacros();
        return 0;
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
