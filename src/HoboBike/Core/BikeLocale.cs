using System;

namespace HoboBike.Core
{
    /// <summary>
    /// Compile-time edition localization table for HoboBike.
    /// Building with -p:HoboBikeEdition=ZH (default) compiles a standalone Simplified Chinese DLL;
    /// building with -p:HoboBikeEdition=EN (defining HOBOBIKE_EN) compiles a completely independent English DLL
    /// aligned with vanilla Hobo: Tough Life English terminology (Willpower, Trust, Lockpicks, crowns, Morale).
    /// </summary>
    public static class BikeLocale
    {
#if HOBOBIKE_EN
        public const bool IsEnglish = true;
        public const string EditionCode = "EN";
        public const string EditionTag = "English Edition";
#else
        public const bool IsEnglish = false;
        public const string EditionCode = "ZH";
        public const string EditionTag = "中文版";
#endif

        public static string TierName(BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return tier switch
            {
                BikeQualityTier.Rusty => "Rusty",
                BikeQualityTier.Street => "Street",
                BikeQualityTier.Sport => "Sport",
                BikeQualityTier.Luxury => "Luxury",
                _ => "Unknown"
            };
#else
            return tier switch
            {
                BikeQualityTier.Rusty => "破旧",
                BikeQualityTier.Street => "街头",
                BikeQualityTier.Sport => "运动",
                BikeQualityTier.Luxury => "豪华",
                _ => "未知"
            };
#endif
        }

        public static string BikeNounWithTier(BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return $"{TierName(tier)} Bike";
#else
            return $"{TierName(tier)}自行车";
#endif
        }

        public static string BikeNounWithTierLower(BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return $"{TierName(tier).ToLowerInvariant()} bike";
#else
            return $"{TierName(tier)}自行车";
#endif
        }

        public static string DefaultBikeDisplayName(BikeQualityTier? tier, uint netId)
        {
#if HOBOBIKE_EN
            string t = tier.HasValue ? TierName(tier.Value) : "Unknown";
            return $"{t} Bike #{netId}";
#else
            string t = tier.HasValue ? TierName(tier.Value) : "未知";
            return $"{t}自行车 #{netId}";
#endif
        }

        public static string NamedBikeWithTier(string customName, BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return $"{customName.Trim()} ({TierName(tier)})";
#else
            return $"{customName.Trim()}（{TierName(tier)}）";
#endif
        }

        public static string LockName(BikeLockKind kind, int stars)
        {
#if HOBOBIKE_EN
            return kind switch
            {
                BikeLockKind.ChainDial => stars switch
                {
                    1 => "Chain Dial Lock",
                    2 => "Linked Dial Lock",
                    3 => "Tri-Linked Dial Lock",
                    _ => "Full-Linked Dial Lock"
                },
                BikeLockKind.HeavyULock => stars switch
                {
                    1 => "Basic Pin Lock",
                    2 => "Pin-Tumbler U-Lock",
                    3 => "Heavy U-Lock",
                    _ => "Armored Security Lock"
                },
                _ => "Bike Lock"
            };
#else
            return kind switch
            {
                BikeLockKind.ChainDial => stars switch
                {
                    1 => "链条拨盘锁",
                    2 => "联动拨盘锁",
                    3 => "三联差速锁",
                    _ => "全联差速锁"
                },
                BikeLockKind.HeavyULock => stars switch
                {
                    1 => "简易弹子锁",
                    2 => "U型弹子锁",
                    3 => "重型防撬锁",
                    _ => "防盗保险锁"
                },
                _ => "车锁"
            };
#endif
        }

        public static string AppearanceSummary(BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return tier switch
            {
                BikeQualityTier.Rusty => "A rusted beater frame with a bone-dry chain",
                BikeQualityTier.Street => "An everyday street commuter in decent shape",
                BikeQualityTier.Sport => "A lightweight sport frame, well maintained",
                BikeQualityTier.Luxury => "A high-end metallic road/mountain bike worth a small fortune",
                _ => "A bicycle"
            };
#else
            return tier switch
            {
                BikeQualityTier.Rusty => "锈迹斑斑的老旧车架，链条发干",
                BikeQualityTier.Street => "常见的街头通勤车，车况尚可",
                BikeQualityTier.Sport => "轻量化运动车架，保养精良",
                BikeQualityTier.Luxury => "高档金属漆豪华公路/山地车，价值不菲",
                _ => "一辆自行车"
            };
#endif
        }

