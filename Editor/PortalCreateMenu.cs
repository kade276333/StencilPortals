using UnityEditor;
using UnityEngine;

namespace Portals.EditorTools
{
    /// <summary>GameObject/Portals menu: a linked portal pair (and a PortalSystem if the scene has none).</summary>
    public static class PortalCreateMenu
    {
        [MenuItem("GameObject/Portals/Portal Pair", false, 10)]
        static void CreatePair(MenuCommand cmd)
        {
            int maskLayer = LayerMask.NameToLayer(Portal.MaskLayerName);
            if (maskLayer < 0)
            {
                EditorUtility.DisplayDialog("Portals",
                    "Add a layer named \"" + Portal.MaskLayerName + "\" (Project Settings > Tags and Layers) first. See the README.", "OK");
                return;
            }

            if (Object.FindFirstObjectByType<PortalSystem>() == null)
            {
                var sys = new GameObject("PortalSystem", typeof(PortalSystem));
                Undo.RegisterCreatedObjectUndo(sys, "Create PortalSystem");
            }

            var root = new GameObject("Portal Pair");
            GameObjectUtility.SetParentAndAlign(root, cmd.context as GameObject);
            Undo.RegisterCreatedObjectUndo(root, "Create Portal Pair");

            Mesh box = AssetDatabase.LoadAssetAtPath<Mesh>(PortalMaskMeshAsset.AssetPath);
            if (box == null) box = PortalMaskMeshAsset.Rebuild();

            Portal a = Make(root.transform, "Portal A", new Vector3(-2f, 1.1f, 0f), 1, box, maskLayer);
            Portal b = Make(root.transform, "Portal B", new Vector3(2f, 1.1f, 0f), 2, box, maskLayer);
            a.partner = b;
            b.partner = a;
            Selection.activeGameObject = root;
        }

        static Portal Make(Transform parent, string name, Vector3 localPos, int stencilRef, Mesh box, int maskLayer)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = localPos;

            var mask = new GameObject("Mask") { layer = maskLayer };
            mask.transform.SetParent(go.transform, false);
            mask.AddComponent<MeshFilter>().sharedMesh = box;
            var mr = mask.AddComponent<MeshRenderer>();
            mr.sharedMaterial = FindMaskMaterial(stencilRef);
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;

            var p = go.AddComponent<Portal>();
            p.maskRenderer = mr;
            p.stencilRef = stencilRef;
            p.SyncMaskTransform();
            return p;
        }

        static Material FindMaskMaterial(int stencilRef)
        {
            string want = "PortalMask_" + stencilRef;
            foreach (string guid in AssetDatabase.FindAssets(want + " t:Material"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (System.IO.Path.GetFileNameWithoutExtension(path) == want) return AssetDatabase.LoadAssetAtPath<Material>(path);
            }
            Debug.LogWarning("Portals: material " + want + " not found; assign it on the Mask renderer.");
            return null;
        }
    }
}
