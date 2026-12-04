using UnityEngine;

/// <summary>
/// Optional. Put on the root of an area whose objects sit on a layer that only its own lights hit (see
/// LayerIsolatedBake, run by Tools/Portals/Bake Portal Lighting). That area's bake then uses this sky for its ambient
/// light instead of the scene's skybox, e.g. a valley under its own dome sky. Does nothing at runtime.
/// </summary>
public class IsolatedBakeSky : MonoBehaviour
{
    [Tooltip("Cubemap used as the sky (ambient) when baking this area.")]
    public Cubemap sky;
    [Tooltip("Ambient intensity multiplier for this area's bake.")]
    public float intensity = 1f;
    [Tooltip("Tint applied to the sky.")]
    public Color tint = Color.white;
}