        public static string EstimatedValueBand(BikeQualityTier tier)
        {
#if HOBOBIKE_EN
            return tier switch
            {
                BikeQualityTier.Rusty => "~115 - 200 cr",
                BikeQualityTier.Street => "~240 - 415 cr",
                BikeQualityTier.Sport => "~475 - 775 cr",
                BikeQualityTier.Luxury => "~900 - 1450 cr",
                _ => "Unknown"
            };
#else
            return tier switch
            {
                BikeQualityTier.Rusty => "约 115 ~ 200 克朗",
                BikeQualityTier.Street => "约 240 ~ 415 克朗",
                BikeQualityTier.Sport => "约 475 ~ 775 克朗",
                BikeQualityTier.Luxury => "约 900 ~ 1450 克朗",
                _ => "估值未知"
            };
#endif
        }

        // =========================================================================
        // Core Rules (AntonServiceCalculator / OwnershipAndTheftRules / PoliceEnforcementRules)
        // =========================================================================
        public static string LaunderNeedBikeNearby()
        {
#if HOBOBIKE_EN
            return "Park a stolen bike within 15m outside";
#else
            return "把偷来的自行车停在门外 15 米内";
#endif
        }

        public static string LaunderTrustTooLow(int required, int current)
        {
#if HOBOBIKE_EN
            return $"Not enough Trust (need {required}, have {current})";
#else
            return $"信任值不足（需要 {required}，当前 {current}）";
#endif
        }

        public static string LaunderCashTooLow(int required, int current)
        {
#if HOBOBIKE_EN
            return $"Not enough crowns (need {required} cr, have {current} cr)";
#else
            return $"克朗不足（需要 {required} 克朗，当前 {current} 克朗）";
#endif
        }

        public static string RepairNoBikeNearby()
        {
#if HOBOBIKE_EN
            return "No bike nearby to repair";
#else
            return "附近没有可维修的车辆";
#endif
        }

        public static string RepairNotNeeded()
        {
#if HOBOBIKE_EN
            return "Bike is in good shape, no repair needed";
#else
            return "车况完好，无需维修";
#endif
        }

        public static string RepairStatusText(bool canAfford, int cost)
        {
#if HOBOBIKE_EN
            return canAfford ? $"Repair to 100% ({cost} cr)" : $"Not enough crowns (need {cost} cr)";
#else
            return canAfford ? $"修复至 100%（{cost} cr）" : $"克朗不足（需 {cost} cr）";
#endif
        }

        public static string LockpickBlockedBeingRidden()
        {
#if HOBOBIKE_EN
            return "This bike is currently being ridden";
#else
            return "车辆正在骑行中";
#endif
        }

        public static string LockpickBlockedByOther()
        {
#if HOBOBIKE_EN
            return "Someone is already picking this lock";
#else
            return "已有人正在撬这辆车的锁";
#endif
        }

        public static string LockpickBlockedOwnBike()
        {
#if HOBOBIKE_EN
            return "This is your own legal bike — no lockpicking needed";
#else
            return "这是你自己的合法车辆，无需撬锁";
#endif
        }

        public static string LockpickBlockedAuthorized()
        {
#if HOBOBIKE_EN
            return "The owner shared riding permission with you — hop right on";
#else
            return "车主已向你开放骑乘权限，可直接骑行";
#endif
        }

        public static string LockpickBlockedUnlocked()
        {
#if HOBOBIKE_EN
            return "This bike isn't locked — just hop on";
#else
            return "该车辆未上锁，可直接骑走";
#endif
        }

        public static string ArrestPenaltySummary(
            bool bikeConfiscated,
            int fineDue,
            int deducted,
            int shortfall,
            float extraPrisonSec,
            float moralePenalty)
        {
#if HOBOBIKE_EN
            string prefix = bikeConfiscated ? "Illegal bicycle confiscated!" : "Arrested for bike theft!";
            return shortfall > 0
                ? $"{prefix} Fine {fineDue} cr, paid {deducted} cr. Unpaid {shortfall} cr added +{extraPrisonSec:0}s jail time and -{moralePenalty:0} Morale."
                : $"{prefix} Paid {deducted} cr fine and sent to jail.";
#else
            string prefix = bikeConfiscated ? "非法自行车已被没收！" : "偷车被捕！";
            return shortfall > 0
                ? $"{prefix}应罚 {fineDue} cr，实扣 {deducted} cr，欠缴 {shortfall} cr 折算加刑 +{extraPrisonSec:0} 秒并损失 {moralePenalty:0} 士气。"
                : $"{prefix}已缴纳罚款 {deducted} cr 并关入监狱。";
#endif
        }
    }
}
