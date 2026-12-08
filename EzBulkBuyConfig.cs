using System.Collections.Generic;
using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace EzBulkBuy;

public class EzBulkBuyConfig : ModConfig {
    public override ConfigScope Mode => ConfigScope.ClientSide;

    // Без [Range] tML даёт целым числам ползунок 0..100 — отсюда и потолок в 100.
    // Атрибут на списке применяется к его элементам.
    [Range(1, 1000000)]
    public List<int> Steps = new() { 10, 100, 1000 };

    [DefaultValue(false)]
    public bool ShowStats;

    [DefaultValue(100000)]
    [Range(1000, int.MaxValue)]
    public int CrashWarnThreshold;
}