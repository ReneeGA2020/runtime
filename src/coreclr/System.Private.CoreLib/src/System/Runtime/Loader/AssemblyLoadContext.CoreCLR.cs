// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.Runtime.Loader
{
    public partial class AssemblyLoadContext
    {
        private static readonly ConditionalWeakTable<AssemblyLoadContext, RuneCLRReflectionPolicy.Session> s_runeCLRPolicySessions = new();
        internal RuneCLRReflectionPolicy.Session? RuneCLRPolicySession =>
            s_runeCLRPolicySessions.TryGetValue(this, out var session) ? session : null;

        internal void RuneCLR_AttachPolicySession(RuneCLRReflectionPolicy.Session session)
        {
            lock (_unloadLock)
            {
                VerifyIsAlive();
                if (!IsCollectible || RuneCLRPolicySession is not null ||
                    (RuneCLR_GetExecutionPolicy() != 1 && !RuneCLR_IsProtectedJitV1()))
                    throw new InvalidOperationException("A UGC session requires a fresh interpreter-required context.");
                s_runeCLRPolicySessions.Add(this, session);
            }
        }
        // Private matching-CoreLib experiment, not a public execution-policy API.
        private static AssemblyLoadContext RuneCLR_CreateInterpreterRequired(
            string name, Func<AssemblyLoadContext, AssemblyName, Assembly?> managedResolver)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(managedResolver);
            if (RuneCLR_GetExecutionPolicyVersion() != 1)
                throw new PlatformNotSupportedException("The runtime cannot create an interpreter-required load context.");
            return new RuneCLRInterpreterLoadContext(name, managedResolver);
        }

        // Ordinary collectible contexts never acquire this capability. A fresh
        // controlled binder is prepared before the resolver can see an image.
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_RuneCLRPrepareProtectedJitV1")]
        private static partial int RuneCLR_PrepareProtectedJitNative(IntPtr binder);

        internal bool RuneCLR_IsProtectedJitV1() =>
            this is RuneCLRInterpreterLoadContext { ProtectedJit: true };

        private static AssemblyLoadContext? RuneCLR_CreateProtectedJitV1(
            string name, Func<AssemblyLoadContext, AssemblyName, Assembly?> managedResolver)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(managedResolver);
            var context = new RuneCLRInterpreterLoadContext(name, managedResolver, protectedJit: true);
            try
            {
                if (RuneCLR_PrepareProtectedJitNative(context._nativeAssemblyLoadContext) == 1)
                    return context;
            }
            catch (EntryPointNotFoundException) { }
            catch
            {
                context.Unload();
                throw;
            }
            context.Unload();
            return null;
        }

        private static int RuneCLR_GetExecutionPolicyVersion() => RuneCLR_GetExecutionPolicyVersionNative();

        // Private RuneCLR experiment: optional callback deadline (version-1 clock mode and
        // the additive epoch mode). The runtime owns no thread and no timer; a trusted host
        // declares the process-wide epoch period, ticks the epoch and brackets each callback.
        private static long RuneCLR_GetCallbackDeadlineVersion() => RuneCLR_DeadlineNative(IntPtr.Zero, 0, 0, 0);

        // bit0: version-1 clock deadline, bit1: opt-in epoch mode.
        private static int RuneCLR_GetCallbackDeadlineCapabilities() =>
            (int)RuneCLR_DeadlineNative(IntPtr.Zero, 9, 0, 0);

        private static long RuneCLR_TickCallbackDeadlineEpoch() => RuneCLR_DeadlineNative(IntPtr.Zero, 7, 0, 0);
        private static long RuneCLR_ReadCallbackDeadlineEpoch() => RuneCLR_DeadlineNative(IntPtr.Zero, 8, 0, 0);

        private static AssemblyLoadContext RuneCLR_CreateCallbackDeadline(string name,
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver, long duration100ns, int interval, long cleanupLimit) =>
            RuneCLR_CreateCallbackDeadlineCore(name, resolver, duration100ns, interval, cleanupLimit, epochMode: false);

        private static AssemblyLoadContext RuneCLR_CreateCallbackDeadlineEpoch(string name,
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver, long duration100ns, int interval,
            long cleanupLimit, long epochPeriodMicros)
        {
            if ((RuneCLR_GetCallbackDeadlineCapabilities() & 2) == 0)
                throw new PlatformNotSupportedException("The runtime cannot create an epoch callback deadline.");
            // The native period latch is process-wide; a conflicting period is rejected by
            // the qcall as ArgumentOutOfRangeException and normalized by the host.
            RuneCLR_DeadlineNative(IntPtr.Zero, 6, epochPeriodMicros, 0);
            return RuneCLR_CreateCallbackDeadlineCore(name, resolver, duration100ns, interval, cleanupLimit, epochMode: true);
        }

        private static AssemblyLoadContext RuneCLR_CreateCallbackDeadlineCore(string name,
            Func<AssemblyLoadContext, AssemblyName, Assembly?> resolver, long duration100ns, int interval,
            long cleanupLimit, bool epochMode)
        {
            ArgumentNullException.ThrowIfNull(name);
            ArgumentNullException.ThrowIfNull(resolver);
            if (RuneCLR_GetCallbackDeadlineVersion() != 1)
                throw new PlatformNotSupportedException("The runtime cannot create a callback deadline.");
            AssemblyLoadContext context = RuneCLR_CreateInterpreterRequired(name, resolver);
            try
            {
                // Cleanup allowance is set before the deadline is enabled.
                context.RuneCLR_DeadlineOperation(10, cleanupLimit, 0);
                context.RuneCLR_DeadlineOperation(epochMode ? 5 : 1, duration100ns, interval);
                return context;
            }
            catch
            {
                context.Unload();
                throw;
            }
        }

        private long RuneCLR_BeginCallbackDeadline() => RuneCLR_DeadlineOperation(2, 0, 0);
        private bool RuneCLR_EndCallbackDeadline(long token) => RuneCLR_DeadlineOperation(3, token, 0) == 1;
        private long RuneCLR_QueryCallbackDeadline(int field) => RuneCLR_DeadlineOperation(4, 0, field);

        private long RuneCLR_DeadlineOperation(int operation, long value, int interval)
        {
            lock (_unloadLock)
            {
                VerifyIsAlive();
                long result = RuneCLR_DeadlineNative(_nativeAssemblyLoadContext, operation, value, interval);
                GC.KeepAlive(this);
                return result;
            }
        }

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_RuneCLRDeadline")]
        private static partial long RuneCLR_DeadlineNative(IntPtr binder, int operation, long value, int interval);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_RuneCLREnableEnvironmentGuardV1")]
        private static partial int RuneCLR_EnableEnvironmentGuardNative(IntPtr binder);

        private int RuneCLR_EnableEnvironmentGuardV1()
        {
            lock (_unloadLock)
            {
                VerifyIsAlive();
                if (RuneCLRPolicySession is null)
                    return 0;
                int version = RuneCLR_EnableEnvironmentGuardNative(_nativeAssemblyLoadContext);
                GC.KeepAlive(this);
                return version;
            }
        }

        private int RuneCLR_GetExecutionPolicy()
        {
            lock (_unloadLock)
            {
                VerifyIsAlive();
                int policy = RuneCLR_GetExecutionPolicyNative(_nativeAssemblyLoadContext);
                GC.KeepAlive(this);
                return policy;
            }
        }

        private sealed class RuneCLRInterpreterLoadContext : AssemblyLoadContext
        {
            private readonly Func<AssemblyLoadContext, AssemblyName, Assembly?> _managedResolver;

            internal bool ProtectedJit { get; }

            internal RuneCLRInterpreterLoadContext(
                string name, Func<AssemblyLoadContext, AssemblyName, Assembly?> managedResolver, bool protectedJit = false)
                : base(false, true, name, requiresInterpreter: !protectedJit)
            {
                ProtectedJit = protectedJit;
                _managedResolver = managedResolver;
            }

            protected override Assembly? Load(AssemblyName assemblyName)
            {
                // The host resolver's own type dependencies keep their original binding context.
                // Loads into this attached context still pass through byte admission below.
                RuneCLRReflectionPolicy.TrustedResolutionDepth++;
                try { return _managedResolver(this, assemblyName); }
                finally { RuneCLRReflectionPolicy.TrustedResolutionDepth--; }
            }

            protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
                throw new NotSupportedException("Native libraries cannot be loaded through a controlled author context.");
        }

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_InitializeInterpreterRequiredLoadContext")]
        private static partial IntPtr InitializeInterpreterRequiredLoadContext(IntPtr ptrAssemblyLoadContext);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_RuneCLRGetExecutionPolicyVersion")]
        private static partial int RuneCLR_GetExecutionPolicyVersionNative();

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_RuneCLRGetExecutionPolicy")]
        private static partial int RuneCLR_GetExecutionPolicyNative(IntPtr ptrNativeAssemblyBinder);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_InitializeAssemblyLoadContext")]
        private static partial IntPtr InitializeAssemblyLoadContext(IntPtr ptrAssemblyLoadContext, [MarshalAs(UnmanagedType.Bool)] bool fRepresentsTPALoadContext, [MarshalAs(UnmanagedType.Bool)] bool isCollectible);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_PrepareForAssemblyLoadContextRelease")]
        private static partial void PrepareForAssemblyLoadContextRelease(IntPtr ptrNativeAssemblyBinder, IntPtr ptrAssemblyLoadContextStrong);

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_LoadFromStream")]
        private static partial void LoadFromStream(IntPtr ptrNativeAssemblyBinder, IntPtr ptrAssemblyArray, int iAssemblyArrayLen, IntPtr ptrSymbols, int iSymbolArrayLen, ObjectHandleOnStack retAssembly);

