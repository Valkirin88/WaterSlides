using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;

public static class NightCityFloorMigration
{
    [MenuItem("Water Slides/Remove Saved Night City Floor")]
    static void Apply()
    {
        const string path = "Assets/WaterSlides/Environment/NightCityArt.asset";
        var meshes = AssetDatabase.LoadAllAssetsAtPath(path).OfType<Mesh>()
            .Where(mesh => mesh.name.StartsWith("District ")).ToArray();
        if (meshes.Length == 0) return;

        float floor = meshes.Min(mesh => mesh.bounds.min.y);
        int removed = 0;
        foreach (var mesh in meshes)
        {
            var indices = mesh.triangles;
            var positions = mesh.vertices;
            var colors = mesh.colors;
            var kept = new List<int>(indices.Length);
            for (int i = 0; i < indices.Length; i += 3)
            {
                int a = indices[i], b = indices[i + 1], c = indices[i + 2];
                Color style = colors[a];
                bool ground = Mathf.Abs(positions[a].y - floor) < .01f &&
                    Mathf.Abs(positions[b].y - floor) < .01f && Mathf.Abs(positions[c].y - floor) < .01f;
                bool road = Mathf.Approximately(style.g, .75f);
                bool carMaterial = (Mathf.Approximately(style.g, .25f) && Mathf.Approximately(style.r, .8f)) ||
                    (Mathf.Approximately(style.g, 1f) && Mathf.Approximately(style.r, .05f));
                bool car = carMaterial && positions[a].y > floor + .25f &&
                    positions[b].y > floor + .25f && positions[c].y > floor + .25f &&
                    positions[a].y < floor + 1.1f && positions[b].y < floor + 1.1f && positions[c].y < floor + 1.1f;
                if (ground || road || car) { removed++; continue; }
                kept.Add(a);
                kept.Add(b);
                kept.Add(c);
            }
            if (kept.Count == indices.Length) continue;
            mesh.SetTriangles(kept, 0, false);
            EditorUtility.SetDirty(mesh);
        }
        AssetDatabase.SaveAssets();
        System.IO.File.WriteAllText("AgentBridge/nightcity-floor-migration.txt", $"{removed} triangles removed across {meshes.Length} district meshes");
    }
}
