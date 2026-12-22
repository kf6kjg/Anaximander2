# basis_universal (the 3D tiles' textures)

Basis Universal 2.50, Apache-2.0, copyright 2016-2026 Binomial LLC: https://github.com/BinomialLLC/basis_universal

Anaximander uses two files of that repository, unmodified, as its authors built them: the WebAssembly modules `basisu_module_st.wasm` (the encoder) and
`basisu_transcoder_module_st.wasm` (the transcoder) from `python/basisu_py/wasm/` at tag `v2_50`. The service runs both to write and read its KTX2 pictures
(ADR 0096); they are in the release archive and the container image under `basis/`. The 3D demo page's worker runs the transcoder, also in a published static
snapshot, where it lies in `vendor/basis/`.

The modules are not committed. `eng/vendor-basis.py` fetches them and refuses anything that does not match the SHA-256 list in `vendored-files.json` here, which
also records the commit and the source archive they were compared with.

- `LICENSE` and `NOTICE` are the project's own, unmodified (Apache-2.0; `LICENSE` is the whole text).
- `Zstandard-LICENSE` is the licence of Zstandard (BSD), which both modules contain.
- `LICENSES-BSD-3-clause.txt` and `LICENSES-MIT.txt` are the project's list of the other code it contains (tinyexr, qoi and others), in the encoder.

Keep them with any copy of the modules. The modules are run by Wasmtime, whose licence is among the package notices (`dependency-notices`).
