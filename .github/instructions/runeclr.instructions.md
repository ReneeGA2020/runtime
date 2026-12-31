---
applyTo: "src/coreclr/**,src/libraries/System.Private.CoreLib/**,src/libraries/System.Text.Json/**,src/native/libs/System.Native/**"
---

# RuneCLR — Fork-Specific Code Review Guidance

When reviewing pull requests targeting `runeclr/dev` (or upstream preparation branches derived from it), pay particular attention to the following invariants:

## 1. Collectible `AssemblyLoadContext` Unloadability & Lifetime Safety
- Never introduce process-wide strong references to collectible `Type`, `MemberInfo`, `Assembly`, `LoaderAllocator`, or generic closures over a collectible `T` (e.g., `Gen2GcCallback`, static caches, `ConcurrentDictionary<Type, ...>`, or `ReflectionEmitCachingMemberAccessor`).
- Any native cache storing pointers into a collectible `LoaderAllocator` (such as `AppDomain::m_AssemblyCache` or `CachedInterfaceDispatch` cells) must either skip caching collectible targets or deterministically clean them up on unload—including for **0-assembly** collectible `LoaderAllocator`s (added in `LoaderAllocator::GCLoaderAllocators()` after `GCLoaderAllocators_RemoveAssemblies()`).
- When unloading a collectible `LoaderAllocator`, ensure cross-ALC back-references (such as `AssemblyBinding::GetParentAssembly()`) are cleared before `Assembly` objects or collectible `LoaderHeap`s are freed.

## 2. Preserve Default / Non-Collectible Runtime Semantics
- Changes in shared CoreCLR loader/binder paths (e.g., `AssemblySpecBindingCache::StoreException()`) must preserve exact behavior for non-collectible binders—including concurrent load-success vs. failure races (`LookupInternal` returning an existing entry must still return `FALSE` from `StoreException`) and not mutating `pSpec->SetBinder()` unexpectedly.
- Opt-in RuneCLR policy/deadline/guard features must remain default-off and keep negligible overhead when disabled.

## 3. CoreCLR VM Invariants
- Entries in `src/coreclr/vm/runtimehelpers.cpp` QCall tables are binary-searched with `strcmp` and **must** remain strictly sorted in ASCII lexicographical order.
- Verify `Crst` lock levels, `GCX_PREEMP()` / `GCX_COOP()` transitions, and GC-safe stack walking (`StackWalkFrames`) when adding reflection origin checks or native helpers.
- Verify ILLink descriptors (`ILLink.Descriptors.Shared.xml`) root any private CoreLib bridge methods invoked via reflection.

## 4. Interpreter & Multi-Platform Build Hygiene
- Guard interpreter dispatch and Windows switch-index specializations consistently across `TARGET_WINDOWS`, `DEBUG`/`Checked`, `TARGET_WASM`, and `FEATURE_EMULATED_TLS` (Android API < 29 ARM64).
- Watch for MSVC warnings-as-errors (e.g., C4714 on `FORCEINLINE` functions in `prestub.cpp` / `interpexec.cpp`).

## 5. Unix / Android PAL Signal Handling
- Signal handlers (`src/coreclr/pal/src/exception/signal.cpp`) must remain async-signal-safe and avoid data races on shared global state across concurrent faulting threads.
- Unhandled native crashes must preserve the unmodified kernel `siginfo_t` / `ucontext_t` path for crash reporters.
