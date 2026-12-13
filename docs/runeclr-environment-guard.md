# Required environment guard V1

A trusted host may call the private AssemblyLoadContext.RuneCLR_EnableEnvironmentGuardV1
through the paired SDK after attaching its origin policy and before admitting any
author image. Only result 1 enables deferred admission. The QCall is compiled
with interpreter support and checks the Required binder. Ordinary contexts,
missing capability, missing policy and late SDK requests cannot opt in.
The binder flag is monotonic and survives policy retirement until collection.

For a guarded defining module, CEEInfo::getCallInfo substitutes throwing CoreLib
targets for the exact Environment.GetEnvironmentVariable(string) and
Environment.get_MachineName MethodDescs. Visibility checks still use the original
member. The interpreter direct call and ldftn paths consume the substituted
handle. This makes delegate invocation subject to the same check even after
the delegate leaves the originating call stack. The stubs throw
UnauthorizedAccessException before argument validation or platform access.
No ambient author stack test applies to calls made by trusted code.

The host must separately enforce reflection invocation with its attached target
policy, and keep unverified indirect routes and other signatures statically
denied. The runtime switch alone provides no general reflection or IO confinement.
Only net9 System.Runtime references with exact raw signatures are deferred by
the coordinated host. No author IL is rewritten. This does not enable author JIT.

Build the matching VM and IL CoreLib with the clr.runtime+clr.corelib subset,
Release, x64, -clrinterpreter. Run RuneCLR.ReflectionPolicy.Tests with
--environment-guard on that private runtime, passing both
-p RuneCLR.EnableReflectionPolicyOriginScan=true and
-p RuneCLR.EnableReflectionPolicy=true to corerun at startup. This exercises early activation,
late refusal, escaped delegate invocation, normal trusted argument validation
and context retirement. Platform acceptance is separate for each target.
