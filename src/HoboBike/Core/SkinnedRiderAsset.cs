using System;
using System.IO;
using System.Text;

namespace HoboBike.Core
{
    public sealed class SkinnedRiderNode
    {
        public string Name { get; init; } = string.Empty;
        public int ParentIndex { get; init; } = -1;
        public Vec3 LocalPos { get; init; }
        public Quat4 LocalRot { get; init; }
        public Vec3 LocalScale { get; init; }
        /// <summary>16 floats in row-major order (m00, m01, m02, m03, m10...)</summary>
        public float[] BindPose { get; init; } = Array.Empty<float>();
    }

    /// <summary>
    /// Zero-reflection pure C# loader for HoboBike's compact .skm ("HBSK") binary skinned rider assets
    /// extracted from Hobo: Tough Life's native playable character FPS body meshes.
    /// </summary>
    public sealed class SkinnedRiderAsset
    {
        private const uint MagicHbsk = 0x4B534248; // "HBSK"

        public SkinnedRiderNode[] Nodes { get; init; } = Array.Empty<SkinnedRiderNode>();
        public int VertexCount { get; init; }
        /// <summary>Flat [x0, y0, z0, x1, y1, z1, ...] in raw bind-pose space</summary>
        public float[] RestPositions { get; init; } = Array.Empty<float>();
        /// <summary>Flat [nx0, ny0, nz0, ...] in raw bind-pose space</summary>
        public float[] RestNormals { get; init; } = Array.Empty<float>();
        public Vec2[] UVs { get; init; } = Array.Empty<Vec2>();
        public byte[] Bone0 { get; init; } = Array.Empty<byte>();
        public byte[] Bone1 { get; init; } = Array.Empty<byte>();
        public float[] Weight0 { get; init; } = Array.Empty<float>();
        public float[] Weight1 { get; init; } = Array.Empty<float>();
        public int[] Indices { get; init; } = Array.Empty<int>();

        // SKM v2 optional pre-baked real character head mesh (Submesh 1 in Head-bone local space -> 0.000ms GPU static mesh!)
        public int HeadVertexCount { get; init; }
        public float[] HeadLocalPositions { get; init; } = Array.Empty<float>();
        public float[] HeadLocalNormals { get; init; } = Array.Empty<float>();
        public Vec2[] HeadUVs { get; init; } = Array.Empty<Vec2>();
        public int[] HeadIndices { get; init; } = Array.Empty<int>();
        public bool HasHeadMesh => HeadVertexCount > 0 && HeadIndices.Length > 0;

        public static SkinnedRiderAsset Parse(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 20)
                throw new InvalidOperationException("SKM buffer too short.");

            using var ms = new MemoryStream(bytes, writable: false);
            using var br = new BinaryReader(ms, Encoding.UTF8);

            uint magic = br.ReadUInt32();
            uint version = br.ReadUInt32();
            if (magic != MagicHbsk || (version != 1 && version != 2))
                throw new InvalidOperationException($"Unsupported SKM header: magic=0x{magic:X8}, ver={version}.");

            int nodeCount = (int)br.ReadUInt32();
            int vertCount = (int)br.ReadUInt32();
            int idxCount = (int)br.ReadUInt32();

            var nodes = new SkinnedRiderNode[nodeCount];
            for (int i = 0; i < nodeCount; i++)
            {
                int nameLen = br.ReadUInt16();
                string name = nameLen > 0 ? Encoding.UTF8.GetString(br.ReadBytes(nameLen)) : string.Empty;
                int parent = br.ReadInt32();
                var lp = new Vec3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var lq = new Quat4(br.ReadSingle(), br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var ls = new Vec3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
                var bp = new float[16];
                for (int k = 0; k < 16; k++) bp[k] = br.ReadSingle();

                nodes[i] = new SkinnedRiderNode
                {
                    Name = name,
                    ParentIndex = parent,
                    LocalPos = lp,
                    LocalRot = lq,
                    LocalScale = ls,
                    BindPose = bp
                };
            }

            var restPos = new float[vertCount * 3];
            var restNrm = new float[vertCount * 3];
            var uvs = new Vec2[vertCount];
            var b0 = new byte[vertCount];
            var b1 = new byte[vertCount];
            var w0 = new float[vertCount];
            var w1 = new float[vertCount];

            for (int v = 0; v < vertCount; v++)
            {
                int v3 = v * 3;
                restPos[v3] = br.ReadSingle();
                restPos[v3 + 1] = br.ReadSingle();
                restPos[v3 + 2] = br.ReadSingle();
                restNrm[v3] = br.ReadSingle();
                restNrm[v3 + 1] = br.ReadSingle();
                restNrm[v3 + 2] = br.ReadSingle();
                uvs[v] = new Vec2(br.ReadSingle(), br.ReadSingle());
                b0[v] = br.ReadByte();
                b1[v] = br.ReadByte();
                w0[v] = br.ReadSingle();
                w1[v] = br.ReadSingle();
            }

            var indices = new int[idxCount];
            for (int i = 0; i < idxCount; i++)
                indices[i] = (int)br.ReadUInt32();

            int headVertCount = 0;
            float[] headPos = Array.Empty<float>();
            float[] headNrm = Array.Empty<float>();
            Vec2[] headUvs = Array.Empty<Vec2>();
            int[] headIndices = Array.Empty<int>();

            if (version >= 2 && ms.Position + 8 <= ms.Length)
            {
                headVertCount = (int)br.ReadUInt32();
                int headIdxCount = (int)br.ReadUInt32();
                if (headVertCount > 0 && headIdxCount > 0)
                {
                    headPos = new float[headVertCount * 3];
                    headNrm = new float[headVertCount * 3];
                    headUvs = new Vec2[headVertCount];
                    for (int v = 0; v < headVertCount; v++)
                    {
                        int v3 = v * 3;
                        headPos[v3] = br.ReadSingle();
                        headPos[v3 + 1] = br.ReadSingle();
                        headPos[v3 + 2] = br.ReadSingle();
                        headNrm[v3] = br.ReadSingle();
                        headNrm[v3 + 1] = br.ReadSingle();
                        headNrm[v3 + 2] = br.ReadSingle();
                        headUvs[v] = new Vec2(br.ReadSingle(), br.ReadSingle());
                    }

                    headIndices = new int[headIdxCount];
                    for (int i = 0; i < headIdxCount; i++)
                        headIndices[i] = (int)br.ReadUInt32();
                }
            }

            return new SkinnedRiderAsset
            {
                Nodes = nodes,
                VertexCount = vertCount,
                RestPositions = restPos,
                RestNormals = restNrm,
                UVs = uvs,
                Bone0 = b0,
                Bone1 = b1,
                Weight0 = w0,
                Weight1 = w1,
                Indices = indices,
                HeadVertexCount = headVertCount,
                HeadLocalPositions = headPos,
                HeadLocalNormals = headNrm,
                HeadUVs = headUvs,
                HeadIndices = headIndices
            };
        }
    }
}
