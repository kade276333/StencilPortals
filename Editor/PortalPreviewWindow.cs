using Portals;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;

/// <summary>
/// Tools/Portals/Preview From Scene View: renders the Scene view's viewpoint through a temporary game camera (so
/// portal views are drawn, which the Scene view camera skips) and shows it in a window. Nothing is saved to disk.
/// </summary>
public class PortalPreviewWindow : EditorWindow
{
    [System.NonSerialized] RenderTexture rt; // GPU-only; lost on script reload, so the window re-renders itself
    string info = "";

    [MenuItem("Tools/Portals/Preview From Scene View")]
    static void Open()
    {
        var w = GetWindow<PortalPreviewWindow>("Portal Preview");
        w.Render();
    }

    void OnGUI()
    {
        using (new EditorGUILayout.HorizontalScope(EditorStyles.toolbar))
        {
            if (GUILayout.Button("Re-render", EditorStyles.toolbarButton, GUILayout.Width(80))) Render();
            GUILayout.Label(info, EditorStyles.miniLabel);
        }
        if (Event.current.type == EventType.Layout && (rt == null || !rt.IsCreated())) Render();
        if (rt == null) return;
        Rect area = GUILayoutUtility.GetRect(1f, 1f, GUILayout.ExpandWidth(true), GUILayout.ExpandHeight(true));
        EditorGUI.DrawPreviewTexture(area, rt, null, ScaleMode.ScaleToFit);
    }

    void Render()
    {
        SceneView sv = SceneView.lastActiveSceneView;
        if (sv == null || sv.camera == null) { info = "No Scene view open."; Repaint(); return; }
        Camera src = sv.camera;

        int w = Mathf.Clamp(src.pixelWidth, 64, 1920);
        int h = Mathf.Clamp(src.pixelHeight, 64, 1080);
        if (rt == null || rt.width != w || rt.height != h)
        {
            ReleaseRT();
            var desc = new RenderTextureDescriptor(w, h, RenderTextureFormat.ARGB32, 24)
            {
                depthStencilFormat = GraphicsFormat.D24_UNorm_S8_UInt, // portals need stencil
                msaaSamples = 1,
                sRGB = true,
            };
            rt = new RenderTexture(desc) { name = "PortalPreview", hideFlags = HideFlags.HideAndDontSave };
        }

        var go = new GameObject("PortalPreviewCamera") { hideFlags = HideFlags.HideAndDontSave };
        PortalSystem sys = PortalSystem.Instance;
        Camera prevTarget = sys != null ? sys.renderCamera : null;
        try
        {
            go.transform.SetPositionAndRotation(src.transform.position, src.transform.rotation);
            var cam = go.AddComponent<Camera>();
            cam.enabled = false;
            cam.CopyFrom(src);
            cam.cameraType = CameraType.Game; // PortalSystem only draws views for a game camera
            cam.targetTexture = rt;
            if (sys != null) sys.renderCamera = cam; // make it the portal render target for this one render
            cam.Render();
            int views = sys != null ? sys.LastViewCount : -1;
            info = $"{w}x{h}  fov {src.fieldOfView:0.#}  portal views {views}" + (sys == null ? "  (no PortalSystem in scene)" : "");
        }
        finally
        {
            if (sys != null) sys.renderCamera = prevTarget;
            DestroyImmediate(go);
        }
        Repaint();
    }

    void ReleaseRT()
    {
        if (rt == null) return;
        rt.Release();
        DestroyImmediate(rt);
        rt = null;
    }

    void OnDisable() => ReleaseRT();
}
