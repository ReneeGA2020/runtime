# RuneCLR development integration branch (`runeclr/dev`)

This branch is RuneCLR's long-lived runtime integration line. It is published in the
fork **ReneeGA2020/runtime**; Microsoft's **dotnet/runtime** remains the upstream.
The fork's default branch keeps tracking upstream and is not modified by this policy.

## Baseline

- Initial commit: 8b085f4aaf7a0063ea5512963525e5d70f6a450a (merge commit).
- Parents: 7cbdad39669188c1f49f0a41216829d9a9005591 (runeclr/reflection-policy-20261027)
  and 275ff40cbf142e7eb9a39acff98a6242a0b83519 (dotnet/runtime main, 2026-11-10).
- Content: the reflection/session-policy work plus that upstream snapshot. It does
  **not** include the later instruction-meter, terminal-prototype, batch-interval,
  mobile or callback-epoch patch stacks; those remain separate experiments. This
  bullet describes the initial commit only; the 2026-11-13 merge `b747ab4d` later added the
  foundational opt-in callback-deadline increment described below.

## Foundational callback-epoch increment (merged 2026-11-13)

The opt-in interpreter callback deadline is part of this branch as of merge commit
`b747ab4d51d8da563b709a8b08ba69d15a314c03` (Merge pull request #2: opt-in interpreter callback
deadline, combined with session-origin dev). It stays **opt-in**: the clock path remains the
default, configuration must happen on a fresh interpreter-required context before its first
execution, and the runtime owns no timer thread of its own. The `InterpExecMethod` checkpoint only
charges a configured callback. The private version-1 ABI, the configure-before-first-execution
contract, the recorded Windows x64 evidence and the limits are in
[the callback-epoch document](runeclr-callback-epoch.md).

The earlier publication branch `runeclr/optional-callback-epoch-integration-final-20261112` (tested
code `e637bd791bd824b3a8118fca47073f6390bcb52a`, measured against the initial baseline at `474eb8ad`) remains
the historical reference for that increment. The initial baseline recorded below is kept as the
historical record; it describes the initial commit, not the current tip.

Large-interval optimization experiments are archived on two separate experiment branches and
are **not** merged into this branch. See
[the large-interval epoch record](runeclr-epoch-large-interval-20261114.md).

## 2026-11-16 upstream sync

The 2026-11-16 merge advanced the Microsoft upstream pin from
`275ff40cbf142e7eb9a39acff98a6242a0b83519` to
`a33eebbe8e6cc76c22f30ac9b9f166ac6469d088` at merge commit
`98f6629cb103f7dd398d8514d80137b2342dc07e` (parent `bcefcb77`).
The merge-triggered follow-ups are the QCall ordering fix
`6ed455709e7` and this documentation update.

Upstream split `src/coreclr/vm/qcallentrypoints.cpp` into separate entrypoint
tables. The five RuneCLR QCall entries were moved into the new
`src/coreclr/vm/runtimehelpers.cpp` table. That table binary-searches by
`strcmp`, so the entries are kept in sorted order; an earlier placement
caused a startup access violation and is retained only as the reason for the
follow-up fix. Both sides also changed the JIT-EE interface, so the merged
interface uses the new GUID
`9d56111e-110b-4d3e-9866-e1950fafb83a`.

Windows x64 Release verification on the merged source:

- `./build.cmd -subset clr+libs -configuration Release -arch x64 -clrinterpreter`:
  0 warnings, 0 errors.
- `src/tests/build.cmd -arch x64 release GenerateLayoutOnly`: Core_Root
  generated; its runtime binaries matched the private testhost layout.
- `RuneCLR.Runtime.Tests`: **157/157** ordinary and **157/157** with
  `--require-interpreter`; the required lane reported
  `SESSION_EXECUTION_POLICY required-interpreter version=1`.
- `RuneCLR.ReflectionPolicy.Tests --require-private-runtime`: PASS,
  `cases=123`.
