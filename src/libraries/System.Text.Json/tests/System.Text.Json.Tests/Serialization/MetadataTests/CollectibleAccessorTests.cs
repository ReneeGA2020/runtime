// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json.Serialization.Metadata;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.DotNet.RemoteExecutor;
using Xunit;

namespace System.Text.Json.Serialization.Tests
{
    public static class CollectibleAccessorTests
    {
        private static object? s_retained;

        public static bool IsSupported => RemoteExecutor.IsSupported && RuntimeFeature.IsDynamicCodeSupported;

        [ConditionalFact(typeof(RemoteExecutor), nameof(RemoteExecutor.IsSupported))]
        public static void ReflectionFallbackDoesNotRequireEmitAccessor()
        {
            RemoteInvokeOptions options = new()
            {
                RuntimeConfigurationOptions =
                {
                    ["System.Runtime.CompilerServices.RuntimeFeature.IsDynamicCodeSupported"] = false
                }
            };

            RemoteExecutor.Invoke(static () =>
            {
                Assert.False(RuntimeFeature.IsDynamicCodeSupported);
                JsonSerializerOptions serializerOptions = new() { TypeInfoResolver = new DefaultJsonTypeInfoResolver() };
                string json = JsonSerializer.Serialize(new CollectibleDto { Text = "fallback-value" }, serializerOptions);
                Assert.Equal("fallback-value", JsonSerializer.Deserialize<CollectibleDto>(json, serializerOptions)!.Text);
            }, options).Dispose();
        }

        [ConditionalTheory(nameof(IsSupported))]
        [InlineData(false)]
        [InlineData(true)]
        public static void SessionOwnedMetadataDoesNotPreventUnload(bool serialize)
        {
            RemoteExecutor.Invoke(static argument =>
            {
                // Isolate the process-static accessor cache from unrelated serializer requests.
                for (int round = 0; round < 2; round++)
                {
                    WeakReference[] references = Exercise(bool.Parse(argument), retain: false, useDefault: false);
                    Assert.True(WaitForCollection(references), Describe(references));
                }
            }, serialize.ToString()).Dispose();
        }

        [ConditionalFact(nameof(IsSupported))]
        public static void RetainedMetadataKeepsBothContextsAliveUntilReleased()
        {
            RemoteExecutor.Invoke(static () =>
            {
                WeakReference[] references = Exercise(serialize: true, retain: true, useDefault: false);
                try
                {
                    Collect();
                    Assert.All(references, reference => Assert.True(reference.IsAlive));
                }
                finally
                {
                    s_retained = null;
                }

                Assert.True(WaitForCollection(references), Describe(references));
            }).Dispose();
        }

        [ConditionalFact(nameof(IsSupported))]
        public static void DefaultOptionsStillOwnTheirMetadata()
        {
            RemoteExecutor.Invoke(static () =>
            {
                WeakReference[] references = Exercise(serialize: true, retain: false, useDefault: true);
                // Without the RuneCLR policy switch, Default retains the original
                // strong cache even after its root-type slot is overwritten.
                JsonSerializer.Serialize(42, JsonSerializerOptions.Default);
                Collect();
                Assert.All(references.Take(6), reference => Assert.True(reference.IsAlive));
            }).Dispose();
        }

        [ConditionalTheory(nameof(IsSupported))]
        [InlineData(false)]
        [InlineData(true)]
        public static void RuneCLRDefaultAndEquivalentOptionsDoNotRootCollectibleContracts(bool equivalent)
        {
            RemoteExecutor.Invoke(static argument =>
            {
                JsonSerializerOptions defaults = JsonSerializerOptions.Default;
                JsonSerializerOptions options = bool.Parse(argument) ? new(defaults) : defaults;
                options.MakeReadOnly();
                JsonTypeInfo stable = defaults.GetTypeInfo(typeof(int));
                Assert.Same(stable, options.GetTypeInfo(typeof(int)));

                for (int round = 0; round < 3; round++)
                {
                    WeakReference[] references = Exercise(serialize: true, retain: round == 0, useDefault: true,
                        optionsOverride: options, nested: true);
                    if (round == 0)
                    {
                        try
                        {
                            Collect();
                            Assert.All(references, reference => Assert.True(reference.IsAlive));
                        }
                        finally
                        {
                            s_retained = null;
                        }
                    }

                    Assert.True(WaitForCollection(references), Describe(references));
                    Assert.Same(stable, options.GetTypeInfo(typeof(int)));
                }

                GC.KeepAlive(options);
            }, equivalent.ToString(), RuneCLRPolicyOptions()).Dispose();
        }

