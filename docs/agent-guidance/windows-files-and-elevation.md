# Windows filesystem and elevation boundaries

State: source-only draft for review. This guide describes reusable methods; it grants no authority to change files, ACLs, services, or accounts.

## Resolve the object before an operation

Start with the caller's selected workspace and the exact destination. Normalize both paths, require the target to be the root or a descendant with a directory separator boundary, and reject unexpected reparse points on existing ancestors and the final entry. Use literal paths so wildcard characters are never interpreted as patterns. A path string alone does not prove which object an open handle reached: for sensitive work, compare the handle's final path, volume/file identity, attributes, and link count with the admitted object. Hold the handle through the relevant read or write and recheck afterward.

For example, a request to read `C:\Example\Project\output.bin` should be admitted against `C:\Example\Project` as a complete root, then checked through a handle to the file. A spelling that merely begins `C:\Example\Project-old` is outside the root. This example is synthetic; actual roots must come from the current task and configuration.

On Windows, a held `FileShare.Read` handle can block later write or rename opens that are subject to sharing admission. It is not a global exclusion against every writer, and it does not by itself stop another hard-link name from being created. Check one-link requirements where they matter, and treat a prior identity observation as a precondition to recheck, not a timeless guarantee. Explicitly decide whether alternate data streams, directory junctions, and network paths belong in the scope; reject them when the contract does not admit them.

## Check the execution identity at the effect boundary

A signed-in user, an elevated administrator token, and LocalSystem are different contexts. Check the exact user SID, actual token elevation and effective rights, session, and process generation where the operation occurs. Administrator group membership alone does not prove that the token is elevated. A parent command being elevated does not prove that a resident execution host is elevated. A child launched directly by an elevated process usually inherits that token, but verify the child at its own effect boundary. Use the supported typed broker for the operation it owns. Authorization from the current user or governing instructions remains separate from access, elevation, and tool availability.

For protected maintenance, bind a request to the exact script or executable digest, arguments, resource lock, queue host, supervisor, and child process. Verify owner and DACL policy on the protected request and receipt files. An ACL owner check alone is insufficient: inspect write-capable ACEs and inheritance against the intended policy. If any identity, path, or ACL field is unknown, stop before the effect.

## Review checklist

- Exact root and target resolved; canonical path and reparse ancestry checked.
- Final opened object identity and type match the admitted object; hard-link and stream policy is explicit.
- The operation uses the intended user, elevation level, session, and live process generation.
- Protected files have the intended owner, DACL protection, and no untrusted writer ACE.
- Handles and resource locks remain held until the operation and its postcondition are complete.
- The result reports only bounded metadata; credentials, file bodies, and raw security descriptors stay out of logs.

## Common failure modes and evidence levels

Path-prefix checks without a separator can admit a sibling directory. Reparse points can redirect an otherwise valid spelling. A hash followed by a second open can race a replacement unless the first object remains pinned. ACL inheritance can change descendant access after a parent update. A successful queue submission proves storage or acceptance only; it does not prove the child ran or that its effect passed.

Static review can establish that guards are present. Disposable fixtures can check path and ACL edge cases. A real user-host probe establishes that host's actual SID, session, and elevation at that moment. An installed protected operation needs its own admission, terminal receipt, and postcondition evidence. Never label one tier as another.
