# RuneCLR Unix/Apple Host Symbol Resolver Hooks

## Motivation

When RuneCLR is embedded as a static library inside a third-party Apple host
executable (such as TapTap iOS consuming `SCEGame.xcframework` via SPM), the
host app is archived with Xcode's default `STRIP_STYLE = all` (`xcrun strip`),
which removes all global symbol names from the host `MH_EXECUTE` export trie.

Managed code resolves ~3,714 `[DllImport("SceRuneClrBridge")]` entries and
`NativeLibrary.TryGetExport` capability probes against the resident host handle
(`dlopen(NULL, RTLD_NOW | RTLD_FIRST)`). Because .NET's
`NativeLibrary.SetDllImportResolver` only maps a library name to a module
handle (and not per-entrypoint function pointers), CoreCLR and
`libSystem.Native` normally invoke `dlsym(handle, symbolName)`, which returns
`NULL` once the host executable has been stripped with `STRIP_STYLE = all`.

To avoid modifying host strip settings, leaking host global symbols, or
rewriting thousands of cross-platform `[DllImport]` declarations into manual
function pointers, `runeclr/dev` adds two opt-in C registration hooks so a host
can register its own static `{name, fn_ptr}` binary-search lookup callback for
its own module handle.

## Exported C ABI

### 1. `libcoreclr` (`src/coreclr/hosts/inc/coreclrhost.h`, `dlls/mscoree/exports.cpp`, `dlls/mscoree/mscorwks_unixexports.src`, `vm/method.cpp`)

```c
typedef const void* (*coreclr_host_symbol_resolver_fn)(const char* symbolName);

int coreclr_set_host_symbol_resolver(
    void* moduleHandle,
    coreclr_host_symbol_resolver_fn resolver);
```

- Intercepts `PInvokeMethodDesc::FindEntryPoint(NATIVE_LIBRARY_HANDLE hMod)` on
  non-Windows targets (`#ifndef TARGET_WINDOWS`).
- When `hMod != NULL && hMod == registeredHandle`, calls `resolver(funcName)`
  first. If it returns non-NULL, that address is returned directly to CoreCLR's
  P/Invoke stub cache; otherwise resolution falls through to `dlsym(hMod, funcName)`.
- Safe to call before `coreclr_initialize` (pure atomic pointer stores; no PAL
  or VM initialization dependency).
- Passing `NULL` for either parameter clears the hook.
- Returns `S_OK` (`0`) on Unix/Apple and `E_NOTIMPL` on Windows.

### 2. `libSystem.Native` (`src/native/libs/System.Native/pal_dynamicload.{h,c}`, `entrypoints.c`)

```c
typedef const void* (*SystemNative_HostSymbolResolver)(const char* symbol);

void SystemNative_SetHostSymbolResolver(
    void* handle,
    SystemNative_HostSymbolResolver resolver);
```

- Intercepts `SystemNative_GetProcAddress(void* handle, const char* symbol)`,
  which backs `System.Runtime.InteropServices.NativeLibrary.GetExport` and
  `NativeLibrary.TryGetExport` on Unix/Apple (`NativeLibrary.Unix.cs`).
- Uses the same handle-scoped release/acquire atomic publication and `dlsym`
  fallback semantics as `libcoreclr`.

## Thread Safety & Isolation Invariants

- Registration writes `fn` (`__ATOMIC_RELEASE`) before `handle`
  (`__ATOMIC_RELEASE`); unregistration clears `handle` before `fn`.
- Lookup loads `handle` (`__ATOMIC_ACQUIRE`) first, compares `hMod == registeredHandle`,
  and only then loads `fn` (`__ATOMIC_ACQUIRE`).
- Every other `dlopen` handle (system libraries, PAL frameworks, R2R owners)
  misses the pointer equality check immediately and executes standard `dlsym`.
- Zero managed ABI, `System.Private.CoreLib`, BCL R2R, or Shared R2R changes:
  `runtime-<rid>.lock.json` is unchanged.

## Maintenance & Verification Checklist (Every Upstream Sync / iOS Rebuild)

1. Confirm both exports remain present on rebuilt Apple dylibs:
   ```bash
   xcrun nm -gU libcoreclr.dylib | grep coreclr_set_host_symbol_resolver
   xcrun nm -gU libSystem.Native.dylib | grep SystemNative_SetHostSymbolResolver
   ```
2. On iOS embedded hosts (`SCEGame`), verify the host logs at startup:
   ```text
   RUNECLR_IOS_HOST_SYMBOL_RESOLVER count=<N> coreclr=1 sysnative=1 handle=0x...
   ```
3. Verify a Release host binary stripped with default `xcrun strip`
   (`STRIP_STYLE = all`) has `0` `_SceRuneClr_*` dyld exports while retaining
   the static lookup table entries (`SceRuneClr_LookupIosExport`).

## Recorded Apple Build Verification (2026-12-28)

- Built on `c1ba1c2c48e` (exact runtime commit pinned in `WasiSparkCore` for
  all 5 RIDs) for both `ios-arm64` and `iossimulator-arm64` with
  `-DFEATURE_INTERPRETER=1 -DCMAKE_OSX_DEPLOYMENT_TARGET=15.3`.
- Export diff vs prior `WasiSparkCore` binaries: strictly
  `+_coreclr_set_host_symbol_resolver` on `libcoreclr.dylib` and
  `+_SystemNative_SetHostSymbolResolver` on `libSystem.Native.dylib` (0 dropped).
- `ios-arm64` dylibs pass `xcrun strip -D -S -no_atom_info` (Xcode 26.3 embed
  phase) and ship in `WasiSparkCore` `02e0d05ea` (`ios_pd` `b979d67b1`),
  standalone TestFlight `v207`, and embedded SPM `SCEGame 1.2.68` (`2.5.0.225`).
- Verified zero diff on all 7 patched files between `c1ba1c2c48e` and
  `runeclr/dev` `3eef1a84d65`.