        [ConditionalFact(nameof(IsSupported))]
        public static void RuneCLRPolymorphicFallbackDoesNotRootCollectibleRuntimeType()
        {
            RemoteExecutor.Invoke(static () =>
            {
                for (int round = 0; round < 2; round++)
                {
                    WeakReference type = SerializeCollectibleSubtype();
                    Assert.True(WaitForCollection(new[] { type }));
                }
            }, RuneCLRPolicyOptions()).Dispose();
        }

        private static RemoteInvokeOptions RuneCLRPolicyOptions() => new()
        {
            RuntimeConfigurationOptions = { ["RuneCLR.EnableReflectionPolicy"] = true }
        };

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference SerializeCollectibleSubtype()
        {
            AssemblyBuilder assembly = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("CollectibleSubtype"), AssemblyBuilderAccess.RunAndCollect);
            Type type = assembly.DefineDynamicModule("Module")
                .DefineType("Subtype", TypeAttributes.Public, typeof(PolymorphicBase)).CreateType()!;
            PolymorphicBase value = (PolymorphicBase)Activator.CreateInstance(type)!;
            value.Value = 73;
            Assert.Equal("{\"Value\":73}", JsonSerializer.Serialize(value));
            return new WeakReference(type);
        }

        [JsonPolymorphic(UnknownDerivedTypeHandling = JsonUnknownDerivedTypeHandling.FallBackToBaseType)]
        [JsonDerivedType(typeof(RegisteredSubtype))]
        public class PolymorphicBase
        {
            public int Value { get; set; }
        }

        public sealed class RegisteredSubtype : PolymorphicBase
        {
        }