- `RuneCLR.SampleHost --collect`: three contexts collected; the late-built
  map collected in both ordinary and required lanes.
- Upstream `JIT/interpreter/InterpreterTester`: Expected 100 / Actual 100,
  PASSED.
- Session-origin fixed lane (`--expect-fixed --require-origin` with the
  origin-scan switch enabled): `fixedModeObserved=true`,
  capability `1`.

This is Windows x64 Release compatibility evidence only. Release does not
provide the Debug-only interpreter dump/list diagnostics, so this record does
not independently prove per-method interpreted entry. It makes no iOS,
physical-device, mobile, R2R composition or performance claim.

## 2026-11-30 upstream sync

The 2026-11-30 merge advanced the Microsoft upstream pin from
`a33eebbe8e6cc76c22f30ac9b9f166ac6469d088` to
`a98255703acacc4c73441dd5ad52302779fb01e7` at merge commit
`1d4db35a3872abaae4581779a506ba98cf77ecb1` (parent
`01cecc2a1af0bdca86a7e5e16780633fecf6e208`, which adds the
System.Text.Json collectible-accessor integration). The upstream range is
327 commits.

The only content conflict was `src/coreclr/inc/jiteeversionguid.h` because
both sides changed the JIT-EE interface; the merged interface uses the new
GUID `414537f7-722d-4782-a5c9-0d06cadf7a78`. A follow-up build fix
`3b16a27b3df` removes the ineffective `FORCEINLINE` hint from
`ExecuteInterpretedMethodBody`: the local callback-deadline reset pushed
LTCG past the force-inline budget, and C4714 is treated as an error.

Windows x64 Release verification on the merged source:

- `./build.cmd -subset clr+libs -configuration Release -arch x64 -clrinterpreter`:
  0 warnings, 0 errors.
- `src/tests/build.cmd -arch x64 release GenerateLayoutOnly`: Core_Root
  generated; coreclr, clrinterpreter, clrjit and System.Private.CoreLib
  hashes matched the private testhost layout.
- `RuneCLR.Runtime.Tests`: **157/157** ordinary and **157/157** with
  `--require-interpreter`; the required lane reported
  `SESSION_EXECUTION_POLICY required-interpreter version=1`.
- `RuneCLR.ReflectionPolicy.Tests --require-private-runtime`: PASS,
  `cases=123`.
- `RuneCLR.SampleHost --collect`: three contexts collected; the late-built
  map collected in both ordinary and required lanes.
- Upstream `JIT/interpreter/InterpreterTester`: Expected 100 / Actual 100,
  PASSED.
- Session-origin fixed lane (`--expect-fixed --require-origin` with the
  origin-scan switch enabled): `fixedModeObserved=true`,
  capability `1`.

This is Windows x64 Release compatibility evidence only. Release does not
provide the Debug-only interpreter dump/list diagnostics, so this record does
not independently prove per-method interpreted entry. It makes no iOS,
physical-device, mobile, R2R composition or performance claim.

## 2026-12-14 upstream sync

The 2026-12-14 merge advanced the Microsoft upstream pin from
`a98255703acacc4c73441dd5ad52302779fb01e7` to
`380a23271da7812ac652e0e76300b7141e86066b` at merge commit
`caf888ee0d4` (parent `9051d030841`, which adds the opt-in
Environment-read guard for Required binders). The upstream range is
228 commits.

Conflicts and integration fixes:

- `src/coreclr/inc/jiteeversionguid.h`: both sides changed the JIT-EE
  interface; the merged interface uses the new GUID
  `3bbdd3fd-a4dd-45e5-86b4-2eae5b049c1c`.
- `RuntimeAssembly.cs`: upstream renamed the inner QCall from
  `InternalLoad` to `Load`; the local
  `RuneCLRReflectionPolicy.TrustedResolutionDepth` wrapper now calls
  `Load` and still restores the depth in `finally`.
