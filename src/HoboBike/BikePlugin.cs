using BepInEx;
using BepInEx.Logging;
using BepInEx.Unity.IL2CPP;
using HarmonyLib;
using HoboBike.Config;
using HoboBike.GameBridge;

namespace HoboBike
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class BikePlugin : BasePlugin
    {
        public const string PluginGuid = "com.hobobike.mod";
        public const string PluginName = "HoboBike";
        public const string PluginVersion = "1.0.0";

        public static ManualLogSource LogSource { get; private set; } = null!;
        public static BikeModConfig Settings { get; private set; } = null!;
        public static Harmony HarmonyInstance { get; private set; } = null!;
        public static HoboBikeBehaviour? Behaviour { get; private set; }

        public override void Load()
        {
            LogSource = Log;
            Settings = new BikeModConfig(Config);

            HarmonyInstance = new Harmony(PluginGuid);
            BikeGameHooks.ApplyAll(HarmonyInstance);

            Behaviour = AddComponent<HoboBikeBehaviour>();

            LogSource.LogInfo(
                $"{PluginName} v{PluginVersion} [{Core.BikeLocale.EditionCode}] loaded (Hardcore Multiplayer Bicycle Edition). " +
                $"Interact={Settings.InteractBikeKey.Value}, Perm={Settings.ToggleTeammatePermKey.Value}, Unstick={Settings.UnstickBikeKey.Value}.");
        }

        public override bool Unload()
        {
            try
            {
                HarmonyInstance?.UnpatchSelf();
            }
            catch { }
            return base.Unload();
        }
    }
}
