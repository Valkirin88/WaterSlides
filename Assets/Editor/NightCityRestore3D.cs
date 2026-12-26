using System.Linq;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

public static class NightCityRestore3D
{
    [MenuItem("Water Slides/Restore Following 3D City")]
    static void Apply()
    {
        if (EditorApplication.isPlaying) return;
        var scene = EditorSceneManager.OpenScene("Assets/Scenes/NightCity.unity");
        var city = scene.GetRootGameObjects().First(r => r.name == "Night City | Glass District");
        city.SetActive(true);
        var follow = city.GetComponent<NightCityFollow>() ?? city.AddComponent<NightCityFollow>();
        follow.Target = Object.FindFirstObjectByType<PlayerView>().transform;
        follow.RoofClearance = 100f;
        RenderSettings.skybox.SetFloat("_PanoramaWeight", 0f);
        var path = "Assets/WaterSlides/Environment/NightCityDistant.jpg";
        var importer = (TextureImporter)AssetImporter.GetAtPath(path);
        if (importer != null)
        {
            importer.maxTextureSize = 4096;
            importer.wrapModeU = TextureWrapMode.Repeat;
            importer.wrapModeV = TextureWrapMode.Clamp;
            importer.SaveAndReimport();
        }
        RenderSettings.skybox.SetTexture("_DistantCity", AssetDatabase.LoadAssetAtPath<Texture2D>(path));
        RenderSettings.skybox.SetFloat("_DistantWeight", 1f);
        RenderSettings.skybox.SetTexture("_CityOverhead", AssetDatabase.LoadAssetAtPath<Texture2D>("Assets/WaterSlides/Environment/NightCityOverhead.png"));
        EditorUtility.SetDirty(RenderSettings.skybox);
        AssetDatabase.SaveAssets();
        EditorSceneManager.MarkSceneDirty(scene);
        EditorSceneManager.SaveScene(scene);
    }
}
