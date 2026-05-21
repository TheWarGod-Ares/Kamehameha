using BlackMagicAPI.Modules.Spells;
using UnityEngine;

namespace Kamehameha
{
    public class KamehamehaData : SpellData
    {
        public override string Name     => "Kamehameha";
        public override float  Cooldown => 120f;
        public override Color  GlowColor => new Color(0.2f, 0.65f, 1f);

        // Speech recognition alternatives for a hard word to say clearly
        public override string[] SubNames => new string[]
        {
            "Kame Hame Ha",
            "Kame Hame",
            "Kamehame",
            "Camera Hama",
            "Camera Hammer",
            "Came A Hama",
            "Come A Hama",
            "Karma Karma",
        };

        public override bool CanSpawnInTeamChest => false;
        public override bool DebugForceSpawn => false;
    }
}
