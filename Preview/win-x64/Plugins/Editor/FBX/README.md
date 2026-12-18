# FBX mesh importer plugin

This Editor plugin uses the OpenFBX parser, isolated in `BladeFbxImporter.dll`. It has no dependency on World, Rendering, .NET or the Editor host. The host discovers `BladeFbx.meshimporter.json` and loads the versioned C ABI in `BladeFbxImporter.h`; importer-specific code stays behind this boundary. The plugin is not part of the Player SDK or either engine DLL.

The implementation vendors the [official OpenFBX sources](https://github.com/nem0/OpenFBX/tree/d67c649ee720d85e45507e547b669e37a1cce9e6) at commit `d67c649ee720d85e45507e547b669e37a1cce9e6`, with its bundled libdeflate 1.18. The desktop `OpenFBX.dll` supplied during development had no accompanying version, header or license metadata; its SHA256 was `6E36AE76F8204BCAAE7C1CA70B3550ABE8920C8A7CA40D6E20BCA5AD41BA1BE3`. It remains untouched. Rebuilding the official source gives this wrapper a verifiable ABI instead of guessing that binary's interfaces. MIT notices for both dependencies ship in `licenses` beside the plugin.

ASCII and binary FBX geometry is loaded through OpenFBX. Each mesh node and material partition becomes one static mesh subasset. Vertices use the engine's position XYZ / UV layout; UV V is flipped to its top-down convention. Scene axes are mapped to +X right, +Y up and +Z forward, using FBX `UnitScaleFactor` to produce meters. Node hierarchy transforms and mesh-only geometric transforms are baked into vertex positions. Negative determinants reverse triangle winding. Polygon triangulation uses OpenFBX's triangulator, including its scratch-buffer path for large concave faces.

This imports the model's base static geometry. Materials identify partitions. When present, authored per-corner normals use the inverse transpose of the baked transform and tangent directions use the forward transform. Tangent handedness follows the increasing-V direction after the UV conversion. Meshes without these streams use the renderer's generated basis. Animation curves, skinning and blend shapes are ignored. OpenFBX evaluates the stored node transform hierarchy and determines support for advanced FBX transform inheritance.

The optional hierarchy entry point exports node-local geometry, parent IDs, skin bind matrices and weights, and single-layer animation stacks sampled at 30 Hz. Static mesh callers continue to use `BladeFbx_Import`. The hierarchy importer retains up to four normalized influences per vertex and supports linear animation sampling.

Stable keys are `node/<FBX node ID>/geometry/<FBX geometry ID>/material/<slot>`. They survive repeated imports of the same source even when mesh display names collide. DCC exporters may replace IDs when re-exporting: a missing prior key must remain unresolved for explicit user reassignment, never silently select a different mesh by array index. No source path or scene pointer is embedded in a key.

The C ABI returns immutable borrowed strings and arrays owned by the returned scene. Callers copy them before `BladeFbx_Free(scene)` or unloading the DLL. The 48-byte x64 `BladeFbxMesh` retains `vertexCount * 5` position/UV floats. The optional `BladeFbx_GetMeshAttributes` export supplies `vertexCount * 3` normal floats and `vertexCount * 4` tangent floats when available. Older hosts can keep using `BladeFbx_GetMesh`. Failure returns null or zero with a thread-local diagnostic from `BladeFbx_GetLastError()`.

Build the engine's `BladeEditorPlugins` target, including when `BLADE_BUILD_EDITOR=OFF`. Artifacts go to the native output's `Plugins/Editor/FBX` folder and are distributed with the Editor. The plugin can also be built independently:

```powershell
cmake -S thirdParty/FBX -B out/fbx-import-check -G "Visual Studio 17 2022" -A x64 -DBUILD_TESTING=ON
cmake --build out/fbx-import-check --config Release --target BladeEditorPlugins BladeFbxImporterTests
ctest --test-dir out/fbx-import-check -C Release --output-on-failure
```

`Tests/Plugins/Fixtures/StaticMesh.fbx` is a project-owned ASCII fixture covering material partitions, hierarchy, nonuniform scaling, geometry translation/scaling, unit/axis conversion, winding, UVs and stable identities. The native test executable accepts an optional external FBX path to validate binary or other real assets without copying them into the repository.
