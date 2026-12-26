using System.IO;
using UnityEditor;
using UnityEngine;

[InitializeOnLoad]
public static class NightCityUnifiedCheck
{
    static NightCityUnifiedCheck()
    {
        EditorApplication.playModeStateChanged += state =>
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
                Capture();
        };
    }

    static void Capture()
    {
        var sky = RenderSettings.skybox;
        if (!sky || !sky.HasProperty("_CityOverhead") || !sky.GetTexture("_CityOverhead"))
            return;

        var cameraObject = new GameObject("Temporary sky check camera", typeof(Camera));
        var camera = cameraObject.GetComponent<Camera>();
        camera.enabled = false;
        camera.clearFlags = CameraClearFlags.Skybox;
        camera.cullingMask = 0;
        camera.fieldOfView = 55;
        var target = new RenderTexture(768, 768, 24);
        var image = new Texture2D(768, 768, TextureFormat.RGB24, false);
        var previous = RenderTexture.active;
        camera.targetTexture = target;
        try
        {
            foreach (int pitch in new[] { 35, 60, 90 })
            {
                camera.transform.rotation = Quaternion.Euler(pitch, 22, 0);
                camera.Render();
                RenderTexture.active = target;
                image.ReadPixels(new Rect(0, 0, 768, 768), 0, 0);
                File.WriteAllBytes($"AgentBridge/nightcity-unified-{pitch}.png", image.EncodeToPNG());
            }
        }
        finally
        {
            RenderTexture.active = previous;
            Object.DestroyImmediate(cameraObject);
            Object.DestroyImmediate(target);
            Object.DestroyImmediate(image);
        }
    }
}
