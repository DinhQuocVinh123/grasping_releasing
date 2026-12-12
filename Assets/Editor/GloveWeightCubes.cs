using TMPro;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Adds six cubes of different WEIGHT to the tray, next to the PhysicsCube, which becomes the 1 N reference. All stand in
/// ONE row, 9 cm apart (so a pinch on one cube does not bump its neighbours), on a tray lengthened to fit, left to right:
///   0.25 N, 0.5 N, 0.75 N, 1 N (PhysicsCube), 1.5 N, 2 N, 3 N, SoftCube
/// The squeezable ball (SquishyBall) is switched off.
/// Every cube is a copy of PhysicsCube (same 3.5 cm size, grab, throw and haptics set-up); only the Rigidbody mass
/// (weight / g) and the colour change: paler = lighter, darker = heavier. A small label "x N" lies on the tray in front
/// of each home slot. HapticRenderer renders the weight of a held cube on the fingers (Render Weight).
/// Running it again only re-applies the settings. Menu, or batch mode:
///   Unity -batchmode -quit -projectPath . -executeMethod GloveWeightCubes.Add
/// </summary>
public static class GloveWeightCubes
{
    private const string ScenePath = "Assets/Scenes/SampleScene.unity";
    private const string MaterialDir = "Assets/Materials/WeightCubes";

    private struct Spec
    {
        public float newton;
        public Color color;
        public Spec(float newton, Color color) { this.newton = newton; this.color = color; }
    }

    private static readonly Spec[] Cubes =
    {
        new Spec(0.25f, new Color(1.00f, 0.88f, 0.70f)),
        new Spec(0.50f, new Color(1.00f, 0.80f, 0.52f)),
        new Spec(0.75f, new Color(1.00f, 0.71f, 0.33f)),
        new Spec(1.50f, new Color(0.85f, 0.45f, 0.08f)),
        new Spec(2.00f, new Color(0.68f, 0.32f, 0.05f)),
        new Spec(3.00f, new Color(0.48f, 0.20f, 0.03f)),
    };

    // ONE row across the tray, in PhysicsArea's local space, left to right:
    //   0.25 N, 0.5 N, 0.75 N, 1 N (PhysicsCube), 1.5 N, 2 N, 3 N, then the SoftCube.
    // Pitch 9 cm between centres -> 5.5 cm free between two 3.5 cm cubes, room for the fingers on either side.
    private const float Pitch = 0.09f;
    private const float RowCenterX = -0.09f;   // PhysicsArea sits 14 cm right of the placement origin, which is 5 cm left of the head -> -0.09 = straight ahead
    private const float RowZ = 0f;
    private const float TrayMargin = 0.035f;   // tray edge beyond the outermost cube faces (m)
    private const float TrayDepth = 0.14f;     // m, front to back
    private const float TrayCenterZ = -0.01f;  // a little toward the user: the labels lie in front of the cubes

    private static float SlotX(int slot, int count) => RowCenterX + (slot - 0.5f * (count - 1)) * Pitch;

    private const float LabelHeight = 0.009f;   // m, text cap height on the tray
    private const float LabelInFront = 0.034f;  // m, label centre in front of the cube centre (cube half size 1.75 cm)
    private const float LabelTiltDeg = 50f;     // 90 = lying flat on the tray, 0 = standing up facing the user

