using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Mosin.MochiriMask
{
    public sealed class ContactPreview : IDisposable
    {
        public SkinnedMeshRenderer source;
        public Mesh skin;
        public Vector3[] p, n;
        public Vector2[] uv;
        public int[] triangles;
        public Texture2D ConfiguredMask { get; private set; }
        public bool Automatic { get; private set; }
        public bool HasSetup { get; private set; }
        public bool CanPress => layers.Count != 0;
        public readonly List<Material> layers = new List<Material>();
        readonly List<Material> display = new List<Material>();
        readonly List<int> slots = new List<int>();
        readonly Matrix4x4[] transforms = new Matrix4x4[9];
        readonly Vector4[] data = new Vector4[9];
        public int ContactCount { get; private set; }
        Vector3 hips;
        float rootScale, bodyScale, range;
        float depth = .015f, radius = .04f;
        int slot = -1;
        bool tessellate;

        public void Dispose()
        {
            if (skin) Object.DestroyImmediate(skin);
            foreach (var mat in display) if (mat) Object.DestroyImmediate(mat);
            display.Clear();
            slots.Clear();
            layers.Clear();
        }

        // The optional shader package is installed by the user. Its scripts may be
        // in another assembly, so only read the serialized configuration.
        static IEnumerable<SerializedObject> Setups(Transform root)
        {
            foreach (var c in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (!c) continue;
                var script = MonoScript.FromMonoBehaviour(c);
                if (script && script.name == "ChoiMochiriSetup") yield return new SerializedObject(c);
            }
        }

        public static SkinnedMeshRenderer FromSelection(GameObject go)
        {
            if (!go || !go.scene.isLoaded || EditorUtility.IsPersistent(go)) return null;
            if (go.TryGetComponent<SkinnedMeshRenderer>(out var body)) return body;
            foreach (var setup in Setups(go.transform))
            using (setup)
            {
                var entries = setup.FindProperty("targets");
                if (entries == null || !entries.isArray) continue;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var field = entries.GetArrayElementAtIndex(i).FindPropertyRelative("renderer");
                    if (field?.objectReferenceValue is SkinnedMeshRenderer mesh && mesh) return mesh;
                }
            }
            return null;
        }

        void ReadSetup(Transform root)
        {
            foreach (var setup in Setups(root))
            using (setup)
            {
                var entries = setup.FindProperty("targets");
                if (entries == null || !entries.isArray) continue;
                for (int i = 0; i < entries.arraySize; i++)
                {
                    var entry = entries.GetArrayElementAtIndex(i);
                    if (entry.FindPropertyRelative("renderer")?.objectReferenceValue != source) continue;
                    slot = entry.FindPropertyRelative("materialSlot")?.intValue ?? -1;
                    tessellate = entry.FindPropertyRelative("useTessellation")?.boolValue ?? false;
                    Automatic = setup.FindProperty("autoMask")?.boolValue ?? false;
                    ConfiguredMask = entry.FindPropertyRelative("touchMask")?.objectReferenceValue as Texture2D;
                    depth = setup.FindProperty("depth")?.floatValue ?? depth;
                    radius = setup.FindProperty("radius")?.floatValue ?? radius;
                    HasSetup = true;
                    return;
                }
            }
        }

        public void Load(SkinnedMeshRenderer renderer)
        {
            if (!renderer || !renderer.gameObject.scene.isLoaded || EditorUtility.IsPersistent(renderer) || !renderer.sharedMesh)
                throw new InvalidOperationException("開いているシーンからメッシュを選んでください。");
            if (skin) throw new InvalidOperationException("プレビューを作り直してください。");
            source = renderer;
            var animator = source.GetComponentInParent<Animator>(true);
            var root = animator ? animator.transform : source.transform.root;
            ReadSetup(root);
            rootScale = Mathf.Max(.0001f,Mathf.Abs(root.lossyScale.y));
            var origin = root.position;
            skin = Bake(source,origin);
            p = skin.vertices;
            n = skin.normals;
            uv = skin.uv;
            if (p.Length == 0 || n.Length != p.Length || uv.Length != p.Length)
                throw new InvalidOperationException("頂点・法線・UV0 のあるメッシュを選んでください。");
            hips = skin.bounds.center;
            bodyScale = rootScale;
            range = Mathf.Max(.1f,skin.bounds.extents.magnitude);
            if (animator && animator.avatar && animator.avatar.isValid && animator.isHuman)
            {
                var hip = animator.GetBoneTransform(HumanBodyBones.Hips);
                if (hip)
                {
                    hips = hip.position-origin;
                    if (hip.parent) bodyScale = Mathf.Max(.0001f,Mathf.Abs(hip.parent.lossyScale.y));
                }
                float Length(HumanBodyBones a, HumanBodyBones b, HumanBodyBones c)
                {
                    var x = animator.GetBoneTransform(a);
                    var y = animator.GetBoneTransform(b);
                    var z = animator.GetBoneTransform(c);
                    return x && y && z ? Vector3.Distance(x.position,y.position)+Vector3.Distance(y.position,z.position) : 0;
                }
                float reach = Mathf.Max(
                    Length(HumanBodyBones.LeftUpperArm,HumanBodyBones.LeftLowerArm,HumanBodyBones.LeftHand),
                    Length(HumanBodyBones.RightUpperArm,HumanBodyBones.RightLowerArm,HumanBodyBones.RightHand));
                if (reach > 0) range = Mathf.Min(3f,reach);
            }
            var materials = source.sharedMaterials;
            if (skin.subMeshCount == 0 || materials.Length == 0 || slot >= materials.Length)
                throw new InvalidOperationException("メッシュのマテリアルスロットを確認してください。");
            var editable = new SortedSet<int>();
            for (int i = 0; i < materials.Length; ++i)
            {
                if (slot >= 0 && slot != i) continue;
                var src = materials[i];
                if (!src || !src.shader) continue;
                int part = Mathf.Min(i,skin.subMeshCount-1);
                if (skin.GetTopology(part) != MeshTopology.Triangles) continue;
                var mat = new Material(src) { hideFlags = HideFlags.HideAndDontSave };
                display.Add(mat);
                slots.Add(part);
                mat.parent = null;
                var shader = ContactShader(src.shader,tessellate);
                if (shader && shader.isSupported) Configure(mat,src,shader);
                editable.Add(part);
            }
            var faces = new List<int>();
            foreach (int part in editable) faces.AddRange(skin.GetTriangles(part));
            triangles = faces.ToArray();
            if (triangles.Length == 0) throw new InvalidOperationException("表示できる三角形がありません。");
            foreach (var index in triangles)
            {
                var st = uv[index];
                if (!(st.x >= 0 && st.y >= 0 && st.x <= 1 && st.y <= 1))
                    throw new InvalidOperationException("この版は UV0 が 0～1 の範囲に収まるメッシュに対応しています。");
            }
        }

        public string Hint => !CanPress ? "編集のみ｜押し込みには対応するちょい足しシェーダーが必要です" :
            layers.Count != display.Count ? "一部のマテリアルは押し込み非対応です" :
            Automatic ? "自動マスク ON｜手動マスクのみプレビュー中" :
            !HasSetup ? "仮の接触設定｜深さ 15 mm・半径 40 mm" :
            $"設定を読込済み　深さ {depth*1000:F1} mm　半径 {radius*1000:F1} mm";

        static Shader ContactShader(Shader current, bool tessellate)
        {
            const string prefix = "Hidden/lilToonChoitashi/";
            string name = current.name;
            if (name.StartsWith(prefix,StringComparison.Ordinal) || name == "lilToonChoitashi/lilToon") return current;
            const string pcss = "Hidden/PCSS4VRC/PCSS4lilToon/";
            if (name.StartsWith(pcss,StringComparison.Ordinal))
                return Shader.Find(prefix+"PCSS4VRC/"+name.Substring(pcss.Length));
            if (name == "PCSS4VRC/PCSS4lilToon/lilToon") return Shader.Find(prefix+"PCSS4VRC/Opaque");
            if (name == "_lil/lilToonMulti") return Shader.Find(prefix+"Multi");
            string suffix;
            if (name == "lilToon") suffix = "Opaque";
            else if (name.StartsWith("Hidden/lilToon",StringComparison.Ordinal))
                suffix = name.Substring("Hidden/lilToon".Length);
            else return null;
            if (suffix.StartsWith("Tessellation",StringComparison.Ordinal))
            {
                tessellate = true;
                suffix = suffix.Substring("Tessellation".Length);
            }
            if (suffix == "") suffix = "Opaque";
            if (suffix == "Outline") suffix = "OpaqueOutline";
            if (tessellate)
            {
                var variant = Shader.Find(prefix+"Tessellation/"+suffix);
                if (variant && variant.isSupported) return variant;
            }
            return Shader.Find(suffix == "Opaque" ? "lilToonChoitashi/lilToon" : prefix+suffix);
        }

        void Configure(Material mat, Material src, Shader shader)
        {
            mat.shader = shader;
            mat.renderQueue = src.renderQueue;
            if (!mat.HasProperty("_Choi_TouchMask")) return;
            layers.Add(mat);
            if (mat.HasProperty("_OutlineWidth")) mat.SetFloat("_OutlineWidth",0);
            if (mat.HasProperty("_OutlineDeleteMesh")) mat.SetFloat("_OutlineDeleteMesh",1);
            mat.DisableKeyword("CHOI_NO_TOUCH");
            mat.EnableKeyword("CHOI_NO_UZUMORE");
            mat.SetFloat("_Choi_TouchEnable",1);
            mat.SetFloat("_Choi_AvatarScale",1);
            mat.SetFloat("_Choi_BaseScale",rootScale);
            mat.SetFloat("_Choi_SizeScale",bodyScale/rootScale);
            mat.SetFloat("_Choi_TouchRange",range/bodyScale);
            mat.SetFloat("_Choi_TouchNormalEps",.004f);
            mat.SetFloat("_Choi_TouchDepth",depth);
            mat.SetFloat("_Choi_TouchRadius",radius);
            mat.SetVectorArray("_VRChatContact_Data_Choi_TouchSelf",new Vector4[9]);
            mat.SetMatrixArray("_VRChatContact_Transforms_Choi_TouchSelf",new Matrix4x4[9]);
        }

        public void BindEdited(Texture2D image)
        {
            foreach (var mat in layers) mat.SetTexture("_Choi_TouchMask",image);
        }

        public void Press(Vector3 point, Vector3 normal)
        {
            ContactCount = CanPress ? 1 : 0;
            transforms[0] = Matrix4x4.Translate(point-normal*.002f);
            UpdateMaterial();
        }

        public void Clear() { ContactCount = 0; }

        public void UpdateMaterial()
        {
            transforms[8] = Matrix4x4.Translate(hips);
            data[8] = new Vector4(0,BitConverter.Int32BitsToSingle(ContactCount),0,0);
            foreach (var mat in layers)
            {
                mat.SetMatrixArray("_VRChatContact_Transforms_Choi_Touch",transforms);
                mat.SetVectorArray("_VRChatContact_Data_Choi_Touch",data);
            }
        }

        public void Draw(PreviewRenderUtility view)
        {
            for (int i = 0; i < display.Count; ++i)
                view.DrawMesh(skin,Matrix4x4.identity,display[i],slots[i]);
        }

        static Mesh Bake(SkinnedMeshRenderer renderer,Vector3 origin)
        {
            var mesh=new Mesh{hideFlags=HideFlags.HideAndDontSave};
            try
            {
                renderer.BakeMesh(mesh,true);
                var m=renderer.transform.localToWorldMatrix;
                var verts=mesh.vertices;var norm=mesh.normals;var tang=mesh.tangents;
                var normalMatrix=m.inverse.transpose;
                for(int i=0;i<verts.Length;i++)
                {
                    verts[i]=m.MultiplyPoint3x4(verts[i])-origin;
                    if(i<norm.Length)norm[i]=normalMatrix.MultiplyVector(norm[i]).normalized;
                    if(i<tang.Length)
                    {
                        Vector3 t=m.MultiplyVector(tang[i]).normalized;
                        tang[i]=new Vector4(t.x,t.y,t.z,tang[i].w);
                    }
                }
                mesh.vertices=verts;
                if(norm.Length!=0)mesh.normals=norm;
                if(tang.Length!=0)mesh.tangents=tang;
                mesh.RecalculateBounds();
                return mesh;
            }
            catch{Object.DestroyImmediate(mesh);throw;}
        }

        public bool Hit(Ray ray,out Vector3 point,out Vector3 normal,out int triangle,out Vector2 texcoord)
        {
            triangle=-1;texcoord=Vector2.zero;
            point=normal=Vector3.zero;
            float best=float.PositiveInfinity;
            for(int k=0;k<triangles.Length;k+=3)
            {
                int a=triangles[k],b=triangles[k+1],c=triangles[k+2];
                Vector3 u=p[b]-p[a],v=p[c]-p[a],h=Vector3.Cross(ray.direction,v);
                float det=Vector3.Dot(u,h);if(det<1e-10f)continue;
                Vector3 to=ray.origin-p[a];float f=Vector3.Dot(to,h)/det;
                // Treat a shared edge hit as belonging to both triangles despite float roundoff.
                const float slack=0.0001f;
                if(f < -slack || f > 1+slack)continue;
                Vector3 q=Vector3.Cross(to,u);float g=Vector3.Dot(ray.direction,q)/det;
                if(g < -slack || f+g > 1+slack)continue;
                float t=Vector3.Dot(v,q)/det;
                if(t<=0||t>=best)continue;
                triangle=k;texcoord=(1-f-g)*uv[a]+f*uv[b]+g*uv[c];
                best=t;point=ray.GetPoint(t);normal=((1-f-g)*n[a]+f*n[b]+g*n[c]).normalized;
            }
            return !float.IsInfinity(best);
        }
    }
}
