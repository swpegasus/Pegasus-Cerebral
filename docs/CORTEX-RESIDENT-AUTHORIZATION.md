# Cortex resident application authorization

This document describes Cerebral source behavior. Source fixtures are not installed
interoperability evidence, Windows peer authentication, or approval to create a grant.

The desktop Worker uses resident-user protocol v2 only when its actual executable,
owner and configured data directory match the protected InstalledUserWorkerBinding.
The headless LocalService/session-zero Worker retains its separate v1 service pipe
and credential. Semantic Cortex/native client credentials and shared HTTPS/MCP
credentials remain independent of both application authorization scopes.

Before the resident client reads secret custody or writes a handshake, its retained
server identity lease authenticates the actual pipe PID/start, ordinary owner/session,
protected registered Cortex InstallLocation and exact held image/publisher. Rechecks
occur immediately before dispatch and after the handshake. Returned JSON identity
fields never replace that operating-system proof.

## Custody and approval

The separate owner-private ResidentApplicationV2 vault uses CurrentUser DPAPI with
v2-specific entropy. Its versioned closed document retains the exact protected
enrollment tuple, canonical scope, random 32-byte credential and attempt journal.
The public enrollment digest is SHA-256 of decoded bytes. Files and private
directories admit only the owner, SYSTEM and Administrators. Directory handles
refuse links and retain ancestor custody; file protection is checked on the same
open handle. Atomic publication takes an exclusive lock and compares the exact
expected record. Concurrent clients cannot both admit the same first attempt.

Custody is durable before enrollment. An attempted enrollment with an absent
scope is unconfirmed; it does not create a new credential or resend enrollment.
Pending and public status responses never establish a session. Re-enabling full
control for an ordinary active grant publishes one explicit upgrade enrollment per
observed grant revision. Its public approval reference is retained. A lost upgrade
reference is unconfirmed and cannot trigger another enrollment at that revision.

Full Access enable/revoke uses the installed Host's fixed six-argument
resident-application-control selector. Arguments contain public scope, request
hash and expected revision only. The helper derives its request path. No generic
elevated shell, supplied executable, private credential or caller attestation is
accepted. The original helper is observed to natural exit; cancellation never
kills or retries it and its code/identity leases remain held until observation.

Successful helper exit is followed by a fresh authenticated connect and an exact
next-revision, unchanged-generation and expected-full-control check. Windows UAC
cancellation before process start is recorded separately from a lost dispatched
helper response. Only the former permits a later explicit retry of that selector.
An uncertain helper remains pending for inspection.

Operation framing is bounded separately from the 16 KiB handshake. Caller-supplied
authority and root-code fields are rejected. Explicit System intent also requires
the connected grant's FullControl flag; Cortex independently rechecks its protected
grant at effect admission. Any lost submitted operation is unconfirmed, retires the
session and is never automatically replayed.

## SDK and internal operator MCP binding

OperatorMcpRegistry.ForInstalledOwner uses the existing service SDK for an actual
session-zero/headless caller. An interactive caller with installed desktop
enrollment captures its bounded local-pipe discovery generation and fixed native
arguments through InstalledUserWorkerConnection, then uses the existing
ForInstalledUserWorker SDK. Every SDK command verifies the actual peer generation,
owner/session, native arguments, enrollment and hello. Discovery is a selector,
not authority. A present invalid desktop binding refuses without falling through
to service, HTTP, a different Worker or a newly started process.

The existing operator registry and stdio adapter remain the MCP surface. This
change adds no network listener, service registration or model-facing credential.

## Deliberate boundaries

Resident rotation refuses through the legacy rotate entry point. Recovery requires
an explicit revoke-all, retained old custody and reviewed new-scope flow; there is
no automatic issue/rotate substitution.

The private peer policy remains strict for unsigned development binaries until both
products agree and implement a separate bilateral policy. A local Development Mode
flag or Bypassed signature result is not Trusted and cannot authorize the Cortex
server to accept a peer. Owner, ACL, path, hash, credential and grant checks remain
required.

The isolated source-linked suites cover closed wire syntax, policy fixtures,
memory-stream session/custody failure paths and installed-user discovery parsing.
They do not exercise actual Windows vault ACL/DPAPI, UAC, signed peer processes,
installed enrollment, a live resident grant or post-install interoperability.