- `src/coreclr/vm/runtimehelpers.cpp`: upstream removed
  `AssemblyNative_InternalLoad` and
  `AssemblyNative_InternalTryGetRawMetadata` and added
  `AssemblyNative_Load`. The local interpreter-policy, environment-guard
  and reflection-policy entries were retained at their sorted positions.

Windows x64 Release verification on the merged source:

- `./build.cmd -subset clr+libs -configuration Release -arch x64 -clrinterpreter`:
  0 errors; 6 NuGet audit warnings for the upstream-pinned MsQuic 2.6.4
  package (NU1903/NU1904), not source warnings.
- `src/tests/build.cmd -arch x64 release GenerateLayoutOnly`: Core_Root
  generated; coreclr, clrinterpreter, clrjit and System.Private.CoreLib
  hashes matched the private testhost layout.
- `RuneCLR.Runtime.Tests`: **157/157** ordinary and **157/157** with
  `--require-interpreter`; the required lane reported
  `SESSION_EXECUTION_POLICY required-interpreter version=1`.
- `RuneCLR.ReflectionPolicy.Tests --require-private-runtime`: PASS,
  `cases=123`.
- `RuneCLR.SampleHost --collect`: three contexts collected; the late-built
  map collected in both ordinary and required lanes.
- Upstream `JIT/interpreter/InterpreterTester`: Expected 100 / Actual 100,
  PASSED.
- Session-origin fixed lane (`--expect-fixed --require-origin` with the
  origin-scan switch enabled): `fixedModeObserved=true`,
  capability `1`.

This is Windows x64 Release compatibility evidence only. Release does not
provide the Debug-only interpreter dump/list diagnostics, so this record does
not independently prove per-method interpreted entry. It makes no iOS,
physical-device, mobile, R2R composition or performance claim.

## 2026-12-19 upstream sync

The 2026-12-19 merge advances the Microsoft upstream pin from
`380a23271da7812ac652e0e76300b7141e86066b` to
`426a7e17bb81f644e82046c37e278b89a7da34e2`, preserving the current
RuneCLR development tip `04fd750ce316607f345db983f19a1e86c5d35b22`.
The upstream range contains 175 commits.

Upstream moved SuperPMI to managed C# implementations and deleted the native
`methodcontext.cpp` and `spmidumphelper.cpp`. The deleted files stay deleted.
The managed method-context dumper derives its flag names from `CorJitFlag`;
the managed `SpmiDumpHelper` now also names RuneCLR `INTERPRET_REQUIRED` bit 34.
Upstream `WASM_MANAGED_HELPER` retains bit 33 in all three flag definitions.
The combined JIT-EE interface uses the new GUID
`9e2350cc-9761-46b3-901c-15a8b493e529`, so its runtime and compiler artifacts
must be built and distributed together.

Windows x64 Release verification on merged source `53ed1e9090d`:

- `./build.cmd -subset clr+libs -configuration Release -arch x64 -clrinterpreter -ci`:
  0 errors; 6 existing NuGet audit warnings for upstream-pinned MsQuic 2.6.4
  (NU1903/NU1904). The moved checkout required regenerating old absolute-path
  CMake caches; this changed no product source.
- Runtime, interpreter, JIT and CoreLib hashes matched both the private testhost
  and the generated Core_Root. Native product version stamps identify the merge.
- `RuneCLR.Runtime.Tests`: **164/164** ordinary and **164/164** with
  `--require-interpreter`, including a map compiled after the host build.
- `RuneCLR.ReflectionPolicy.Tests --require-private-runtime`: **123 cases** pass.
- The separate `--environment-guard` and `--protected-jit` lanes pass, including
  protected-JIT / required-interpreter / protected-JIT context collection.
- The session-origin fixed lane reports `fixedModeObserved=true`,
  `originScanCapability=1` and a permitted trusted host thread.
- The sample host completes A-B-A and collects each context in both modes.
- Upstream `JIT/interpreter` builds successfully; `InterpreterTester` exits 100.
  Running its `Interpreter.dll` body with `DOTNET_Interpreter=RunInterpreterTests`
  also exits 100 and prints `All tests passed successfully!`.
