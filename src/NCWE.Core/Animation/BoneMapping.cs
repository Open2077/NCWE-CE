// SPDX-License-Identifier: GPL-3.0-only
using System.Text.RegularExpressions;

namespace NCWE.Core.Animation;

// Which bone of a source skeleton drives which joint of the game's rig. Skeletons from Mixamo,
// Unreal (UE4 / UE5 mannequins), Blender Rigify, motion capture (BVH, CMU), 3ds Max Biped,
// Character Creator and the game itself name the same bones differently: each name is read for a
// side, a body part and an index, then chains (spine, fingers) are spread over the game's joints.
// The user can correct any line (the studio's mapping table); this only proposes.
public static partial class BoneMapping
{
    public enum Part { None, Hips, Spine, Neck, Head, Shoulder, UpperArm, ForeArm, Hand, Thigh, Calf, Foot, Toe, Thumb, Index, Middle, Ring, Pinky }

    // Number: the joint's place in its chain (-1: none); 0 for a palm (metacarpal) bone.
    public readonly record struct Reading(char Side, Part Part, int Number);

    // The game joints a source can drive, by part (side "Left"/"Right" prefixed where it has one).
    private static readonly string[] Spines = ["Spine", "Spine1", "Spine2", "Spine3"];

    // The joints every humanoid source must provide: without them the body cannot be carried.
    public static readonly string[] Required = ["Hips", "Head", "LeftArm", "RightArm", "LeftForeArm", "RightForeArm", "LeftUpLeg", "RightUpLeg", "LeftLeg", "RightLeg", "LeftFoot", "RightFoot"];

    // For each driven joint, the joint whose direction it points to (the rest-pose correction).
    public static readonly IReadOnlyDictionary<string, string> PrimaryChild = BuildChildren();

    private static Dictionary<string, string> BuildChildren()
    {
        var c = new Dictionary<string, string>(StringComparer.Ordinal) { ["Hips"] = "Spine", ["Spine"] = "Spine1", ["Spine1"] = "Spine2", ["Spine2"] = "Spine3", ["Spine3"] = "Neck", ["Neck"] = "Head" };
        foreach (var side in new[] { "Left", "Right" })
        {
            foreach (var (a, b) in new[] { ("Shoulder", "Arm"), ("Arm", "ForeArm"), ("ForeArm", "Hand"), ("Hand", "HandMiddle1"), ("UpLeg", "Leg"), ("Leg", "Foot"), ("Foot", "ToeBase") }) c[side + a] = side + b;
            c[side + "InHandThumb"] = side + "HandThumb1"; c[side + "HandThumb1"] = side + "HandThumb2";
            foreach (var f in new[] { "Index", "Middle", "Ring", "Pinky" })
            {
                c[side + "InHand" + f] = side + "Hand" + f + "1";
                c[side + "Hand" + f + "1"] = side + "Hand" + f + "2"; c[side + "Hand" + f + "2"] = side + "Hand" + f + "3";
            }
        }
        return c;
    }

    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex Separators();
    [GeneratedRegex("(?<=[a-z])(?=[A-Z])|(?<=[A-Za-z])(?=[0-9])|(?<=[0-9])(?=[A-Za-z])")] private static partial Regex WordBreaks();

    // A name read as words: "mixamorig:LeftUpLeg" → [left, up, leg]; "DEF-upper_arm.L.001" →
    // [upper, arm, l, 001]; "Bip01 L Finger12" → [l, finger, 12].
    public static string[] Words(string name)
    {
        int cut = Math.Max(name.LastIndexOf(':'), name.LastIndexOf('|'));
        if (cut >= 0 && cut < name.Length - 1) name = name[(cut + 1)..];
        var spaced = WordBreaks().Replace(name, " ");
        var words = Separators().Split(spaced.ToLowerInvariant()).Where(w => w.Length > 0).ToList();
        string[] noise = ["mixamorig", "mixamorig1", "mixamorig2", "def", "org", "mch", "cc", "base", "bip", "bip01", "bip001", "b", "jnt", "joint", "bone", "skel", "sk", "armature", "rig", "c", "ctrl"];
        // A leading "bip 01" is Biped's prefix.
        while (words.Count > 1 && (noise.Contains(words[0]) || words[0] is "01" or "001" && words.Count > 1)) words.RemoveAt(0);
        return [.. words];
    }

