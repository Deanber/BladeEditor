using BladeEngine;
using BladeProject.Assets;

namespace BladeEditor.Projects;

internal sealed partial class ProjectWorkspace
{
    internal Mesh CreateSculptMesh(Mesh source)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop Play before creating an editable mesh copy.");
        var mesh = RequireProject().Assets.CreateSculptMesh(Guid.Empty, source);
        AssetsChanged?.Invoke();
        return mesh;
    }

    internal bool IsSculptMesh(Mesh mesh) => Project?.Assets.IsSculptMesh(mesh) == true;

    internal Mesh? TryLoadSculptMesh(Guid id) => Project?.Assets.TryLoadSculptMesh(id);

    internal AssetReference? TryGetSculptMeshSource(Mesh mesh) => mesh.AssetLocalId == 0
        ? Project?.Assets.TryGetSculptMeshSource(mesh.AssetId) : null;

    internal void SaveSculptMesh(Mesh mesh)
    {
        if (IsPlaying) throw new InvalidOperationException("Stop Play before saving sculpt changes.");
        RequireProject().Assets.SaveSculptMesh(mesh);
    }
}
