using BepInEx.Configuration;
using HoboBike.Core;
using UnityEngine;

namespace HoboBike.Config
{
    public sealed class BikeModConfig
    {
        // General & Unlock
        public ConfigEntry<bool> UnlockWithoutAntonQuest { get; }
        public ConfigEntry<bool> EnableDebugTestingMode { get; }
        public ConfigEntry<KeyCode> ToggleDebugPanelKey { get; }
        public ConfigEntry<int> MinActiveStreetBikes { get; }
        public ConfigEntry<int> MaxActiveStreetBikes { get; }
        public ConfigEntry<float> RespawnCooldownMinHours { get; }
        public ConfigEntry<float> RespawnCooldownMaxHours { get; }

        // Riding & Controls
        public ConfigEntry<float> GlobalSpeedScale { get; }
        public ConfigEntry<float> CruiseStaminaFraction { get; }
        public ConfigEntry<bool> EnableCameraCornerLean { get; }
        public ConfigEntry<float> FreeLookMouseSensitivity { get; }
        public ConfigEntry<float> SoundVolume { get; }

        // Keybinds
        public ConfigEntry<KeyCode> InteractBikeKey { get; }
        public ConfigEntry<KeyCode> ToggleTeammatePermKey { get; }
        public ConfigEntry<KeyCode> RenameBikeKey { get; }
        public ConfigEntry<KeyCode> UnstickBikeKey { get; }
        public ConfigEntry<KeyCode> RingBellKey { get; }
        public ConfigEntry<KeyCode> ToggleHeadlampKey { get; }
        public ConfigEntry<KeyCode> EmergencyRepairKey { get; }

        // Police & Economy
        public ConfigEntry<float> FineValueRatio { get; }
        public ConfigEntry<float> ParkedImpoundDurationSec { get; }
        public ConfigEntry<float> AbandonedBikeTimeoutHours { get; }
        public ConfigEntry<float> PoliceRideDetectRadius { get; }
        public ConfigEntry<float> PoliceParkedDetectRadius { get; }

