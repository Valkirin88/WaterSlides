using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

// Создаёт в открытой сцене объект «Ride Audio» с источниками звука и настроенным
// RideAudio. Повторный запуск ничего не дублирует.
public static class RideAudioSetup
{
    const string ObjectName = "Ride Audio";
    const string Sounds = "Assets/SUIMONO - WATER SYSTEM 2/SOUNDS/";
    const string DemoSounds = "Assets/SUIMONO - WATER SYSTEM 2/_DEMO/SOUNDS/";

    [MenuItem("Water Slides/Setup Ride Audio")]
    public static void Setup()
    {
        if (Application.isPlaying)
            return;
        var existing = Object.FindFirstObjectByType<RideAudio>(FindObjectsInactive.Include);
        var go = existing != null ? existing.gameObject : new GameObject(ObjectName);
        var audio = existing != null ? existing : go.AddComponent<RideAudio>();

        var so = new SerializedObject(audio);
        so.FindProperty("_player").objectReferenceValue = Object.FindFirstObjectByType<PlayerView>(FindObjectsInactive.Include);
        so.FindProperty("_water").objectReferenceValue = Source(go.transform, "Water", Load(DemoSounds + "sfx_river.wav"), true);
        so.FindProperty("_wind").objectReferenceValue = Source(go.transform, "Wind", Load(DemoSounds + "sfx_wind_high.wav"), true);
        so.FindProperty("_impact").objectReferenceValue = Source(go.transform, "Impact", null, false);
        so.FindProperty("_hardLandingClip").objectReferenceValue = Load(Sounds + "water_bigsplash.wav");
        var clips = so.FindProperty("_landingClips");
        clips.arraySize = 3;
        for (int i = 0; i < 3; i++)
            clips.GetArrayElementAtIndex(i).objectReferenceValue = Load(Sounds + $"water_splash0{i + 1}.wav");
        so.ApplyModifiedPropertiesWithoutUndo();

        EditorSceneManager.MarkSceneDirty(go.scene);
        EditorSceneManager.SaveScene(go.scene);
        Debug.Log($"Water Slides: звук езды настроен в сцене {go.scene.name}.");
    }

    static AudioClip Load(string path)
    {
        var clip = AssetDatabase.LoadAssetAtPath<AudioClip>(path);
        if (clip == null)
            Debug.LogError("Water Slides: не найден звук " + path);
        return clip;
    }

    static AudioSource Source(Transform parent, string name, AudioClip clip, bool loop)
    {
        var child = parent.Find(name);
        if (child == null)
        {
            child = new GameObject(name).transform;
            child.SetParent(parent, false);
        }
        if (!child.TryGetComponent<AudioSource>(out var source))
            source = child.gameObject.AddComponent<AudioSource>();
        source.clip = clip;
        source.loop = loop;
        source.playOnAwake = loop;
        source.volume = loop ? 0f : 1f;
        source.spatialBlend = 0f;
        source.dopplerLevel = 0f;
        return source;
    }
}