    [MenuItem("Glove/Add weight cubes to the tray")]
    public static void Add()
    {
        string report;
        try
        {
            var scene = EditorSceneManager.OpenScene(ScenePath);
            GameObject cube = Find("PhysicsCube"), cubeHome = Find("PhysicsCube_Home");
            if (cube == null || cubeHome == null) throw new System.Exception("PhysicsCube / PhysicsCube_Home not found");
            Transform area = cubeHome.transform.parent;
            float g = Physics.gravity.magnitude;
            float restY = cubeHome.transform.localPosition.y;   // centre height of a 3.5 cm cube resting on the tray
            float half = 0.5f * cube.transform.localScale.y;

            // Row order: the light cubes, the 1 N reference, the heavy cubes, the soft cube
            const int count = 8;
            int refSlot = 3;
            GameObject soft = Find("SoftCube"), softHome = Find("SoftCube_Home");

            // The reference: exactly 1 N
            cube.GetComponent<Rigidbody>().mass = 1f / g;
            EditorUtility.SetDirty(cube.GetComponent<Rigidbody>());
            cubeHome.transform.localPosition = new Vector3(SlotX(refSlot, count), restY, RowZ);
            cube.transform.SetPositionAndRotation(cubeHome.transform.position, cubeHome.transform.rotation);
            Label("WeightLabel_1N", "1 N", area, cubeHome.transform.localPosition, half);

            if (soft != null && softHome != null)
            {
                Vector3 sp = softHome.transform.localPosition;
                softHome.transform.localPosition = new Vector3(SlotX(count - 1, count), sp.y, RowZ);
                soft.transform.SetPositionAndRotation(softHome.transform.position, softHome.transform.rotation);
            }

            // Tray: long enough for the whole row
            GameObject tray = Find("PhysicsTray");
            if (tray != null)
            {
                float left = SlotX(0, count) - half, right = SlotX(count - 1, count) + 0.02f; // soft cube is 4 cm
                Vector3 tp = tray.transform.localPosition, ts = tray.transform.localScale;
                tray.transform.localPosition = new Vector3(0.5f * (left + right), tp.y, TrayCenterZ);
                tray.transform.localScale = new Vector3(right - left + 2f * TrayMargin, ts.y, TrayDepth);
            }

            // The squeezable ball: off for now (SetActive(true) on SquishyBall brings it back)
            GameObject ball = Find("SquishyBall");
            if (ball != null) ball.SetActive(false);

            var placer = Object.FindAnyObjectByType<PlaceInFrontOfHead>(FindObjectsInactive.Include);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < Cubes.Length; i++)
            {
                var spec = Cubes[i];
                int slot = i < refSlot ? i : i + 1;
                string tag = Name(spec.newton);
                GameObject home = Find($"WeightCube_{tag}_Home");
                if (home == null)
                {
                    home = new GameObject($"WeightCube_{tag}_Home");
                    home.transform.SetParent(area, false);
                }
                home.transform.localPosition = new Vector3(SlotX(slot, count), restY, RowZ);
                home.transform.localRotation = cubeHome.transform.localRotation;

                GameObject c = Find($"WeightCube_{tag}");
                if (c == null)
                {
                    c = Object.Instantiate(cube, cube.transform.parent);
                    c.name = $"WeightCube_{tag}";
                }
                c.transform.localScale = cube.transform.localScale;
                c.transform.SetPositionAndRotation(home.transform.position, home.transform.rotation);

                var rb = c.GetComponent<Rigidbody>();
                rb.mass = spec.newton / g;
                EditorUtility.SetDirty(rb);

                var grab = c.GetComponent<PhysicsPinchGrabbable>();
                var so = new SerializedObject(grab);
                so.FindProperty("_home").objectReferenceValue = home.transform;
                so.ApplyModifiedPropertiesWithoutUndo();

                c.GetComponent<MeshRenderer>().sharedMaterial = ColourMaterial(cube.GetComponent<MeshRenderer>().sharedMaterial, tag, spec.color);
                Label($"WeightLabel_{tag}", Text(spec.newton), area, home.transform.localPosition, half);
                AddSnapBody(placer, grab);
                sb.Append($" {tag}={rb.mass * 1000f:F1}g");
            }

            EditorSceneManager.MarkSceneDirty(scene);
            EditorSceneManager.SaveScene(scene);
            AssetDatabase.SaveAssets();
            report = $"weight cubes ok:{sb} | reference {1000f / g:F1}g | placer {(placer != null)} | row x {SlotX(0, count):F3}..{SlotX(count - 1, count):F3}" +
                     $" | tray {(tray != null ? tray.transform.localScale.ToString("F3") : "none")} | ball {(ball != null ? "off" : "not found")}";
        }
        catch (System.Exception e) { report = "LOI: " + e; }
        Debug.Log("[GloveWeightCubes] " + report);
        if (Application.isBatchMode) EditorApplication.Exit(report.StartsWith("LOI") ? 1 : 0);
    }

    private static string Name(float newton) => newton.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "N";
    private static string Text(float newton) => newton.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + " N";

    private static Material ColourMaterial(Material source, string tag, Color color)
    {
        if (!AssetDatabase.IsValidFolder(MaterialDir)) AssetDatabase.CreateFolder("Assets/Materials", "WeightCubes");
        string path = $"{MaterialDir}/WeightCube_{tag}.mat";
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            mat = new Material(source) { name = $"WeightCube_{tag}" };
            AssetDatabase.CreateAsset(mat, path);
        }
        if (mat.HasProperty("_BaseColor")) mat.SetColor("_BaseColor", color);
        if (mat.HasProperty("_Color")) mat.SetColor("_Color", color);
        EditorUtility.SetDirty(mat);
        return mat;
    }

    /// <summary>White text with a dark outline (readable over passthrough and the translucent tray), lying tilted on the tray in
    /// front of the slot. No collider: it never touches the fingers.</summary>
    private static void Label(string name, string text, Transform area, Vector3 slot, float cubeHalf)
    {
        GameObject go = Find(name);
        if (go == null)
        {
            go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(area, false);
        }
        var tmp = go.GetComponent<TextMeshPro>();
        if (tmp == null) tmp = go.AddComponent<TextMeshPro>();
        tmp.text = text;
        tmp.fontSize = 10f;
        tmp.textWrappingMode = TextWrappingModes.NoWrap;
        tmp.alignment = TextAlignmentOptions.Center;
        tmp.color = Color.white;
        tmp.fontSharedMaterial = LabelMaterial(tmp);
        tmp.rectTransform.sizeDelta = new Vector2(20f, 5f);
        tmp.ForceMeshUpdate();
        float h = Mathf.Max(1e-4f, tmp.GetRenderedValues(true).y);
        go.transform.localScale = Vector3.one * (LabelHeight / h);
        float trayTop = slot.y - cubeHalf;
        var pos = new Vector3(slot.x, trayTop + 0.5f * LabelHeight * Mathf.Cos(LabelTiltDeg * Mathf.Deg2Rad) + 0.001f,
                              slot.z - LabelInFront);
        // A RectTransform under a plain Transform: setting localPosition on an EXISTING label only moved z (x, y stayed in
        // anchoredPosition), so re-running the layout stacked the labels. Set the anchors and the anchored position explicitly.
        var rt = tmp.rectTransform;
        rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(0.5f, 0.5f);
        rt.anchoredPosition3D = pos;
        rt.localPosition = pos;
        go.transform.localRotation = Quaternion.Euler(LabelTiltDeg, 0f, 0f);
        EditorUtility.SetDirty(tmp);
    }

    private static Material LabelMaterial(TextMeshPro tmp)
    {
        const string path = "Assets/Materials/WeightCubes/WeightLabel.mat";
        if (!AssetDatabase.IsValidFolder(MaterialDir)) AssetDatabase.CreateFolder("Assets/Materials", "WeightCubes");
        var mat = AssetDatabase.LoadAssetAtPath<Material>(path);
        if (mat == null)
        {
            if (tmp.font == null) tmp.font = TMP_Settings.defaultFontAsset;
            mat = new Material(tmp.font.material) { name = "WeightLabel" };
            AssetDatabase.CreateAsset(mat, path);
        }
        mat.EnableKeyword("OUTLINE_ON");
        if (mat.HasProperty("_OutlineWidth")) mat.SetFloat("_OutlineWidth", 0.25f);
        if (mat.HasProperty("_OutlineColor")) mat.SetColor("_OutlineColor", new Color(0.1f, 0.07f, 0.03f, 1f));
        if (mat.HasProperty("_FaceDilate")) mat.SetFloat("_FaceDilate", 0.15f);
        EditorUtility.SetDirty(mat);
        return mat;
    }

    private static void AddSnapBody(PlaceInFrontOfHead placer, PhysicsPinchGrabbable grab)
    {
        if (placer == null) return;
        var ps = new SerializedObject(placer);
        var list = ps.FindProperty("_snapBodies");
        for (int i = 0; i < list.arraySize; i++)
            if (list.GetArrayElementAtIndex(i).objectReferenceValue == grab) return;
        list.arraySize++;
        list.GetArrayElementAtIndex(list.arraySize - 1).objectReferenceValue = grab;
        ps.ApplyModifiedPropertiesWithoutUndo();
    }

    private static GameObject Find(string name)
    {
        foreach (var t in Object.FindObjectsByType<Transform>(FindObjectsInactive.Include, FindObjectsSortMode.None))
            if (t.name == name) return t.gameObject;
        return null;
    }
}
