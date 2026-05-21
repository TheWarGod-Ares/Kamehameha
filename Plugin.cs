using BepInEx;
using BlackMagicAPI.Managers;
using HarmonyLib;

namespace Kamehameha
{
    [BepInPlugin(Plugin.GUID, Plugin.NAME, Plugin.VERSION)]
    [BepInDependency("com.d1gq.black.magic.api")]
    [BepInDependency("com.magearena.modsync", BepInDependency.DependencyFlags.HardDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string GUID    = "com.thewargod_ares.kamehameha";
        public const string NAME    = "Kamehameha";
        public const string VERSION = "1.0.0";

        // ModSync: both host and client must have this mod installed
        public static string modsync = "all";
        private void Awake()
        {
            new Harmony(GUID).PatchAll(typeof(Plugin).Assembly);
            BlackMagicManager.RegisterSpell(this, typeof(KamehamehaData), typeof(KamehamehaLogic));
            Logger.LogInfo("Kamehameha loaded — say 'Kamehameha' to ascend.");
        }
    }
}
