// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Reflection.Emit;
using System.Runtime.Loader;

namespace System.Reflection
{
    // Private, opt-in reflection experiment. Operation IDs form the versioned host bridge contract.
    internal static partial class RuneCLRReflectionPolicy
    {
        private static readonly AsyncLocal<Scope?> s_current = new AsyncLocal<Scope?>();
        private static volatile bool s_everEntered;
        [ThreadStatic] private static bool t_checking;
        [ThreadStatic] private static int t_internalDelegateCreation;
        [ThreadStatic] internal static int TrustedResolutionDepth;
        internal const int MaximumUgcImageBytes = 32 * 1024 * 1024;
        internal const int SessionOriginCapability = 1;
        private const int MaximumStackOrigins = 16;
        private static readonly bool s_sessionOriginScan = ReadSessionOriginScanSwitch();
        private static int s_attachedSessions;

        private static int RuneCLR_GetReflectionPolicyVersion() => 4;

        // Additive capability contract. The versioned entry points stay at 4 so the
        // published host bridge keeps binding; capability bits describe optional support.
        private static int RuneCLR_GetReflectionPolicyCapabilities()
        {
            int capabilities = 0;
            if (s_sessionOriginScan)
            {
                try
                {
                    AssemblyLoadContext? ignored = null;
                    _ = RuneCLR_GetStackLoadContextNative(-1, ObjectHandleOnStack.Create(ref ignored));
                    capabilities |= SessionOriginCapability;
                }
                catch (EntryPointNotFoundException) { }
            }
            return capabilities;
        }

        // Opt-in only: an absent switch means disabled, so a host that does not enable
        // this experiment keeps the pre-existing reflection-policy behavior.
        private static bool ReadSessionOriginScanSwitch() =>
            AppContext.TryGetSwitch("RuneCLR.EnableReflectionPolicyOriginScan", out bool enabled) && enabled;

        // Attached sessions are never forgotten: a retired session keeps a fail-closed
        // tombstone so author frames that still execute cannot silently become unrestricted.
        private static bool SessionOriginScanActive =>
            s_sessionOriginScan && Volatile.Read(ref s_attachedSessions) != 0;

        // Stack-only state for a single policy check. A matching VM returns
        // null, one context or a GC-tracked array in inner-to-outer order.
        private ref struct StackOrigins
        {
            private object[]? _owners;
            private int _next;

            // The one-owner result consumes the complete walk immediately.
            internal readonly bool HasMore => _next < (_owners?.Length ?? MaximumStackOrigins);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool TryNext([NotNullWhen(true)] out AssemblyLoadContext? context)
            {
                context = null;
                if (_next == 0)
                {
                    // -1 probes the entry point, -2 is reserved for the earlier
                    // counted lookup. -3 requests the complete snapshot.
                    object? snapshot = null;
                    int status = RuneCLR_GetStackLoadContextNative(-3, ObjectHandleOnStack.Create(ref snapshot));
                    if (status == -1 && snapshot is null)
                    {
                        _next = MaximumStackOrigins;
                        return false;
                    }
                    if (status == -2 && snapshot is AssemblyLoadContext only)
                    {
                        _next = MaximumStackOrigins;
                        context = only;
                        return true;
                    }
                    if (status < -2 && status >= -(MaximumStackOrigins + 1) &&
                        snapshot is object[] owners && owners.Length == -status - 1)
                    {
                        _owners = owners;
                    }
                    else if (status != 0 || snapshot is not null)
                    {
                        throw WalkFailed(status);
                    }
                    // Legacy runtimes treat negative indices as availability
                    // probes. Status zero must still perform the original walk.
                }

                if (_owners is not null)
                {
                    if (_next == _owners.Length)
                        return false;
                    context = _owners[_next++] as AssemblyLoadContext ?? throw WalkFailed(2);
                    return true;
                }

                if (_next == MaximumStackOrigins)
                    return false;
                AssemblyLoadContext? resolved = null;
                int indexedStatus = RuneCLR_GetStackLoadContextNative(_next++, ObjectHandleOnStack.Create(ref resolved));
                if (indexedStatus != 0)
                    throw WalkFailed(indexedStatus);
                context = resolved;
                return context is not null;
            }

            private static NotSupportedException WalkFailed(int status) => new NotSupportedException(status == 1
                ? "Too many distinct non-default load contexts execute on this thread for the session-origin policy."
                : "The runtime could not inspect this thread for the session-origin policy.");
        }

