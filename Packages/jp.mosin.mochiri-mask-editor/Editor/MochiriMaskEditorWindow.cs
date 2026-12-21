using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
namespace Mosin.MochiriMask
{
    using Pick = Mosin.MochiriMask.MaskBrush.Pick;
    using Mark = Mosin.MochiriMask.MaskBrush.Mark;

    public sealed class MochiriMaskEditorWindow : EditorWindow
    {
        const float Fov = 34f, Side = 256f, HoldSeconds = .20f;
        const string Title = "もっちりマスク編集";
        static readonly Color Accent = new Color(.24f,.89f,.84f);
        static readonly Color Amber = new Color(1f,.64f,.19f);
        static readonly float Span = 2 * Mathf.Tan(Fov * Mathf.Deg2Rad * .5f);

        // Save only the choices and strokes across a domain reload, never temporary meshes.
        [SerializeField] List<Mark> edits = new List<Mark>();
        [SerializeField] int count, saved;
        [SerializeField] SkinnedMeshRenderer body;
        [SerializeField] Mesh originalMesh;
        [SerializeField] Texture2D input;
        [SerializeField] bool startup = true, white = true, selected, editing, pinned;
        [SerializeField] Mark active;
        [SerializeField] float radius = 55;
        [SerializeField] Vector3 pivot;
        [SerializeField] Quaternion rotation;
        [SerializeField] float distance;

        [NonSerialized] PreviewRenderUtility view;
        [NonSerialized] ContactPreview model;
        [NonSerialized] MaskBrush brush;
        [NonSerialized] string problem, notice;
        [NonSerialized] bool hovering, testing, down, rendered;
        [NonSerialized] Pick hover;
        [NonSerialized] bool maskDrag, overMask, visible;
        [NonSerialized] Rect maskView = new Rect(0,0,1,1);
        [NonSerialized] Vector2 startPos;
        [NonSerialized] double startTime, feedbackUntil;
        [NonSerialized] int drag, mouseId;
        [NonSerialized] Vector3[] ring = new Vector3[65];

        [MenuItem("Tools/ryoctrl/Mochiri Mask Editor")]
        public static void Open()
        {
            var w = GetWindow<MochiriMaskEditorWindow>(Title);
            if (!w.body && !w.hasUnsavedChanges && !EditorApplication.isPlayingOrWillChangePlaymode)
                w.SetBody(ContactPreview.FromSelection(Selection.activeGameObject));
            w.Show();
            w.Focus();
            w.Repaint();
        }

        void OnEnable()
        {
            minSize = new Vector2(740,545);
            wantsMouseMove = true;
            wantsMouseEnterLeaveWindow = true;
            saveChangesMessage = "編集中のもっちりマスクを新しい PNG に書き出しますか？";
            EditorApplication.playModeStateChanged += ModeChanged;
        }

        void OnDisable()
        {
            EditorApplication.playModeStateChanged -= ModeChanged;
            Release();
        }

