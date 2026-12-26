using UnityEngine;

// Короткая вибрация при посадке. На Android — импульс заданной длины и силы,
// на остальных телефонах — системная вибрация (её длину задать нельзя).
public static class RideHaptics
{
#if UNITY_ANDROID && !UNITY_EDITOR
    static AndroidJavaObject s_vibrator;
    static int s_sdk;
    static bool s_ready;
#endif

    // strength 0..1
    public static void Impact(float strength)
    {
        strength = Mathf.Clamp01(strength);
        if (strength <= 0f)
            return;
#if UNITY_ANDROID && !UNITY_EDITOR
        try
        {
            if (!s_ready)
            {
                s_ready = true;
                using var version = new AndroidJavaClass("android.os.Build$VERSION");
                s_sdk = version.GetStatic<int>("SDK_INT");
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                s_vibrator = activity.Call<AndroidJavaObject>("getSystemService", "vibrator");
            }
            if (s_vibrator == null)
                return;
            long ms = (long)Mathf.Lerp(20f, 60f, strength);
            if (s_sdk >= 26)
            {
                using var effects = new AndroidJavaClass("android.os.VibrationEffect");
                using var effect = effects.CallStatic<AndroidJavaObject>("createOneShot", ms, (int)Mathf.Lerp(60f, 255f, strength));
                s_vibrator.Call("vibrate", effect);
            }
            else
                s_vibrator.Call("vibrate", ms);
        }
        catch (AndroidJavaException e)
        {
            Debug.LogWarning("RideHaptics: " + e.Message);
        }
#elif (UNITY_IOS || UNITY_ANDROID) && !UNITY_EDITOR
        Handheld.Vibrate();
#endif
    }

#if UNITY_ANDROID
    // Упоминание Handheld.Vibrate заставляет Unity добавить разрешение VIBRATE в манифест.
    [UnityEngine.Scripting.Preserve]
    static void RequestVibratePermission() => Handheld.Vibrate();
#endif
}
