using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using HoboBike.Core;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace HoboBike.GameBridge
{
    /// <summary>
    /// Pure-managed URP/Lit runtime .glb loader & 16-skin cache for BepInEx 6 IL2CPP.
    /// Uses ONLY verified unstripped IL2CPP APIs:
    /// - ImageConversion.LoadImage(Texture2D, Il2CppStructArray&lt;byte&gt;, bool) [Cached=True]
    /// - Mesh.vertices / normals / uv / subMeshCount / SetTriangles(Il2CppStructArray&lt;int&gt;, int) [Cached=True]
    /// - Material SetTexture / SetColor / SetFloat / SetInt / EnableKeyword / SetOverrideTag [Cached=True]
    ///
    /// Coordinate conversion (right-handed glTF +Y up/+Z fwd/+X left -> left-handed Unity +Y up/+Z fwd/+X right):
    /// - Pos/Normal: (-x, y, z)
    /// - Quaternion: (qx, -qy, -qz, qw)
    /// - Triangle winding: (i0, i2, i1)
    /// - UV0: (u, 1 - v)
    /// </summary>
    public sealed class GlbModelLoader
    {
        // 1.30x world scale (matches vanilla Hobo: Tough Life character scale & Blender-verified 1:1 seated rider ergonomics)
        public const float BikeWorldScale = 1.30f;

        private static readonly int BaseMapId = Shader.PropertyToID("_BaseMap");
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int MetallicId = Shader.PropertyToID("_Metallic");
        private static readonly int SmoothnessId = Shader.PropertyToID("_Smoothness");
        private static readonly int AlphaClipId = Shader.PropertyToID("_AlphaClip");
        private static readonly int CutoffId = Shader.PropertyToID("_Cutoff");
        private static readonly int CullId = Shader.PropertyToID("_Cull");
        private static readonly int SurfaceId = Shader.PropertyToID("_Surface");

        private readonly Dictionary<BikeQualityTier, GameObject> _templates = new();
        private readonly Dictionary<BikeQualityTier, Material> _baseMainMaterials = new();
        private readonly Dictionary<(BikeQualityTier Tier, byte SkinIndex), Material> _skinMaterialCache = new();
        private readonly List<UnityEngine.Object> _ownedAssets = new();

        private string _modelsDir = string.Empty;
        private Shader? _urpLitShader;

        public bool HasTemplate(BikeQualityTier tier) => _templates.ContainsKey(tier) && _templates[tier] != null;

        public void EnsureLoaded()
        {
            if (_templates.Count == 4)
                return;

            _modelsDir = ResolveModelsDirectory();
            _urpLitShader = Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard")
                ?? Shader.Find("Sprites/Default");

            if (string.IsNullOrEmpty(_modelsDir) || !Directory.Exists(_modelsDir))
            {
                BikePlugin.LogSource.LogWarning($"[GlbLoader] Models directory not found (searched near plugin DLL). Falling back to vanilla static meshes.");
                return;
            }

            LoadTierTemplate(BikeQualityTier.Rusty, "bike_rusty");
            LoadTierTemplate(BikeQualityTier.Street, "bike_street");
            LoadTierTemplate(BikeQualityTier.Sport, "bike_sport");
            LoadTierTemplate(BikeQualityTier.Luxury, "bike_luxury");

            // Pre-warm all 16 skin textures up front using Span bulk copy so mid-gameplay spawning/laundering never stalls!
            PrewarmAllSkins();

            BikePlugin.LogSource.LogInfo($"[GlbLoader] Loaded {_templates.Count}/4 articulated .glb bicycle templates and {_skinMaterialCache.Count} skins from '{_modelsDir}'.");
        }

        private void PrewarmAllSkins()
        {
            for (int t = 0; t < 4; t++)
            {
                var tier = (BikeQualityTier)t;
                if (!_baseMainMaterials.ContainsKey(tier))
                    continue;
                for (byte s = 1; s <= 3; s++)
                    GetOrLoadSkinMaterial(tier, s);
            }
        }

        public GameObject? InstantiateTierVisual(BikeQualityTier tier, Transform parent)
        {
            if (!_templates.TryGetValue(tier, out var tpl) || tpl == null)
                return null;

            var inst = UnityEngine.Object.Instantiate(tpl, parent);
            inst.name = $"Visual_{tier}";
            inst.SetActive(true);
            inst.transform.localPosition = Vector3.zero;
            inst.transform.localRotation = Quaternion.identity;
            inst.transform.localScale = new Vector3(BikeWorldScale, BikeWorldScale, BikeWorldScale);
            return inst;
        }

        public Material? GetOrLoadSkinMaterial(BikeQualityTier tier, byte skinIndex)
        {
            skinIndex = (byte)Math.Clamp((int)skinIndex, 0, 3);
            var key = (tier, skinIndex);
            if (_skinMaterialCache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            if (!_baseMainMaterials.TryGetValue(tier, out var baseMat) || baseMat == null)
                return null;

            string prefix = GetTierPrefix(tier);
            string skinPath = Path.Combine(_modelsDir, $"{prefix}_skin{skinIndex}.png");
            if (!File.Exists(skinPath))
            {
                _skinMaterialCache[key] = baseMat;
                return baseMat;
            }

            try
            {
                byte[] pngBytes = File.ReadAllBytes(skinPath);
                var tex = LoadTextureFromBytes(pngBytes, $"{prefix}_skin{skinIndex}");
                if (tex == null)
                    return baseMat;

                var mat = new Material(baseMat);
                mat.name = $"Mat_BikeMain_{prefix}_s{skinIndex}";
                mat.SetTexture(BaseMapId, tex);
                mat.SetTexture(MainTexId, tex);
                mat.mainTexture = tex;
                _ownedAssets.Add(mat);
                _skinMaterialCache[key] = mat;
                return mat;
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogWarning($"[GlbLoader] Failed loading skin '{skinPath}': {ex.Message}");
                return baseMat;
            }
        }

        public void Dispose()
        {
            foreach (var tpl in _templates.Values)
            {
                if (tpl != null) UnityEngine.Object.Destroy(tpl);
            }
            _templates.Clear();
            _baseMainMaterials.Clear();
            _skinMaterialCache.Clear();

            for (int i = 0; i < _ownedAssets.Count; i++)
            {
                if (_ownedAssets[i] != null)
                    UnityEngine.Object.Destroy(_ownedAssets[i]);
            }
            _ownedAssets.Clear();
        }

        private void LoadTierTemplate(BikeQualityTier tier, string prefix)
        {
            if (_templates.ContainsKey(tier) && _templates[tier] != null)
                return;

            string glbPath = Path.Combine(_modelsDir, $"{prefix}.glb");
            if (!File.Exists(glbPath))
            {
                BikePlugin.LogSource.LogWarning($"[GlbLoader] Missing model file: {glbPath}");
                return;
            }

            try
            {
                byte[] bytes = File.ReadAllBytes(glbPath);
                var scene = GlbBinaryParser.Parse(bytes);

                // 1. Decode embedded textures
                var unityTextures = new Texture2D?[scene.Images.Count];
                for (int i = 0; i < scene.Images.Count; i++)
                {
                    var img = scene.Images[i];
                    if (img.Bytes.Length > 0)
                        unityTextures[i] = LoadTextureFromBytes(img.Bytes, $"{prefix}_img{i}");
                }

                // 2. Build URP/Lit materials (with full Alpha Clip + Double-Sided support for Mat_BikeChain!)
                var unityMaterials = new Material[scene.Materials.Count];
                for (int i = 0; i < scene.Materials.Count; i++)
                {
                    var mData = scene.Materials[i];
                    var mat = BuildUrpMaterial(mData, unityTextures);
                    unityMaterials[i] = mat;
                    _ownedAssets.Add(mat);

                    if (mData.Name.StartsWith("Mat_BikeMain", StringComparison.OrdinalIgnoreCase))
                    {
                        _baseMainMaterials[tier] = mat;
                        _skinMaterialCache[(tier, 0)] = mat;
                    }
                }

                // 3. Build Unity Meshes (multi-primitive -> multi-submesh)
                var unityMeshes = new (Mesh Mesh, Material[] SubMats)[scene.Meshes.Count];
                for (int i = 0; i < scene.Meshes.Count; i++)
                {
                    unityMeshes[i] = BuildUnityMesh(scene.Meshes[i], unityMaterials);
                    _ownedAssets.Add(unityMeshes[i].Mesh);
                }

                // 4. Construct inactive GameObject template hierarchy
                var templateRoot = new GameObject($"HoboBike_GlbTpl_{prefix}");
                UnityEngine.Object.DontDestroyOnLoad(templateRoot);
                templateRoot.SetActive(false);

                for (int i = 0; i < scene.RootNodeIndices.Count; i++)
                {
                    int rootIdx = scene.RootNodeIndices[i];
                    if (rootIdx >= 0 && rootIdx < scene.Nodes.Count)
                        BuildNodeHierarchy(scene, rootIdx, templateRoot.transform, unityMeshes);
                }

                _templates[tier] = templateRoot;
                BikePlugin.LogSource.LogInfo(
                    $"[GlbLoader] Loaded {prefix}.glb: {scene.Nodes.Count} nodes, {scene.Meshes.Count} meshes, {scene.Materials.Count} materials.");
            }
            catch (Exception ex)
            {
                BikePlugin.LogSource.LogError($"[GlbLoader] Error loading '{glbPath}': {ex}");
            }
        }

        private void BuildNodeHierarchy(
            GlbSceneData scene,
            int nodeIdx,
            Transform parent,
            (Mesh Mesh, Material[] SubMats)[] unityMeshes)
        {
            var n = scene.Nodes[nodeIdx];
            var go = new GameObject(string.IsNullOrEmpty(n.Name) ? $"Node_{nodeIdx}" : n.Name);
            go.transform.SetParent(parent, false);

            // Convert right-handed glTF TRS -> left-handed Unity TRS (X-axis mirror)
            go.transform.localPosition = new Vector3(-n.Translation.X, n.Translation.Y, n.Translation.Z);
            go.transform.localRotation = new Quaternion(n.Rotation.X, -n.Rotation.Y, -n.Rotation.Z, n.Rotation.W);
            go.transform.localScale = new Vector3(n.Scale.X, n.Scale.Y, n.Scale.Z);

            if (n.MeshIndex >= 0 && n.MeshIndex < unityMeshes.Length)
            {
                var (mesh, subMats) = unityMeshes[n.MeshIndex];
                if (mesh != null)
                {
                    var mf = go.AddComponent<MeshFilter>();
                    mf.sharedMesh = mesh;
                    var mr = go.AddComponent<MeshRenderer>();
                    var il2Mats = new Il2CppReferenceArray<Material>(subMats.Length);
                    for (int m = 0; m < subMats.Length; m++)
                        il2Mats[m] = subMats[m];
                    mr.sharedMaterials = il2Mats;
                }
            }

            for (int c = 0; c < n.Children.Length; c++)
            {
                int childIdx = n.Children[c];
                if (childIdx >= 0 && childIdx < scene.Nodes.Count)
                    BuildNodeHierarchy(scene, childIdx, go.transform, unityMeshes);
            }
        }

        private (Mesh Mesh, Material[] SubMats) BuildUnityMesh(GlbMeshData meshData, Material[] unityMaterials)
        {
            int totalVerts = 0;
            bool anyNormals = false;
            bool anyUvs = false;
            for (int p = 0; p < meshData.Primitives.Count; p++)
            {
                var pr = meshData.Primitives[p];
                totalVerts += pr.Positions.Length;
                if (pr.Normals.Length == pr.Positions.Length && pr.Positions.Length > 0) anyNormals = true;
                if (pr.TexCoords0.Length == pr.Positions.Length && pr.Positions.Length > 0) anyUvs = true;
            }

            var verts = new Il2CppStructArray<Vector3>(totalVerts);
            var norms = anyNormals ? new Il2CppStructArray<Vector3>(totalVerts) : null;
            var uvs = anyUvs ? new Il2CppStructArray<Vector2>(totalVerts) : null;
            Span<Vector3> vertsSpan = verts.AsSpan();
            Span<Vector3> normsSpan = norms != null ? norms.AsSpan() : Span<Vector3>.Empty;
            Span<Vector2> uvsSpan = uvs != null ? uvs.AsSpan() : Span<Vector2>.Empty;

            var subIndices = new List<Il2CppStructArray<int>>(meshData.Primitives.Count);
            var subMats = new Material[meshData.Primitives.Count];

            int vOffset = 0;
            for (int p = 0; p < meshData.Primitives.Count; p++)
            {
                var pr = meshData.Primitives[p];
                int nVerts = pr.Positions.Length;

                for (int i = 0; i < nVerts; i++)
                {
                    var vp = pr.Positions[i];
                    ref Vector3 ov = ref vertsSpan[vOffset + i];
                    ov.x = -vp.X;
                    ov.y = vp.Y;
                    ov.z = vp.Z;

                    if (norms != null)
                    {
                        ref Vector3 on = ref normsSpan[vOffset + i];
                        if (i < pr.Normals.Length)
                        {
                            var vn = pr.Normals[i];
                            on.x = -vn.X;
                            on.y = vn.Y;
                            on.z = vn.Z;
                        }
                        else
                        {
                            on.x = 0f;
                            on.y = 1f;
                            on.z = 0f;
                        }
                    }

                    if (uvs != null)
                    {
                        ref Vector2 ou = ref uvsSpan[vOffset + i];
                        if (i < pr.TexCoords0.Length)
                        {
                            var vt = pr.TexCoords0[i];
                            // Flip V from glTF top-left origin to Unity bottom-left Texture2D origin!
                            ou.x = vt.X;
                            ou.y = 1f - vt.Y;
                        }
                        else
                        {
                            ou.x = 0f;
                            ou.y = 0f;
                        }
                    }
                }

                // Flip triangle winding (i0, i2, i1) to match X-axis handedness mirror
                int idxCount = (pr.Indices.Length / 3) * 3;
                var tris = new Il2CppStructArray<int>(idxCount);
                Span<int> trisSpan = tris.AsSpan();
                for (int t = 0; t < idxCount; t += 3)
                {
                    trisSpan[t] = vOffset + pr.Indices[t];
                    trisSpan[t + 1] = vOffset + pr.Indices[t + 2];
                    trisSpan[t + 2] = vOffset + pr.Indices[t + 1];
                }
                subIndices.Add(tris);

                subMats[p] = (pr.MaterialIndex >= 0 && pr.MaterialIndex < unityMaterials.Length)
                    ? unityMaterials[pr.MaterialIndex]
                    : CreateFallbackMaterial();

                vOffset += nVerts;
            }

            var mesh = new Mesh { name = meshData.Name };
            if (totalVerts > 65000)
                mesh.indexFormat = UnityEngine.Rendering.IndexFormat.UInt32;

            mesh.vertices = verts;
            if (norms != null) mesh.normals = norms;
            if (uvs != null) mesh.uv = uvs;

            mesh.subMeshCount = subIndices.Count;
            for (int s = 0; s < subIndices.Count; s++)
                mesh.SetTriangles(subIndices[s], s);

            if (norms == null)
                mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return (mesh, subMats);
        }

        private Material BuildUrpMaterial(GlbMaterialData mData, Texture2D?[] textures)
        {
            var mat = new Material(_urpLitShader);
            mat.name = string.IsNullOrEmpty(mData.Name) ? "GlbMat" : mData.Name;

            var col = new Color(mData.BaseColorR, mData.BaseColorG, mData.BaseColorB, mData.BaseColorA);
            mat.SetColor(BaseColorId, col);
            mat.SetColor(ColorId, col);
            mat.SetFloat(MetallicId, Mathf.Clamp01(mData.MetallicFactor));
            // glTF Roughness -> Unity URP Smoothness = 1 - Roughness
            mat.SetFloat(SmoothnessId, Mathf.Clamp01(1f - mData.RoughnessFactor));

            if (mData.BaseColorImageIndex >= 0 && mData.BaseColorImageIndex < textures.Length)
            {
                var tex = textures[mData.BaseColorImageIndex];
                if (tex != null)
                {
                    mat.SetTexture(BaseMapId, tex);
                    mat.SetTexture(MainTexId, tex);
                    mat.mainTexture = tex;
                }
            }

            // Double-sided meshes (chainring, disc rotors, chain strip) -> Cull Off (0)
            if (mData.DoubleSided)
                mat.SetInt(CullId, 0);

            // Alpha Cutout (MASK) for perforated disc brake rotors, chainrings & chain
            if (string.Equals(mData.AlphaMode, "MASK", StringComparison.OrdinalIgnoreCase))
            {
                mat.SetFloat(SurfaceId, 0f); // Opaque surface with Alpha Clip
                mat.SetFloat(AlphaClipId, 1f);
                mat.SetFloat(CutoffId, Mathf.Clamp(mData.AlphaCutoff, 0.05f, 0.95f));
                mat.EnableKeyword("_ALPHATEST_ON");
                mat.SetOverrideTag("RenderType", "TransparentCutout");
                mat.renderQueue = 2450; // AlphaTest
            }

            return mat;
        }

        private Material CreateFallbackMaterial()
        {
            var m = new Material(_urpLitShader);
            m.SetColor(BaseColorId, new Color(0.65f, 0.65f, 0.68f, 1f));
            _ownedAssets.Add(m);
            return m;
        }

        private Texture2D? LoadTextureFromBytes(byte[] data, string name)
        {
            if (data == null || data.Length == 0)
                return null;

            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
            tex.name = name;
            var il2Bytes = new Il2CppStructArray<byte>(data.Length);
            data.AsSpan().CopyTo(il2Bytes.AsSpan());

            // markNonReadable: true uploads straight to GPU and releases duplicate CPU texture memory immediately
            if (!ImageConversion.LoadImage(tex, il2Bytes, true))
            {
                UnityEngine.Object.Destroy(tex);
                return null;
            }

            tex.filterMode = FilterMode.Trilinear;
            tex.wrapMode = TextureWrapMode.Repeat;
            tex.anisoLevel = 4;
            _ownedAssets.Add(tex);
            return tex;
        }

        public static string GetTierPrefix(BikeQualityTier tier) => tier switch
        {
            BikeQualityTier.Rusty => "bike_rusty",
            BikeQualityTier.Street => "bike_street",
            BikeQualityTier.Sport => "bike_sport",
            BikeQualityTier.Luxury => "bike_luxury",
            _ => "bike_street"
        };

        private static string ResolveModelsDirectory()
        {
            try
            {
                string dllPath = Assembly.GetExecutingAssembly().Location;
                string? dllDir = Path.GetDirectoryName(dllPath);
                if (!string.IsNullOrEmpty(dllDir))
                {
                    string candidate = Path.Combine(dllDir, "models");
                    if (Directory.Exists(candidate))
                        return candidate;
                }
            }
            catch { }

            string fallback = Path.Combine(BepInEx.Paths.PluginPath, "HoboBike", "models");
            if (Directory.Exists(fallback))
                return fallback;

            return string.Empty;
        }
    }
}
