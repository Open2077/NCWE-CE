// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;
using System.Text;
using NCWE.Core.Animation;

namespace NCWE.Formats.Animation;

// An animation source as bytes, so that a file can be read in another process (the importer's
// native library may stop its process on some files) and handed back: the skeleton (names,
// parents, rest matrices) and every clip's sampled tracks.
public static class AnimSourceFile
{
    private const string Magic = "NCWE-ANIMSOURCE-1";

    public static void Write(AnimSource source, Stream stream)
    {
        using var w = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        w.Write(Magic);
        w.Write(source.File); w.Write(source.Format);
        w.Write(source.Notes.Length); foreach (var n in source.Notes) w.Write(n);
        w.Write(source.Skeleton.Bones.Length);
        foreach (var b in source.Skeleton.Bones) { w.Write(b.Name); w.Write(b.Parent); Matrix(w, b.Rest); }
        w.Write(source.Clips.Length);
        foreach (var c in source.Clips)
        {
            w.Write(c.Name); w.Write(c.Fps); w.Write(c.Frames); w.Write(c.Tracks.Length);
            foreach (var t in c.Tracks)
            {
                w.Write(t.Bone);
                w.Write((byte)((t.Translation is null ? 0 : 1) | (t.Rotation is null ? 0 : 2) | (t.Scale is null ? 0 : 4)));
                if (t.Translation is { } tr) foreach (var v in tr) Vector(w, v);
                if (t.Rotation is { } ro) foreach (var q in ro) { w.Write(q.X); w.Write(q.Y); w.Write(q.Z); w.Write(q.W); }
                if (t.Scale is { } sc) foreach (var v in sc) Vector(w, v);
            }
        }
    }

    public static AnimSource Read(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (r.ReadString() != Magic) throw new InvalidDataException("Not an animation source file.");
        string file = r.ReadString(), format = r.ReadString();
        var notes = new string[Count(r, 10_000)];
        for (int i = 0; i < notes.Length; i++) notes[i] = r.ReadString();
        var bones = new SourceBone[Count(r, 100_000)];
        for (int i = 0; i < bones.Length; i++) bones[i] = new SourceBone(r.ReadString(), r.ReadInt32(), Matrix(r));
        var skeleton = new SourceSkeleton(bones);
        var clips = new SourceClip[Count(r, 10_000)];
        for (int c = 0; c < clips.Length; c++)
        {
            string name = r.ReadString(); float fps = r.ReadSingle(); int frames = r.ReadInt32();
            if (frames is < 0 or > 10_000_000) throw new InvalidDataException("Bad frame count.");
            var tracks = new SourceTrack[Count(r, 100_000)];
            for (int t = 0; t < tracks.Length; t++)
            {
                int bone = r.ReadInt32(); byte flags = r.ReadByte();
                Vector3[]? tr = (flags & 1) != 0 ? Vectors(r, frames) : null;
                Quaternion[]? ro = null;
                if ((flags & 2) != 0) { ro = new Quaternion[frames]; for (int f = 0; f < frames; f++) ro[f] = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); }
                Vector3[]? sc = (flags & 4) != 0 ? Vectors(r, frames) : null;
                tracks[t] = new SourceTrack(bone, tr, ro, sc);
            }
            clips[c] = new SourceClip(name, fps, frames, tracks);
        }
        return new AnimSource(file, format, skeleton, clips) { Notes = notes };
    }

    private static int Count(BinaryReader r, int max) { int n = r.ReadInt32(); return n >= 0 && n <= max ? n : throw new InvalidDataException("Bad count."); }
    private static void Vector(BinaryWriter w, Vector3 v) { w.Write(v.X); w.Write(v.Y); w.Write(v.Z); }
    private static Vector3[] Vectors(BinaryReader r, int n) { var a = new Vector3[n]; for (int i = 0; i < n; i++) a[i] = new(r.ReadSingle(), r.ReadSingle(), r.ReadSingle()); return a; }
    private static void Matrix(BinaryWriter w, Matrix4x4 m) { for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) w.Write(m[i, j]); }
    private static Matrix4x4 Matrix(BinaryReader r) { var m = new Matrix4x4(); for (int i = 0; i < 4; i++) for (int j = 0; j < 4; j++) m[i, j] = r.ReadSingle(); return m; }
}
