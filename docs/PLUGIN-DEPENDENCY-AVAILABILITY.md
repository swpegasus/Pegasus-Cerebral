# Dependency availability observation, version 1

This is an optional host capability, not a permission, readiness check, invocation lease, peer-plugin API or installer.

Native consumers use `IDesktopPluginDependencyHostV1.GetDependencySnapshot()` and must declare `requiredHostFacets: ["dependency-availability/1"]` in desktop manifest schema 4. Service consumers use `IServicePluginDependencyHostV1.GetDependencySnapshot()` and the same requirement in existing service schema 2. API version remains 1.

The legacy Core `NativeDesktopPluginPackage.Inspect(string)` retains its exact ABI and schema 1–3 ceiling. Updated callers explicitly use `InspectWithHostFacetRequirements(string)` for schema 4 structural inspection. An old Desktop calling the legacy method still refuses schema 4 even with a newer Core. Structural inspection and package fingerprinting do not establish host capability. The current native runtime checks actual scoped-host support and required SDK metadata before loading code. Old Workers reject an unknown required service facet before loading code.

A plugin referencing new SDK types is not made compatible with old SDK binaries by an interface test. Interface absence on a host that can load the consumer means unsupported; an empty supported snapshot means no declared dependencies. Actual old-binary execution is a separate evidence tier from a fake old host compiled against a new SDK.

Snapshots contain only the consumer's declared dependencies (maximum 32), version constraints, observed versions and opaque generation identifiers. Entries and lists are copied/read-only. Codes are available, missing, disabled, incompatible, failed, blocked or unknown, with fixed host-authored messages. No paths, exception bodies, credentials, URLs or CLR provider instances are returned. A known initialization/load failure differs from an unreadable selection. A staged update alone leaves the existing active generation valid. Disabled observations never enter the executable candidate list.

Snapshots are point-in-time observations. Retired/disposed scopes refuse calls; they never silently retarget to a replacement consumer/provider. Refresh/reload through the normal host lifecycle after such refusal. The existing service `Dependencies` property remains unchanged.

Consumers decide which features depend on an optional provider, provide usable independent features, and explain unavailable dependent features. Check the appropriate permission/readiness contract again before an action; dependency presence grants nothing. Required dependency admission remains fail-closed.

Public catalog/documentation URLs are deferred until a real reviewed catalog exists. This unit adds no Goal or Planning package, model/GPU use, automatic installation or cross-plugin invocation.

Verification is coordinated separately: package/manifest, real scoped-host and deterministic lifecycle fixtures are source additions until actually run. No build, installed-state, live Worker, model or end-to-end acceptance is implied by this document.