    public static Reading Read(string name)
    {
        var w = Words(name).ToList();
        if (w.Count == 0) return default;
        string joined = string.Concat(w);
        // Helpers and ends: not body joints.
        string[] ignored = ["end", "nub", "tip", "twist", "roll", "pole", "target", "helper", "jiggle", "breast", "eye", "jaw", "tongue", "teeth", "lid", "brow", "lip", "cheek", "ear", "nose", "prop", "weapon", "trajectory", "reference", "attach", "socket", "camera", "light", "ik", "corrective", "share", "bend", "dummy", "null"];
        if (w.Any(x => ignored.Contains(x)) || joined.EndsWith("end", StringComparison.Ordinal) && joined.Length > 3 && !joined.EndsWith("hand", StringComparison.Ordinal)) return default;
        // Side: a word "l"/"r"/"left"/"right", or a name starting with "left"/"right" (Mixamo), or a
        // Biped / CMU single-letter prefix ("LHand", "RThigh").
        char side = '\0';
        int at = w.FindIndex(x => x is "l" or "left" or "lf" or "lft");
        if (at >= 0) { side = 'L'; w.RemoveAt(at); }
        else if ((at = w.FindIndex(x => x is "r" or "right" or "rt" or "rgt")) >= 0) { side = 'R'; w.RemoveAt(at); }
        else if (joined.StartsWith("left", StringComparison.Ordinal)) { side = 'L'; w[0] = w[0][4..]; }
        else if (joined.StartsWith("right", StringComparison.Ordinal)) { side = 'R'; w[0] = w[0][5..]; }
        else if (w[0].Length > 1 && w[0][0] is 'l' or 'r' && IsPartWord(w[0][1..])) { side = w[0][0] == 'l' ? 'L' : 'R'; w[0] = w[0][1..]; }
        w.RemoveAll(x => x.Length == 0);
        int number = -1;
        var digits = w.LastOrDefault(x => x.All(char.IsAsciiDigit));
        if (digits is not null) { number = int.Parse(digits.Length > 3 ? digits[^3..] : digits, System.Globalization.CultureInfo.InvariantCulture); w.Remove(digits); }
        bool palm = w.Remove("metacarpal") | w.Remove("palm") | w.Remove("meta");
        string key = string.Concat(w);
        // The game's own palm bones: "LeftInHandIndex".
        if (key.StartsWith("inhand", StringComparison.Ordinal)) palm = true;
        var part = key switch
        {
            "hips" or "hip" or "pelvis" when side == '\0' => Part.Hips,
            "spine" or "chest" or "upperchest" or "torso" or "abdomen" or "lowerback" or "waist" or "back" or "spinelower" or "spineupper" or "spinemid" => side == '\0' ? Part.Spine : Part.None,
            "neck" => side == '\0' ? Part.Neck : Part.None,
            "head" => side == '\0' ? Part.Head : Part.None,
            "shoulder" or "clavicle" or "collar" or "collarbone" => Part.Shoulder,
            "arm" or "upperarm" or "uparm" or "humerus" => Part.UpperArm,
            "forearm" or "lowerarm" or "loarm" or "elbow" or "radius" => Part.ForeArm,
            "hand" or "wrist" => Part.Hand,
            "upleg" or "thigh" or "upperleg" or "femur" => Part.Thigh,
            "leg" or "calf" or "shin" or "lowerleg" or "knee" or "tibia" or "loleg" => Part.Calf,
            "foot" or "ankle" => Part.Foot,
            "toe" or "toes" or "toebase" or "ball" or "football" => Part.Toe,
            _ => Finger(key)
        };
        if (part is >= Part.Shoulder && side == '\0') return default;
        // Biped fingers: "Finger0" (thumb) ... "Finger4" (pinky), then "Finger01", "Finger02" for
        // the next joints of finger 0.
        if (key is "finger" or "fingers" && digits is { Length: 1 or 2 })
        {
            int finger = digits[0] - '0', joint = digits.Length == 2 ? digits[1] - '0' : 0;
            part = finger switch { 0 => Part.Thumb, 1 => Part.Index, 2 => Part.Middle, 3 => Part.Ring, 4 => Part.Pinky, _ => Part.None };
            number = joint + 1;
            if (side == '\0') return default;
        }
        if (palm && part >= Part.Thumb) number = 0;
        return new Reading(side, part, number);
    }

    private static Part Finger(string key) => key switch
    {
        "thumb" or "handthumb" or "inhandthumb" or "fthumb" or "thumbfinger" => Part.Thumb,
        "index" or "handindex" or "inhandindex" or "findex" or "indexfinger" or "pointer" => Part.Index,
        "middle" or "handmiddle" or "inhandmiddle" or "fmiddle" or "middlefinger" => Part.Middle,
        "ring" or "handring" or "inhandring" or "fring" or "ringfinger" => Part.Ring,
        "pinky" or "handpinky" or "inhandpinky" or "fpinky" or "little" or "pinkyfinger" or "littlefinger" or "small" => Part.Pinky,
        _ => Part.None
    };

