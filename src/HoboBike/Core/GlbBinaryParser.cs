using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HoboBike.Core
{
    public readonly struct Vec2
    {
        public float X { get; }
        public float Y { get; }
        public Vec2(float x, float y) { X = x; Y = y; }
    }

    public readonly struct Quat4
    {
        public float X { get; }
        public float Y { get; }
        public float Z { get; }
        public float W { get; }
        public Quat4(float x, float y, float z, float w) { X = x; Y = y; Z = z; W = w; }
        public static Quat4 Identity => new(0f, 0f, 0f, 1f);
    }

    public sealed class GlbNodeData
    {
        public string Name { get; set; } = string.Empty;
        public int MeshIndex { get; set; } = -1;
        public int[] Children { get; set; } = Array.Empty<int>();
        public Vec3 Translation { get; set; } = Vec3.Zero;
        public Quat4 Rotation { get; set; } = Quat4.Identity;
        public Vec3 Scale { get; set; } = new(1f, 1f, 1f);
    }

    public sealed class GlbPrimitiveData
    {
        public int MaterialIndex { get; set; } = -1;
        public Vec3[] Positions { get; set; } = Array.Empty<Vec3>();
        public Vec3[] Normals { get; set; } = Array.Empty<Vec3>();
        public Vec2[] TexCoords0 { get; set; } = Array.Empty<Vec2>();
        public int[] Indices { get; set; } = Array.Empty<int>();
    }

    public sealed class GlbMeshData
    {
        public string Name { get; set; } = string.Empty;
        public List<GlbPrimitiveData> Primitives { get; } = new();
    }

    public sealed class GlbMaterialData
    {
        public string Name { get; set; } = string.Empty;
        public float BaseColorR { get; set; } = 1f;
        public float BaseColorG { get; set; } = 1f;
        public float BaseColorB { get; set; } = 1f;
        public float BaseColorA { get; set; } = 1f;
        public float MetallicFactor { get; set; } = 0f;
        public float RoughnessFactor { get; set; } = 0.6f;
        public int BaseColorImageIndex { get; set; } = -1;
        public string AlphaMode { get; set; } = "OPAQUE";
        public float AlphaCutoff { get; set; } = 0.5f;
        public bool DoubleSided { get; set; }
    }

    public sealed class GlbImageData
    {
        public string Name { get; set; } = string.Empty;
        public string MimeType { get; set; } = string.Empty;
        public byte[] Bytes { get; set; } = Array.Empty<byte>();
    }

    public sealed class GlbSceneData
    {
        public List<GlbNodeData> Nodes { get; } = new();
        public List<int> RootNodeIndices { get; } = new();
        public List<GlbMeshData> Meshes { get; } = new();
        public List<GlbMaterialData> Materials { get; } = new();
        public List<GlbImageData> Images { get; } = new();
    }

    /// <summary>
    /// Zero-reflection, pure C# binary glTF 2.0 (.glb) parser safe for IL2CPP and unit-testable in xUnit.
    /// Extracts node hierarchy (with TRS), multi-primitive meshes (positions/normals/UV0/indices),
    /// PBR materials (including Alpha MASK + DoubleSided), and embedded PNG/JPEG image byte buffers.
    /// </summary>
    public static class GlbBinaryParser
    {
        private const uint MagicGlTf = 0x46546C67; // "glTF"
        private const uint ChunkJson = 0x4E4F534A; // "JSON"
        private const uint ChunkBin = 0x004E4942;  // "BIN\0"

        public static GlbSceneData Parse(byte[] glbBytes)
        {
            if (glbBytes == null || glbBytes.Length < 20)
                throw new InvalidOperationException("GLB buffer too short.");

            uint magic = BitConverter.ToUInt32(glbBytes, 0);
            uint version = BitConverter.ToUInt32(glbBytes, 4);
            if (magic != MagicGlTf || version != 2)
                throw new InvalidOperationException($"Unsupported GLB header: magic=0x{magic:X8}, ver={version}.");

            string? jsonText = null;
            int binOffset = -1;
            int binLength = 0;

            int pos = 12;
            while (pos + 8 <= glbBytes.Length)
            {
                int chunkLen = BitConverter.ToInt32(glbBytes, pos);
                uint chunkType = BitConverter.ToUInt32(glbBytes, pos + 4);
                pos += 8;
                if (chunkLen < 0 || pos + chunkLen > glbBytes.Length)
                    break;

                if (chunkType == ChunkJson && jsonText == null)
                {
                    jsonText = Encoding.UTF8.GetString(glbBytes, pos, chunkLen);
                }
                else if (chunkType == ChunkBin && binOffset < 0)
                {
                    binOffset = pos;
                    binLength = chunkLen;
                }
                pos += chunkLen;
            }

            if (string.IsNullOrEmpty(jsonText))
                throw new InvalidOperationException("GLB missing JSON chunk.");

            var root = MiniJson.Parse(jsonText);
            var scene = new GlbSceneData();

            var bufferViews = ReadBufferViews(root["bufferViews"]);
            var accessors = ReadAccessors(root["accessors"]);

            // 1. Images
            var imagesJson = root["images"];
            if (imagesJson.Arr != null)
            {
                for (int i = 0; i < imagesJson.Arr.Count; i++)
                {
                    var imgJ = imagesJson.Arr[i];
                    var imgData = new GlbImageData
                    {
                        Name = imgJ["name"].Str ?? $"image_{i}",
                        MimeType = imgJ["mimeType"].Str ?? string.Empty
                    };
                    int bvIdx = imgJ["bufferView"].AsInt(-1);
                    if (bvIdx >= 0 && bvIdx < bufferViews.Count && binOffset >= 0)
                    {
                        var bv = bufferViews[bvIdx];
                        if (bv.ByteOffset >= 0 && bv.ByteOffset + bv.ByteLength <= binLength)
                        {
                            var slice = new byte[bv.ByteLength];
                            Buffer.BlockCopy(glbBytes, binOffset + bv.ByteOffset, slice, 0, bv.ByteLength);
                            imgData.Bytes = slice;
                        }
                    }
                    scene.Images.Add(imgData);
                }
            }

            // 2. Textures -> map texture index to image source index
            var texToImage = new List<int>();
            var texturesJson = root["textures"];
            if (texturesJson.Arr != null)
            {
                for (int i = 0; i < texturesJson.Arr.Count; i++)
                    texToImage.Add(texturesJson.Arr[i]["source"].AsInt(-1));
            }

            // 3. Materials
            var matsJson = root["materials"];
            if (matsJson.Arr != null)
            {
                for (int i = 0; i < matsJson.Arr.Count; i++)
                {
                    var mJ = matsJson.Arr[i];
                    var mat = new GlbMaterialData
                    {
                        Name = mJ["name"].Str ?? $"mat_{i}",
                        AlphaMode = mJ["alphaMode"].Str ?? "OPAQUE",
                        AlphaCutoff = mJ["alphaCutoff"].AsFloat(0.5f),
                        DoubleSided = mJ["doubleSided"].AsBool(false)
                    };

                    var pbr = mJ["pbrMetallicRoughness"];
                    if (pbr.Obj != null)
                    {
                        var bcf = pbr["baseColorFactor"].Arr;
                        if (bcf != null && bcf.Count >= 4)
                        {
                            mat.BaseColorR = bcf[0].AsFloat(1f);
                            mat.BaseColorG = bcf[1].AsFloat(1f);
                            mat.BaseColorB = bcf[2].AsFloat(1f);
                            mat.BaseColorA = bcf[3].AsFloat(1f);
                        }
                        mat.MetallicFactor = pbr["metallicFactor"].AsFloat(0f);
                        mat.RoughnessFactor = pbr["roughnessFactor"].AsFloat(0.55f);

                        var bct = pbr["baseColorTexture"];
                        if (bct.Obj != null)
                        {
                            int tIdx = bct["index"].AsInt(-1);
                            if (tIdx >= 0 && tIdx < texToImage.Count)
                                mat.BaseColorImageIndex = texToImage[tIdx];
                        }
                    }

                    scene.Materials.Add(mat);
                }
            }

            // 4. Meshes
            var meshesJson = root["meshes"];
            if (meshesJson.Arr != null)
            {
                for (int i = 0; i < meshesJson.Arr.Count; i++)
                {
                    var meshJ = meshesJson.Arr[i];
                    var meshData = new GlbMeshData { Name = meshJ["name"].Str ?? $"mesh_{i}" };
                    var prims = meshJ["primitives"].Arr;
                    if (prims != null)
                    {
                        for (int p = 0; p < prims.Count; p++)
                        {
                            var pJ = prims[p];
                            var attrs = pJ["attributes"];
                            int posAcc = attrs["POSITION"].AsInt(-1);
                            if (posAcc < 0 || posAcc >= accessors.Count) continue;

                            var prim = new GlbPrimitiveData
                            {
                                MaterialIndex = pJ["material"].AsInt(-1),
                                Positions = ReadVec3Array(glbBytes, binOffset, binLength, bufferViews, accessors[posAcc])
                            };

                            int normAcc = attrs["NORMAL"].AsInt(-1);
                            if (normAcc >= 0 && normAcc < accessors.Count)
                                prim.Normals = ReadVec3Array(glbBytes, binOffset, binLength, bufferViews, accessors[normAcc]);

                            int uvAcc = attrs["TEXCOORD_0"].AsInt(-1);
                            if (uvAcc >= 0 && uvAcc < accessors.Count)
                                prim.TexCoords0 = ReadVec2Array(glbBytes, binOffset, binLength, bufferViews, accessors[uvAcc]);

                            int idxAcc = pJ["indices"].AsInt(-1);
                            if (idxAcc >= 0 && idxAcc < accessors.Count)
                            {
                                prim.Indices = ReadIndexArray(glbBytes, binOffset, binLength, bufferViews, accessors[idxAcc]);
                            }
                            else
                            {
                                var seq = new int[prim.Positions.Length];
                                for (int k = 0; k < seq.Length; k++) seq[k] = k;
                                prim.Indices = seq;
                            }

                            meshData.Primitives.Add(prim);
                        }
                    }
                    scene.Meshes.Add(meshData);
                }
            }

            // 5. Nodes
            var nodesJson = root["nodes"];
            if (nodesJson.Arr != null)
            {
                for (int i = 0; i < nodesJson.Arr.Count; i++)
                {
                    var nJ = nodesJson.Arr[i];
                    var node = new GlbNodeData
                    {
                        Name = nJ["name"].Str ?? $"node_{i}",
                        MeshIndex = nJ["mesh"].AsInt(-1)
                    };

                    var chArr = nJ["children"].Arr;
                    if (chArr != null && chArr.Count > 0)
                    {
                        node.Children = new int[chArr.Count];
                        for (int c = 0; c < chArr.Count; c++)
                            node.Children[c] = chArr[c].AsInt(-1);
                    }

                    var tArr = nJ["translation"].Arr;
                    if (tArr != null && tArr.Count >= 3)
                        node.Translation = new Vec3(tArr[0].AsFloat(0f), tArr[1].AsFloat(0f), tArr[2].AsFloat(0f));

                    var rArr = nJ["rotation"].Arr;
                    if (rArr != null && rArr.Count >= 4)
                        node.Rotation = new Quat4(rArr[0].AsFloat(0f), rArr[1].AsFloat(0f), rArr[2].AsFloat(0f), rArr[3].AsFloat(1f));

                    var sArr = nJ["scale"].Arr;
                    if (sArr != null && sArr.Count >= 3)
                        node.Scale = new Vec3(sArr[0].AsFloat(1f), sArr[1].AsFloat(1f), sArr[2].AsFloat(1f));

                    scene.Nodes.Add(node);
                }
            }

            // 6. Scene root nodes
            int defaultScene = root["scene"].AsInt(0);
            var scenesArr = root["scenes"].Arr;
            if (scenesArr != null && defaultScene >= 0 && defaultScene < scenesArr.Count)
            {
                var rNodes = scenesArr[defaultScene]["nodes"].Arr;
                if (rNodes != null)
                {
                    for (int i = 0; i < rNodes.Count; i++)
                        scene.RootNodeIndices.Add(rNodes[i].AsInt(-1));
                }
            }
            if (scene.RootNodeIndices.Count == 0 && scene.Nodes.Count > 0)
            {
                // Fallback: collect all nodes not referenced as a child
                var isChild = new bool[scene.Nodes.Count];
                for (int i = 0; i < scene.Nodes.Count; i++)
                {
                    foreach (int c in scene.Nodes[i].Children)
                        if (c >= 0 && c < isChild.Length) isChild[c] = true;
                }
                for (int i = 0; i < isChild.Length; i++)
                    if (!isChild[i]) scene.RootNodeIndices.Add(i);
            }

            return scene;
        }

        private readonly struct BufferViewInfo
        {
            public int ByteOffset { get; init; }
            public int ByteLength { get; init; }
            public int ByteStride { get; init; }
        }

        private readonly struct AccessorInfo
        {
            public int BufferView { get; init; }
            public int ByteOffset { get; init; }
            public int ComponentType { get; init; }
            public int Count { get; init; }
        }

        private static List<BufferViewInfo> ReadBufferViews(JsonVal arrVal)
        {
            var list = new List<BufferViewInfo>();
            if (arrVal.Arr == null) return list;
            for (int i = 0; i < arrVal.Arr.Count; i++)
            {
                var v = arrVal.Arr[i];
                list.Add(new BufferViewInfo
                {
                    ByteOffset = v["byteOffset"].AsInt(0),
                    ByteLength = v["byteLength"].AsInt(0),
                    ByteStride = v["byteStride"].AsInt(0)
                });
            }
            return list;
        }

        private static List<AccessorInfo> ReadAccessors(JsonVal arrVal)
        {
            var list = new List<AccessorInfo>();
            if (arrVal.Arr == null) return list;
            for (int i = 0; i < arrVal.Arr.Count; i++)
            {
                var a = arrVal.Arr[i];
                list.Add(new AccessorInfo
                {
                    BufferView = a["bufferView"].AsInt(-1),
                    ByteOffset = a["byteOffset"].AsInt(0),
                    ComponentType = a["componentType"].AsInt(5126),
                    Count = a["count"].AsInt(0)
                });
            }
            return list;
        }

        private static Vec3[] ReadVec3Array(byte[] glb, int binOffset, int binLength, List<BufferViewInfo> bvs, AccessorInfo acc)
        {
            if (acc.BufferView < 0 || acc.BufferView >= bvs.Count || binOffset < 0 || acc.Count <= 0)
                return Array.Empty<Vec3>();

            var bv = bvs[acc.BufferView];
            int stride = bv.ByteStride > 0 ? bv.ByteStride : 12;
            int start = binOffset + bv.ByteOffset + acc.ByteOffset;
            var res = new Vec3[acc.Count];

            for (int i = 0; i < acc.Count; i++)
            {
                int off = start + i * stride;
                if (off + 12 > binOffset + binLength) break;
                res[i] = new Vec3(
                    BitConverter.ToSingle(glb, off),
                    BitConverter.ToSingle(glb, off + 4),
                    BitConverter.ToSingle(glb, off + 8));
            }
            return res;
        }

        private static Vec2[] ReadVec2Array(byte[] glb, int binOffset, int binLength, List<BufferViewInfo> bvs, AccessorInfo acc)
        {
            if (acc.BufferView < 0 || acc.BufferView >= bvs.Count || binOffset < 0 || acc.Count <= 0)
                return Array.Empty<Vec2>();

            var bv = bvs[acc.BufferView];
            int stride = bv.ByteStride > 0 ? bv.ByteStride : 8;
            int start = binOffset + bv.ByteOffset + acc.ByteOffset;
            var res = new Vec2[acc.Count];

            for (int i = 0; i < acc.Count; i++)
            {
                int off = start + i * stride;
                if (off + 8 > binOffset + binLength) break;
                res[i] = new Vec2(
                    BitConverter.ToSingle(glb, off),
                    BitConverter.ToSingle(glb, off + 4));
            }
            return res;
        }

        private static int[] ReadIndexArray(byte[] glb, int binOffset, int binLength, List<BufferViewInfo> bvs, AccessorInfo acc)
        {
            if (acc.BufferView < 0 || acc.BufferView >= bvs.Count || binOffset < 0 || acc.Count <= 0)
                return Array.Empty<int>();

            var bv = bvs[acc.BufferView];
            int elemSize = acc.ComponentType switch
            {
                5121 => 1, // UNSIGNED_BYTE
                5123 => 2, // UNSIGNED_SHORT
                5125 => 4, // UNSIGNED_INT
                _ => 2
            };
            int stride = bv.ByteStride > 0 ? bv.ByteStride : elemSize;
            int start = binOffset + bv.ByteOffset + acc.ByteOffset;
            var res = new int[acc.Count];

            for (int i = 0; i < acc.Count; i++)
            {
                int off = start + i * stride;
                if (off + elemSize > binOffset + binLength) break;
                res[i] = acc.ComponentType switch
                {
                    5121 => glb[off],
                    5123 => BitConverter.ToUInt16(glb, off),
                    5125 => (int)BitConverter.ToUInt32(glb, off),
                    _ => BitConverter.ToUInt16(glb, off)
                };
            }
            return res;
        }

        // =========================================================================
        // Minimal zero-reflection JSON AST (IL2CPP-safe)
        // =========================================================================
        private readonly struct JsonVal
        {
            public readonly Dictionary<string, JsonVal>? Obj;
            public readonly List<JsonVal>? Arr;
            public readonly string? Str;
            public readonly double Num;
            public readonly bool Bool;
            public readonly bool HasNum;
            public readonly bool HasBool;

            public JsonVal(Dictionary<string, JsonVal> obj) : this() { Obj = obj; }
            public JsonVal(List<JsonVal> arr) : this() { Arr = arr; }
            public JsonVal(string str) : this() { Str = str; }
            public JsonVal(double num) : this() { Num = num; HasNum = true; }
            public JsonVal(bool b) : this() { Bool = b; HasBool = true; }

            public JsonVal this[string key] =>
                Obj != null && Obj.TryGetValue(key, out var v) ? v : default;

            public int AsInt(int def) => HasNum ? (int)Math.Round(Num) : def;
            public float AsFloat(float def) => HasNum ? (float)Num : def;
            public bool AsBool(bool def) => HasBool ? Bool : def;
        }

        private sealed class MiniJson
        {
            private readonly string _s;
            private int _i;

            private MiniJson(string s) { _s = s; }

            public static JsonVal Parse(string s)
            {
                var p = new MiniJson(s);
                return p.ReadValue();
            }

            private void SkipWs()
            {
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n' || c == '\0') _i++;
                    else break;
                }
            }

            private JsonVal ReadValue()
            {
                SkipWs();
                if (_i >= _s.Length) return default;
                char c = _s[_i];
                if (c == '{') return ReadObject();
                if (c == '[') return ReadArray();
                if (c == '"') return new JsonVal(ReadString());
                if (c == 't') { _i += 4; return new JsonVal(true); }
                if (c == 'f') { _i += 5; return new JsonVal(false); }
                if (c == 'n') { _i += 4; return default; }
                return ReadNumber();
            }

            private JsonVal ReadObject()
            {
                var dict = new Dictionary<string, JsonVal>(StringComparer.Ordinal);
                _i++; // '{'
                SkipWs();
                if (_i < _s.Length && _s[_i] == '}') { _i++; return new JsonVal(dict); }
                while (_i < _s.Length)
                {
                    SkipWs();
                    if (_i >= _s.Length || _s[_i] != '"') break;
                    string key = ReadString();
                    SkipWs();
                    if (_i < _s.Length && _s[_i] == ':') _i++;
                    dict[key] = ReadValue();
                    SkipWs();
                    if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                    if (_i < _s.Length && _s[_i] == '}') { _i++; break; }
                    break;
                }
                return new JsonVal(dict);
            }

            private JsonVal ReadArray()
            {
                var list = new List<JsonVal>();
                _i++; // '['
                SkipWs();
                if (_i < _s.Length && _s[_i] == ']') { _i++; return new JsonVal(list); }
                while (_i < _s.Length)
                {
                    list.Add(ReadValue());
                    SkipWs();
                    if (_i < _s.Length && _s[_i] == ',') { _i++; continue; }
                    if (_i < _s.Length && _s[_i] == ']') { _i++; break; }
                    break;
                }
                return new JsonVal(list);
            }

            private string ReadString()
            {
                _i++; // '"'
                var sb = new StringBuilder();
                while (_i < _s.Length)
                {
                    char c = _s[_i++];
                    if (c == '"') break;
                    if (c == '\\' && _i < _s.Length)
                    {
                        char e = _s[_i++];
                        switch (e)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (_i + 4 <= _s.Length && int.TryParse(_s.Substring(_i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int cp))
                                {
                                    sb.Append((char)cp);
                                    _i += 4;
                                }
                                break;
                            default: sb.Append(e); break;
                        }
                    }
                    else sb.Append(c);
                }
                return sb.ToString();
            }

            private JsonVal ReadNumber()
            {
                int start = _i;
                while (_i < _s.Length)
                {
                    char c = _s[_i];
                    if ((c >= '0' && c <= '9') || c == '-' || c == '+' || c == '.' || c == 'e' || c == 'E') _i++;
                    else break;
                }
                if (double.TryParse(_s.Substring(start, _i - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                    return new JsonVal(d);
                return default;
            }
        }
    }
}
