# Jolt for Web Player

The editor embeds the single-threaded `dist/jolt-physics.wasm-compat.js` from [jolt-physics 1.1.2](https://www.npmjs.com/package/jolt-physics/v/1.1.2) as a gzip resource. The uncompressed source SHA-256 is `C2555FA7FDC09AB079F8CDBE6FAF8F2A2FEA0C7FA8D078FC486101AEA6E06B7E`. The included MIT license ships alongside `jolt.js` in each build that uses physics.

To update, obtain the pinned tarball with `npm pack jolt-physics@1.1.2 --ignore-scripts`, verify the registry integrity, then gzip the original UTF-8 file without transcoding and copy its LICENSE. The editor adapts the module export and import URL in WebPlayback.WriteJolt when writing a classic script for offline use. Verify the local WebAssembly payload, body creation and collision tests after changing versions.