    private static bool IsPartWord(string w) => w is "hand" or "foot" or "thigh" or "calf" or "clavicle" or "forearm" or "upperarm" or "toe" or "shoulder" or "arm" or "leg" or "upleg" or "hip" or "thumb" or "index" or "middle" or "ring" or "pinky" or "toes" or "humerus" or "radius" or "femur" or "tibia" or "wrist";

    // The proposed mapping: game joint name → source bone name, for every joint a bone was found for.
    public static Dictionary<string, string> Auto(SourceSkeleton skeleton)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        // The game's own rig maps by name.
        var rig = CyberpunkRig.Load(AnimBody.Male);
        if (rig.Joints.Count(j => skeleton.ByName.ContainsKey(rig.Bones[j].Name)) >= 60)
        {
            foreach (var j in rig.Joints) if (skeleton.ByName.ContainsKey(rig.Bones[j].Name)) result[rig.Bones[j].Name] = rig.Bones[j].Name;
            return result;
        }
        var readings = skeleton.Bones.Select(b => Read(b.Name)).ToArray();
        int Pick(Part part, char side, Func<int, bool>? where = null)
        {
            // The shallowest bone of the part (a twist or helper copy sits deeper), the one with no number first.
            var found = Enumerable.Range(0, readings.Length).Where(i => readings[i].Part == part && readings[i].Side == side && (where?.Invoke(i) ?? true))
                .OrderBy(i => skeleton.Depth(i)).ThenBy(i => readings[i].Number < 0 ? -1 : readings[i].Number).ToArray();
            return found.Length > 0 ? found[0] : -1;
        }
        void Set(string joint, int bone) { if (bone >= 0) result[joint] = skeleton.Bones[bone].Name; }
        int hips = Pick(Part.Hips, '\0');
        if (hips < 0)
        {
            // No "hips": the bone the two thighs hang from.
            int lt = Pick(Part.Thigh, 'L'), rt = Pick(Part.Thigh, 'R');
            if (lt >= 0 && rt >= 0) hips = Enumerable.Range(0, skeleton.Bones.Length).Where(i => skeleton.IsAncestor(i, lt) && skeleton.IsAncestor(i, rt)).OrderByDescending(skeleton.Depth).FirstOrDefault(-1);
        }
        Set("Hips", hips);
        int head = Pick(Part.Head, '\0');
        // Neck: the neck bone nearest the hips on the way to the head.
        int neck = Pick(Part.Neck, '\0', i => head < 0 || skeleton.IsAncestor(i, head));
        if (head < 0)
        {
            // Rigify numbers the whole column "spine.001" ... "spine.006": the last is the head, the
            // one before it the neck.
            var column = Enumerable.Range(0, readings.Length).Where(i => readings[i].Part == Part.Spine).OrderBy(skeleton.Depth).ToList();
            if (column.Count >= 5 && skeleton.IsAncestor(column[^2], column[^1])) { head = column[^1]; if (neck < 0) neck = column[^2]; }
        }
        Set("Head", head);
        Set("Neck", neck);
        // Spine: the bones between the hips and the neck (or head), spread over Spine..Spine3.
        int top = neck >= 0 ? neck : head;
        if (top >= 0)
        {
            var chain = new List<int>();
            for (int b = skeleton.Bones[top].Parent; b >= 0 && b != hips; b = skeleton.Bones[b].Parent) chain.Add(b);
            chain.Reverse();
            // Only the ones that read as spine, unless none do (an unnamed chain).
            var spine = chain.Where(i => readings[i].Part == Part.Spine).ToList();
            if (spine.Count == 0) spine = chain;
            if (spine.Count > 0)
            {
                if (spine.Count >= Spines.Length)
                    for (int s = 0; s < Spines.Length; s++) Set(Spines[s], spine[(int)MathF.Round(s * (spine.Count - 1) / (float)(Spines.Length - 1))]);
                else for (int s = 0; s < spine.Count; s++) Set(Spines[s], spine[s]);
            }
        }
        foreach (var (side, name) in new[] { ('L', "Left"), ('R', "Right") })
        {
            int hand = Pick(Part.Hand, side);
            int shoulder = Pick(Part.Shoulder, side, i => hand < 0 || skeleton.IsAncestor(i, hand));
            int arm = Pick(Part.UpperArm, side, i => hand < 0 || skeleton.IsAncestor(i, hand));
            int fore = Pick(Part.ForeArm, side, i => hand < 0 || skeleton.IsAncestor(i, hand));
            int foot = Pick(Part.Foot, side);
            int thigh = Pick(Part.Thigh, side, i => foot < 0 || skeleton.IsAncestor(i, foot));
            int calf = Pick(Part.Calf, side, i => foot < 0 || skeleton.IsAncestor(i, foot));
            int toe = Pick(Part.Toe, side, i => foot < 0 || skeleton.IsAncestor(foot, i));
            // A clavicle read as "shoulder" while the arm is missing: Mixamo's LeftShoulder is the clavicle, LeftArm the arm.
            Set(name + "Shoulder", shoulder); Set(name + "Arm", arm); Set(name + "ForeArm", fore); Set(name + "Hand", hand);
            Set(name + "UpLeg", thigh); Set(name + "Leg", calf); Set(name + "Foot", foot); Set(name + "ToeBase", toe);
            if (hand < 0) continue;
            foreach (var (part, finger) in new[] { (Part.Thumb, "Thumb"), (Part.Index, "Index"), (Part.Middle, "Middle"), (Part.Ring, "Ring"), (Part.Pinky, "Pinky") })
            {
                var chain = Enumerable.Range(0, readings.Length).Where(i => readings[i].Part == part && readings[i].Side == side && skeleton.IsAncestor(hand, i))
                    .OrderBy(skeleton.Depth).ThenBy(i => readings[i].Number).ToList();
                if (chain.Count == 0) continue;
                // A fourth bone at the tip with nothing below it (Mixamo's "Index4") is an end, not a joint.
                if (chain.Count >= 4 && readings[chain[0]].Number != 0 && !skeleton.Bones.Any(b => b.Parent == chain[^1])) chain.RemoveAt(chain.Count - 1);
                if (part == Part.Thumb)
                {
                    // The game's thumb: InHandThumb, HandThumb1, HandThumb2 (three bones, from the hand).
                    string[] joints = [name + "InHandThumb", name + "HandThumb1", name + "HandThumb2"];
                    for (int k = 0; k < Math.Min(3, chain.Count); k++) Set(joints[k], chain[k]);
                }
                else
                {
                    // Other fingers: InHand<Finger> (in the palm) then Hand<Finger>1..3. A three-bone
                    // chain is the finger itself; a fourth bone in front is the palm's.
                    int start = chain.Count >= 4 ? 1 : 0;
                    if (chain.Count >= 4) Set(name + "InHand" + finger, chain[0]);
                    for (int k = 0; k < 3 && start + k < chain.Count; k++) Set(name + "Hand" + finger + (k + 1), chain[start + k]);
                }
            }
        }
        return result;
    }

    // The joints a mapping leaves without a source among those every humanoid needs.
    public static string[] Missing(IReadOnlyDictionary<string, string> mapping, SourceSkeleton skeleton) =>
        [.. Required.Where(j => !mapping.TryGetValue(j, out var s) || !skeleton.ByName.ContainsKey(s))];

    // A name for the convention the skeleton follows (shown in the studio).
    public static string Convention(SourceSkeleton skeleton)
    {
        var names = skeleton.Bones.Select(b => b.Name).ToArray();
        if (CyberpunkRig.Load(AnimBody.Male).Joints.Count(j => skeleton.ByName.ContainsKey(CyberpunkRig.Load(AnimBody.Male).Bones[j].Name)) >= 60) return "Cyberpunk 2077";
        if (names.Any(n => n.StartsWith("mixamorig", StringComparison.OrdinalIgnoreCase))) return "Mixamo";
        if (names.Any(n => n.StartsWith("DEF-", StringComparison.Ordinal))) return "Blender Rigify";
        if (names.Any(n => n.StartsWith("Bip0", StringComparison.OrdinalIgnoreCase))) return "3ds Max Biped";
        if (names.Any(n => n.StartsWith("CC_Base", StringComparison.OrdinalIgnoreCase))) return "Character Creator";
        if (names.Contains("pelvis") && names.Contains("spine_01")) return "Unreal Engine";
        if (names.Contains("LowerBack") || names.Contains("LHipJoint")) return "Motion capture (CMU)";
        if (names.Contains("Hips") && names.Contains("LeftUpLeg")) return "Humanoid (Mixamo-style names)";
        return "Generic";
    }
}
