#if UNITY_EDITOR
using UnityEditor;
using UnityEngine;

namespace Portals.EditorTools
{
    /// <summary>Builds the shared unit mask box (Portal.BuildUnitBox) as a mesh asset that portals and prefabs reference.</summary>
    public static class PortalMaskMeshAsset
    {
        /// <summary>The package's PortalMaskBox mesh asset (found by name, so the package can live anywhere under Assets).</summary>
        public static string AssetPath
        {
            get
            {
                foreach (string guid in AssetDatabase.FindAssets("PortalMaskBox t:Mesh"))
                {
                    string path = AssetDatabase.GUIDToAssetPath(guid);
                    if (path.EndsWith("/PortalMaskBox.asset")) return path;
                }
                return "Assets/PortalMaskBox.asset";
            }
        }

        [MenuItem("Tools/Portals/Rebuild Mask Mesh")]
        public static Mesh Rebuild()
        {
            string path = AssetPath;
            var mesh = AssetDatabase.LoadAssetAtPath<Mesh>(path);
            if (mesh == null)
            {
                mesh = new Mesh();
                Portal.BuildUnitBox(mesh);
                AssetDatabase.CreateAsset(mesh, path);
            }
            else
            {
                Portal.BuildUnitBox(mesh); // in place, keeps the GUID so references stay
                EditorUtility.SetDirty(mesh);
            }
            AssetDatabase.SaveAssets();
            return mesh;
        }
    }
}
#endif
