using System.IO;
using System.Text;
using BladeEngine;

namespace BladeEditor.Projects;

// Keep this helper independently distributable when an older project retains
// a customized material-asset or Inspector template group.
internal sealed partial class AssetCatalog
{
    internal string SaveShader(Guid id, string definition)
    {
        RequireWritable(); var asset = Require(id);
        if (asset.Kind != AssetKind.Shader) throw new InvalidOperationException("Select a shader asset.");
        string shaderLab = Shader.Parse(definition, asset.FullPath).ToShaderLab();
        ProjectFiles.Write(asset.FullPath, stream =>
        {
            using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true);
            writer.Write(shaderLab);
        }, overwrite: true);
        return shaderLab;
    }
}