#if FEATURE_MULTITHREADING
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "MultiCoreJIT_SetProfileRoot", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void SetProfileRoot(string directoryPath);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "MultiCoreJIT_StartProfile", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void StartProfile(string? profile, IntPtr ptrNativeAssemblyBinder);
#endif

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_LoadFromPath", StringMarshalling = StringMarshalling.Utf16)]
        private static partial void LoadFromPath(IntPtr ptrNativeAssemblyBinder, string? ilPath, ObjectHandleOnStack retAssembly);

        internal static Assembly[] GetLoadedAssemblies()
        {
            Assembly[]? assemblies = null;
            GetLoadedAssemblies(ObjectHandleOnStack.Create(ref assemblies));
            return assemblies!;
        }

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_GetLoadedAssemblies")]
        private static partial void GetLoadedAssemblies(ObjectHandleOnStack retAssemblies);

        // SAFETY: Reads tracing state.
        [MethodImpl(MethodImplOptions.InternalCall)]
        internal static extern safe bool IsTracingEnabled();

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_TraceResolvingHandlerInvoked", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void TraceResolvingHandlerInvoked(string assemblyName, string handlerName, string? alcName, string? resultAssemblyName, string? resultAssemblyPath);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_TraceAssemblyResolveHandlerInvoked", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void TraceAssemblyResolveHandlerInvoked(string assemblyName, string handlerName, string? resultAssemblyName, string? resultAssemblyPath);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_TraceAssemblyLoadFromResolveHandlerInvoked", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void TraceAssemblyLoadFromResolveHandlerInvoked(string assemblyName, [MarshalAs(UnmanagedType.Bool)] bool isTrackedAssembly, string requestingAssemblyPath, string? requestedAssemblyPath);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_TraceSatelliteSubdirectoryPathProbed", StringMarshalling = StringMarshalling.Utf16)]
        internal static partial void TraceSatelliteSubdirectoryPathProbed(string filePath, int hResult);

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        private RuntimeAssembly InternalLoadFromPath(string? assemblyPath)
        {
            AssemblyLoadContext? owner = RuneCLRReflectionPolicy.LoadContext(this);
            if (owner is not null)
            {
                byte[] image;
                using (IO.FileStream stream = IO.File.OpenRead(assemblyPath!))
                {
                    if (stream.Length > RuneCLRReflectionPolicy.MaximumUgcImageBytes)
                        throw new BadImageFormatException("UGC assembly exceeds the managed-IL input limit.");
                    image = new byte[checked((int)stream.Length)];
                    stream.ReadExactly(image);
                }
                return (RuntimeAssembly)owner.RuneCLR_LoadValidated(image, default, assemblyPath);
            }
            RuntimeAssembly? loadedAssembly = null;
            int resolutionDepth = RuneCLRReflectionPolicy.TrustedResolutionDepth;
            RuneCLRReflectionPolicy.TrustedResolutionDepth = 0;
            try
            {
                LoadFromPath(_nativeAssemblyLoadContext, assemblyPath, ObjectHandleOnStack.Create(ref loadedAssembly));
            }
            finally { RuneCLRReflectionPolicy.TrustedResolutionDepth = resolutionDepth; }
            return loadedAssembly!;
        }

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        internal unsafe Assembly InternalLoad(ReadOnlySpan<byte> arrAssembly, ReadOnlySpan<byte> arrSymbols)
        {
            AssemblyLoadContext? owner = RuneCLRReflectionPolicy.LoadContext(this);
            if (owner is not null)
                return owner.RuneCLR_LoadValidated(arrAssembly, arrSymbols, null);
            return RuneCLR_LoadRaw(arrAssembly, arrSymbols);
        }

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        private Assembly RuneCLR_LoadValidated(ReadOnlySpan<byte> assembly, ReadOnlySpan<byte> symbols, string? path)
        {
            lock (_unloadLock)
            {
                VerifyIsAlive();
                if (assembly.Length > RuneCLRReflectionPolicy.MaximumUgcImageBytes)
                    throw new BadImageFormatException("UGC assembly exceeds the managed-IL input limit.");
                if (symbols.Length > RuneCLRReflectionPolicy.MaximumUgcImageBytes)
                    throw new BadImageFormatException("UGC symbol store exceeds the managed-input limit.");
                // Validate and load the same private snapshot, never the author's mutable array/path.
                byte[] image = assembly.ToArray();
                RuneCLRPolicySession!.Admit(image, path);
                return RuneCLR_LoadRaw(image, symbols);
            }
        }

        [RequiresUnreferencedCode("Types and members the loaded assembly depends on might be removed")]
        private unsafe Assembly RuneCLR_LoadRaw(ReadOnlySpan<byte> arrAssembly, ReadOnlySpan<byte> arrSymbols)
        {
            RuntimeAssembly? loadedAssembly = null;
            int resolutionDepth = RuneCLRReflectionPolicy.TrustedResolutionDepth;
            RuneCLRReflectionPolicy.TrustedResolutionDepth = 0;
            try
            {
                fixed (byte* ptrAssembly = arrAssembly, ptrSymbols = arrSymbols)
                {
                    LoadFromStream(_nativeAssemblyLoadContext, new IntPtr(ptrAssembly), arrAssembly.Length,
                        new IntPtr(ptrSymbols), arrSymbols.Length, ObjectHandleOnStack.Create(ref loadedAssembly));
                }
            }
            finally { RuneCLRReflectionPolicy.TrustedResolutionDepth = resolutionDepth; }
            return loadedAssembly!;
        }

