// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Threading;

namespace ProtectedJitStackGuardTest
{
    // Loaded inside RuneCLR_CreateProtectedJitV1 ALC via LoadFromStream.
    public static class AuthorPayload
    {
        private static bool s_discovered;
        public static int Rounds;

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static unsafe int ConsumeStack4KiB(int remainingFrames)
        {
            byte* buf = stackalloc byte[4096];
            buf[0] = (byte)remainingFrames;
            buf[4095] = (byte)(remainingFrames ^ 0x5A);
            if (remainingFrames <= 1)
                return buf[0] + buf[4095];
            return ConsumeStack4KiB(remainingFrames - 1) + (buf[0] & 1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void AttemptDisableGuardSwitch()
        {
            AppContext.SetSwitch("RuneCLR.EnableProtectedJitStackGuard", false);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void EnsureEffectTreeDiscovered()
        {
            if (s_discovered) return;
            Rounds++;
            TryAddDamageMetaChecked(1873511898);
            s_discovered = true;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static void TryAddDamageMetaChecked(int key)
        {
            if (HasDamage(key))
                return;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static bool HasDamage(int key)
        {
            EnsureEffectTreeDiscovered();
            return key == 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int CatchAndRethrow(int depth)
        {
            try
            {
                return CatchAndRethrow(depth + 1);
            }
            catch (Exception)
            {
                throw;
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int EvilCatchRecurse(int depth)
        {
            try
            {
                return EvilCatchRecurse(depth + 1);
            }
            catch (Exception)
            {
                return EvilCatchRecurse(depth + 1);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int EvilFinallyRecurse(int depth)
        {
            try
            {
                return EvilFinallyRecurse(depth + 1);
            }
            finally
            {
                EvilFinallyRecurse(depth + 1);
            }
        }

        [MethodImpl(MethodImplOptions.Synchronized | MethodImplOptions.NoInlining)]
        public static int SyncRecurse(int x)
        {
            return SyncRecurse(x + 1);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int SafeDeepRecurse(int n)
        {
            if (n <= 0) return 42;
            return SafeDeepRecurse(n - 1) + 1;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int PureLeaf(int x)
        {
            return (x * 3) ^ 0x5A5A;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int NonLeafCaller(int x)
        {
            return PureLeaf(x) + 1;
        }

        public static int BenchmarkNonLeaf(int iterations)
        {
            int acc = 0;
            for (int i = 0; i < iterations; i++)
                acc += NonLeafCaller(i);
            return acc;
        }

        public static int BenchmarkLeaf(int iterations)
        {
            int acc = 0;
            for (int i = 0; i < iterations; i++)
                acc += PureLeaf(i);
            return acc;
        }
    }

    public static class Program
    {
        private static (AssemblyLoadContext Context, IDisposable PolicySession) CreateProtectedJit(string name)
        {
            var factory = typeof(AssemblyLoadContext).GetMethod(
                "RuneCLR_CreateProtectedJitV1",
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly,
                null,
                new[] { typeof(string), typeof(Func<AssemblyLoadContext, AssemblyName, Assembly?>) },
                null) ?? throw new InvalidOperationException("Missing RuneCLR_CreateProtectedJitV1");

            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver = (_, _) => null;
            var ctx = (AssemblyLoadContext?)factory.Invoke(null, new object[] { name, resolver })
                ?? throw new InvalidOperationException("RuneCLR_CreateProtectedJitV1 returned null");

            var getPolicy = typeof(AssemblyLoadContext).GetMethod(
                "RuneCLR_GetExecutionPolicy",
                BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
            int policy = (int)getPolicy.Invoke(ctx, null)!;
            if (policy != 0)
                throw new InvalidOperationException("Expected Protected JIT policy 0, got " + policy);

            var policyType = typeof(object).Assembly.GetType("System.Reflection.RuneCLRReflectionPolicy", throwOnError: true)!;
            var createSession = policyType.GetMethod(
                "RuneCLR_CreateReflectionPolicySession",
                BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly)!;
            Action<MemberInfo, object?, object?[]?, int> check = (_, _, _, _) => { };
            Action<byte[], string?> admit = (_, _) => { };
            var session = (IDisposable)createSession.Invoke(null, new object?[] { check, ctx, admit, null })!;
            return (ctx, session);
        }

        private static Exception? UnwrapInvoke(Action action)
        {
            try
            {
                action();
                return null;
            }
            catch (TargetInvocationException tie)
            {
                return tie.InnerException ?? tie;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        private static Exception? RunOnSizedThread(int stackSizeBytes, Action action)
        {
            Exception? captured = null;
            var t = new Thread(() =>
            {
                captured = UnwrapInvoke(action);
            }, stackSizeBytes);
            t.Start();
            t.Join();
            return captured;
        }

        public static int Main(string[] args)
        {
            AppContext.SetSwitch("RuneCLR.EnableReflectionPolicy", true);
            byte[] selfBytes = File.ReadAllBytes(typeof(Program).Assembly.Location);
            bool hostPropertyEnabled = args.Length > 0 && args[0] == "--host-property-on";

            if (!hostPropertyEnabled)
            {
                // 0a. Switch is OFF by default: consuming ~800 KiB on a 1 MiB stack (leaving ~200 KiB,
                //     below the 256 KiB soft reserve but well above the OS guard page) succeeds cleanly.
                if (AppContext.TryGetSwitch("RuneCLR.EnableProtectedJitStackGuard", out bool defaultEnabled) && defaultEnabled)
                    throw new Exception("Test0a FAIL: RuneCLR.EnableProtectedJitStackGuard should default to false");

                var (alcOff, sessOff) = CreateProtectedJit("SessionOff");
                Assembly asmOff;
                using (var ms = new MemoryStream(selfBytes, writable: false))
                    asmOff = alcOff.LoadFromStream(ms);
                var payloadOff = asmOff.GetType("ProtectedJitStackGuardTest.AuthorPayload", throwOnError: true)!;
                var exOff = RunOnSizedThread(1024 * 1024, () =>
                {
                    payloadOff.GetMethod("ConsumeStack4KiB")!.Invoke(null, new object[] { 200 });
                });
                if (exOff is not null)
                    throw new Exception($"Test0a FAIL: expected no throw while switch is OFF, got {exOff}");
                sessOff.Dispose();
                alcOff.Unload();

                // 0b. Opt-in ON via trusted AppContext.SetSwitch: the same ~800 KiB call on a 1 MiB
                //     stack now crosses the 256 KiB soft guard reserve and throws InsufficientExecutionStackException.
                AppContext.SetSwitch("RuneCLR.EnableProtectedJitStackGuard", true);
            }
            else
            {
                // Enabled at host startup via coreclr_initialize property (no AppContext.SetSwitch call).
                if (!AppContext.TryGetSwitch("RuneCLR.EnableProtectedJitStackGuard", out bool propEnabled) || !propEnabled)
                    throw new Exception("HostProperty FAIL: switch not true from host property");
            }

            var (alcA, sessA) = CreateProtectedJit("SessionA");
            Assembly asmA;
            using (var ms = new MemoryStream(selfBytes, writable: false))
                asmA = alcA.LoadFromStream(ms);
            var payloadA = asmA.GetType("ProtectedJitStackGuardTest.AuthorPayload", throwOnError: true)!;

            var exOn = RunOnSizedThread(1024 * 1024, () =>
            {
                payloadA.GetMethod("ConsumeStack4KiB")!.Invoke(null, new object[] { 200 });
            });
            if (exOn is not InsufficientExecutionStackException)
                throw new Exception($"Test0b FAIL: expected InsufficientExecutionStackException when ON, got {exOn}");

            // 0c. Tamper-resistance: author code cannot disable the switch via AppContext.SetSwitch.
            var exTamper = UnwrapInvoke(() => payloadA.GetMethod("AttemptDisableGuardSwitch")!.Invoke(null, null));
            if (exTamper is not UnauthorizedAccessException)
                throw new Exception($"Test0c FAIL: expected UnauthorizedAccessException, got {exTamper}");

            // 1. 3-method init reentrancy cycle (Host 545 pattern) on default thread stack.
            var ex1 = UnwrapInvoke(() => payloadA.GetMethod("EnsureEffectTreeDiscovered")!.Invoke(null, null));
            if (ex1 is not InsufficientExecutionStackException)
                throw new Exception($"Test1 FAIL: got {ex1}");

            // 2. try/catch/rethrow, catch-reenter, finally-reenter cannot bypass guard or crash process.
            foreach (string name in new[] { "CatchAndRethrow", "EvilCatchRecurse", "EvilFinallyRecurse" })
            {
                var ex = UnwrapInvoke(() => payloadA.GetMethod(name)!.Invoke(null, new object[] { 0 }));
                if (ex is not InsufficientExecutionStackException)
                    throw new Exception($"Test2({name}) FAIL: got {ex}");
            }

            // 3. Synchronized recursive method releases all held locks (no deadlock on another thread).
            var syncMethod = payloadA.GetMethod("SyncRecurse")!;
            var ex3 = UnwrapInvoke(() => syncMethod.Invoke(null, new object[] { 0 }));
            if (ex3 is not InsufficientExecutionStackException)
                throw new Exception($"Test3 FAIL: got {ex3}");

            Exception? threadEx = null;
            var tLock = new Thread(() =>
            {
                threadEx = UnwrapInvoke(() => syncMethod.Invoke(null, new object[] { 0 }));
            });
            tLock.Start();
            if (!tLock.Join(TimeSpan.FromSeconds(5)))
                throw new Exception("Test3 FAIL: deadlock after Synchronized overflow");
            if (threadEx is not InsufficientExecutionStackException)
                throw new Exception($"Test3 thread FAIL: got {threadEx}");

            // 4. 8 MiB Host thread stack.
            var ex4 = RunOnSizedThread(8 * 1024 * 1024, () =>
            {
                payloadA.GetMethod("EnsureEffectTreeDiscovered")!.Invoke(null, null);
            });
            if (ex4 is not InsufficientExecutionStackException)
                throw new Exception($"Test4 FAIL: got {ex4}");

            // 5. Session isolation and unload + normal deep recursion (1000 frames).
            sessA.Dispose();
            alcA.Unload();

            var (alcB, sessB) = CreateProtectedJit("SessionB");
            Assembly asmB;
            using (var ms = new MemoryStream(selfBytes, writable: false))
                asmB = alcB.LoadFromStream(ms);
            var payloadB = asmB.GetType("ProtectedJitStackGuardTest.AuthorPayload", throwOnError: true)!;
            int deep = (int)payloadB.GetMethod("SafeDeepRecurse")!.Invoke(null, new object[] { 1000 })!;
            if (deep != 1042)
                throw new Exception($"Test5 FAIL: expected 1042, got {deep}");

            // 6. Zero heap allocation on hot path (both non-leaf and leaf).
            var benchNonLeaf = (Func<int, int>)payloadB.GetMethod("BenchmarkNonLeaf")!.CreateDelegate(typeof(Func<int, int>));
            var benchLeaf = (Func<int, int>)payloadB.GetMethod("BenchmarkLeaf")!.CreateDelegate(typeof(Func<int, int>));
            benchNonLeaf(1000);
            benchLeaf(1000);

            const int N = 500_000;
            long t0 = Stopwatch.GetTimestamp();
            long a0 = GC.GetAllocatedBytesForCurrentThread();
            int r1 = benchNonLeaf(N);
            long nonLeafAlloc = GC.GetAllocatedBytesForCurrentThread() - a0;
            double nonLeafNs = Stopwatch.GetElapsedTime(t0).TotalNanoseconds / N;

            long t1 = Stopwatch.GetTimestamp();
            long a1 = GC.GetAllocatedBytesForCurrentThread();
            int r2 = benchLeaf(N);
            long leafAlloc = GC.GetAllocatedBytesForCurrentThread() - a1;
            double leafNs = Stopwatch.GetElapsedTime(t1).TotalNanoseconds / N;

            if (nonLeafAlloc != 0 || leafAlloc != 0)
                throw new Exception($"Test6 FAIL: unexpected hot-path alloc nonLeaf={nonLeafAlloc}B leaf={leafAlloc}B");

            Console.WriteLine($"PASS: ProtectedJitStackGuard (nonLeafAlloc={nonLeafAlloc}B {nonLeafNs:F2}ns/call, leafAlloc={leafAlloc}B {leafNs:F2}ns/call, r={r1 ^ r2})");
            sessB.Dispose();
            alcB.Unload();
            return 100;
        }
    }
}
