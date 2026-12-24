// SPDX-License-Identifier: GPL-3.0-only
using System.Text.RegularExpressions;

namespace NCWE.Core;

public enum FurnitureRoom { Bedroom, Living, Kitchen, Bathroom, Office, Hobby, Outdoors, Other }

// In the order the cards of a room come in.
public enum FurnitureKind
{
    Bed, Bedding, Wardrobe, Nightstand, Cabinet, Shelf, Sofa, Armchair, Table, Chair, Stool, Bench, Desk, OfficeChair, FilingCabinet, Safe, Computer, Screen,
    Lamp, Rug, Curtain, Mirror, Picture, Plant, Vase, Decor, Fireplace, Aquarium, Climate,
    KitchenCounter, BarCounter, Fridge, Stove, Appliance, Sink, Tableware,
    Toilet, Shower, Towel, BathroomFurniture, WashingMachine,
    Gym, Music, Games, Toys,
    Lounger, Umbrella, Camping, StreetLamp, Bin,
    Lab, ShopFitting, Vending, Box, WorkLight
}

// The game's furniture by what it is and the rooms it goes in, told from the names of its files and folders:
// the meshes carry nothing else that says it.
public static class FurnitureCatalog
{
    private const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant;

    // Whole words of a name, which `_` and digits part: "bed" is not in "embedded", "tub" not in "tube".
    private static Regex Words(string words) => new($"(?<![a-z])(?:{words})(?:s|es)?(?![a-z])", Loose);

    // Where furniture is kept; what else is under those folders is not looked at.
    private static readonly Regex Kept = new(@"\\(decoration|furniture)\\|\\gameplay\\devices\\", Loose);
    private static readonly Regex NotKept = new(@"\\(architecture|characters|vehicles|weapons|fx|apparel|clothes|food|decals|stickers|advertising|public_utility|prefabs|_temp|_meshes|attachments|doors|adult)\\", Loose);
    // Stand-ins, wreckage, wiring, and meshes baked for one place or effect.
    private static readonly Regex NotWhole = new(@"proxy|shadow|occlu|collision|collider|_lod|destr|dstr|_dst|broken|debris|debries|fragment|exploded|blockout|floaters|\d{7,}|(?<![a-z])(cables?|wires?|corpse|sim|decals?|ui|logo|conveyor|solar|transformer|generator)(?![a-z])", Loose);