- A probe against the built managed SuperPMI library confirms separate Wasm
  and required-interpreter enum names and the combined flag dump.

These are Windows x64 functional results. They do not establish Android,
iOS, physical-device or performance acceptance.

## 2026-12-28 upstream sync

The 2026-12-28 merge advances the Microsoft upstream pin from
`426a7e17bb81f644e82046c37e278b89a7da34e2` to
`83d6db9706cf44e29cf650e0c08e571d9fe7a773` (87 Microsoft commits),
preserving fork parent `e8eb6528285e52fe8602271bb98852ccdd71d2af`.
The merge is `8cef57947e1`; test-only follow-ups are `e9bf4aefeee`
and `4e303fad594`. Main still targets .NET 12; no official v12.0.0
release/tag or release/12 branch was found at this run.

Both sides changed the JIT-EE interface. The combined interface uses the
new GUID `34a702a5-4e78-4eac-94c2-aa58ae2ace74`.
Upstream replaces the switch dispatch loop with direct dispatch, adds a
cached-call fast path and returns to parent frames inside the dispatch block.
The integration retains RuneCLR's checked/unchecked switch entries, uses direct
next-opcode dispatch in both switch backends, and refreshes deadline state on
the new child-frame call and parent-frame return paths. The obsolete shared-tail
`continue` is replaced with an unreachable assertion. Existing dev fixes remain;
no additional experimental branch was merged.

The callback deadline fixture adds cached direct calls and an unbudgeted helper
returning to a budgeted caller. Each termination case owns a fresh context: a
terminated context must not begin another callback. Its new `--functional` lane
omits the timing comparison.

Windows x64 Release verification:

- `build.cmd -subset clr+libs -configuration Release -arch x64 -clrinterpreter -ci`:
  PASS, 0 errors and 6 NuGet audit warnings for upstream-pinned MsQuic 2.6.4.
- Core_Root generated; coreclr, interpreter, JIT and CoreLib hashes match the
  private testhost. Crossgen2 comes from the same source build.
- RuneCLR source snapshot `27e19108c6a096272cc5bd6ea481d0c1b8f42fc8`:
  runtime tests **164/164** ordinary and **164/164** required-interpreter,
  including the map built after the host; required policy version 1 acknowledged.
- Private reflection policy: **123 cases**; environment guard and protected JIT
  lanes pass with explicit origin-scan configuration, including nested owners
  and context collection.
- SampleHost A-B-A and late-built maps complete and collect in both modes.
- Session-origin fixed lane: `fixedModeObserved=true`, `originScanCapability=1`.
- Epoch functional suite: **24 passed, 0 skipped, 0 failed**.
- All six interpreter-dispatch probe processes pass.
- Upstream InterpreterTester and explicit RunInterpreterTests body each exit 100;
  the latter reports `All tests passed successfully!`.
- Runtime callback deadline `--functional`: PASS, including both new regressions.

The initial upstream test build hit Windows command-line length during repeated
VS environment initialization; a process-local minimal PATH resolved it. The
first environment-guard invocation lacked the fixture's required explicit
origin-scan setting. The first new budget regression incorrectly reused a
terminated context; the test-only follow-up gives each case its own context.
Failed attempts and successful reruns remain in the external evidence record.

These are Windows functional results, not mobile/device or performance evidence.
The original RuneCLR worktree was not modified; its tracked source was archived
and built in the evidence directory. Cadence and promotion rules are unchanged.

## Host symbol resolver hooks for stripped Apple static hosts (2026-12-28)

To let third-party iOS hosts (such as TapTap embedding `SCEGame.xcframework`
with default `STRIP_STYLE = all` and zero exported `_SceRuneClr_*` symbols)
resolve `[DllImport("SceRuneClrBridge")]` and `NativeLibrary.TryGetExport`
through a host-owned static function-pointer table without modifying managed
`[DllImport]` declarations or CoreLib/R2R artifacts, `runeclr/dev` exports two
opt-in Unix/Apple registration hooks:

- `coreclr_set_host_symbol_resolver(void* moduleHandle, coreclr_host_symbol_resolver_fn resolver)`
  in `libcoreclr` (`src/coreclr/vm/method.cpp`, `dlls/mscoree/exports.cpp`,
  `dlls/mscoree/mscorwks_unixexports.src`, `hosts/inc/coreclrhost.h`).
- `SystemNative_SetHostSymbolResolver(void* handle, SystemNative_HostSymbolResolver resolver)`
  in `libSystem.Native` (`src/native/libs/System.Native/pal_dynamicload.{h,c}`,
  `entrypoints.c`).

Both hooks are handle-scoped, lock-free (`__ATOMIC_RELEASE`/`__ATOMIC_ACQUIRE`),
and fall through to `dlsym` when unregistered or when the callback returns
`NULL`. Full contract, invariants, and rebuild verification steps are documented
in [the host symbol resolver document](runeclr-host-symbol-resolver.md). Preserve
both hooks across all future upstream `dotnet/runtime` syncs.

## 2027-01-02 upstream sync

The 2027-01-02 merge advances the Microsoft upstream pin from
`83d6db9706cf44e29cf650e0c08e571d9fe7a773` to
`ce3dd6339c1d9cf9ed5ed4860d9f6b7a91d0a9b2` (66 Microsoft commits),
preserving fork parent `7b9e71da51ae5722f380d6574c7d0b54df3cb282` at merge
commit `55a4123610751fc93a33da2046eced440ded14e5`. Fork `main` was also
fast-forwarded from `426a7e17bb8` to `ce3dd6339c1`. Upstream `main` still
targets .NET 12 (`12.0.0-alpha`); no official `release/12*` branch or `v12*`
GA tag exists yet.

Integration notes:

- Two RuneCLR upstream PRs landed in Microsoft `main` and match `runeclr/dev`
  byte-for-byte: `#140061` (`SharedArrayPool<T>` / `Gen2GcCallback` collectible
  unload) and `#140062` (ARM64 `InterpreterStub` `FEATURE_EMULATED_TLS`).
- Upstream did not change the JIT-EE interface (`jiteeversionguid.h`), so the
  existing GUID `34a702a5-4e78-4eac-94c2-aa58ae2ace74` is preserved. Upstream
  `#140087` now validates JIT-EE GUID compatibility at crossgen2/ILC startup.
- `src/coreclr/pal/src/exception/seh.cpp`: upstream `#139856` (macOS Release
  Full LTO) added `__attribute__((noinline))` directly above
  `SEHProcessException`, where `runeclr/dev` had inserted
  `SEHCanHandleHardwareException`. The merge places
  `SEHCanHandleHardwareException` before the `SEHProcessException` comment
  block so `__attribute__((noinline))` applies to `SEHProcessException`.
- Upstream `#139712` changed test utility `PlatformDetection.IsPreciseGcSupported`
  to `!IsInterpreter` (tracking conservative interpreter stack reporting in
  `dotnet/runtime#118965`). This is test-only; RuneCLR's own suites remain the
  required collectible-unload gate under the interpreter.

Windows x64 Release verification on merged source `55a41236107`:

- `build.cmd -subset clr -configuration Release -arch x64 -clrinterpreter -ci`:
  PASS, 0 warnings, 0 errors (including `System.Private.CoreLib` crossgen2).
- `build.cmd -subset libs -configuration Release -arch x64 -clrinterpreter -ci`:
  PASS, 0 errors and the 6 existing NuGet audit warnings for upstream-pinned
  MsQuic 2.6.4.
- `src/tests/build.cmd -arch x64 release GenerateLayoutOnly`: PASS; `coreclr.dll`,
  `clrinterpreter.dll`, `clrjit.dll` and `System.Private.CoreLib.dll` SHA-256
  hashes match across `artifacts/bin/coreclr/windows.x64.Release`, the private
  testhost and `Core_Root`.