        private static void DemandStackOrigins(MemberInfo member, object? receiver, object?[]? arguments,
            int operation, Scope? ambient, StackOrigins origins = default)
        {
            while (origins.TryNext(out AssemblyLoadContext? context))
            {
                Session? session = context.RuneCLRPolicySession;
                if (session is null || ambient?.Includes(session) == true)
                    continue;
                DemandOrigin(session, member, receiver, arguments, operation);
            }
        }

        private static void DemandOrigin(Session session, MemberInfo member, object? receiver,
            object?[]? arguments, int operation)
        {
            // Enforcement state stays unreachable to author code on this path too.
            GuardMember(member, member as Type ?? member.DeclaringType);
            t_checking = true;
            try
            {
                session.Demand(member, receiver, arguments, operation);
                if (operation == 4)
                    session.Demand(ResolveDispatch((MethodInfo)member, receiver), receiver, arguments, 0);
            }
            finally
            {
                t_checking = false;
            }
        }

        private static void DemandStackOriginsFixed(MemberInfo member, object? receiver,
            int argCount, object? arg1, object? arg2, object? arg3, object? arg4,
            int operation, Scope? ambient, StackOrigins origins = default)
        {
            while (origins.TryNext(out AssemblyLoadContext? context))
            {
                Session? session = context.RuneCLRPolicySession;
                if (session is null || ambient?.Includes(session) == true)
                    continue;
                DemandOriginFixed(session, member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
            }
        }

        private static void DemandOriginFixed(Session session, MemberInfo member, object? receiver,
            int argCount, object? arg1, object? arg2, object? arg3, object? arg4, int operation)
        {
            GuardMember(member, member as Type ?? member.DeclaringType);
            t_checking = true;
            try
            {
                session.DemandFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
                if (operation == 4)
                    session.DemandFixed(ResolveDispatch((MethodInfo)member, receiver), receiver, argCount, arg1, arg2, arg3, arg4, 0);
            }
            finally
            {
                t_checking = false;
            }
        }

        private static Session? StackSession(Session? origin)
        {
            StackOrigins origins = default;
            while (origins.TryNext(out AssemblyLoadContext? context))
            {
                Session? session = context.RuneCLRPolicySession;
                if (session is null)
                    continue;
                if (origin is not null && !ReferenceEquals(origin, session))
                    throw new InvalidOperationException("Assembly loads cannot cross UGC policy sessions.");
                origin = session;
            }
            return origin;
        }

        private static bool HasStackOrigin()
        {
            StackOrigins origins = default;
            while (origins.TryNext(out AssemblyLoadContext? context))
            {
                if (context.RuneCLRPolicySession is not null)
                    return true;
            }
            return false;
        }

        // The QCall ABI appends the hidden error-status parameter only when it is declared.
        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "RuneCLRReflectionPolicy_GetStackLoadContext")]
        private static partial int RuneCLR_GetStackLoadContextNative(int skip, ObjectHandleOnStack context);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "RuneCLRReflectionPolicy_CaptureCallerAssemblies")]
        private static partial int RuneCLR_CaptureCallerAssembliesNative(ObjectHandleOnStack callerAssemblies);

        [ErrorHandler(typeof(QCallExceptionStatusMarshaller), ErrorLocation.HiddenLastParameter)]
        [LibraryImport(RuntimeHelpers.QCall, EntryPoint = "RuneCLRReflectionPolicy_IsValueTypeEqualsCaller")]
        private static partial int RuneCLR_IsValueTypeEqualsCallerNative();

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RuneCLR_CaptureCallerAssembliesV1(Assembly?[] callerAssemblies)
        {
            if (callerAssemblies is null || callerAssemblies.Length == 0)
                return -1;
            object? arr = callerAssemblies;
            return RuneCLR_CaptureCallerAssembliesNative(ObjectHandleOnStack.Create(ref arr));
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RuneCLR_IsValueTypeEqualsCallerV1() =>
            RuneCLR_IsValueTypeEqualsCallerNative();

        private static IDisposable RuneCLR_EnterReflectionPolicy(Action<MemberInfo, object?, object?[]?, int> check)
        {
            ArgumentNullException.ThrowIfNull(check);
            if (!AppContext.TryGetSwitch("RuneCLR.EnableReflectionPolicy", out bool enabled) || !enabled)
                throw new PlatformNotSupportedException("The RuneCLR reflection-policy experiment is disabled.");

            return new Session(check).Activate(retireSession: true);
        }

        private static IDisposable RuneCLR_CreateReflectionPolicySession(
            Action<MemberInfo, object?, object?[]?, int> check, AssemblyLoadContext context,
            Action<byte[], string?> admit, out Func<IDisposable> activate)
        {
            ArgumentNullException.ThrowIfNull(check);
            if (!AppContext.TryGetSwitch("RuneCLR.EnableReflectionPolicy", out bool enabled) || !enabled)
                throw new PlatformNotSupportedException("The RuneCLR reflection-policy experiment is disabled.");
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(admit);
            var session = new Session(check, context, admit);
            // Publish the sticky scan requirement before the owner mapping can be observed,
            // so a concurrent stack-walk lookup cannot see the owner while scans look disabled.
            // A failed attach leaves the counter set, which only keeps the scan armed.
            session.MarkAttached();
            context.RuneCLR_AttachPolicySession(session);
            activate = () => session.Activate(retireSession: false);
            return session;
        }

        private static IDisposable RuneCLR_CreateReflectionPolicySessionFixed(
            Action<MemberInfo, object?, object?[]?, int> check,
            Action<MemberInfo, object?, int, object?, object?, object?, object?, int> checkFixed,
            AssemblyLoadContext context,
            Action<byte[], string?> admit, out Func<IDisposable> activate)
        {
            ArgumentNullException.ThrowIfNull(check);
            ArgumentNullException.ThrowIfNull(checkFixed);
            if (!AppContext.TryGetSwitch("RuneCLR.EnableReflectionPolicy", out bool enabled) || !enabled)
                throw new PlatformNotSupportedException("The RuneCLR reflection-policy experiment is disabled.");
            ArgumentNullException.ThrowIfNull(context);
            ArgumentNullException.ThrowIfNull(admit);
            var session = new Session(check, checkFixed, context, admit);
            session.MarkAttached();
            context.RuneCLR_AttachPolicySession(session);
            activate = () => session.Activate(retireSession: false);
            return session;
        }

        internal static AssemblyLoadContext? LoadContext(AssemblyLoadContext? requested)
        {
            Scope? scope = s_everEntered ? s_current.Value : null;
            Session? current = scope?.LoadSession();
            Session? attached = requested?.RuneCLRPolicySession;
            if (attached is null && requested?.RuneCLR_IsProtectedJitV1() == true)
                throw new InvalidOperationException("The protected author context has no admission policy.");
            if (current is not null && attached is not null && !ReferenceEquals(current, attached))
                throw new InvalidOperationException("Assembly loads cannot cross UGC policy sessions.");
            // Resolver owned dependencies keep their normal binding context, but an
            // explicitly attached session still receives the same admission path.
            if (TrustedResolutionDepth != 0)
                return attached?.LoadContext();
            Session? origin = current ?? attached;
            int attachedCount = Volatile.Read(ref s_attachedSessions);
            if (s_sessionOriginScan && attachedCount != 0 && (origin is null || attachedCount > 1))
            {
                // A present ambient or requested context must not mask another actual
                // owner on the stack; a different owner refuses the load.
                origin = StackSession(origin);
            }
            return origin?.LoadContext();
        }

        internal static bool InternalDelegateCreationAllowed => t_internalDelegateCreation > 0;

        internal static void DemandInternalDelegateCreation(string route)
        {
            if (HasScope && !InternalDelegateCreationAllowed)
                throw new NotSupportedException(route + " is unsupported while a reflection policy is active.");
        }

        internal static Delegate CreateDynamicMethodDelegate(DynamicMethod method, Type delegateType)
        {
            ArgumentNullException.ThrowIfNull(method);
            ArgumentNullException.ThrowIfNull(delegateType);
            int previous = t_internalDelegateCreation;
            t_internalDelegateCreation = previous + 1;
            try { return method.CreateDelegate(delegateType, target: null); }
            finally { t_internalDelegateCreation = previous; }
        }

        internal static void Check(MethodInfo method, object? receiver, object?[]? arguments)
        {
            if (!TryBeginCheck(out Session? first, out StackOrigins origins))
                return;
            CheckMethodShape(method, receiver);
            CompleteCheck(method, receiver, arguments, method.IsVirtual && !method.IsStatic ? 4 : 0, first, origins);
        }

        private static void CheckMethodShape(MethodInfo method, object? receiver)
        {
            if (method.IsVirtual && !method.IsStatic && receiver is not null)
            {
                Type receiverType = receiver.GetType();
                // Reject object-dependent casts before the host's receiver compatibility check.
                if (receiverType.IsCOMObject || typeof(Runtime.InteropServices.IDynamicInterfaceCastable).IsAssignableFrom(receiverType) ||
                    (method.DeclaringType?.IsInterface == true && receiverType.IsArray))
                    RefuseUnsupported("Special runtime dispatch");
            }
            if (method.Name is "Invoke" or "BeginInvoke" or "EndInvoke" &&
                method.DeclaringType is Type type && typeof(Delegate).IsAssignableFrom(type))
                RefuseUnsupported("Reflected delegate invocation");
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CheckInvoker(MethodBase method, object? receiver, ReadOnlySpan<object?> arguments)
        {
            if (!TryBeginCheck(out Session? first, out StackOrigins origins))
                return;
            switch (arguments.Length)
            {
                case 0: CheckActiveInvokerFixed(method, receiver, 0, null, null, null, null, first, origins); return;
                case 1: CheckActiveInvokerFixed(method, receiver, 1, arguments[0], null, null, null, first, origins); return;
                case 2: CheckActiveInvokerFixed(method, receiver, 2, arguments[0], arguments[1], null, null, first, origins); return;
                case 3: CheckActiveInvokerFixed(method, receiver, 3, arguments[0], arguments[1], arguments[2], null, first, origins); return;
                case 4: CheckActiveInvokerFixed(method, receiver, 4, arguments[0], arguments[1], arguments[2], arguments[3], first, origins); return;
                default: CheckActiveInvoker(method, receiver, arguments.ToArray(), first, origins); return;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void CheckInvoker(MethodBase method, object? receiver, int count,
            object? arg1, object? arg2, object? arg3, object? arg4)
        {
            if (!TryBeginCheck(out Session? first, out StackOrigins origins))
                return;
            if ((uint)count > 4)
                throw new ArgumentOutOfRangeException(nameof(count));
            CheckActiveInvokerFixed(method, receiver, count, arg1, arg2, arg3, arg4, first, origins);
        }

        // Only for runtime reflection metadata and invokers. Carry the first actual owner in this call,
        // never across invocations. No user callback runs between lookup and demand.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryBeginCheck(out Session? first, out StackOrigins origins)
        {
            first = null;
            origins = default;
            if (!s_everEntered)
                return false;
            if (s_current.Value is not null)
                return true;
            if (!SessionOriginScanActive)
                return false;
            while (origins.TryNext(out AssemblyLoadContext? context))
            {
                first = context.RuneCLRPolicySession;
                if (first is not null)
                    return true;
            }
            return false;
        }

        private static void CheckActiveInvoker(MethodBase method, object? receiver, object?[] arguments,
            Session? first, StackOrigins origins)
        {
            if (method is DynamicMethod)
                throw new NotSupportedException("Dynamic MethodInvoker invocation is unsupported while a reflection policy is active.");
            int operation;
            if (method is MethodInfo info)
            {
                CheckMethodShape(info, receiver);
                operation = info.IsVirtual && !info.IsStatic ? 4 : 0;
            }
            else if (method is ConstructorInfo)
                operation = 1;
            else
                throw new NotSupportedException("Dynamic reflection targets are unsupported by the reflection policy.");

            CompleteCheck(method, receiver, arguments, operation, first, origins);
        }

        private static void CheckActiveInvokerFixed(MethodBase method, object? receiver, int count,
            object? arg1, object? arg2, object? arg3, object? arg4,
            Session? first, StackOrigins origins)
        {
            if (method is DynamicMethod)
                throw new NotSupportedException("Dynamic MethodInvoker invocation is unsupported while a reflection policy is active.");
            int operation;
            if (method is MethodInfo info)
            {
                CheckMethodShape(info, receiver);
                operation = info.IsVirtual && !info.IsStatic ? 4 : 0;
            }
            else if (method is ConstructorInfo)
                operation = 1;
            else
                throw new NotSupportedException("Dynamic reflection targets are unsupported by the reflection policy.");

            CompleteCheckFixed(method, receiver, count, arg1, arg2, arg3, arg4, operation, first, origins);
        }

        private static void CompleteCheck(MemberInfo member, object? receiver, object?[]? arguments,
            int operation, Session? first, StackOrigins origins)
        {
            if (first is null)
            {
                CheckMember(member, receiver, arguments, operation);
                return;
            }
            DemandOrigin(first, member, receiver, arguments, operation);
            if (origins.HasMore)
                DemandStackOrigins(member, receiver, arguments, operation, ambient: null, origins);
        }

        private static void CompleteCheckFixed(MemberInfo member, object? receiver,
            int argCount, object? arg1, object? arg2, object? arg3, object? arg4,
            int operation, Session? first, StackOrigins origins)
        {
            if (first is null)
            {
                CheckMemberFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
                return;
            }
            DemandOriginFixed(first, member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
            if (origins.HasMore)
                DemandStackOriginsFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation, ambient: null, origins);
        }

        internal static void CheckConstructor(ConstructorInfo constructor, object? receiver, object?[]? arguments) =>
            CheckMember(constructor, receiver, arguments, 1);

        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2070:UnrecognizedReflectionPattern",
            Justification = "Activator already requires the constructor. This policy lookup executes no user code and fails if metadata is absent.")]
        internal static void CheckDefaultConstruction(RuntimeType type)
        {
            if (!HasScope)
                return;
            ConstructorInfo? constructor = type.GetConstructor(BindingFlags.Public | BindingFlags.NonPublic |
                BindingFlags.Instance, null, Type.EmptyTypes, null);
            if (constructor is not null)
                CheckConstructor(constructor, null, null);
            else if (type.IsValueType)
                CheckMember(type, null, null, 5);
            else
                throw new MissingMethodException("No parameterless constructor exists.");
        }

        internal static void CheckPropertySetter(MethodInfo setter, object? receiver, object? value)
        {
            if (!TryBeginCheck(out Session? first, out StackOrigins origins))
                return;
            CheckMethodShape(setter, receiver);
            CompleteCheckFixed(setter, receiver, 1, value, null, null, null,
                setter.IsVirtual && !setter.IsStatic ? 4 : 0, first, origins);
        }

        internal static void CheckField(FieldInfo field, object? receiver, object? value, bool write)
        {
            if (!TryBeginCheck(out Session? first, out StackOrigins origins))
                return;
            CompleteCheckFixed(field, receiver, write ? 1 : 0, value, null, null, null, write ? 3 : 2, first, origins);
        }

        internal static void RefuseDirectFieldAccess()
        {
            if (HasScope)
                throw new NotSupportedException("TypedReference field access is unsupported by the reflection-policy experiment.");
        }

        internal static void RefuseUnsupported(string route)
        {
            if (HasScope)
                throw new NotSupportedException(route + " is unsupported while a reflection policy is active.");
        }

        internal static bool HasScope
        {
            get
            {
                if (!s_everEntered)
                    return false;
                if (s_current.Value is not null)
                    return true;
                if (!SessionOriginScanActive)
                    return false;
                return HasStackOrigin();
            }
        }

        [UnconditionalSuppressMessage("ReflectionAnalysis", "IL2060:UnrecognizedReflectionPattern",
            Justification = "Rebinds an existing closed invocation's generic arguments to its runtime-resolved implementation. Missing metadata fails closed.")]
        private static MethodInfo ResolveDispatch(MethodInfo method, object? receiver)
        {
            if (method is not RuntimeMethodInfo runtimeMethod || receiver is null ||
                method.DeclaringType is not RuntimeType declaringType || !declaringType.IsInstanceOfType(receiver))
                throw new InvalidOperationException("Reflection dispatch requires a compatible runtime receiver.");

            RuntimeType receiverType = (RuntimeType)receiver.GetType();
            // These can use object-dependent dispatch outside the ordinary method table.
            if (receiverType.IsCOMObject || typeof(Runtime.InteropServices.IDynamicInterfaceCastable).IsAssignableFrom(receiverType) ||
                (declaringType.IsInterface && receiverType.IsArray))
                throw new NotSupportedException("Special runtime reflection dispatch is unsupported.");

            RuntimeMethodHandleInternal handle;
            if (declaringType.IsInterface)
                handle = receiverType.TypeHandle.GetInterfaceMethodImplementation(declaringType.TypeHandle,
                    IRuntimeMethodInfo.GetValue(runtimeMethod));
            else
                handle = RuntimeTypeHandle.GetMethodAt(receiverType, RuntimeMethodHandle.GetSlot(runtimeMethod));

            if (handle.IsNullHandle())
                throw new NotSupportedException("The final reflection dispatch target could not be resolved.");
            RuntimeType reflectedType = RuntimeMethodHandle.GetDeclaringType(handle);
            if (!reflectedType.IsInterface)
                reflectedType = receiverType;
            MethodInfo target = (MethodInfo)RuntimeType.GetMethodBase(reflectedType, handle)!;
            if (method.IsGenericMethod)
                target = target.GetGenericMethodDefinition().MakeGenericMethod(method.GetGenericArguments());
            if (target.IsAbstract || target.ContainsGenericParameters)
                throw new NotSupportedException("The final reflection dispatch target must be closed and executable.");
            GC.KeepAlive(runtimeMethod);
            GC.KeepAlive(receiver);
            return target;
        }

        private static void GuardMember(MemberInfo member, Type? declaring)
        {
            if (declaring is not RuntimeType || ReferenceEquals(declaring.Module, typeof(object).Module))
            {
                for (Type? enclosing = declaring; enclosing is not null; enclosing = enclosing.DeclaringType)
                    if (enclosing == typeof(RuneCLRReflectionPolicy) ||
                        enclosing == typeof(InvokerEmitUtil) ||
                        enclosing == typeof(MethodInvokerCommon) ||
                        enclosing == typeof(MethodBaseInvoker))
                        throw new InvalidOperationException("Reflection cannot access the active policy's enforcement or invoker-compiler state.");
                if (declaring == typeof(AssemblyLoadContext) &&
                    (member.Name.StartsWith("RuneCLR", StringComparison.Ordinal) || member.Name.StartsWith("s_runeCLR", StringComparison.Ordinal)))
                    throw new InvalidOperationException("Reflection cannot access the UGC loader's enforcement state.");
            }
            if (t_checking)
                throw new InvalidOperationException("A reflection-policy callback cannot recursively invoke reflection.");
        }

        private static void CheckMember(MemberInfo member, object? receiver, object?[]? arguments, int operation)
        {
            if (!s_everEntered)
                return;
            Scope? scope = s_current.Value;
            int attachedCount = Volatile.Read(ref s_attachedSessions);
            if (scope is not null)
            {
                GuardMember(member, member as Type ?? member.DeclaringType);
                t_checking = true;
                try
                {
                    scope.Demand(member, receiver, arguments, operation);
                    if (operation == 4)
                        scope.Demand(ResolveDispatch((MethodInfo)member, receiver), receiver, arguments, 0);
                }
                finally
                {
                    t_checking = false;
                }
                // Normal flowing execution still owes every other actual owner on the stack.
                // A single attached owner already present in this chain cannot be masked.
                if (s_sessionOriginScan && attachedCount != 0 &&
                    (attachedCount > 1 || !scope.IncludesAttachedSession()))
                    DemandStackOrigins(member, receiver, arguments, operation, scope);
                return;
            }
            if (!s_sessionOriginScan || attachedCount == 0)
                return;
            DemandStackOrigins(member, receiver, arguments, operation, ambient: null);
        }

        private static void CheckMemberFixed(MemberInfo member, object? receiver,
            int argCount, object? arg1, object? arg2, object? arg3, object? arg4, int operation)
        {
            if (!s_everEntered)
                return;
            Scope? scope = s_current.Value;
            int attachedCount = Volatile.Read(ref s_attachedSessions);
            if (scope is not null)
            {
                GuardMember(member, member as Type ?? member.DeclaringType);
                t_checking = true;
                try
                {
                    scope.DemandFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
                    if (operation == 4)
                        scope.DemandFixed(ResolveDispatch((MethodInfo)member, receiver), receiver, argCount, arg1, arg2, arg3, arg4, 0);
                }
                finally
                {
                    t_checking = false;
                }
                if (s_sessionOriginScan && attachedCount != 0 &&
                    (attachedCount > 1 || !scope.IncludesAttachedSession()))
                    DemandStackOriginsFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation, scope);
                return;
            }
            if (!s_sessionOriginScan || attachedCount == 0)
                return;
            DemandStackOriginsFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation, ambient: null);
        }

        internal sealed class Session : IDisposable
        {
            private readonly object _gate = new object();
            private Action<MemberInfo, object?, object?[]?, int>? _check;
            private Action<MemberInfo, object?, int, object?, object?, object?, object?, int>? _checkFixed;
            private AssemblyLoadContext? _context;
            private Action<byte[], string?>? _admit;
            private readonly bool _ownsContext;

            internal Session(Action<MemberInfo, object?, object?[]?, int> check) => _check = check;

            // Counted once per attached context and never forgotten, so a retired session
            // cannot silently become unrestricted while its author frames still execute.
            internal void MarkAttached() => Interlocked.Increment(ref s_attachedSessions);

            internal Session(Action<MemberInfo, object?, object?[]?, int> check, AssemblyLoadContext context,
                Action<byte[], string?> admit) : this(check)
            {
                _context = context;
                _admit = admit;
                _ownsContext = true;
            }

            internal Session(Action<MemberInfo, object?, object?[]?, int> check,
                Action<MemberInfo, object?, int, object?, object?, object?, object?, int> checkFixed,
                AssemblyLoadContext context, Action<byte[], string?> admit) : this(check, context, admit)
            {
                _checkFixed = checkFixed;
            }

            // Identity of an attached owner survives retirement; a retired owner still fails closed.
            internal bool OwnsContext => _ownsContext;

            internal AssemblyLoadContext? LoadContext()
            {
                lock (_gate)
                {
                    if (_check is null) throw new InvalidOperationException("The UGC policy session has retired.");
                    return _context;
                }
            }

            internal void Admit(byte[] image, string? path)
            {
                lock (_gate)
                {
                    if (_check is null || _admit is null)
                        throw new InvalidOperationException("The UGC policy session has retired.");
                    _admit(image, path);
                }
            }

            internal IDisposable Activate(bool retireSession)
            {
                lock (_gate)
                {
                    if (_check is null)
                        throw new ObjectDisposedException("Reflection-policy session");
                    var scope = new Scope(this, s_current.Value, retireSession);
                    s_current.Value = scope;
                    s_everEntered = true;
                    return scope;
                }
            }

            internal void Demand(MemberInfo member, object? receiver, object?[]? arguments, int operation)
            {
                lock (_gate)
                {
                    Action<MemberInfo, object?, object?[]?, int> check = _check ??
                        throw new InvalidOperationException("The reflection-policy session has retired.");
                    check(member, receiver, arguments, operation);
                }
            }

            internal void DemandFixed(MemberInfo member, object? receiver,
                int argCount, object? arg1, object? arg2, object? arg3, object? arg4, int operation)
            {
                lock (_gate)
                {
                    if (_checkFixed is { } checkFixed)
                    {
                        checkFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
                        return;
                    }
                    Action<MemberInfo, object?, object?[]?, int> check = _check ??
                        throw new InvalidOperationException("The reflection-policy session has retired.");
                    check(member, receiver, PackFixedArguments(argCount, arg1, arg2, arg3, arg4, operation), operation);
                }
            }

            private static object?[]? PackFixedArguments(int count, object? arg1, object? arg2, object? arg3, object? arg4, int operation)
            {
                if (operation == 2 || operation == 5)
                    return null;
                return count switch
                {
                    0 => Array.Empty<object?>(),
                    1 => new object?[] { arg1 },
                    2 => new object?[] { arg1, arg2 },
                    3 => new object?[] { arg1, arg2, arg3 },
                    4 => new object?[] { arg1, arg2, arg3, arg4 },
                    _ => throw new ArgumentOutOfRangeException(nameof(count))
                };
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    // The load context mapping stays as a retired tombstone: later checks
                    // fail closed instead of treating still-executing author frames as trusted.
                    // No evaluator, admission callback or load context remains reachable here.
                    _check = null;
                    _checkFixed = null;
                    _context = null;
                    _admit = null;
                }
            }
        }

        private sealed class Scope : IDisposable
        {
            private readonly Scope? _previous;
            private readonly Session _session;
            private readonly bool _retireSession;
            private int _retired;

            internal Scope(Session session, Scope? previous, bool retireSession)
            {
                _session = session;
                _previous = previous;
                _retireSession = retireSession;
            }

            internal void Demand(MemberInfo member, object? receiver, object?[]? arguments, int operation)
            {
                if (Volatile.Read(ref _retired) != 0)
                    throw new InvalidOperationException("The reflection-policy scope has retired.");
                // Nested scopes can narrow the outer decision but cannot replace it with a wider policy.
                _previous?.Demand(member, receiver, arguments, operation);
                _session.Demand(member, receiver, arguments, operation);
            }

            internal void DemandFixed(MemberInfo member, object? receiver,
                int argCount, object? arg1, object? arg2, object? arg3, object? arg4, int operation)
            {
                if (Volatile.Read(ref _retired) != 0)
                    throw new InvalidOperationException("The reflection-policy scope has retired.");
                _previous?.DemandFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
                _session.DemandFixed(member, receiver, argCount, arg1, arg2, arg3, arg4, operation);
            }

            internal bool Includes(Session session)
            {
                if (ReferenceEquals(_session, session))
                    return true;
                return _previous?.Includes(session) == true;
            }

            // True when the ambient chain already governs the only attached context owner.
            internal bool IncludesAttachedSession()
            {
                if (_session.OwnsContext)
                    return true;
                return _previous?.IncludesAttachedSession() == true;
            }

            internal Session? LoadSession()
            {
                if (Volatile.Read(ref _retired) != 0)
                    throw new InvalidOperationException("The reflection-policy scope has retired.");
                Session? previous = _previous?.LoadSession();
                AssemblyLoadContext? owner = _session.LoadContext();
                if (owner is not null && previous is not null && !ReferenceEquals(owner, previous.LoadContext()))
                    throw new InvalidOperationException("Nested assembly loads cannot change UGC policy-session ownership.");
                return owner is null ? previous : _session;
            }

            public void Dispose()
            {
                if (Volatile.Read(ref _retired) != 0)
                    return;
                if (!ReferenceEquals(s_current.Value, this))
                    throw new InvalidOperationException("Reflection-policy scopes must retire in nesting order.");

                // Flowed execution contexts retain a retired marker, not a live host callback or unrestricted access.
                Volatile.Write(ref _retired, 1);
                if (_retireSession) _session.Dispose();
                s_current.Value = _previous;
            }
        }
    }
}
