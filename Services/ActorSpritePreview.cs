using OpenTK.Mathematics;
using Sm64DecompLevelViewer.Models;

namespace Sm64DecompLevelViewer.Services;

public static class ActorSpritePreview
{
    // A viewer convenience for flat decal sprites, including unused assets with no
    // behavior script to supply BILLBOARD(). Do not change their source geometry.
    public static bool IsFlatSprite(VisualMesh mesh) => mesh.Vertices.Count >= 3 && !mesh.HasBillboards &&
        mesh.Triangles.Count > 0 && mesh.Triangles.All(t => t.DecalTexture) &&
        mesh.Vertices.All(v => v.Z == mesh.Vertices[0].Z) &&
        mesh.Vertices.Max(v => v.X) > mesh.Vertices.Min(v => v.X) &&
        mesh.Vertices.Max(v => v.Y) > mesh.Vertices.Min(v => v.Y);

    public static void FaceCamera(VisualMesh mesh)
    {
        if (!IsFlatSprite(mesh)) return;
        var anchor = new Vector3((mesh.Vertices.Min(v => v.X) + mesh.Vertices.Max(v => v.X)) / 2f,
            mesh.Vertices.Min(v => v.Y), mesh.Vertices[0].Z);
        var billboard = new GeoBillboard { RestWorldMatrix = Matrix4.CreateTranslation(anchor) };
        foreach (var vertex in mesh.Vertices)
        {
            vertex.Billboard = billboard;
            vertex.BillboardPosition = new Vector3(vertex.RestX, vertex.RestY, vertex.RestZ) - anchor;
        }
        foreach (var instance in mesh.DisplayListInstances) instance.Billboard = billboard;
    }
}
