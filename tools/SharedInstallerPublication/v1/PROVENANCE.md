# Shared installer publication v1 source

This is the canonical product-neutral PowerShell source for a staged directory
rename and rollback. Cerebral imports the module and compiles the adjacent C#
file in memory from this workspace. Cortex may import only an exact reviewed
copy under its own repository and link that same C# file into Setup; it must
not maintain a second native identity implementation. Neither product needs
the other checkout at build or run time.

The caller admits its stage, existing root, layout, signatures, and exact
content before invoking the shared function. It supplies closed root entry
plans; the shared function checks their shape and moves only the named sibling
directories. A small Windows helper is compiled in memory by PowerShell to
hold the entire local-drive directory chain through the parent with
LIST_DIRECTORY/READ_ATTRIBUTES and no DELETE sharing. Separate stage and
previous handles allow their intended renames. It compares their volume and
128-bit file IDs before and after each move. A denied old-root
rename returns to the caller with those handles still held only when the same
original roots remain at their admitted coordinates. Unsupported native
identity stops before the first move. Cerebral alone owns its `kit.ini`-last
contained fallback and legacy kit layouts.

A caller that already holds the same native directory custody may pass that
typed object to the publisher after supplying the same closed entry plans. The
publisher checks the held identities at the original coordinates and borrows
the handles through publication; the caller retains disposal responsibility.

`source-manifest.v1.json` pins both code files for review and import. It is
provenance, not a signature or permission to publish. The accompanying LICENSE
is the unchanged Pegasus Community License 1.0 from this repository. This
bundle adds no third-party dependency or separately deployed runtime package.

Source preparation and synthetic tests do not establish installed publication
or recovery behavior; each product qualifies that separately.
