using System;
using UnityEngine;
using VrCommand.Simulation;

namespace VrCommand.Unity
{
    [Serializable] public sealed class FieldPropDefinition
    { public string assetSet, units, origin, detail; public FieldPropMesh[] props; }
    [Serializable] public sealed class FieldPropMesh
    { public string kind; public float[] positions, normals, colors, uv; public int[] triangles; }

    // Original, fixed geometry shared byte-for-byte with the replay viewer's
    // generated data. Visual meshes never become authoritative colliders.
    public sealed class FieldPropModels : IDisposable
    {
        private readonly Mesh[] meshes = new Mesh[2];
        private Material material;
        private Texture2D detail;
        public static FieldPropDefinition Read(string profile = WorldAssetSets.RefinedFieldProps)
        {
            if (profile != WorldAssetSets.RefinedFieldProps && profile != WorldAssetSets.FieldProps) throw new ArgumentException("Unknown prop profile.");
            var asset = Resources.Load<TextAsset>("VrCommand/" + profile);
            if (asset == null) throw new InvalidOperationException("Field prop geometry is missing.");
            var data = JsonUtility.FromJson<FieldPropDefinition>(asset.text);
            if (data == null || data.assetSet != profile || data.units != "metres" || data.origin != "feet"
                || data.props == null || data.props.Length != 2 || data.props[0].kind != "Sandbag" || data.props[1].kind != "Barrel")
                throw new InvalidOperationException("Unsupported field prop geometry.");
            return data;
        }
        public FieldPropModels()
        {
            try
            {
                var data = Read();
                for (var i = 0; i < 2; i++) meshes[i] = BuildMesh(data.props[i], data.assetSet);
                var shader = Resources.Load<Shader>("VrCommand/FieldProps");
                if (shader == null) throw new InvalidOperationException("Field prop shader is missing.");
                material = new Material(shader) { name = data.assetSet, enableInstancing = true };
                var pixels = Convert.FromBase64String(data.detail);
                if (pixels.Length != 256 * 128 * 4) throw new ArgumentException("Invalid field prop atlas.");
                detail = new Texture2D(256, 128, TextureFormat.RGBA32, true, true) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Trilinear };
                detail.LoadRawTextureData(pixels);
                detail.Apply(true, true);
                material.SetTexture("_BaseMap", detail);
                material.EnableKeyword("FIELD_PROP_DETAIL");
            }
            catch { Dispose(); throw; }
        }
        public static Mesh BuildMesh(FieldPropMesh source, string assetSet = WorldAssetSets.FieldProps)
        {
            if (source == null || source.positions == null || source.positions.Length == 0 || source.positions.Length % 3 != 0
                || source.positions.Length > 6000 || source.normals == null || source.normals.Length != source.positions.Length
                || source.colors == null || source.colors.Length != source.positions.Length / 3 * 4
                || source.triangles == null || source.triangles.Length == 0 || source.triangles.Length % 3 != 0 || source.triangles.Length > 1800)
                throw new ArgumentException("Invalid field prop mesh arrays.");
            var count = source.positions.Length / 3; var positions = new Vector3[count]; var normals = new Vector3[count]; var colors = new Color[count];
            for (var i = 0; i < count; i++)
            {
                positions[i] = new Vector3(source.positions[i * 3], source.positions[i * 3 + 1], source.positions[i * 3 + 2]);
                normals[i] = new Vector3(source.normals[i * 3], source.normals[i * 3 + 1], source.normals[i * 3 + 2]);
                colors[i] = new Color(source.colors[i * 4], source.colors[i * 4 + 1], source.colors[i * 4 + 2], source.colors[i * 4 + 3]);
                if (!float.IsFinite(positions[i].sqrMagnitude) || positions[i].sqrMagnitude > 9 || !float.IsFinite(normals[i].sqrMagnitude)
                    || Mathf.Abs(normals[i].magnitude - 1) > .001f || !ValidColor(colors[i])) throw new ArgumentException("Invalid field prop vertex.");
            }
            foreach (var index in source.triangles) if (index < 0 || index >= count) throw new ArgumentException("Invalid field prop triangle.");
            var mesh = new Mesh { name = source.kind + " / " + assetSet, vertices = positions, normals = normals, colors = colors, triangles = source.triangles };
            if (source.uv != null && source.uv.Length > 0)
            {
                if (source.uv.Length != count * 2) { Release(mesh); throw new ArgumentException("Invalid field prop UV count."); }
                var uv = new Vector2[count];
                for (var i = 0; i < count; i++) uv[i] = new Vector2(source.uv[2*i], source.uv[2*i+1]);
                mesh.uv = uv;
            }
            mesh.RecalculateBounds(); return mesh;
        }
        private static bool ValidColor(Color value) => float.IsFinite(value.r) && float.IsFinite(value.g) && float.IsFinite(value.b)
            && value.r >= 0 && value.r <= 1 && value.g >= 0 && value.g <= 1 && value.b >= 0 && value.b <= 1 && value.a == 1;
        public GameObject Create(bool barrel)
        {
            var root = new GameObject(barrel ? "Fuel Drum / " + material.name : "Sandbag Wall / " + material.name);
            root.AddComponent<MeshFilter>().sharedMesh = meshes[barrel ? 1 : 0];
            root.AddComponent<MeshRenderer>().sharedMaterial = material;
            return root;
        }
        public void Dispose()
        {
            foreach (var mesh in meshes) Release(mesh);
            Release(material); material = null;
            Release(detail); detail = null;
        }
        private static void Release(UnityEngine.Object value)
        { if (value == null) return; if (Application.isPlaying) UnityEngine.Object.Destroy(value); else UnityEngine.Object.DestroyImmediate(value); }
    }
}
