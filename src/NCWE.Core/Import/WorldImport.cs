// SPDX-License-Identifier: GPL-3.0-only
using System.Collections.Immutable;
using System.Numerics;

namespace NCWE.Core.Import;

// What other tools' files bring into a project: World Builder (entSpawner) groups, projects and
// exports, ArchiveXL mods (their sectors and the changes their .xl files make to the game's),
// AMM presets. A reader turns a file into a WorldImport; the session checks its resources against
// the game's archives and makes project objects of it, as one undo step.

public enum ImportedKind { Mesh, Entity, Light, Decal, Particle, Effect, Collision, Occluder }

// One thing to add, before it is a project object.
public sealed record ImportedObject(ImportedKind Kind, string Name, PlacementTransform Transform)
{
    public string NodeReference { get; init; } = "";
    // The mesh, entity template, decal material, particle system, effect or occluder mesh.
    public string Resource { get; init; } = "";
    public string Appearance { get; init; } = "default";
    // Lights and decals: what the editor models of them.
    public ElementProperties? Properties { get; init; }
    // Collision: its shapes, relative to the transform, and the sector whose geometry cache holds
    // the cooked meshes of its mesh shapes.
    public ImmutableArray<CollisionShape> Shapes { get; init; } = [];
    public ulong CookedSector { get; init; }
    // Meshes: the occlusion written on the node (null: the mesh's own).
    public MeshOccluder? Occluder { get; init; }
    // The groups it was in, from the outermost (they become outliner folders).
    public ImmutableArray<string> Folder { get; init; } = [];
    // Hidden in the tool it comes from (kept hidden in the outliner).
    public bool Hidden { get; init; }
}

// A change one part of a node gets: an instance of an instanced mesh node, an actor of a
// collision node, or one shape of an actor.
public sealed record ImportedPartEdit(int Index, bool Deleted)
{
    public int Shape { get; init; } = -1;
    public Vector3? Position { get; init; }
    public Quaternion? Rotation { get; init; }
    public Vector3? Scale { get; init; }
}

// A change to one node of a game sector, as an ArchiveXL file states it: the node is found by
// its place in the sector's node data (Index), guarded by the sector's count of them.
public sealed record ImportedEdit(string SectorPath, int ExpectedNodes, int Index, string NodeType, bool Deleted)
{
    public string Name { get; init; } = "";
    public Vector3? Position { get; init; }
    public Quaternion? Rotation { get; init; }
    public Vector3? Scale { get; init; }
    // Instances or actors the node is expected to have, when the change is to some of them.
    public int ExpectedParts { get; init; } = -1;
    public ImmutableArray<ImportedPartEdit> Parts { get; init; } = [];
    [System.Text.Json.Serialization.JsonIgnore] public bool WholeNode => Parts.IsDefaultOrEmpty;
}

public sealed class WorldImport(string format, string name)
{
    // What the file is, in a few words ("World Builder group", "ArchiveXL mod"...).
    public string Format { get; } = format;
    public string Name { get; set; } = name;
    public List<ImportedObject> Objects { get; } = [];
    public List<ImportedEdit> Edits { get; } = [];
    // What the editor has no object for, by kind (a node type or the tool's own name for it).
    public SortedDictionary<string, int> Skipped { get; } = new(StringComparer.Ordinal);
    // What was changed or lost on the way, one sentence each.
    public List<string> Notes { get; } = [];

    public void Skip(string kind, int count = 1) => Skipped[kind] = Skipped.GetValueOrDefault(kind) + count;
    public void Note(string text) { if (!Notes.Contains(text)) Notes.Add(text); }

    public void Add(WorldImport other, string? folder = null)
    {
        foreach (var o in other.Objects) Objects.Add(folder is null ? o : o with { Folder = o.Folder.Insert(0, folder) });
        Edits.AddRange(other.Edits);
        foreach (var (kind, count) in other.Skipped) Skip(kind, count);
        foreach (string note in other.Notes) Note(note);
    }

    // The box of what it adds (null: it adds nothing).
    public (Vector3 Minimum, Vector3 Maximum)? Bounds()
    {
        if (Objects.Count == 0) return null;
        Vector3 low = new(float.MaxValue), high = new(float.MinValue);
        foreach (var o in Objects) { low = Vector3.Min(low, o.Transform.Position); high = Vector3.Max(high, o.Transform.Position); }
        return (low, high);
    }
}

// What an import did to the project, for the report.
public sealed record ImportReport(string Format, string Name)
{
    public int Meshes { get; init; }
    public int Entities { get; init; }
    public int Lights { get; init; }
    public int Decals { get; init; }
    public int Effects { get; init; }
    public int Collisions { get; init; }
    public int Occluders { get; init; }
    // Game nodes deleted and moved by the file's changes.
    public int Deleted { get; init; }
    public int Moved { get; init; }
    // Changes that found no node (another game version, or a sector the game does not have).
    public int EditsLeftOut { get; init; }
    // Objects whose resource the game's archives do not hold, by resource.
    public ImmutableSortedDictionary<string, int> MissingResources { get; init; } = ImmutableSortedDictionary<string, int>.Empty;
    public ImmutableSortedDictionary<string, int> Skipped { get; init; } = ImmutableSortedDictionary<string, int>.Empty;
    public ImmutableArray<string> Notes { get; init; } = [];
    public ImmutableArray<string> Created { get; init; } = [];
    public Vector3? Centre { get; init; }
    public int Added => Meshes + Entities + Lights + Decals + Effects + Collisions + Occluders;
    public int LeftOut => MissingResources.Values.Sum();
    public bool Empty => Added == 0 && Deleted == 0 && Moved == 0;
}
