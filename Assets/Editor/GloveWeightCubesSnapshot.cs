using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Renders the weight-cube row on the tray to PNGs (whole row + close-up of the labels), seen from roughly where the user's
/// eyes are, to check the labels without the headset. Batch mode:
///   Unity -batchmode -quit -projectPath . -executeMethod GloveWeightCubesSnapshot.Shoot -snapshotDir D:/claude_tmp
/// </summary>
public static class GloveWeightCubesSnapshot
{
    public static void Shoot()
    {
        string dir = "D:/claude_tmp";
        var args = System.Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length - 1; i++) if (args[i] == "-snapshotDir") dir = args[i + 1];
        string report;
        try
        {
            var scene = EditorSceneManager.OpenScene("Assets/Scenes/SampleScene.unity");
            // Only the tray and the cubes (the hands, rig and UI sit around the origin in Edit mode); the scene is not saved
            foreach (var r in scene.GetRootGameObjects())
                if (!(r.name.StartsWith("WeightCube_") || r.name == "PhysicsCube" || r.name == "SoftCube" ||
                      r.name == "SquishyBall_WorldHome" || r.name == "Directional Light"))
                    r.SetActive(false);
            Transform area = GameObject.Find("PhysicsArea").transform;
            Transform reference = GameObject.Find("PhysicsCube_Home").transform;
            // The head sits 15 cm above and 35 cm behind the placement origin (PhysicsArea's parent)
            Transform root = area.parent;
            Vector3 eye = root.TransformPoint(new Vector3(0.05f, 0.15f, -0.35f));
            Render(eye, reference.position, 70f, $"{dir}/weightcubes_row.png");
            Render(Vector3.Lerp(eye, reference.position, 0.6f), reference.position + root.forward * -0.02f, 40f, $"{dir}/weightcubes_labels.png");
            report = "ok";
        }
        catch (System.Exception e) { report = "LOI: " + e; }
        Debug.Log("[GloveWeightCubesSnapshot] " + report);
        if (Application.isBatchMode) EditorApplication.Exit(report.StartsWith("LOI") ? 1 : 0);
    }

    private static void Render(Vector3 from, Vector3 at, float fov, string path)
    {
        var go = new GameObject("SnapshotCam");
        var cam = go.AddComponent<Camera>();
        cam.transform.position = from;
        cam.transform.LookAt(at);
        cam.fieldOfView = fov;
        cam.nearClipPlane = 0.01f;
        cam.clearFlags = CameraClearFlags.SolidColor;
        cam.backgroundColor = new Color(0.35f, 0.35f, 0.38f);
        var rt = new RenderTexture(1600, 900, 24);
        cam.targetTexture = rt;
        cam.Render();
        RenderTexture.active = rt;
        var tex = new Texture2D(rt.width, rt.height, TextureFormat.RGB24, false);
        tex.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
        tex.Apply();
        System.IO.File.WriteAllBytes(path, tex.EncodeToPNG());
        RenderTexture.active = null;
        cam.targetTexture = null;
        Object.DestroyImmediate(rt);
        Object.DestroyImmediate(go);
    }
}