    // The first that fits: a side table before a table, an office chair before a chair.
    private static readonly (FurnitureKind Kind, Regex Name)[] Rules =
    [
        (FurnitureKind.Bedding, Words("pillow|blanket|quilt|duvet|bedding|bed_?sheet|mattress_[a-z]_cloth")),
        (FurnitureKind.Lounger, Words("deck_?chair|sun_?bed|sun_?lounger|hammock")),
        // A desk lamp is a lamp, what tidies a desk is not one.
        (FurnitureKind.Lamp, Words("desk_lamp|lamp(_[0-9]+)?_desk")),
        (FurnitureKind.Decor, Words("desk_organizer")),
        (FurnitureKind.Bed, Words("bed|bunk_?bed|mattress")),
        (FurnitureKind.WashingMachine, Words("washing_machine|washer|laundry|dryer_machine")),
        (FurnitureKind.Toilet, Words("toilet|toilette|urinal")),
        (FurnitureKind.Shower, Words("shower|bath_?tub|onsen")),
        (FurnitureKind.Towel, Words("towel(_rack)?")),
        (FurnitureKind.Sink, Words("sink|wash_?basin|tap_sink|faucet")),
        (FurnitureKind.BathroomFurniture, Words("bathroom")),
        (FurnitureKind.Mirror, Words("mirror")),
        (FurnitureKind.Fridge, Words("fridge|refrigerator|freezer|ice_machine|ice_maker")),
        (FurnitureKind.Stove, Words("stove|oven|microwave|cooking_appliance|cooker")),
        (FurnitureKind.Appliance, Words("coffee_machine|kitchen_appliance|drink_machine|vacuum_sealer|toaster|blender")),
        (FurnitureKind.FilingCabinet, Words("file_cabinet|filing_cabinet")),
        (FurnitureKind.Wardrobe, Words("wardrobe|locker|commode|closet")),
        (FurnitureKind.Nightstand, Words("side_table|night_?stand|bedside(_table)?")),
        (FurnitureKind.OfficeChair, Words("office_chair|office_stool")),
        (FurnitureKind.Armchair, Words("arm_?chair|bean_bag|low_seat|lounge_chair|couchette")),
        (FurnitureKind.Sofa, Words("sofa|couch")),
        (FurnitureKind.Stool, Words("stool|bar_counter_[0-9]+_[a-z]_stool")),
        (FurnitureKind.Bench, Words("bench")),
        (FurnitureKind.Chair, Words("chair|cinema_seat")),
        (FurnitureKind.Desk, Words("desk|workstation")),
        (FurnitureKind.Fireplace, Words("fire_?place")),
        (FurnitureKind.Aquarium, Words("aquarium|aquqrium|fish_?tank")),
        (FurnitureKind.Umbrella, Words("umbrella|parasol")),
        (FurnitureKind.Camping, Words("tent|camping|sleeping_bag|bbq|barbecue|flamingo_garden")),
        (FurnitureKind.Table, Words("table")),
        (FurnitureKind.BarCounter, Words("bar_counter|bar_[a-z]_counter|bar_[a-z]_table|club_bar_cabinet")),
        (FurnitureKind.ShopFitting, Words("shop|market|showcase|(cloth_|floor_)?display_(case|stand)|floor_display|cash_register|vending_kiosk")),
        (FurnitureKind.Vending, Words("vending_machine|drop_point")),
        (FurnitureKind.KitchenCounter, Words("kitchen|counter")),
        (FurnitureKind.Cabinet, Words("cabinet|cupboard|sideboard|dresser|drawer_unit")),
        (FurnitureKind.Safe, Words("safe")),
        (FurnitureKind.Shelf, Words("shelf|shelves|bookshelf|bookcase|wall_rack")),
        (FurnitureKind.Computer, Words("computer(_panels)?|laptop|keyboard|monitor|data_terminal|service_computer")),
        // A folding screen divides a room; it shows nothing.
        (FurnitureKind.Decor, Words("asian_screen|room_divider|folding_screen|dream_catcher|disco_ball|sculpture|statue|trophy|figurine|hand_fan|telescope|katana_stand|globe|clock")),
        (FurnitureKind.Screen, Words("television|tv|wall_screen|screens?_decoration")),
        (FurnitureKind.Gym, Words("gym|gym_weights|punching_bag|boxing_gloves|dumbbell|treadmill|wooden_dummy")),
        (FurnitureKind.Music, Words("guitar|drums?|piano|balalaika|amplifier|speaker|microphone|dj_set|record_player|vinyl|juke_?box|pandeiro|handpan_drum|conga_drum")),
        (FurnitureKind.Games, Words("arcade|game_machine|pachinko|billiard|casino|roulette|poker|playing_cards|game_card|basketball|dart_?board|go_board|warri_board|surf_board|hockey_stick|cricket_bat|loteria|ball_[a-z]_billiard")),
        (FurnitureKind.Curtain, Words("curtain|drape|window_blinds?")),
        (FurnitureKind.Rug, Words("carpet|rug|floor_mat|doormat")),
        (FurnitureKind.Picture, Words("painting|picture_frame|poster")),
        (FurnitureKind.Plant, Words("plant|planter|flower_pot|bonsai")),
        (FurnitureKind.Vase, Words("vase")),
        (FurnitureKind.Climate, Words("air_?conditioner|ceiling_fan|heater|radiator|air_purifier")),
        (FurnitureKind.Lamp, Words("lamp|lantern|chandelier|candle(stick)?|ceiling_light|wall_light|corridor_light"))
    ];

    private static readonly Regex LabName = Words("lab|morgue|medical|surgical|bio_monitor");
    private static readonly Regex LabFolder = new(@"\\(furniture\\lab|electronics\\medical|decoration\\medical)\\", Loose);
    private static readonly Regex BinName = Words("bin|trash_?can|garbage_can|dumpster");
    private static readonly Regex BoxName = Words("crate|box|cardboard_box|barrel");