        [ConditionalFact(nameof(IsSupported))]
        public static void StableAccessorsAreReusedAndCollectibleDelegateArgumentsAreNotCached()
        {
            RemoteExecutor.Invoke(static () =>
            {
                Type accessorType = typeof(JsonSerializer).Assembly.GetType(
                    "System.Text.Json.Serialization.Metadata.ReflectionEmitCachingMemberAccessor", throwOnError: true)!;
                object accessor = Activator.CreateInstance(accessorType)!;
                MethodInfo getterFactory = accessorType.GetMethods().Single(method =>
                    method.Name == "CreatePropertyGetter" && method.GetGenericArguments().Length == 1).MakeGenericMethod(typeof(int));
                PropertyInfo stableProperty = typeof(StableBase).GetProperty(nameof(StableBase.Value))!;
                Delegate stable = (Delegate)getterFactory.Invoke(accessor, new object[] { stableProperty })!;
                Assert.Same(stable, getterFactory.Invoke(accessor, new object[] { stableProperty }));
                Assert.Equal(13, stable.DynamicInvoke(new StableBase { Value = 13 }));

                AssemblyLoadContext context = new("accessor-delegate", isCollectible: true);
                try
                {
                    Type collectible = context.LoadFromAssemblyPath(typeof(CollectibleDto).Assembly.Location)
                        .GetType(typeof(InheritedDto).FullName!, throwOnError: true)!;
                    object value = Activator.CreateInstance(collectible)!;
                    PropertyInfo reflectedProperty = collectible.GetProperty(nameof(Collection<int>.Count))!;
                    Assert.Same(typeof(Collection<int>), reflectedProperty.DeclaringType);
                    Assert.True(reflectedProperty.IsCollectible);
                    Delegate getter = (Delegate)getterFactory.Invoke(accessor, new object[] { reflectedProperty })!;
                    Assert.NotSame(getter, getterFactory.Invoke(accessor, new object[] { reflectedProperty }));
                    Assert.Equal(0, getter.DynamicInvoke(value));

                    MethodInfo constructorFactory = accessorType.GetMethods().Single(method =>
                        method.Name == "CreateParameterizedConstructor" && method.GetGenericArguments().Length == 5);
                    ConstructorInfo constructor = typeof(StableConstructor).GetConstructors().Single();
                    for (int slot = 0; slot < 4; slot++)
                    {
                        Type[] arguments = { typeof(StableConstructor), typeof(object), typeof(object), typeof(object), typeof(object) };
                        arguments[slot + 1] = collectible;
                        MethodInfo factory = constructorFactory.MakeGenericMethod(arguments);
                        Delegate create = (Delegate)factory.Invoke(accessor, new object[] { constructor })!;
                        Assert.NotSame(create, factory.Invoke(accessor, new object[] { constructor }));
                        Assert.Same(value, ((StableConstructor)create.DynamicInvoke(value, null, null, null)!).Value);
                    }
                }
                finally
                {
                    context.Unload();
                }
            }).Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static WeakReference[] Exercise(bool serialize, bool retain, bool useDefault,
            JsonSerializerOptions? optionsOverride = null, bool nested = false)
        {
            AssemblyLoadContext first = new("first", isCollectible: true);
            AssemblyLoadContext second = new("second", isCollectible: true);
            Assembly a = first.LoadFromAssemblyPath(typeof(CollectibleDto).Assembly.Location);
            Assembly b = second.LoadFromAssemblyPath(typeof(CollectibleDto).Assembly.Location);
            Type at = a.GetType(typeof(CollectibleDto).FullName!, throwOnError: true)!;
            Type bt = b.GetType(typeof(CollectibleDto).FullName!, throwOnError: true)!;
            object av = Activator.CreateInstance(at)!;
            object bv = Activator.CreateInstance(bt)!;
            at.GetProperty(nameof(CollectibleDto.Text))!.SetValue(av, "first-value");
            bt.GetProperty(nameof(CollectibleDto.Text))!.SetValue(bv, "second-value");
            Assert.NotSame(at, bt);

            List<WeakReference> references = new() { new(first), new(second), new(at), new(bt), new(a), new(b) };
            if (serialize)
            {
                JsonSerializerOptions options = optionsOverride ?? (useDefault ? JsonSerializerOptions.Default : new()
                {
                    TypeInfoResolver = new DefaultJsonTypeInfoResolver()
                });
                using Barrier barrier = new(4);
                Task[] workers = Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
                {
                    barrier.SignalAndWait();
                    RoundTrip(av, at, options);
                    RoundTrip(bv, bt, options);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
                Task.WaitAll(workers);

                Type pairType = typeof(KeyValuePair<,>).MakeGenericType(at, bt);
                object pair = Activator.CreateInstance(pairType, av, bv)!;
                if (nested)
                {
                    Type arrayType = pairType.MakeArrayType();
                    Array array = Array.CreateInstance(pairType, 1);
                    array.SetValue(pair, 0);
                    Type listType = typeof(List<>).MakeGenericType(arrayType);
                    var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
                    list.Add(array);
                    pair = list;
                    pairType = listType;
                    references.Add(new WeakReference(listType));
                }

                RoundTrip(pair, pairType, ReferenceEquals(options, JsonSerializerOptions.Default) ? null : options);
                JsonTypeInfo info = options.GetTypeInfo(pairType);
                Assert.True(options.IsReadOnly);
                Assert.Same(info, options.GetTypeInfo(pairType));
                if (optionsOverride is null)
                {
                    references.AddRange(new[] { new WeakReference(options), new(options.TypeInfoResolver!), new(info) });
                }
                else
                {
                    references.Add(new WeakReference(info));
                }
                if (retain)
                {
                    s_retained = info;
                }
            }

            first.Unload();
            second.Unload();
            return references.ToArray();
        }

        private static void RoundTrip(object value, Type type, JsonSerializerOptions? options)
        {
            string json = JsonSerializer.Serialize(value, type, options);
            object clone = JsonSerializer.Deserialize(json, type, options)!;
            Assert.Same(type, clone.GetType());
            Assert.Equal(json, JsonSerializer.Serialize(clone, type, options));
        }

        private static bool WaitForCollection(WeakReference[] references)
        {
            for (int attempt = 0; attempt < 30; attempt++)
            {
                Collect();
                if (references.All(reference => !reference.IsAlive))
                {
                    return true;
                }

                Thread.Sleep(20);
            }

            return false;
        }

        private static void Collect()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        private static string Describe(WeakReference[] references) =>
            "Retained references: " + string.Join(", ", references.Select(reference => reference.IsAlive));

        public class StableBase
        {
            public int Value { get; set; }
        }

        public sealed class CollectibleDto
        {
            public string? Text { get; set; }
        }

        public sealed class InheritedDto : Collection<int>
        {
        }

        public sealed class StableConstructor
        {
            public StableConstructor(object value) => Value = value;
            public object Value { get; }
        }
    }
}
#endif
