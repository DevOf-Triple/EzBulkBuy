using System.Collections.Generic;
using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace EzBulkBuy;

public class EzBulkBuyConfig : ModConfig {
    public override ConfigScope Mode => ConfigScope.ClientSide;

    // Шаги для кнопок ±. Сколько шагов — столько пар кнопок. ±max всегда есть.
    public List<int> Steps = new() { 10, 100, 1000 };

    // Блок статистики сбоку. По умолчанию выключен.
    [DefaultValue(false)]
    public bool ShowStats;

    // Порог мигающего предупреждения о возможном краше.
    [DefaultValue(100000)]
    [Range(1000, int.MaxValue)]
    public int CrashWarnThreshold;
}