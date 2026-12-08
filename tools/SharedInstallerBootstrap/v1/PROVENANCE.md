# Shared installer bootstrap v1 source

This is the canonical product-neutral .NET 10 source bundle for the Pegasus
Windows installer native-to-managed handoff. Cerebral compiles these files into
its managed verifier as source. Cortex may import only an exact reviewed copy
under its own repository; neither product needs the other checkout at build or
run time. The bundle creates no separately deployed runtime DLL or package.

The accompanying `LICENSE` is the canonical Cerebral project's Pegasus
Community License 1.0, copied without changing its terms or attribution. Keep
it with every source snapshot, including the Cortex import. This bundle adds
no separately licensed third-party source or dependencies.

`source-manifest.v1.json` records the exact five code filenames, byte lengths,
SHA-256 hashes and source version. An importer must verify those exact bytes,
record its own snapshot provenance, and stop a signing or publish pass on drift.
The manifest is source provenance, not a signature, trust decision, or
authorization to install.

The bundle owns the fixed native handoff admission, embedded RCDATA shape and
resource-byte checks, one-shot PGSR/PGSB/PGSH transport, exact launched-child
handle transfer, and natural child observation. It has no product manifest,
signature, installer switch, data-root, trust-store or installed-state policy.
The internal `IQualifiedBootstrapContext` carries a product adapter's already
admitted roots, manifest digest, owner generation and borrowed custody handles;
implementing that interface does not grant admission by itself.

This extraction is source preparation. A clean compile of the earlier
Cerebral-local version and pure parser/frame checks do not prove this moved
source, a Cortex import, the native guard, installer execution, crash custody,
or installed behavior. Those require separate exact-version verification.
