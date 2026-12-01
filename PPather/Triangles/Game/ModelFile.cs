/*
  This file is part of ppather.

    PPather is free software: you can redistribute it and/or modify
    it under the terms of the GNU Lesser General Public License as published by
    the Free Software Foundation, either version 3 of the License, or
    (at your option) any later version.

    PPather is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU Lesser General Public License for more details.

    You should have received a copy of the GNU Lesser General Public License
    along with ppather.  If not, see <http://www.gnu.org/licenses/>.

    Copyright Pontus Borg 2008

 */

using StormDll;

using System;
using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

using static System.Buffers.Binary.BinaryPrimitives;

namespace Wmo;

public static class ModelFile
{
    [SkipLocalsInit]
    public static Model Read(ArchiveSet archive, ReadOnlySpan<char> fileName)
    {
        using MpqFileStream mpq = archive.GetStream(fileName);
        int length = (int)mpq.Length;

        var pooler = ArrayPool<byte>.Shared;
        byte[] array = null;

        Span<byte> stream = length <= MpqFileStream.MaxStackLimit
            ? stackalloc byte[length]
            : (array = pooler.Rent(length)).AsSpan(0, length);

        mpq.Read(stream);

        // Modern CASC M2 files wrap the MD20 payload inside an 'MD21' chunk (8-byte header),
        // followed by auxiliary chunks including 'SFID' (Skin FileDataIDs for LOD0..LODn).
        uint skin0Fdid = 0;
        ReadOnlySpan<byte> fullStream = stream;
        if (stream.Length >= 12 &&
            stream[0] == (byte)'M' && stream[1] == (byte)'D' &&
            stream[2] == (byte)'2' && stream[3] == (byte)'1')
        {
            uint md21Size = ReadUInt32LittleEndian(stream[4..]);
            int payloadLen = (int)Math.Min(md21Size, (uint)(stream.Length - 8));
            stream = stream.Slice(8, payloadLen);

            int pos = 8 + payloadLen;
            while (pos + 8 <= fullStream.Length)
            {
                uint cSize = ReadUInt32LittleEndian(fullStream[(pos + 4)..]);
                if (fullStream[pos] == (byte)'S' && fullStream[pos + 1] == (byte)'F' &&
                    fullStream[pos + 2] == (byte)'I' && fullStream[pos + 3] == (byte)'D' &&
                    cSize >= 4 && pos + 12 <= fullStream.Length)
                {
                    skin0Fdid = ReadUInt32LittleEndian(fullStream[(pos + 8)..]);
                    break;
                }
                long next = (long)pos + 8L + cSize;
                if (next <= pos || next > fullStream.Length)
                    break;
                pos = (int)next;
            }
        }

        ReadOnlySpan<byte> begining = stream;

        stream = stream[((sizeof(byte) * 4) + (sizeof(UInt32) * 14))..];

        uint nVertices = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        uint ofsVertices = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        stream = stream[((sizeof(UInt32) * 23) + (sizeof(Single) * 14))..];

        uint nBoundingTriangles = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        uint ofsBoundingTriangles = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        uint nBoundingVertices = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        uint ofsBoundingVertices = ReadUInt32LittleEndian(stream);
        stream = stream[sizeof(UInt32)..];

        stream = stream[(sizeof(UInt32) * 18)..];

        // `begining` aliases the rented array, so the reads below must happen
        // before it goes back to the pool.
        float[] verts = ReadVertices(begining, nVertices, ofsVertices);
        ushort[] bTris = ReadBoundingTriangles(begining, nBoundingTriangles, ofsBoundingTriangles);
        float[] bVerts = ReadBoundingVertices(begining, nBoundingVertices, ofsBoundingVertices);

        if (array != null)
            pooler.Return(array);

        ushort[] visTris = skin0Fdid != 0 && nVertices > 0
            ? ReadSkinTriangles(archive, skin0Fdid, nVertices)
            : [];

        return new Model(verts, bTris, bVerts, visTris);
    }