#if TARGET_WINDOWS
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_LoadFromInMemoryModule")]
        private static partial IntPtr LoadFromInMemoryModuleInternal(IntPtr ptrNativeAssemblyBinder, IntPtr hModule, ObjectHandleOnStack retAssembly);


        /// <summary>
        /// Load a module that has already been loaded into memory by the OS loader as a .NET assembly.
        /// </summary>
        internal Assembly LoadFromInMemoryModule(IntPtr moduleHandle)
        {
            if (RuneCLRReflectionPolicy.LoadContext(this) is not null)
                throw new NotSupportedException("OS-loaded native modules are unsupported in a UGC session.");
            ArgumentNullException.ThrowIfNull(moduleHandle);

            lock (_unloadLock)
            {
                VerifyIsAlive();

                RuntimeAssembly? loadedAssembly = null;
                LoadFromInMemoryModuleInternal(
                    _nativeAssemblyLoadContext,
                    moduleHandle,
                    ObjectHandleOnStack.Create(ref loadedAssembly));
                return loadedAssembly!;
            }
        }
#endif

        // This method is invoked by the VM when using the host-provided assembly load context
        // implementation.
        [UnmanagedCallersOnly]
        private static unsafe IntPtr ResolveUnmanagedDll(char* pUnmanagedDllName, IntPtr gchAssemblyLoadContext, Exception* pException)
        {
            try
            {
                AssemblyLoadContext context = (AssemblyLoadContext)(GCHandle.FromIntPtr(gchAssemblyLoadContext).Target)!;
                return context.LoadUnmanagedDll(new string(pUnmanagedDllName));
            }
            catch (Exception ex)
            {
                *pException = ex;
                return default;
            }
        }

        // This method is invoked by the VM to resolve a native library using the ResolvingUnmanagedDll event
        // after trying all other means of resolution.
        [UnmanagedCallersOnly]
        private static unsafe IntPtr ResolveUnmanagedDllUsingEvent(char* pUnmanagedDllName, Assembly* pAssembly, IntPtr gchAssemblyLoadContext, Exception* pException)
        {
            try
            {
                AssemblyLoadContext context = (AssemblyLoadContext)(GCHandle.FromIntPtr(gchAssemblyLoadContext).Target)!;
                return context.GetResolvedUnmanagedDll(*pAssembly, new string(pUnmanagedDllName));
            }
            catch (Exception ex)
            {
                *pException = ex;
                return default;
            }
        }

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "AssemblyNative_GetLoadContextForAssembly")]
        private static partial IntPtr GetLoadContextForAssembly(QCallAssembly assembly);

        // Returns the load context in which the specified assembly has been loaded
        public static AssemblyLoadContext? GetLoadContext(Assembly assembly)
        {
            ArgumentNullException.ThrowIfNull(assembly);

            RuntimeAssembly? rtAsm = GetRuntimeAssembly(assembly);

            // We only support looking up load context for runtime assemblies.
            AssemblyLoadContext? loadContextForAssembly = null;
            if (rtAsm != null)
            {
                RuntimeAssembly runtimeAssembly = rtAsm;
                IntPtr ptrAssemblyLoadContext = GetLoadContextForAssembly(new QCallAssembly(ref runtimeAssembly));
                if (ptrAssemblyLoadContext == IntPtr.Zero)
                {
                    // If the load context is returned null, then the assembly was bound using the TPA binder
                    // and we shall return reference to the "Default" binder.
                    loadContextForAssembly = Default;
                }
                else
                {
                    loadContextForAssembly = (AssemblyLoadContext)(GCHandle.FromIntPtr(ptrAssemblyLoadContext).Target)!;
                }
            }

            return loadContextForAssembly;
        }

        // Set the root directory path for profile optimization.
        public void SetProfileOptimizationRoot(string directoryPath)
        {
#if FEATURE_MULTITHREADING
            SetProfileRoot(directoryPath);
#endif
        }

        // Start profile optimization for the specified profile name.
        public void StartProfileOptimization(string? profile)
        {
#if FEATURE_MULTITHREADING
            StartProfile(profile, _nativeAssemblyLoadContext);
#endif
        }

        private static RuntimeAssembly? GetRuntimeAssembly(Assembly? asm)
        {
            return
                asm == null ? null :
                asm is RuntimeAssembly rtAssembly ? rtAssembly :
                asm is System.Reflection.Emit.RuntimeAssemblyBuilder ab ? ab.InternalAssembly :
                null;
        }

        // Assembly load runtime activity name
        private const string AssemblyLoadName = "AssemblyLoad";

        // The native binder can trace assembly loads even when the managed provider is disabled.
        private static string AssemblyLoadProviderName => EventSource.IsSupported ? NativeRuntimeEventSource.Log.Name : string.Empty;

        /// <summary>
        /// Called by the runtime to start an assembly load activity for tracing
        /// </summary>
        [UnmanagedCallersOnly]
        private static unsafe void StartAssemblyLoad(Guid* activityId, Guid* relatedActivityId, Exception* pException)
        {
            try
            {
                // Make sure ActivityTracker is enabled
                ActivityTracker.Instance.Enable();

                // Don't use trace to TPL event source in ActivityTracker - that event source is a singleton and its instantiation may have triggered the load.
                ActivityTracker.Instance.OnStart(AssemblyLoadProviderName, AssemblyLoadName, 0, ref *activityId, ref *relatedActivityId, EventActivityOptions.Recursive, useTplSource: false);
            }
            catch (Exception ex)
            {
                *pException = ex;
            }
        }

        /// <summary>
        /// Called by the runtime to stop an assembly load activity for tracing
        /// </summary>
        [UnmanagedCallersOnly]
        private static unsafe void StopAssemblyLoad(Guid* activityId, Exception* pException)
        {
            try
            {
                // Don't use trace to TPL event source in ActivityTracker - that event source is a singleton and its instantiation may have triggered the load.
                ActivityTracker.Instance.OnStop(AssemblyLoadProviderName, AssemblyLoadName, 0, ref *activityId, useTplSource: false);
            }
            catch (Exception ex)
            {
                *pException = ex;
            }
        }

        /// <summary>
        /// Called by the runtime to make sure the default ALC is initialized
        /// </summary>
        [UnmanagedCallersOnly]
        private static unsafe void InitializeDefaultContext(Exception* pException)
        {
            try
            {
                _ = Default;
            }
            catch (Exception ex)
            {
                *pException = ex;
            }
        }
    }
}