- RuneCLR private CoreCLR tests on `Core_Root`:
  `CallbackEpochDeadline --functional` PASS (exit 0);
  `ProtectedJitStackGuard` PASS (exit 100);
  `CollectibleCctorMinOpts` PASS (exit 100, 15/15 assertions).
- Upstream CoreCLR tests on `Core_Root`:
  `JIT/interpreter/InterpreterTester` exit 100;
  `Interpreter.dll` (`DOTNET_Interpreter=RunInterpreterTests`) exit 100
  (`All tests passed successfully!`);
  new upstream regressions `CallSiteEH` (`DOTNET_InterpMode=1`), `newarr_eh`
  (`DOTNET_InterpMode=1`) and `McjLoadContexts` all exit 100.
- Managed library tests on the private testhost:
  `System.Runtime.Loader.Tests` 214 total (0 failed, 1 skipped);
  `System.Buffers.Tests` 93 total (0 failed, 1 skipped);
  `System.Text.Json.Tests` (`CollectibleAccessorTests`) 9/9 passed.
- RuneCLR host suites (`577cb28371d5`) on the private testhost:
  `RuneCLR.Runtime.Tests` **165/165** ordinary and **165/165**
  `--require-interpreter` (with late-map);
  `RuneCLR.ReflectionPolicy.Tests`: `--require-private-runtime` **124 cases**,
  `--environment-guard` and `--protected-jit` all PASS;
  `RuneCLR.SessionOrigin.Tests --expect-fixed --require-origin`: PASS
  (`fixedModeObserved=true`, `originScanCapability=1`, `hostThreadAllowed=true`);
  `RuneCLR.EpochDeadline.Tests`: **24 passed, 0 skipped, 0 failed**;
  `RuneCLR.SampleHost --collect` A-B-A completes and collects in both modes;
  `eng/verify-interpreter-dispatch.ps1` all 6 probe lanes PASS;
  `RuneCLR.GroupedHost.Tests` `--positive` **8/8** and `--callback-policy` **2/2** PASS.

These are Windows x64 Release functional results only. They do not establish
macOS, Linux, Android, iOS, physical-device or performance acceptance.

## Cadence

Merge Microsoft upstream **every two weeks, Monday 10:00 Asia/Shanghai**. The
schedule is owned by an external automation task; this document only defines the
policy it must follow.

## Upstream tracking until .NET 12 GA

- While dotnet/runtime **main** still targets .NET 12, merge main.
- After main moves to .NET 13, verify the official .NET 12 release branch from
  Microsoft releases/tags and track that branch instead of main.
- Stop condition: when the official .NET 12 GA release/tag is confirmed, perform
  one final upstream sync and verification, then retire the periodic task.

## Merge and promotion rules

- Prepare each merge in an isolated candidate checkout (branch and worktree), then
  build and run the positive regression set before advancing `runeclr/dev`.
- Only advance the remote branch with a non-force push after the gates pass; on any
  failure leave the remote branch unchanged and keep the candidate for diagnosis.
- Runtime and crossgen2 outputs must be produced and paired from the same merged
  source; do not mix artifacts from different builds.
- Preserve RuneCLR bug-fix patches (including the known open upstream issues) until
  official fixes are published, verified locally and retested.
- Report desktop build/test evidence and any platform/device validation separately;
  a Windows result does not establish iOS or device capability.

## Verification recorded for the initial baseline

- Windows x64 Release `clr+libs` build with `FEATURE_INTERPRETER=1` (0 warnings/errors).
- RuneCLR `bdbc7f5` runtime suite: 156/156 baseline and 156/156 with
  `--require-interpreter`.
- Reflection/session policy suite with `--require-private-runtime`: PASS, 123 cases.
- `RuneCLR.SampleHost --collect`: hello map completes, entities released, unload collected.
- Upstream focused `JIT/Interpreter` case: \"All tests passed successfully!\" on this runtime.

Assisted-by: Cindy (https://cindy.app)
