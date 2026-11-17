# PrimMesher profile/path primitives

Derived from LibreMetaverse.PrimMesher 3.3.0, source revision
`7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91`, file `PrimMesher/PrimMesher.cs`:
https://github.com/cinderblocks/libremetaverse/blob/7f1cbd11ff110edbe494f98f1a9ff3cbcc187d91/PrimMesher/PrimMesher.cs

The source copyright and BSD conditions/disclaimer are retained in LICENSE.txt
and the derived source file. Anaximander uses only profile/path primitives in a
private namespace. The unused mesh facade and process-global angle cache are
removed; generic angle metadata is normalized to turns; the checked application
adapter owns extrusion, normals, caps, face numbering and UV conventions.
These changes are application-owned; no upstream repository is modified.

See docs/adr/0026-coarse-prim-meshes-and-depth.md and the Brief01 execution
record for rationale and verification limits.

The source header refers to CONTRIBUTORS.TXT; that file was absent at both the
repository root and PrimMesher directory at the pinned revision. The original
copyright statement and complete redistribution conditions/disclaimer are retained.
