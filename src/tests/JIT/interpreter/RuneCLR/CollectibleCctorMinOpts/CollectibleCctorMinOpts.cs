// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;

namespace CollectibleCctorMinOptsTest
{
    public static class StackProbe
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CallerFrameContains(string methodName, out bool found)
        {
            var trace = new StackTrace(skipFrames: 1, fNeedFileInfo: false);
            found = false;
            for (int i = 0; i < trace.FrameCount; i++)
            {
                var m = trace.GetFrame(i)?.GetMethod();
                if (m is not null && string.Equals(m.Name, methodName, StringComparison.Ordinal))
                {
                    found = true;
                    break;
                }
            }
            return trace.FrameCount;
        }

        // Non-tail-call body so a Full-Opt callee cannot tail-call away its own frame.
        // In RyuJIT Full-Opt callers: AggressiveInlining inlines this method (absent from stack -> false).
        // In RyuJIT MinOpts callers: inlining is disabled (present on stack -> true).
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TinyInlineProbe()
        {
            int depth = CallerFrameContains(nameof(TinyInlineProbe), out bool found);
            return depth > 0 && found;
        }
    }

    // Non-collectible (Default ALC) type: its .cctor must never be forced to MinOpts.
    public static class DefaultAlcTarget
    {
        public static readonly bool CctorWasMinOpts;

        static DefaultAlcTarget()
        {
            CctorWasMinOpts = StackProbe.TinyInlineProbe();
        }
    }

    // Loaded inside collectible ALCs via LoadFromStream.
    public static class CollectibleTarget
    {
        public static readonly bool CctorWasMinOpts;
        public static readonly bool CalleeFromCctorWasMinOpts;

        static CollectibleTarget()
        {
            CctorWasMinOpts = StackProbe.TinyInlineProbe();
            CalleeFromCctorWasMinOpts = CalledByCctorHotHelper();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool CalledByCctorHotHelper()
        {
            return StackProbe.TinyInlineProbe();
        }
    }

    public static class CollectibleAggressiveOptCctorTarget
    {
        public static readonly bool CctorWasMinOpts;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        static CollectibleAggressiveOptCctorTarget()
        {
            CctorWasMinOpts = StackProbe.TinyInlineProbe();
        }
    }

    public static class GuardedSwitchTamperTarget
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void AttemptDisableSwitch()
        {
            AppContext.SetSwitch("RuneCLR.EnableCollectibleCctorMinOpts", false);
        }
    }

    public static class Program
    {
        private static int s_failures;

        private static void Check(bool condition, string description)
        {
            if (condition)
            {
                Console.WriteLine($"PASS: {description}");
            }
            else
            {
                Console.Error.WriteLine($"FAIL: {description}");
                s_failures++;
            }
        }

        private static (bool cctorMinOpts, bool calleeMinOpts, bool aggressiveOptMinOpts) ProbeInFreshCollectibleAlc(byte[] assemblyBytes)
        {
            var alc = new AssemblyLoadContext("CollectibleCctorProbe", isCollectible: true);
            try
            {
                using var ms = new MemoryStream(assemblyBytes, writable: false);
                var asm = alc.LoadFromStream(ms);

                var t = asm.GetType("CollectibleCctorMinOptsTest.CollectibleTarget", throwOnError: true)!;
                bool cctorMinOpts = (bool)t.GetField("CctorWasMinOpts")!.GetValue(null)!;
                bool calleeMinOpts = (bool)t.GetField("CalleeFromCctorWasMinOpts")!.GetValue(null)!;

                var agg = asm.GetType("CollectibleCctorMinOptsTest.CollectibleAggressiveOptCctorTarget", throwOnError: true)!;
                bool aggMinOpts = (bool)agg.GetField("CctorWasMinOpts")!.GetValue(null)!;

                return (cctorMinOpts, calleeMinOpts, aggMinOpts);
            }
            finally
            {
                alc.Unload();
            }
        }

        private static void VerifyGuardedAuthorCannotToggleSwitch(byte[] assemblyBytes)
        {
            var factory = typeof(AssemblyLoadContext).GetMethod(
                "RuneCLR_CreateProtectedJitV1",
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(string), typeof(Func<AssemblyLoadContext, AssemblyName, Assembly?>) },
                null);
            if (factory is null)
            {
                Console.WriteLine("INFO: RuneCLR_CreateProtectedJitV1 absent; skipping guarded tamper check.");
                return;
            }

            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", true);
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver = (_, _) => null;
            var alc = (AssemblyLoadContext)factory.Invoke(null, new object[] { "GuardedSwitchTamper", resolver })!;
            var policyType = typeof(object).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", throwOnError: true)!;
            var createSession = policyType.GetMethod(
                "RuneCLR_CreateReflectionPolicySession",
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)!;
            Action<MemberInfo, object?, object?[]?, int> check = (_, _, _, _) => { };
            Action<byte[], string?> admit = (_, _) => { };
            using var session = (IDisposable)createSession.Invoke(null, new object?[] { check, alc, admit, null })!;
            try
            {
                using var ms = new MemoryStream(assemblyBytes, writable: false);
                var asm = alc.LoadFromStream(ms);
                var t = asm.GetType("CollectibleCctorMinOptsTest.GuardedSwitchTamperTarget", throwOnError: true)!;
                var m = t.GetMethod("AttemptDisableSwitch", BindingFlags.Public | BindingFlags.Static)!;

                bool unauthorized = false;
                try
                {
                    m.Invoke(null, null);
                }
                catch (TargetInvocationException tie) when (tie.InnerException is UnauthorizedAccessException)
                {
                    unauthorized = true;
                }
                Check(unauthorized, "Protected JIT author frame cannot toggle RuneCLR.EnableCollectibleCctorMinOpts");
            }
            finally
            {
                alc.Unload();
            }
        }

        public static int Main(string[] args)
        {
            byte[] selfBytes = File.ReadAllBytes(typeof(Program).Assembly.Location);

            if (args.Length > 0 && args[0] == "--env-disabled")
            {
                var (cctorOff, calleeOff, aggOff) = ProbeInFreshCollectibleAlc(selfBytes);
                Check(!cctorOff, "DOTNET_RuneCLR_CollectibleCctorMinOpts=0 disables collectible .cctor MinOpts");
                Check(!calleeOff, "DOTNET_RuneCLR_CollectibleCctorMinOpts=0 keeps callee Full-Opt");
                Check(!aggOff, "DOTNET_RuneCLR_CollectibleCctorMinOpts=0 keeps AggressiveOptimization .cctor Full-Opt");
                return s_failures == 0 ? 100 : 1;
            }

            if (args.Length > 0 && args[0] == "--default-alc-no-tiering")
            {
                Check(!DefaultAlcTarget.CctorWasMinOpts, "Default (non-collectible) ALC .cctor remains Full-Opt (with TieredCompilation=0)");
                return s_failures == 0 ? 100 : 1;
            }

            // 1. Default state is ON for collectible ALC .cctor, WITHOUT contaminating methods called by .cctor
            //    and WITHOUT overriding [MethodImpl(AggressiveOptimization)].
            var (cctorDefault, calleeDefault, aggDefault) = ProbeInFreshCollectibleAlc(selfBytes);
            Check(cctorDefault, "Collectible ALC .cctor compiles in MinOpts by default");
            Check(!calleeDefault, "Helper method called by collectible .cctor remains Full-Opt (no contamination)");
            Check(!aggDefault, "Collectible .cctor with [MethodImpl(AggressiveOptimization)] stays Full-Opt");

            // 2. Guarded author code cannot flip the switch.
            VerifyGuardedAuthorCannotToggleSwitch(selfBytes);
            var (cctorAfterTamper, _, _) = ProbeInFreshCollectibleAlc(selfBytes);
            Check(cctorAfterTamper, "Collectible .cctor stays MinOpts after rejected author tamper attempt");

            // 3. Trusted host AppContext.SetSwitch(..., false) disables it cleanly.
            AppContext.SetSwitch("RuneCLR.EnableCollectibleCctorMinOpts", false);
            var (cctorDisabled, calleeDisabled, _) = ProbeInFreshCollectibleAlc(selfBytes);
            Check(!cctorDisabled, "AppContext.SetSwitch(false) disables collectible .cctor MinOpts");
            Check(!calleeDisabled, "Callee remains Full-Opt when switch is false");

            // 4. Trusted host AppContext.SetSwitch(..., true) re-enables it cleanly.
            AppContext.SetSwitch("RuneCLR.EnableCollectibleCctorMinOpts", true);
            var (cctorReenabled, calleeReenabled, _) = ProbeInFreshCollectibleAlc(selfBytes);
            Check(cctorReenabled, "AppContext.SetSwitch(true) re-enables collectible .cctor MinOpts");
            Check(!calleeReenabled, "Callee remains Full-Opt after re-enabling switch");

            // 5. Subprocess checks:
            //    a) DOTNET_RuneCLR_CollectibleCctorMinOpts=0 disables from startup.
            //    b) Default (non-collectible) ALC .cctor stays Full-Opt when TieredCompilation=0.
            string? hostPath = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(hostPath) && File.Exists(hostPath))
            {
                int RunChild(string flag, string envKey, string envVal)
                {
                    var psi = new ProcessStartInfo(hostPath)
                    {
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true
                    };
                    psi.ArgumentList.Add(typeof(Program).Assembly.Location);
                    psi.ArgumentList.Add(flag);
                    psi.Environment[envKey] = envVal;
                    using var proc = Process.Start(psi)!;
                    Console.Write(proc.StandardOutput.ReadToEnd());
                    string err = proc.StandardError.ReadToEnd();
                    if (!string.IsNullOrEmpty(err)) Console.Error.Write(err);
                    proc.WaitForExit();
                    return proc.ExitCode;
                }

                int rcEnv = RunChild("--env-disabled", "DOTNET_RuneCLR_CollectibleCctorMinOpts", "0");
                Check(rcEnv == 100, $"Subprocess --env-disabled exited with 100 (got {rcEnv})");

                int rcDef = RunChild("--default-alc-no-tiering", "DOTNET_TieredCompilation", "0");
                Check(rcDef == 100, $"Subprocess --default-alc-no-tiering exited with 100 (got {rcDef})");
            }

            return s_failures == 0 ? 100 : 1;
        }
    }
}