    private static ushort[] ReadSkinTriangles(ArchiveSet archive, uint skinFdid, uint nModelVertices)
    {
        try
        {
            string skinName = $"fdid:{skinFdid}";
            using MpqFileStream? mpq = archive.GetStream(skinName);
            if (mpq == null)
                return [];
            int len = (int)mpq.Length;
            if (len < 20)
                return [];

            byte[] buf = ArrayPool<byte>.Shared.Rent(len);
            try
            {
                Span<byte> s = buf.AsSpan(0, len);
                mpq.Read(s);
                if (s[0] != (byte)'S' || s[1] != (byte)'K' || s[2] != (byte)'I' || s[3] != (byte)'N')
                    return [];

                uint nSkinVerts = ReadUInt32LittleEndian(s[4..]);
                uint ofsSkinVerts = ReadUInt32LittleEndian(s[8..]);
                uint nIndices = ReadUInt32LittleEndian(s[12..]);
                uint ofsIndices = ReadUInt32LittleEndian(s[16..]);

                if (nSkinVerts == 0 || nIndices < 3 ||
                    ofsSkinVerts + nSkinVerts * 2 > (uint)len ||
                    ofsIndices + nIndices * 2 > (uint)len)
                    return [];

                ReadOnlySpan<ushort> lookup = MemoryMarshal.Cast<byte, ushort>(s.Slice((int)ofsSkinVerts, (int)(nSkinVerts * 2)));
                ReadOnlySpan<ushort> indices = MemoryMarshal.Cast<byte, ushort>(s.Slice((int)ofsIndices, (int)(nIndices * 2)));

                int triIndices = (int)(nIndices / 3) * 3;
                ushort[] outTris = new ushort[triIndices];
                int outCount = 0;
                for (int i = 0; i < triIndices; i += 3)
                {
                    ushort l0 = indices[i];
                    ushort l1 = indices[i + 1];
                    ushort l2 = indices[i + 2];
                    if (l0 >= nSkinVerts || l1 >= nSkinVerts || l2 >= nSkinVerts)
                        continue;
                    ushort v0 = lookup[l0];
                    ushort v1 = lookup[l1];
                    ushort v2 = lookup[l2];
                    if (v0 >= nModelVertices || v1 >= nModelVertices || v2 >= nModelVertices)
                        continue;
                    outTris[outCount++] = v0;
                    outTris[outCount++] = v1;
                    outTris[outCount++] = v2;
                }
                return outCount == outTris.Length ? outTris : outTris[..outCount];
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
        catch
        {
            return [];
        }
    }

    [SkipLocalsInit]
    private static float[] ReadBoundingVertices(ReadOnlySpan<byte> stream, uint nVertices, uint ofsVertices)
    {
        if (nVertices == 0)
            return [];

        ReadOnlySpan<byte> vertexData = stream.Slice((int)ofsVertices, (int)nVertices * 3 * sizeof(float));
        float[] output = new float[nVertices * 3];

        MemoryMarshal.Cast<byte, float>(vertexData).CopyTo(output);
        return output;
    }

    [SkipLocalsInit]
    private static ushort[] ReadBoundingTriangles(ReadOnlySpan<byte> stream, uint nTriangles, uint ofsTriangles)
    {
        if (nTriangles == 0)
            return [];

        ReadOnlySpan<byte> triangleData = stream.Slice((int)ofsTriangles, (int)(nTriangles * sizeof(ushort)));

        ushort[] output = new ushort[nTriangles];
        MemoryMarshal.Cast<byte, ushort>(triangleData).CopyTo(output.AsSpan());

        return output;
    }

    [SkipLocalsInit]
    private static float[] ReadVertices(ReadOnlySpan<byte> stream, uint nVertices, uint ofsVertices)
    {
        float[] output = new float[nVertices * 3];

        ReadOnlySpan<byte> verticesData = stream[(int)ofsVertices..];

        // M2Vertex is 48 bytes: pos(12) + boneWeights(4) + boneIndices(4) + normal(12) + uv0(8) + uv1(8)
        const int stride = 48;
        const int vertexCoordsSize = sizeof(float) * 3;
        if (nVertices == 0 || ofsVertices + (ulong)nVertices * stride > (ulong)stream.Length)
            return [];

        for (int i = 0; i < nVertices; i++)
        {
            int offset = i * stride;

            ReadOnlySpan<byte> vertexBytes = verticesData.Slice(offset, vertexCoordsSize);
            MemoryMarshal.Cast<byte, float>(vertexBytes)
                         .CopyTo(output.AsSpan(i * 3, 3));
        }
        return output;
    }
}
