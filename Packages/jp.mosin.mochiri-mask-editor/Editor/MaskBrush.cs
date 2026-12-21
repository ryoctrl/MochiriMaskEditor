using System;
using System.Collections.Generic;
using System.IO;
using Unity.Collections;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Mosin.MochiriMask
{
    // Edits are small, replayable descriptions in the same space as the contact preview.
    // The PNG and the shader share the same full-size, uncompressed sRGB texture.
    public sealed class MaskBrush : IDisposable
    {
        [Serializable]
        public struct Pick
        {
            public int triangle;
            public Vector2 uv;
            public Vector3 point, normal;
        }

        [Serializable]
        public struct Mark
        {
            public Pick center;
            public float radiusMm, strength;
        }

        struct Pixel
        {
            public int index;
            public Color32 original;
            public float from, weight;
        }

        sealed class Joint
        {
            public readonly List<int> corners = new List<int>();
            public readonly List<int> vertices = new List<int>();
            public int visit;
        }

        readonly ContactPreview model;
        readonly Joint[] joints;
        readonly int[] visited;
        readonly Queue<int> pending = new Queue<int>();
        readonly List<Joint> seams = new List<Joint>();
        readonly List<Pixel> footprint = new List<Pixel>();
        readonly Dictionary<int,int> lookup = new Dictionary<int,int>();
        readonly float[] linear = new float[256];
        readonly byte[] encoded = new byte[65536];
        readonly int width, height;
        readonly Color32[] baseline;
        int generation;
        Mark previous;
        bool cached;
        public Texture2D Image { get; private set; }
        public int PixelCount => footprint.Count;
        public float VertexWeight(int index) => Sample(model.uv[index]);

        public MaskBrush(ContactPreview target, Texture2D input, bool white = true)
        {
            model = target;
            var raw = model.source.sharedMesh.vertices;
            joints = new Joint[raw.Length];
            visited = new int[model.triangles.Length / 3];
            var weld = new Dictionary<Vector3, Joint>();
            for (int i = 0; i < raw.Length; ++i)
            {
                if (!weld.TryGetValue(raw[i], out var j)) weld.Add(raw[i], j = new Joint());
                joints[i] = j;
            }
            var used = new bool[raw.Length];
            for (int i = 0; i < model.triangles.Length; ++i)
            {
                int vertex = model.triangles[i];
                if (!used[vertex]) joints[vertex].vertices.Add(vertex);
                used[vertex] = true;
                joints[vertex].corners.Add(i - i % 3);
            }
            for (int i = 0; i < linear.Length; ++i) linear[i] = Mathf.GammaToLinearSpace(i / 255f);
            for (int i = 0; i < encoded.Length; ++i)
                encoded[i] = (byte)Mathf.RoundToInt(255f * Mathf.LinearToGammaSpace(i / 65535f));

            if (input)
            {
                string path = AssetDatabase.GetAssetPath(input);
                string ext = Path.GetExtension(path).ToLowerInvariant();
                if (ext != ".png" && ext != ".jpg" && ext != ".jpeg")
                    throw new ArgumentException("Project 内の PNG または JPEG を指定してください。");
                var decoded = new Texture2D(2, 2, TextureFormat.RGBA32, false, true)
                    { hideFlags = HideFlags.HideAndDontSave };
                try
                {
                    if (!decoded.LoadImage(File.ReadAllBytes(path), false))
                        throw new IOException("画像を読み込めません。");
                    width = decoded.width;
                    height = decoded.height;
                    if (width != height || width < 512 || width > 4096 || !Mathf.IsPowerOfTwo(width))
                        throw new ArgumentException("512 / 1024 / 2048 / 4096 px の正方形の画像を指定してください。");
                    baseline = decoded.GetPixels32();
                }
                finally { Object.DestroyImmediate(decoded); }
            }
            else
            {
                width = height = 2048;
                baseline = new Color32[width * height];
                Color32 initial = white ? Color.white : Color.black;
                for (int i = 0; i < baseline.Length; ++i) baseline[i] = initial;
            }

            try
            {
                Image = new Texture2D(width, height, TextureFormat.RGBA32, false, false)
                {
                    hideFlags = HideFlags.HideAndDontSave, name = "Mochiri Mask (preview)",
                    wrapMode = TextureWrapMode.Repeat, filterMode = FilterMode.Bilinear
                };
                Image.SetPixels32(baseline);
                Publish();
            }
            catch { Dispose(); throw; }
        }

        public void Dispose()
        {
            if (Image) Object.DestroyImmediate(Image);
            Image = null;
        }

        public bool TryPick(Ray ray, out Pick hit)
        {
            hit = default;
            return model.Hit(ray, out hit.point, out hit.normal, out hit.triangle, out hit.uv);
        }

        // UV0 triangle lookup uses both winding directions (mirrored islands).
        // A black texel is a valid selection. Only the empty space between faces misses.
        public bool TryPickUV(Vector2 uv, out Pick hit)
        {
            hit = default;
            if (uv.x < 0 || uv.y < 0 || uv.x > 1 || uv.y > 1) return false;
            var indices = model.triangles;
            var coords = model.uv;
            for (int k = 0; k < indices.Length; k += 3)
            {
                int a = indices[k], b = indices[k+1], c = indices[k+2];
                Vector2 A = coords[a], B = coords[b], C = coords[c];
                if ((uv.x < A.x && uv.x < B.x && uv.x < C.x) ||
                    (uv.x > A.x && uv.x > B.x && uv.x > C.x) ||
                    (uv.y < A.y && uv.y < B.y && uv.y < C.y) ||
                    (uv.y > A.y && uv.y > B.y && uv.y > C.y)) continue;
                Vector2 u = B-A, v = C-A, d = uv-A;
                float det = u.x*v.y-u.y*v.x;
                if (Mathf.Abs(det) < 1e-12f) continue;
                float f = (d.x*v.y-d.y*v.x)/det, g = (u.x*d.y-u.y*d.x)/det;
                if (f < -1e-5f || g < -1e-5f || f+g > 1.00001f) continue;
                hit.triangle = k;
                hit.uv = uv;
                hit.point = (1-f-g)*model.p[a]+f*model.p[b]+g*model.p[c];
                hit.normal = ((1-f-g)*model.n[a]+f*model.n[b]+g*model.n[c]).normalized;
                return true;
            }
            return false;
        }

        public void Press(Pick hit)
        {
            model.Press(hit.point,hit.normal);
        }

        // Match the linear_repeat LOD 0 sample used by the vertex shader.
        int At(int x, int y) => ((y + height) % height) * width + (x + width) % width;
        float Read(NativeArray<Color32> pixels, Vector2 uv)
        {
            float x = uv.x * width - .5f, y = uv.y * height - .5f;
            int a = Mathf.FloorToInt(x), b = Mathf.FloorToInt(y);
            float low = Mathf.Lerp(linear[pixels[At(a,b)].r], linear[pixels[At(a+1,b)].r], x-a);
            float high = Mathf.Lerp(linear[pixels[At(a,b+1)].r], linear[pixels[At(a+1,b+1)].r], x-a);
            return Mathf.Lerp(low, high, y-b);
        }

        public float Sample(Vector2 uv) => Read(Image.GetRawTextureData<Color32>(), uv);
        void Publish()
        {
            Image.Apply(false, false);
            model.BindEdited(Image);
        }

        void Put(NativeArray<Color32> pixels, int index, float weight, float seamBase = -1)
        {
            if (weight <= 0) return;
            Color32 original = pixels[index];
            var value = new Pixel { index = index, weight = weight, original = original,
                from = seamBase < 0 ? linear[original.r] : seamBase };
            if (lookup.TryGetValue(index, out int slot))
            {
                if (seamBase >= 0 || weight > footprint[slot].weight) footprint[slot] = value;
                return;
            }
            lookup.Add(index, footprint.Count);
            footprint.Add(value);
        }

        // A soft radial profile in metres. Its slope is zero at both ends.
        static float Falloff(float distance, float radius)
        {
            float t = Mathf.Clamp01((1 - distance / radius) / .85f);
            return t * t * (3 - 2 * t);
        }

        void Rasterize(NativeArray<Color32> pixels, int a, int b, int c, Vector3 origin, float radius)
        {
            Vector2 A = model.uv[a] * width, B = model.uv[b] * width, C = model.uv[c] * width;
            Vector2 u = B-A, v = C-A;
            float det = u.x*v.y - u.y*v.x;
            if (Mathf.Abs(det) < 1e-7f) return;
            Vector2 lo = Vector2.Min(A, Vector2.Min(B,C)), hi = Vector2.Max(A, Vector2.Max(B,C));
            int x0 = Mathf.Max(0, Mathf.FloorToInt(lo.x)), x1 = Mathf.Min(width-1, Mathf.FloorToInt(hi.x));
            int y0 = Mathf.Max(0, Mathf.FloorToInt(lo.y)), y1 = Mathf.Min(height-1, Mathf.FloorToInt(hi.y));
            Vector3 p = model.p[a]-origin, du = model.p[b]-model.p[a], dv = model.p[c]-model.p[a];
            for (int y = y0; y <= y1; ++y)
            for (int x = x0; x <= x1; ++x)
            {
                float s = x+.5f-A.x, t = y+.5f-A.y;
                float f = (s*v.y-t*v.x)/det, g = (t*u.x-s*u.y)/det;
                if (f < -1e-5f || g < -1e-5f || f+g > 1.00001f) continue;
                var offset = p+du*f+dv*g;
                if (offset.sqrMagnitude < radius*radius)
                    Put(pixels, y*width+x, Falloff(offset.magnitude,radius));
            }
        }

        // Walk connected faces only. A sphere can intersect an edge without containing
        // either endpoint, especially on a coarse mesh. Weld only for traversal, never edit geometry.
        void Enqueue(int k)
        {
            if (visited[k/3] == generation) return;
            visited[k/3] = generation;
            pending.Enqueue(k);
        }

        void Build(NativeArray<Color32> pixels, Mark mark)
        {
            footprint.Clear();
            lookup.Clear();
            seams.Clear();
            pending.Clear();
            ++generation;
            Enqueue(mark.center.triangle);
            var indices = model.triangles;
            Vector3 center = mark.center.point;
            float r = mark.radiusMm * .001f;
            while (pending.Count > 0)
            {
                int k = pending.Dequeue();
                Rasterize(pixels, indices[k], indices[k+1], indices[k+2], center, r);
                for (int j = 0; j < 3; ++j)
                {
                    int a = indices[k+j], b = indices[k+(j+1)%3];
                    Joint start = joints[a], end = joints[b];
                    Vector3 delta = model.p[a]-center;
                    if (delta.sqrMagnitude < r*r && start.visit != generation)
                    {
                        start.visit = generation;
                        if (start.vertices.Count > 1) seams.Add(start);
                    }
                    Vector3 edge = model.p[b]-model.p[a];
                    float f = Mathf.Clamp01(-Vector3.Dot(delta,edge) / Mathf.Max(edge.sqrMagnitude,1e-14f));
                    if ((delta+edge*f).sqrMagnitude > r*r) continue;
                    foreach (int other in start.corners)
                        if (visited[other/3] != generation && end.corners.Contains(other)) Enqueue(other);
                }
            }
            // Give all UV copies of a touched joint the same four bilinear taps,
            // including taps just outside an island. Read from the unmodified stamp base.
            foreach (var joint in seams)
            {
                float from = 0;
                foreach (int i in joint.vertices) from += Read(pixels,model.uv[i]);
                from /= joint.vertices.Count;
                float weight = Falloff(Vector3.Distance(center,model.p[joint.vertices[0]]), r);
                foreach (int i in joint.vertices)
                {
                    int x = Mathf.FloorToInt(model.uv[i].x*width-.5f);
                    int y = Mathf.FloorToInt(model.uv[i].y*height-.5f);
                    for (int v = 0; v <= 1; ++v)
                    for (int u = 0; u <= 1; ++u)
                        Put(pixels, At(x+u,y+v), weight, from);
                }
            }
        }

        void ApplyMark(Mark mark, bool replace)
        {
            var pixels = Image.GetRawTextureData<Color32>();
            bool reuse = replace && cached && previous.center.triangle == mark.center.triangle
                && previous.center.point.Equals(mark.center.point) && previous.radiusMm == mark.radiusMm;
            if (!reuse)
            {
                if (replace && cached)
                    foreach (var p in footprint) pixels[p.index] = p.original;
                Build(pixels, mark);
            }
            foreach (var p in footprint)
            {
                float weight = Mathf.Lerp(p.from,mark.strength,p.weight);
                byte gray = encoded[Mathf.RoundToInt(Mathf.Clamp01(weight)*65535f)];
                pixels[p.index] = new Color32(gray,gray,gray,p.original.a);
            }
            previous = mark;
            cached = true;
        }

        public void Paint(Mark mark, bool replaceLast)
        {
            ApplyMark(mark, replaceLast);
            Publish();
        }

        public void Rebuild(IList<Mark> history, int count)
        {
            Image.SetPixels32(baseline);
            cached = false;
            footprint.Clear();
            lookup.Clear();
            for (int i = 0; i < count; ++i) ApplyMark(history[i],false);
            Publish();
        }

        public byte[] Encode()
        {
            var png = Image.EncodeToPNG();
            if (png == null || png.Length < 8) throw new IOException("PNG を作成できません。");
            return png;
        }

        // A new file only. Never replace a user's image or its importer settings.
        public void SaveNew(string path)
        {
            if (!path.StartsWith("Assets/",StringComparison.Ordinal) || path.Contains("..") || path.Contains("\\") ||
                !path.EndsWith(".png",StringComparison.OrdinalIgnoreCase) || File.Exists(path+".meta"))
                throw new IOException("Assets 内で未使用の PNG ファイル名を選んでください。");
            if (File.Exists(path)) throw new IOException("すでに存在するファイルには保存できません。");
            var png = Encode();
            using (var stream = new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                stream.Write(png,0,png.Length);
            AssetDatabase.ImportAsset(path,ImportAssetOptions.ForceSynchronousImport);
            var importer = AssetImporter.GetAtPath(path) as TextureImporter;
            if (!importer) throw new IOException("PNG を保存しましたが、Unity が読み込めませんでした。");
            importer.textureType = TextureImporterType.Default;
            importer.sRGBTexture = true;
            importer.alphaIsTransparency = false;
            importer.npotScale = TextureImporterNPOTScale.None;
            importer.maxTextureSize = width;
            importer.textureCompression = TextureImporterCompression.Uncompressed;
            importer.crunchedCompression = false;
            importer.mipmapEnabled = false;
            importer.filterMode = FilterMode.Bilinear;
            importer.wrapMode = TextureWrapMode.Repeat;
            importer.SaveAndReimport();
            var asset = AssetDatabase.LoadAssetAtPath<Texture2D>(path);
            if (!asset || asset.width != width || asset.height != height)
                throw new IOException("PNG は保存済みです。Unity のプラットフォーム別の解像度設定を確認してください。");
        }
    }
}