    public static FurnitureKind? Of(string path)
    {
        if (!Kept.IsMatch(path) || NotKept.IsMatch(path)) return null;
        string name = NameOnly(path); if (NotWhole.IsMatch(name)) return null;
        bool In(string folder) => path.Contains(folder, StringComparison.OrdinalIgnoreCase);
        // Folders that say more than the names in them.
        if (LabFolder.IsMatch(path) || LabName.IsMatch(name)) return FurnitureKind.Lab;
        if (In(@"\garbage\")) return BinName.IsMatch(name) ? FurnitureKind.Bin : null;
        if (BinName.IsMatch(name)) return FurnitureKind.Bin;
        if (In(@"\music\")) return FurnitureKind.Music;
        if (In(@"\sculptures\")) return FurnitureKind.Decor;
        if (In(@"\dining_accessories\")) return FurnitureKind.Tableware;
        if (In(@"\toys\")) return FurnitureKind.Toys;
        if (In(@"\camping\")) return FurnitureKind.Camping;
        foreach (var (kind, words) in Rules)
        {
            if (!words.IsMatch(name)) continue;
            // Lamps of streets, works and laboratories are not those of a home.
            if (kind == FurnitureKind.Lamp && In(@"\lighting\street\")) return FurnitureKind.StreetLamp;
            if (kind == FurnitureKind.Lamp && (In(@"\lighting\industrial\") || In(@"\lighting\lab\"))) return FurnitureKind.WorkLight;
            return kind;
        }
        // Crates and barrels only where goods are kept: elsewhere a box is a part of a device.
        return In(@"\containers\") && BoxName.IsMatch(name) ? FurnitureKind.Box : null;
    }

    // A piece of an item: a door of a fridge, a drawer, a lid.
    private static readonly Regex PartName = new(@"(?<![a-z])(door|drawer|lid|leg|flap|cover|attachment|part|arm|blades?|handle|cap|key|pedal|wheel|thread|rail|railing|hooks|pole|stick|holder|hollow|noshelves|no_shelves|emmisive|panel|footrest|headrest|mount|cord|quilt|duvet|pot|wall_inside|drain|emissive|device_mesh|tap_[a-z])s?(?![a-z])|_[a-z0-9]_(seat|screen|glass)(_|$)|mirror_([a-z]_)?(frame|bulb|glass)", Loose);
    // For ordering: whole items come first.
    public static bool IsPart(string path)
    {
        // A side table is a whole table, not the side of one.
        if (BuildCatalog.IsFragment(path.Replace("side_table", "table", StringComparison.OrdinalIgnoreCase))) return true;
        string name = NameOnly(path);
        // A coffee machine's pot is a part; a flower pot is not.
        return PartName.IsMatch(name) && !name.Contains("flower_pot", StringComparison.OrdinalIgnoreCase);
    }

    private static readonly FurnitureRoom[][] InRooms = BuildRooms();
    private static FurnitureRoom[][] BuildRooms()
    {
        const FurnitureRoom Bed = FurnitureRoom.Bedroom, Liv = FurnitureRoom.Living, Kit = FurnitureRoom.Kitchen, Bath = FurnitureRoom.Bathroom,
            Off = FurnitureRoom.Office, Hob = FurnitureRoom.Hobby, Out = FurnitureRoom.Outdoors, Oth = FurnitureRoom.Other;
        var rooms = new FurnitureRoom[Enum.GetValues<FurnitureKind>().Length][];
        void Set(FurnitureKind kind, params FurnitureRoom[] into) => rooms[(int)kind] = into;
        Set(FurnitureKind.Bed, Bed); Set(FurnitureKind.Bedding, Bed, Liv); Set(FurnitureKind.Wardrobe, Bed); Set(FurnitureKind.Nightstand, Bed, Liv);
        Set(FurnitureKind.Cabinet, Liv, Bed, Off); Set(FurnitureKind.Shelf, Liv, Off, Oth); Set(FurnitureKind.Sofa, Liv); Set(FurnitureKind.Armchair, Liv, Bed);
        Set(FurnitureKind.Table, Liv, Kit, Off); Set(FurnitureKind.Chair, Liv, Kit, Off); Set(FurnitureKind.Stool, Kit, Liv); Set(FurnitureKind.Bench, Out, Hob);
        Set(FurnitureKind.Desk, Off, Bed); Set(FurnitureKind.OfficeChair, Off); Set(FurnitureKind.FilingCabinet, Off); Set(FurnitureKind.Safe, Off, Bed);
        Set(FurnitureKind.Computer, Off, Bed); Set(FurnitureKind.Screen, Liv, Bed); Set(FurnitureKind.Lamp, Liv, Bed, Off); Set(FurnitureKind.Rug, Liv, Bed);
        Set(FurnitureKind.Curtain, Liv, Bed, Bath); Set(FurnitureKind.Mirror, Bath, Bed); Set(FurnitureKind.Picture, Liv, Bed, Off); Set(FurnitureKind.Plant, Liv, Off, Out);
        Set(FurnitureKind.Vase, Liv, Bed); Set(FurnitureKind.Decor, Liv, Off); Set(FurnitureKind.Fireplace, Liv); Set(FurnitureKind.Aquarium, Liv); Set(FurnitureKind.Climate, Liv, Bed, Off);
        Set(FurnitureKind.KitchenCounter, Kit); Set(FurnitureKind.BarCounter, Kit, Hob); Set(FurnitureKind.Fridge, Kit); Set(FurnitureKind.Stove, Kit); Set(FurnitureKind.Appliance, Kit);
        Set(FurnitureKind.Sink, Kit, Bath); Set(FurnitureKind.Tableware, Kit); Set(FurnitureKind.Toilet, Bath); Set(FurnitureKind.Shower, Bath); Set(FurnitureKind.Towel, Bath);
        Set(FurnitureKind.BathroomFurniture, Bath); Set(FurnitureKind.WashingMachine, Bath, Kit);
        Set(FurnitureKind.Gym, Hob); Set(FurnitureKind.Music, Hob, Liv); Set(FurnitureKind.Games, Hob); Set(FurnitureKind.Toys, Hob, Bed);
        Set(FurnitureKind.Lounger, Out); Set(FurnitureKind.Umbrella, Out); Set(FurnitureKind.Camping, Out); Set(FurnitureKind.StreetLamp, Out); Set(FurnitureKind.Bin, Out, Kit, Off);
        Set(FurnitureKind.Lab, Oth); Set(FurnitureKind.ShopFitting, Oth); Set(FurnitureKind.Vending, Oth, Off); Set(FurnitureKind.Box, Oth); Set(FurnitureKind.WorkLight, Oth);
        return rooms;
    }

    // The first is the room it is mostly found in.
    public static IReadOnlyList<FurnitureRoom> Rooms(FurnitureKind kind) => InRooms[(int)kind];

    // In English, the text the interface translates.
    public static string Label(FurnitureRoom room) => room switch { FurnitureRoom.Living => "Living room", FurnitureRoom.Hobby => "Hobby and leisure", FurnitureRoom.Other => "Other places", _ => room.ToString() };
    public static string Label(FurnitureKind kind) => kind switch
    {
        FurnitureKind.Bed => "Beds", FurnitureKind.Bedding => "Pillows and bedding", FurnitureKind.Wardrobe => "Wardrobes and lockers", FurnitureKind.Nightstand => "Side tables", FurnitureKind.Cabinet => "Cabinets",
        FurnitureKind.Shelf => "Shelves", FurnitureKind.Sofa => "Sofas", FurnitureKind.Armchair => "Armchairs", FurnitureKind.Table => "Tables", FurnitureKind.Chair => "Chairs", FurnitureKind.Stool => "Stools",
        FurnitureKind.Bench => "Benches", FurnitureKind.Desk => "Desks", FurnitureKind.OfficeChair => "Office chairs", FurnitureKind.FilingCabinet => "Filing cabinets", FurnitureKind.Safe => "Safes",
        FurnitureKind.Computer => "Computers", FurnitureKind.Screen => "TVs and screens", FurnitureKind.Lamp => "Lamps", FurnitureKind.Rug => "Rugs", FurnitureKind.Curtain => "Curtains",
        FurnitureKind.Mirror => "Mirrors", FurnitureKind.Picture => "Paintings and posters", FurnitureKind.Plant => "Plants and planters", FurnitureKind.Vase => "Vases", FurnitureKind.Decor => "Decoration",
        FurnitureKind.Fireplace => "Fireplaces", FurnitureKind.Aquarium => "Aquariums", FurnitureKind.Climate => "Fans and air conditioners", FurnitureKind.KitchenCounter => "Kitchen counters",
        FurnitureKind.BarCounter => "Bar counters", FurnitureKind.Fridge => "Fridge", FurnitureKind.Stove => "Stoves and ovens", FurnitureKind.Appliance => "Kitchen appliances",
        FurnitureKind.Sink => "Sinks", FurnitureKind.Tableware => "Tableware and pans", FurnitureKind.Toilet => "Toilets", FurnitureKind.Shower => "Showers and bathtubs", FurnitureKind.Towel => "Towels",
        FurnitureKind.BathroomFurniture => "Bathroom furniture", FurnitureKind.WashingMachine => "Washing and laundry", FurnitureKind.Gym => "Gym", FurnitureKind.Music => "Music", FurnitureKind.Games => "Games",
        FurnitureKind.Toys => "Toys", FurnitureKind.Lounger => "Loungers", FurnitureKind.Umbrella => "Umbrellas", FurnitureKind.Camping => "Camping and garden", FurnitureKind.StreetLamp => "Street lamps",
        FurnitureKind.Bin => "Trash bins", FurnitureKind.Lab => "Lab and medical", FurnitureKind.ShopFitting => "Shop fittings", FurnitureKind.Vending => "Vending machines",
        FurnitureKind.Box => "Boxes and barrels", FurnitureKind.WorkLight => "Work lights", _ => kind.ToString()
    };

    // Whether typed words are the name of a category: each begins one of its words.
    public static bool Names(IReadOnlyList<string> terms, string label)
    {
        var words = label.Split([' ', ',', '-', '/'], StringSplitOptions.RemoveEmptyEntries);
        return terms.Count > 0 && terms.All(t => t.Length > 1 && words.Any(w => w.StartsWith(t, StringComparison.CurrentCultureIgnoreCase)));
    }

    private static string NameOnly(string path)
    {
        int slash = path.LastIndexOf('\\'), dot = path.LastIndexOf('.');
        return dot > slash ? path[(slash + 1)..dot] : path[(slash + 1)..];
    }
}