        public BikeModConfig(ConfigFile config)
        {
#if HOBOBIKE_EN
            UnlockWithoutAntonQuest = config.Bind(
                "1_General", "UnlockWithoutAntonQuest", false,
                "Debug option: set to true to skip Anton's first bike-stealing quest and unlock citywide bike spawns immediately (default false, follows normal progression).");

            EnableDebugTestingMode = config.Bind(
                "1_General", "EnableDebugTestingMode", false,
                "QA debug panel toggle (default false / hidden for regular co-op play; set to true to open the debug panel with F9).");

            ToggleDebugPanelKey = config.Bind(
                "3_Keybinds", "ToggleDebugPanelKey", KeyCode.F9,
                "Hotkey to toggle the QA debug testing panel (default F9).");

            MinActiveStreetBikes = config.Bind(
                "1_General", "MinActiveStreetBikes", 8,
                new ConfigDescription("Minimum active locked street bicycles maintained across the 23 city spawn points.", new AcceptableValueRange<int>(2, 20)));

            MaxActiveStreetBikes = config.Bind(
                "1_General", "MaxActiveStreetBikes", 12,
                new ConfigDescription("Maximum active locked street bicycles maintained across the 23 city spawn points.", new AcceptableValueRange<int>(4, 23)));

            RespawnCooldownMinHours = config.Bind(
                "1_General", "RespawnCooldownMinHours", 12f,
                new ConfigDescription("Minimum respawn cooldown (in-game hours) for a spawn spot after its bike is stolen.", new AcceptableValueRange<float>(1f, 72f)));

            RespawnCooldownMaxHours = config.Bind(
                "1_General", "RespawnCooldownMaxHours", 24f,
                new ConfigDescription("Maximum respawn cooldown (in-game hours) for a spawn spot after its bike is stolen.", new AcceptableValueRange<float>(2f, 96f)));

            GlobalSpeedScale = config.Bind(
                "2_Riding", "GlobalSpeedScale", 1.0f,
                new ConfigDescription("Global bicycle riding speed multiplier.", new AcceptableValueRange<float>(0.6f, 1.8f)));

            CruiseStaminaFraction = config.Bind(
                "2_Riding", "CruiseStaminaFraction", 0.20f,
                new ConfigDescription("Stamina drain ratio while cruising compared to vanilla sprinting (default 0.20 = 20%).", new AcceptableValueRange<float>(0.0f, 0.8f)));

            EnableCameraCornerLean = config.Bind(
                "2_Riding", "EnableCameraCornerLean", true,
                "Subtly tilt the first-person camera when cornering at speed (disable if prone to motion sickness).");

            FreeLookMouseSensitivity = config.Bind(
                "2_Riding", "FreeLookMouseSensitivity", 2.2f,
                new ConfigDescription("First-person riding mouse free-look sensitivity (horizontal ±142 deg / vertical -82 to +78 deg with progressive edge resistance).", new AcceptableValueRange<float>(0.5f, 6.0f)));

            SoundVolume = config.Bind(
                "2_Riding", "SoundVolume", 0.70f,
                new ConfigDescription("Procedural mod SFX volume (bell, lockpicking audio cues, police whistle, crashes).", new AcceptableValueRange<float>(0.0f, 1.0f)));

            InteractBikeKey = config.Bind("3_Keybinds", "InteractBikeKey", KeyCode.E, "Mount / dismount / lockpick / call police on bike thief");
            ToggleTeammatePermKey = config.Bind("3_Keybinds", "ToggleTeammatePermKey", KeyCode.T, "Toggle teammate riding permission on your laundered bike");
            RenameBikeKey = config.Bind("3_Keybinds", "RenameBikeKey", KeyCode.N, "Set a custom name while aiming at your laundered bike");
            UnstickBikeKey = config.Bind("3_Keybinds", "UnstickBikeKey", KeyCode.R, "Upright / unstick a nearby parked bike while on foot");
            RingBellKey = config.Bind("3_Keybinds", "RingBellKey", KeyCode.B, "Ring bicycle bell while riding");
            ToggleHeadlampKey = config.Bind("3_Keybinds", "ToggleHeadlampKey", KeyCode.F, "Toggle bicycle headlamp while riding");
            EmergencyRepairKey = config.Bind("3_Keybinds", "EmergencyRepairKey", KeyCode.G, "Field-repair a broken chain to 30% durability for 5 cr");

            FineValueRatio = config.Bind(
                "4_PoliceAndEconomy", "FineValueRatio", 0.60f,
                new ConfigDescription("Arrest fine as a fraction of the illegal bike's appraised value (default 0.60 = 60%).", new AcceptableValueRange<float>(0.2f, 1.2f)));

            ParkedImpoundDurationSec = config.Bind(
                "4_PoliceAndEconomy", "ParkedImpoundDurationSec", 5.0f,
                new ConfigDescription("Seconds required for patrolling police to inspect and impound a parked illegal bike.", new AcceptableValueRange<float>(2f, 15f)));

            AbandonedBikeTimeoutHours = config.Bind(
                "4_PoliceAndEconomy", "AbandonedBikeTimeoutHours", 6.0f,
                new ConfigDescription("In-game hours before unattended older stolen bikes are swept up by police.", new AcceptableValueRange<float>(1f, 48f)));

            PoliceRideDetectRadius = config.Bind(
                "4_PoliceAndEconomy", "PoliceRideDetectRadius", 22f,
                new ConfigDescription("Max detection range (meters) for patrol police spotting a player riding an illegal bike.", new AcceptableValueRange<float>(10f, 40f)));

            PoliceParkedDetectRadius = config.Bind(
                "4_PoliceAndEconomy", "PoliceParkedDetectRadius", 16f,
                new ConfigDescription("Max detection range (meters) for patrol police spotting a parked illegal bike.", new AcceptableValueRange<float>(8f, 30f)));
#else
            UnlockWithoutAntonQuest = config.Bind(
                "1_General", "UnlockWithoutAntonQuest", false,
                "调试选项：设为 true 可跳过首次安东偷车任务直接解锁全城自由偷车与刷新（默认 false，遵守正常游戏流程）。");

            EnableDebugTestingMode = config.Bind(
                "1_General", "EnableDebugTestingMode", false,
                "临时测试调试模式开关（默认 false 隐藏面板，便于正式与好友联机游玩；如需测试可在配置文件中手动改为 true 后按 F9 呼出）。");

            ToggleDebugPanelKey = config.Bind(
                "3_Keybinds", "ToggleDebugPanelKey", KeyCode.F9,
                "呼出/收起临时调试测试面板的快捷键（默认 F9，避开 HoboAssist 的 F5/F6/F8）。");

            MinActiveStreetBikes = config.Bind(
                "1_General", "MinActiveStreetBikes", 8,
                new ConfigDescription("全城 23 个刷新点维持的最少可偷自行车数量。", new AcceptableValueRange<int>(2, 20)));

            MaxActiveStreetBikes = config.Bind(
                "1_General", "MaxActiveStreetBikes", 12,
                new ConfigDescription("全城 23 个刷新点维持的最多可偷自行车数量。", new AcceptableValueRange<int>(4, 23)));

            RespawnCooldownMinHours = config.Bind(
                "1_General", "RespawnCooldownMinHours", 12f,
                new ConfigDescription("点位自行车被偷后的最短补刷冷却（游戏内小时）。", new AcceptableValueRange<float>(1f, 72f)));

            RespawnCooldownMaxHours = config.Bind(
                "1_General", "RespawnCooldownMaxHours", 24f,
                new ConfigDescription("点位自行车被偷后的最长补刷冷却（游戏内小时）。", new AcceptableValueRange<float>(2f, 96f)));

            GlobalSpeedScale = config.Bind(
                "2_Riding", "GlobalSpeedScale", 1.0f,
                new ConfigDescription("自行车整体骑行速度倍率。", new AcceptableValueRange<float>(0.6f, 1.8f)));

            CruiseStaminaFraction = config.Bind(
                "2_Riding", "CruiseStaminaFraction", 0.20f,
                new ConfigDescription("普通巡航时体力消耗相对于原版跑步的比例（默认 0.20 即跑步的 20%）。", new AcceptableValueRange<float>(0.0f, 0.8f)));

            EnableCameraCornerLean = config.Bind(
                "2_Riding", "EnableCameraCornerLean", true,
                "高速转弯时第一人称镜头是否轻微侧倾（±6°；易晕 3D 可关闭）。");

            FreeLookMouseSensitivity = config.Bind(
                "2_Riding", "FreeLookMouseSensitivity", 2.2f,
                new ConfigDescription("骑行第一人称鼠标自由环视灵敏度（水平 ±142° / 垂直 -82°~+78°，边缘渐进阻力）。", new AcceptableValueRange<float>(0.5f, 6.0f)));

            SoundVolume = config.Bind(
                "2_Riding", "SoundVolume", 0.70f,
                new ConfigDescription("模组程序化音效音量（车铃、开锁声纹、警哨、撞车等）。", new AcceptableValueRange<float>(0.0f, 1.0f)));

            InteractBikeKey = config.Bind("3_Keybinds", "InteractBikeKey", KeyCode.E, "上车 / 下车 / 撬锁 / 现场报警快捷键");
            ToggleTeammatePermKey = config.Bind("3_Keybinds", "ToggleTeammatePermKey", KeyCode.T, "车主切换洗白车是否允许队友借骑");
            RenameBikeKey = config.Bind("3_Keybinds", "RenameBikeKey", KeyCode.N, "瞄准自己已洗白的自行车时为其自定义命名");
            UnstickBikeKey = config.Bind("3_Keybinds", "UnstickBikeKey", KeyCode.R, "下车时近距离扶正/推离卡点自行车");
            RingBellKey = config.Bind("3_Keybinds", "RingBellKey", KeyCode.B, "骑行时按响车铃");
            ToggleHeadlampKey = config.Bind("3_Keybinds", "ToggleHeadlampKey", KeyCode.F, "骑行时开关车头灯");
            EmergencyRepairKey = config.Bind("3_Keybinds", "EmergencyRepairKey", KeyCode.G, "车辆断链报废时就地应急抢修至 30% 耐久");

            FineValueRatio = config.Bind(
                "4_PoliceAndEconomy", "FineValueRatio", 0.60f,
                new ConfigDescription("骑黑车被抓后的罚款占车辆估值比例（默认 60%）。", new AcceptableValueRange<float>(0.2f, 1.2f)));

            ParkedImpoundDurationSec = config.Bind(
                "4_PoliceAndEconomy", "ParkedImpoundDurationSec", 5.0f,
                new ConfigDescription("巡警发现路边黑车后完成检查登记并没收所需秒数。", new AcceptableValueRange<float>(2f, 15f)));

            AbandonedBikeTimeoutHours = config.Bind(
                "4_PoliceAndEconomy", "AbandonedBikeTimeoutHours", 6.0f,
                new ConfigDescription("闲置旧未洗白黑车放置多少游戏内小时后会被警察巡查清运没收。", new AcceptableValueRange<float>(1f, 48f)));

            PoliceRideDetectRadius = config.Bind(
                "4_PoliceAndEconomy", "PoliceRideDetectRadius", 22f,
                new ConfigDescription("巡警发现骑黑车玩家的最远视距（米）。", new AcceptableValueRange<float>(10f, 40f)));

            PoliceParkedDetectRadius = config.Bind(
                "4_PoliceAndEconomy", "PoliceParkedDetectRadius", 16f,
                new ConfigDescription("巡警发现路边违停黑车的最远视距（米）。", new AcceptableValueRange<float>(8f, 30f)));
#endif
        }

        public BikeTuningConfig BuildTuningConfig()
        {
            return new BikeTuningConfig
            {
                GlobalSpeedScale = GlobalSpeedScale.Value,
                CruiseStaminaFraction = CruiseStaminaFraction.Value,
                FineValueRatio = FineValueRatio.Value,
                ParkedImpoundDurationSec = ParkedImpoundDurationSec.Value,
                AbandonedBikeTimeoutHours = AbandonedBikeTimeoutHours.Value,
                PoliceRideDetectRadius = PoliceRideDetectRadius.Value,
                PoliceParkedDetectRadius = PoliceParkedDetectRadius.Value,
                MinActiveStreetBikes = MinActiveStreetBikes.Value,
                MaxActiveStreetBikes = Mathf.Max(MinActiveStreetBikes.Value, MaxActiveStreetBikes.Value),
                RespawnCooldownMinHours = RespawnCooldownMinHours.Value,
                RespawnCooldownMaxHours = Mathf.Max(RespawnCooldownMinHours.Value, RespawnCooldownMaxHours.Value)
            };
        }
    }
}
