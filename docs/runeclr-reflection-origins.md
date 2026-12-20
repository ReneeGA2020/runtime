# Reflection policy origin enumeration

This is a private extension to the existing origin-scan capability. The
RuneCLR.EnableReflectionPolicy and RuneCLR.EnableReflectionPolicyOriginScan
switches, activation, sticky session registration and retirement rules stay
unchanged. Enable both switches before using JSON or attaching author code.

## VM contract

A non-negative index still returns the corresponding distinct non-default
load context and status zero. Index -1 probes availability. Index -3 requests
all distinct non-default contexts in innermost-first order from one complete
FUNCTIONSONLY walk, including interpreter frames. This is independent of
whether a context has a policy attached.

| Result | Status | GC reference |
| --- | --- | --- |
| Legacy VM, unknown negative index | 0 | null, retry with non-negative indices |
| No owners | -1 | null |
| One owner | -2 | that AssemblyLoadContext |
| Two through sixteen owners | -(count + 1) | object array of exactly count contexts |
| Overflow | 1 | reject |
| Failed walk or unresolvable executing owner | 2 | reject |

Resolve all handles in cooperative mode. The native callback cannot trigger GC.
Only the multiple-owner handoff allocates. Before that allocation, protect the
resolved references in a GC frame. Never pass binder handles to managed code.
A mismatched status, length or entry type fails closed.

CoreLib holds the snapshot in a stack-only cursor. It rechecks session bindings
and checks operations against the current receiver, argument values and virtual
dispatch target. An ambient scope does not mask an actual outer owner. A policy
callback failure propagates. No snapshot or grant survives the call.

## Verification

Build private CoreCLR and CoreLib together with interpreter support and the
same-source JIT, crossgen2 and libraries. Exercise the RuneCLR SDK reflection
suite with --require-private-runtime, --protected-jit and --environment-guard,
plus SessionOrigin.Tests with --require-origin and the fixed, conflict,
retirement and overflow modes. Repeat on a binary-compatible older native
build for the fallback path. Test mixed JIT / interpreted nested callbacks,
a relocating collection inside a policy callback, denial before side effects,
and collection after retirement.

The optimization leaves the walker flags unchanged. A partial unwind through
an arbitrary author or framework stack cannot establish all owners. Host-only
frames with suppressed execution context and no executing author frame remain
outside stack-origin attribution. Desktop tests do not establish Apple device
behavior. Exercise the separate SDK ReflectionSerialization fixture in an
interpreter-required arm64 device host with the non-Emit JSON accessor.
