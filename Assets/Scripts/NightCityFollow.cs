using UnityEngine;

// Keep the existing 3D district below the rider, including during free fall.
[DefaultExecutionOrder(10000)]
public sealed class NightCityFollow : MonoBehaviour
{
    public Transform Target;
    public float RoofClearance = 100f;
    Vector3 offset;
    bool initialized;

    void LateUpdate()
    {
        if (!Target) return;
        if (!initialized)
        {
            float roof = float.NegativeInfinity;
            foreach (var renderer in GetComponentsInChildren<Renderer>())
                roof = Mathf.Max(roof, renderer.bounds.max.y);
            if (float.IsNegativeInfinity(roof)) return;
            offset = transform.position - Target.position;
            offset.y = transform.position.y - roof - RoofClearance;
            initialized = true;
        }
        transform.position = Target.position + offset;
    }
}
