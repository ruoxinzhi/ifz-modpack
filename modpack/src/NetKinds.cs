using System;
using System.Collections.Generic;

namespace IFZ.ModPack
{
    /// <summary>
    /// One table that maps what the vanilla build menu calls a thing to the code
    /// path that can actually create it.
    ///
    /// Verified against the corpus (BuildingMenuCanvas.SpawnMainActions:196-300):
    ///   Farm / Minefield / FishermanStructure / ClayPitStructure -> controller.CreateStructure
    ///   Tower   -> TowerFactory.Create(prefab)            (Towers/TowerFactory.cs:18)
    ///   Wall    -> WallFactory.Create(prefab, pos, rot, isGenerated)  (Walls/WallFactory.cs:24)
    ///   Gate    -> GateFactory.Create(prefab)             (Gates/GateFactory.cs:18)
    ///   Building      -> `case PlaceableObjectType.Building: break;` - the vanilla
    ///                    button is a no-op, city buildings are *adopted*, not built
    ///   AdoptBuilding -> BuildingsController.HandleStartAdaptation (click on a
    ///                    building), not a placement
    ///   ConvoyStructure -> migration only
    /// So "everything the player can place" is exactly the set below - anything
    /// else is a button that does nothing in single player either.
    /// </summary>
    public static class NetKinds
    {
        public const string Farm = "farm";
        public const string Mine = "mine";
        public const string Fish = "fish";
        public const string Clay = "clay";
        public const string Tower = "tower";
        public const string Wall = "wall";
        public const string Gate = "gate";
        public const string Adopt = "adopt";
        public const string Solar = "solar";
        public const string Wind = "wind";
        public const string Pole = "pole";

        private static readonly Dictionary<string, string> ByTypeName =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Farm", Farm },
            { "Minefield", Mine },
            { "FishermanStructure", Fish },
            { "ClayPitStructure", Clay },
            { "Tower", Tower },
            { "Wall", Wall },
            { "Gate", Gate },
            { "AdoptBuilding", Adopt },
            { "SolarFarm", Solar },
            { "WindTurbine", Wind },
            { "ElectricPole", Pole }
        };

        private static readonly Dictionary<string, string> ControllerFields =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { Farm, "FarmlandsController" },
            { Mine, "MinefieldController" },
            { Fish, "FishermanStructureController" },
            { Clay, "ClayPitStructureController" },
            { Solar, "SolarFarmsController" },
            { Wind, "WindTurbinesController" }
        };

        private static readonly Dictionary<string, string> Factories =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { Tower, "Gameplay.Rebuilding.Towers.TowerFactory" },
            { Wall, "Gameplay.Rebuilding.Walls.WallFactory" },
            { Gate, "Gameplay.Rebuilding.Gates.GateFactory" }
        };

        private static readonly Dictionary<string, string> Sections =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "Defence", "防御" }, { "Defense", "防御" }, { "Walls", "围墙" },
            { "Food", "食物" }, { "Farm", "农作" }, { "Farming", "农作" },
            { "Production", "生产" }, { "Industry", "工业" },
            { "Storage", "仓储" }, { "Stockroom", "仓储" },
            { "Housing", "居住" }, { "Medical", "医疗" }, { "Health", "医疗" },
            { "Research", "研究" }, { "Military", "军事" }, { "Towers", "塔楼" },
            { "Scavenging", "搜刮" }, { "Water", "水源" }
        };

        /// <summary>Placeable kind for a PlaceableObjectType name; null when not buildable.</summary>
        public static string Of(string placeableTypeName)
        {
            if (string.IsNullOrEmpty(placeableTypeName)) return null;
            string kind;
            return ByTypeName.TryGetValue(placeableTypeName, out kind) ? kind : null;
        }

        /// <summary>Adoption: pick a blueprint, then claim an existing building.</summary>
        public static bool IsAdopt(string kind)
        {
            return string.Equals(kind, Adopt, StringComparison.OrdinalIgnoreCase);
        }

        public static bool Placeable(string kind)
        {
            return !string.IsNullOrEmpty(kind)
                   && (ControllerFields.ContainsKey(kind) || Factories.ContainsKey(kind)
                       || string.Equals(kind, Pole, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>PlaceableObjectsController field to pull the controller from.</summary>
        public static string ControllerField(string kind)
        {
            string field;
            return ControllerFields.TryGetValue(kind ?? "", out field) ? field : null;
        }

        /// <summary>Zenject factory type name for tower / wall / gate.</summary>
        public static string Factory(string kind)
        {
            string name;
            return Factories.TryGetValue(kind ?? "", out name) ? name : null;
        }

        /// <summary>Player-facing section title; never the raw enum name.</summary>
        public static string Section(string enumName)
        {
            string word;
            if (Sections.TryGetValue(enumName ?? "", out word)) return word;
            return "其他";
        }
    }
}
