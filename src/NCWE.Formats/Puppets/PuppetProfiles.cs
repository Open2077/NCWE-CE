// SPDX-License-Identifier: GPL-3.0-only
using System.Numerics;

namespace NCWE.Formats.Puppets;

public enum PuppetBody { Male, Female }

public static class PuppetProfiles
{
    public static PuppetModelSource Cyberpunk(PuppetBody body)
    {
        bool female = body == PuppetBody.Female;
        string family = female ? "wa" : "ma", rig = female ? "woman_base" : "man_base";
        string head = $@"base\characters\head\{family}\h0_000_{family}_c__basehead";
        string headStem = female ? "h0_000_wa__basehead" : "h0_000_ma_c__basehead";
        string eyeStem = female ? "he_000_wa__basehead" : "he_000_ma_c__basehead";
        Vector4 skin = new(.55f, .69f, .73f, 1), clothes = new(.17f, .3f, .38f, 1);
        return new(female ? "Cyberpunk female" : "Cyberpunk male",
        [
            $@"base\characters\base_entities\{rig}\{rig}.rig",
            $@"base\characters\base_entities\{rig}\deformations_rigs\{rig}_deformations.rig",
            $@"{head}\h0_000_{family}_c__basehead_skeleton.rig"
        ],
        [
            new($@"base\characters\common\base_bodies\{(female ? "woman_average" : "man_average")}\t0_000_{family}_base__full.mesh", skin),
            new($@"{head}\{headStem}.mesh", skin),
            new($@"{head}\{eyeStem}.mesh", new(.24f, .3f, .32f, 1)),
            new($@"base\characters\garment\citizen_casual\torso\t1_024_tshirt__sweater\t1_024_{family}_tshirt__sweater.mesh", clothes),
            new($@"base\characters\garment\citizen_casual\legs\l1_004_pants__sweatpants\l1_004_{family}_pants__sweatpants.mesh", clothes)
        ]);
    }
}