        void ModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode) Release();
            if (state == PlayModeStateChange.EnteredEditMode) { problem = null; Repaint(); }
        }

        void Release()
        {
            down = testing = hovering = rendered = maskDrag = overMask = false;
            drag = 0;
            feedbackUntil = 0;
            view?.Cleanup();
            view = null;
            brush?.Dispose();
            brush = null;
            model?.Dispose();
            model = null;
        }

        void Init()
        {
            Release();
            model = new ContactPreview();
            model.Load(body);
            if (startup) input = model.ConfiguredMask;
            try { brush = new MaskBrush(model,input,white); }
            catch (Exception) when (startup && input)
            {
                input = null;
                notice = "設定画像を読めないため白で開始しました。ベース画像を指定してください。";
                brush = new MaskBrush(model,null,true);
            }
            if (count > 0) brush.Rebuild(edits,count);
            foreach (var mat in model.layers)
                if (mat.HasProperty("_EnvLightStrength")) mat.SetFloat("_EnvLightStrength",1);
            view = new PreviewRenderUtility();
            view.camera.clearFlags = CameraClearFlags.SolidColor;
            view.camera.backgroundColor = new Color(.10f,.20f,.24f);
            view.camera.allowHDR = view.camera.allowMSAA = false;
            view.lights[0].intensity = 1.15f;
            view.lights[1].intensity = .6f;
            view.ambientColor = new Color(.47f,.50f,.53f);
            if (startup || distance <= 0) Frame();
            startup = false;
            hasUnsavedChanges = count != saved;
        }

        Rect Canvas => new Rect(0,64,Mathf.Max(1,position.width-Side),Mathf.Max(1,position.height-109));

        public void SetBody(SkinnedMeshRenderer next)
        {
            if (next == body && next && next.sharedMesh == originalMesh) return;
            if (hasUnsavedChanges && !EditorUtility.DisplayDialog(Title,
                "メッシュを切り替えると、書き出していない調整が消えます。切り替えますか？",
                "切り替える","キャンセル")) return;
            Release();
            problem = notice = null;
            body = next;
            originalMesh = next ? next.sharedMesh : null;
            selected = editing = pinned = hasUnsavedChanges = false;
            startup = white = true;
            input = null;
            active = default;
            count = saved = 0;
            edits.Clear();
            maskView = new Rect(0,0,1,1);
            Repaint();
        }

        void Frame()
        {
            hovering = false;
            rotation = Quaternion.LookRotation(-body.transform.root.forward,body.transform.root.up);
            var box = model.skin.bounds;
            pivot = box.center;
            distance = Mathf.Max(.1f,Mathf.Max(box.size.y,box.size.x*Canvas.height/Canvas.width)*1.13f/Span);
            Repaint();
        }

        void Update()
        {
            double now = EditorApplication.timeSinceStartup;
            if (down && !testing && now-startTime >= HoldSeconds)
            {
                testing = true;
                Repaint();
            }
            if (feedbackUntil > 0 && now >= feedbackUntil) { feedbackUntil = 0; Repaint(); }
        }

        void OnLostFocus()
        {
            drag = 0;
            down = testing = hovering = maskDrag = overMask = false;
            Repaint();
        }

        public Ray ViewRay(Vector2 pos)
        {
            Vector2 delta = (pos-Canvas.center)*(Span/Canvas.height);
            return new Ray(pivot-rotation*Vector3.forward*distance,
                rotation*new Vector3(delta.x,-delta.y,1));
        }

        Rect MaskRect
        {
            get
            {
                float size = Mathf.Clamp(position.height-356,1,Side-28);
                return new Rect(Canvas.xMax+(Side-size)*.5f,116,size,size);
            }
        }

        Vector2 MaskUV(Vector2 pos)
        {
            var rect = MaskRect;
            return maskView.min+new Vector2(pos.x-rect.x,rect.yMax-pos.y)*(maskView.width/rect.width);
        }

        void SetMaskView(Vector2 min, float span)
        {
            maskView = new Rect(Mathf.Clamp(min.x,0,1-span),Mathf.Clamp(min.y,0,1-span),span,span);
        }

        void FacePoint(Pick pick)
        {
            pivot = pick.point;
            Vector3 up = Mathf.Abs(pick.normal.y) > .99f ? Vector3.forward : Vector3.up;
            rotation = Quaternion.LookRotation(-pick.normal,up);
            distance = Mathf.Max(.16f,radius*.004f);
        }

        bool IsVisible(Pick hit)
        {
            Vector3 eye = pivot-rotation*Vector3.forward*distance;
            Vector3 ray = hit.point-eye;
            if (Vector3.Dot(ray,rotation*Vector3.forward) <= .001f || Vector3.Dot(ray,hit.normal) >= 0)
                return false;
            Vector2 pixel = Project(hit.point);
            if (pixel.x < 10 || pixel.x > Canvas.width-10 || pixel.y < 10 || pixel.y > Canvas.height-10)
                return false;
            return brush.TryPick(new Ray(eye,ray),out var front) && (front.point-hit.point).sqrMagnitude < 1e-6f;
        }

        void Hover(Vector2 pos)
        {
            // While dragging, leaving the initiating view releases the simulated contact.
            // Never interpret the other view as a continuation of a drag.
            overMask = (drag == 0 || maskDrag) && MaskRect.Contains(pos);
            if (overMask)
            {
                hovering = brush.TryPickUV(MaskUV(pos),out hover);
                visible = hovering && IsVisible(hover);
                if (hovering && down && !visible)
                {
                    FacePoint(hover);
                    visible = true;
                }
            }
            else
            {
                hovering = !maskDrag && Canvas.Contains(pos) && brush.TryPick(ViewRay(pos),out hover);
                visible = hovering;
                if (hovering && !maskView.Contains(hover.uv))
                    SetMaskView(hover.uv-maskView.size*.5f,maskView.width);
            }
        }

        void SelectPoint(Pick point)
        {
            selected = true;
            editing = false;
            active = new Mark { center = point, radiusMm = radius, strength = brush.Sample(point.uv) };
            notice = null;
            Repaint();
        }

        void InputViews()
        {
            var e = Event.current;
            Rect area = Canvas;
            mouseId = GUIUtility.GetControlID("Mochiri.Mask".GetHashCode(), FocusType.Passive);
            bool body = area.Contains(e.mousePosition), mask = MaskRect.Contains(e.mousePosition);
            if (e.type == EventType.MouseLeaveWindow) { hovering = overMask = false; Repaint(); }
            if (e.type == EventType.MouseMove)
            {
                bool was = hovering || overMask;
                Hover(e.mousePosition);
                if (was || hovering || overMask) Repaint();
            }
            if (mask && drag == 0 && e.type == EventType.ScrollWheel)
            {
                Vector2 anchor = MaskUV(e.mousePosition);
                float span = Mathf.Clamp(maskView.width*Mathf.Exp(.10f*e.delta.y),1f/12f,1);
                SetMaskView(anchor-(anchor-maskView.min)*(span/maskView.width),span);
                Hover(e.mousePosition);
                e.Use();
                Repaint();
                return;
            }
            if (body && drag == 0 && e.type == EventType.ScrollWheel)
            {
                Hover(e.mousePosition);
                float next = Mathf.Clamp(distance*Mathf.Exp(.07f*e.delta.y),.022f,10f);
                if (hovering)
                {
                    Vector3 eye = pivot-rotation*Vector3.forward*distance;
                    float z = Vector3.Dot(hover.point-eye,rotation*Vector3.forward);
                    float zoom = Mathf.Clamp(z*next/distance,.022f,10f);
                    pivot = hover.point+(eye-hover.point)*(zoom/z)+rotation*Vector3.forward*zoom;
                    distance = zoom;
                }
                else distance = next;
                e.Use();
                Repaint();
                return;
            }
            if (e.type == EventType.MouseDown && (body || mask) && e.button <= 2 && GUIUtility.hotControl == 0)
            {
                GUIUtility.hotControl = mouseId;
                GUI.FocusControl(null);
                maskDrag = mask;
                drag = e.button == 2 ? 3 : e.button == 1 || (e.alt && body) ? 2 : 1;
                if (mask && drag == 2) maskView = new Rect(0,0,1,1);
                startPos = e.mousePosition;
                startTime = EditorApplication.timeSinceStartup;
                down = drag == 1;
                testing = false;
                Hover(startPos);
                e.Use();
                Repaint();
                return;
            }
            if (GUIUtility.hotControl != mouseId) return;
            if (e.type == EventType.MouseDrag)
            {
                if (drag == 1)
                {
                    if ((e.mousePosition-startPos).sqrMagnitude > 9) testing = true;
                }
                else if (maskDrag)
                {
                    if (drag == 3)
                        SetMaskView(maskView.min-new Vector2(e.delta.x,-e.delta.y)*(maskView.width/MaskRect.width),maskView.width);
                }
                else if (drag == 2)
                    rotation = Quaternion.AngleAxis(e.delta.x*.35f,Vector3.up)*rotation*Quaternion.Euler(-e.delta.y*.35f,0,0);
                else if (drag == 3)
                    pivot -= rotation*new Vector3(e.delta.x,-e.delta.y,0)*(distance*Span/area.height);
                Hover(e.mousePosition);
                e.Use();
                Repaint();
            }
            else if (e.rawType == EventType.MouseUp || e.type == EventType.Ignore)
            {
                bool released = e.rawType == EventType.MouseUp;
                bool click = released && down && !testing && (maskDrag ? mask : body) &&
                    EditorApplication.timeSinceStartup-startTime < HoldSeconds;
                if (click)
                {
                    Hover(e.mousePosition);
                    if (hovering) SelectPoint(hover);
                }
                down = testing = maskDrag = false;
                drag = 0;
                GUIUtility.hotControl = 0;
                if (released) Hover(e.mousePosition);
                else hovering = overMask = false;
                if (e.type != EventType.Ignore) e.Use();
                Repaint();
            }
        }

        static void Cross(Vector2 pt, Color color)
        {
            for (int i = 0; i <= 1; ++i)
            {
                int half = 8-i, size = 4-i*2;
                Color ink = i == 0 ? new Color(0,0,0,.84f) : color;
                EditorGUI.DrawRect(new Rect(pt.x-half,pt.y-size*.5f,half*2,size),ink);
                EditorGUI.DrawRect(new Rect(pt.x-size*.5f,pt.y-half,size,half*2),ink);
            }
        }

        // Leave the middle open so the depression remains visible under the pointer.
        static void ContactMarker(Vector2 pt, Color color)
        {
            for (int pass = 0; pass < 2; ++pass)
            {
                Color ink = pass == 0 ? new Color(0,0,0,.8f) : color;
                int half = 2-pass;
                for (int sign = -1; sign <= 1; sign += 2)
                {
                    float offset = sign*9-4+pass;
                    EditorGUI.DrawRect(new Rect(pt.x+offset,pt.y-half,8-pass*2,half*2),ink);
                    EditorGUI.DrawRect(new Rect(pt.x-half,pt.y+offset,half*2,8-pass*2),ink);
                }
            }
        }

        Vector2 Project(Vector3 point)
        {
            Vector3 v = Quaternion.Inverse(rotation)*(point-pivot);
            float scale = Canvas.height/(Span*Mathf.Max(.0001f,distance+v.z));
            return Canvas.size*.5f+new Vector2(v.x,-v.y)*scale;
        }

        void RenderBody()
        {
            if (testing && hovering) brush.Press(hover);
            else if (!testing && selected && (pinned || feedbackUntil > 0)) brush.Press(active.center);
            else { model.Clear(); model.UpdateMaterial(); }
            var area = Canvas;
            var cam = view.camera;
            cam.transform.SetPositionAndRotation(pivot-rotation*Vector3.forward*distance,rotation);
            cam.fieldOfView = Fov;
            cam.nearClipPlane = .001f;
            cam.farClipPlane = 24;
            view.lights[0].transform.rotation = rotation*Quaternion.Euler(29,-39,0);
            view.lights[1].transform.rotation = rotation*Quaternion.Euler(8,128,0);
            view.BeginPreview(area, GUIStyle.none);
            Texture result;
            try
            {
                cam.aspect = area.width/area.height;
                model.Draw(view);
                view.Render(false,false);
            }
            finally { result = view.EndPreview(); }
            GUI.DrawTexture(area,result,ScaleMode.StretchToFill,false);
            rendered = true;
            GUI.BeginGroup(area);
            try
            {
                if (selected && !testing)
                {
                    var pick = active.center;
                    Vector3 eye = pivot-rotation*Vector3.forward*distance;
                    if (Vector3.Dot(eye-pick.point,pick.normal) > 0)
                    {
                        Vector3 u = Vector3.Cross(pick.normal, Mathf.Abs(pick.normal.y) < .9f ? Vector3.up : Vector3.right).normalized;
                        Vector3 v = Vector3.Cross(pick.normal,u);
                        for (int i = 0; i < ring.Length; ++i)
                        {
                            float a = Mathf.PI*2*i/(ring.Length-1);
                            ring[i] = Project(pick.point+(u*Mathf.Cos(a)+v*Mathf.Sin(a))*radius*.001f);
                        }
                        Color old = Handles.color;
                        try { Handles.color = Amber; Handles.DrawAAPolyLine(2,ring); }
                        finally { Handles.color = old; }
                        if (model.ContactCount == 0) Cross(Project(pick.point),Amber);
                        else ContactMarker(Project(pick.point),Amber);
                    }
                }
                if (hovering && visible && (drag == 0 || down))
                {
                    if (testing) ContactMarker(Project(hover.point),Accent);
                    else Cross(Project(hover.point),Accent);
                }
            }
            finally { GUI.EndGroup(); }
        }

        void UVMarker(Rect rect, Vector2 uv, Color color, bool pressing)
        {
            if (!maskView.Contains(uv)) return;
            var local = (uv-maskView.min)/maskView.width;
            var pt = new Vector2(rect.width*local.x,rect.height*(1-local.y));
            if (pressing) ContactMarker(pt,color);
            else Cross(pt,color);
        }

        void Header()
        {
            if (GUI.Button(new Rect(8,35,62,23),"全体")) Frame();
            using (new EditorGUI.DisabledScope(!selected))
            {
                if (GUI.Button(new Rect(75,35,90,23),"選択に寄る"))
                {
                    FacePoint(active.center);
                    if (!maskView.Contains(active.center.uv))
                        SetMaskView(active.center.uv-maskView.size*.5f,maskView.width);
                    hovering = false;
                }
            }
            GUI.Label(new Rect(171,36,Canvas.width-176,22),new GUIContent(model.Hint,model.Hint),EditorStyles.miniLabel);
            float x = Canvas.xMax+10;
            using (new EditorGUI.DisabledScope(count == 0))
                if (GUI.Button(new Rect(x,6,116,23),"取り消す")) Step(-1);
            using (new EditorGUI.DisabledScope(count >= edits.Count))
                if (GUI.Button(new Rect(x+120,6,116,23),"やり直す")) Step(1);
        }

        void Sidebar()
        {
            float x = Canvas.xMax+10, w = Side-20, h = position.height;
            Rect thumb = MaskRect;
            GUI.Label(new Rect(x,37,w,19),"ベース画像　" + brush.Image.width + " px",EditorStyles.boldLabel);
            var source = (Texture2D)EditorGUI.ObjectField(new Rect(x,58,w,21),input,typeof(Texture2D),false);
            if (source != input) SwitchBase(source,true);
            if (GUI.Button(new Rect(x,84,78,23),"シーン設定")) SwitchBase(model.ConfiguredMask,true);
            if (GUI.Button(new Rect(x+82,84,75,23),"白で新規")) SwitchBase(null,true);
            if (GUI.Button(new Rect(x+161,84,75,23),"黒で新規")) SwitchBase(null,false);
            if (Event.current.type == EventType.Repaint)
            {
                GUI.DrawTextureWithTexCoords(thumb,brush.Image,maskView,false);
                GUI.BeginGroup(thumb);
                try
                {
                    if (selected) UVMarker(thumb,active.center.uv,Amber,!testing && (pinned || feedbackUntil > 0));
                    if (hovering && (drag == 0 || down)) UVMarker(thumb,hover.uv,Accent,testing);
                }
                finally { GUI.EndGroup(); }
            }
            float y = thumb.yMax+4;
            GUI.Label(new Rect(x,y,w,20),testing && hovering ? "水色 … 押し込み中　 橙 … 選択位置" : "水色 … カーソル　 橙 … 選択位置",EditorStyles.centeredGreyMiniLabel);
            y += 25;
            using (new EditorGUI.DisabledScope(!selected))
            {
                float strength = active.strength*100;
                GUI.Label(new Rect(x,y,w,20),selected ? $"沈み込み　{strength:F0} %" : "3D またはマスクをクリック",EditorStyles.boldLabel);
                EditorGUI.BeginChangeCheck();
                float next = GUI.HorizontalSlider(new Rect(x+2,y+24,w-4,18),strength,0,100);
                if (EditorGUI.EndChangeCheck()) Adjust(next*.01f,radius);
                GUI.Label(new Rect(x,y+40,w,18),"黒  0%  動かない　　　　 白  100%  最大",EditorStyles.miniLabel);
            }
            y += 64;
            GUI.Label(new Rect(x,y,w,20),$"編集半径　{radius:F0} mm",EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            float mm = GUI.HorizontalSlider(new Rect(x+2,y+24,w-4,18),radius,10,160);
            if (EditorGUI.EndChangeCheck())
            {
                radius = Mathf.Round(mm);
                if (editing) Adjust(active.strength,radius);
            }
            using (new EditorGUI.DisabledScope(!selected))
            {
                using (new EditorGUI.DisabledScope(!model.CanPress))
                    pinned = GUI.Toggle(new Rect(x,y+47,w,21),pinned,"選択位置を押し続ける");
            }
            GUI.Label(new Rect(x,h-72,w,21),"元画像とシーンは変更されません",EditorStyles.centeredGreyMiniLabel);
            if (GUI.Button(new Rect(x,h-46,w,35),"PNG を別名で書き出す")) Export();
        }

        void Footer()
        {
            float y = Canvas.yMax+3, w = Canvas.width-12;
            string line = overMask && !hovering ? "マスクの余白です。素体に対応する部分を選んでください。" :
                overMask && !visible ? "クリックまたは長押しで、この位置を 3D に表示します。" :
                model.ContactCount > 0 ?
                $"押し込み中　接点のマスク強度 {brush.Sample(testing ? hover.uv : active.center.uv):P0}　｜　調整 {count} か所" :
                !model.CanPress ? (notice ?? "マスク編集のみ利用できます。対応シェーダーが見つかりません。") :
                (notice ?? "3D・マスク共通　クリックで選択　長押し・ドラッグで押す");
            GUI.Label(new Rect(7,y,w,20),new GUIContent(line,line),EditorStyles.boldLabel);
            GUI.Label(new Rect(7,y+20,w,18),overMask ? "マスク　ホイールで拡大・縮小　中ドラッグで移動　右クリックで全体表示" :
                "右ドラッグで回転　中ドラッグで移動　ホイールで拡大・縮小",EditorStyles.miniLabel);
        }

        void SwitchBase(Texture2D next, bool newWhite)
        {
            if (hasUnsavedChanges && !EditorUtility.DisplayDialog(Title,
                "今の編集内容を破棄してベースを切り替えますか？","切り替える","キャンセル")) return;
            try
            {
                var replacement = new MaskBrush(model,next,newWhite);
                brush.Dispose();
                brush = replacement;
            }
            catch (Exception ex)
            {
                EditorUtility.DisplayDialog(Title,ex.Message,"閉じる");
                return;
            }
            input = next;
            maskView = new Rect(0,0,1,1);
            white = newWhite;
            selected = editing = pinned = hovering = false;
            active = default;
            edits.Clear();
            count = saved = 0;
            hasUnsavedChanges = false;
            notice = null;
            feedbackUntil = 0;
            model.Clear();
            Repaint();
        }

        // One selection = one undo step. An adjustment always starts at the same baseline.
        void Adjust(float value, float mm)
        {
            if (!selected) return;
            active.strength = Mathf.Clamp01(value);
            active.radiusMm = Mathf.Clamp(mm,10,160);
            brush.Paint(active,editing);
            if (editing)
            {
                if (saved == count) saved = -1;
                edits[count-1] = active;
            }
            else
            {
                if (saved > count) saved = -1;
                if (edits.Count > count) edits.RemoveRange(count,edits.Count-count);
                edits.Add(active);
                ++count;
            }
            editing = true;
            hasUnsavedChanges = true;
            notice = null;
            feedbackUntil = EditorApplication.timeSinceStartup+.7;
            Repaint();
        }

        void Step(int delta)
        {
            int target = count+delta;
            if (target < 0 || target > edits.Count) return;
            if (delta == 1) brush.Paint(edits[count],false);
            else brush.Rebuild(edits,target);
            count = target;
            selected = editing = pinned = false;
            active = default;
            feedbackUntil = 0;
            model.Clear();
            notice = null;
            hasUnsavedChanges = saved != count;
            Repaint();
        }

        bool Export()
        {
            if (brush == null) return false;
            string file = AssetDatabase.GenerateUniqueAssetPath("Assets/MochiriMask.png");
            string path = EditorUtility.SaveFilePanelInProject("マスクを別名で書き出す",
                Path.GetFileNameWithoutExtension(file),"png","保存先を選んでください。","Assets");
            if (string.IsNullOrEmpty(path)) return false;
            if (File.Exists(path))
            {
                EditorUtility.DisplayDialog(Title,"元画像を残すため、新しいファイル名を指定してください。","閉じる");
                return false;
            }
            try
            {
                brush.SaveNew(path);
                saved = count;
                hasUnsavedChanges = false;
                editing = false;
                notice = "保存済み　"+Path.GetFileName(path);
                EditorGUIUtility.PingObject(AssetDatabase.LoadAssetAtPath<Texture2D>(path));
                Repaint();
                return true;
            }
            catch (Exception ex) { EditorUtility.DisplayDialog(Title,ex.Message,"閉じる"); return false; }
        }

        public override void SaveChanges()
        {
            if (Export()) base.SaveChanges();
        }

        public string Status()
        {
            if (problem != null) return "ERROR "+problem;
            if (!rendered || brush == null) return "pending";
            return $"ready {input?.name ?? (white ? "white" : "black")} {brush.Image.width}px edits={count} "+
                $"pointer={(hovering ? (overMask ? "mask" : "3D") : "none")} uv={hover.uv.ToString("F5")} pressing={testing && hovering} marker={hovering && visible && (drag == 0 || down)} zoom={1f/maskView.width:F2} "+
                $"layers={model.layers.Count} contacts={model.ContactCount} canvas={Canvas.size} centerHit={brush.TryPick(ViewRay(Canvas.center),out _)}";
        }

        void OnGUI()
        {
            if (EditorApplication.isPlayingOrWillChangePlaymode)
            {
                EditorGUILayout.HelpBox("もっちりマスク編集は Edit Mode で使えます。",MessageType.Info);
                return;
            }
            float width = Canvas.width;
            GUI.Label(new Rect(8,8,67,21),"メッシュ",EditorStyles.boldLabel);
            EditorGUI.BeginChangeCheck();
            var next = (SkinnedMeshRenderer)EditorGUI.ObjectField(new Rect(73,7,width-177,21),
                body,typeof(SkinnedMeshRenderer),true);
            if (EditorGUI.EndChangeCheck()) SetBody(next);
            if (GUI.Button(new Rect(width-99,6,94,23),"選択から取得"))
            {
                var chosen = ContactPreview.FromSelection(Selection.activeGameObject);
                if (chosen) SetBody(chosen);
                else ShowNotification(new GUIContent("対象メッシュか、もっちり設定のあるアバターを選択してください。"));
            }
            if (!body || !body.gameObject.scene.isLoaded || !body.sharedMesh || body.sharedMesh != originalMesh)
            {
                if (model != null) Release();
                EditorGUI.HelpBox(new Rect(10,46,position.width-20,69),
                    "Hierarchy で素体を選び「選択から取得」を押すか、上の欄へドラッグしてください。\n"+
                    "対象はシーン内の Skinned Mesh Renderer です。押し込みの確認には、ちょい足し lilToon が必要です。",
                    MessageType.Info);
                return;
            }
            if (problem != null)
            {
                EditorGUI.HelpBox(new Rect(10,46,position.width-20,68),problem,MessageType.Warning);
                if (GUI.Button(new Rect(10,120,120,25),"再読み込み")) { problem = null; Release(); Repaint(); }
                return;
            }
            try
            {
                if (model == null || !model.source) Init();
                var e = Event.current;
                if (e.type == EventType.KeyDown && (e.control || e.command) && GUIUtility.hotControl == 0)
                {
                    if (e.keyCode == KeyCode.Z || e.keyCode == KeyCode.Y)
                    {
                        Step(e.shift || e.keyCode == KeyCode.Y ? 1 : -1);
                        e.Use();
                    }
                    else if (e.keyCode == KeyCode.S) { e.Use(); Export(); }
                }
                InputViews();
                Header();
                Sidebar();
                if (e.type == EventType.Repaint) { RenderBody(); Footer(); }
            }
            catch (ExitGUIException) { throw; }
            catch (Exception ex)
            {
                Release();
                problem = ex.Message;
                if (!(ex is InvalidOperationException) && !(ex is ArgumentException)) Debug.LogException(ex);
                Repaint();
            }
        }
    }
}
